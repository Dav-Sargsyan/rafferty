using System.Buffers;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace Rafferty2.Core;

/// <param name="Clients">Connections Telegram keeps open through Rafferty right now.</param>
public sealed record TelegramStatus(bool Listening = false, int Clients = 0, string? Problem = null);

/// <summary>
/// A proxy for Telegram Desktop on this computer only. Telegram's data centers are closed by address,
/// which no alt can change, so the app's traffic is carried to the same data centers through the
/// addresses of Telegram's web version. Messages stay encrypted by Telegram itself.
/// </summary>
public sealed class TelegramProxy : IAsyncDisposable
{
    private static readonly TimeSpan OpeningTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan SilenceLimit = TimeSpan.FromSeconds(5);

    private readonly TelegramRoutes _routes;
    private readonly AppLog _log;
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private int _clients;
    private string? _lastProblem;
    private string? _lastRoute;

    public TelegramProxy(AppLog log) : this(log, TelegramRoutes.Shared) { }

    internal TelegramProxy(AppLog log, TelegramRoutes routes)
    {
        _log = log;
        _routes = routes;
    }

    public TelegramStatus Status { get; private set; } = new();

    public event Action? Changed;

    /// <summary>The port in use; differs from the wanted one only when that was 0.</summary>
    public int Port => (_listener?.LocalEndpoint as IPEndPoint)?.Port ?? 0;

    public static string NewSecret() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

    /// <summary>The link that offers Telegram Desktop to use this proxy.</summary>
    public static string Link(int port, string secret) => $"tg://proxy?server=127.0.0.1&port={port}&secret={secret}";

    /// <summary>Starts listening. False when the port is taken.</summary>
    public async Task<bool> StartAsync(int port, string secret)
    {
        await StopAsync().ConfigureAwait(false);
        var listener = new TcpListener(IPAddress.Loopback, port) { ExclusiveAddressUse = true };
        try
        {
            listener.Start();
        }
        catch (SocketException ex)
        {
            listener.Dispose();
            _log.Warning(L.T($"Telegram: порт {port} занят ({ex.SocketErrorCode}).", $"Telegram: port {port} is in use ({ex.SocketErrorCode})."));
            Set(new(Problem: L.T($"Порт {port} занят другой программой.", $"Another program is using port {port}.")));
            return false;
        }
        _listener = listener;
        _cts = new CancellationTokenSource();
        _ = AcceptAsync(listener, Convert.FromHexString(secret), _cts.Token);
        Set(new(Listening: true));
        return true;
    }

    public async Task StopAsync()
    {
        if (_cts is { } cts)
        {
            _cts = null;
            await cts.CancelAsync().ConfigureAwait(false);
        }
        _listener?.Dispose();
        _listener = null;
        Set(new());
    }

    private async Task AcceptAsync(TcpListener listener, byte[] secret, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                var client = await listener.AcceptSocketAsync(token).ConfigureAwait(false);
                _ = ServeAsync(client, secret, token);
            }
            catch (Exception) when (token.IsCancellationRequested) { return; }
            catch (ObjectDisposedException) { return; }
            catch (SocketException) { }
        }
    }

    private async Task ServeAsync(Socket socket, byte[] secret, CancellationToken stop)
    {
        socket.NoDelay = true;
        await using var app = new NetworkStream(socket, ownsSocket: true);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var counted = false;
        try
        {
            var opening = new byte[TelegramCipher.OpeningLength];
            using (var wait = CancellationTokenSource.CreateLinkedTokenSource(stop))
            {
                wait.CancelAfter(OpeningTimeout);
                await app.ReadExactlyAsync(opening, wait.Token).ConfigureAwait(false);
            }
            using var cipher = TelegramCipher.Accept(opening, secret);
            if (cipher is null)
            {
                Report(L.T("Telegram: неверный ключ прокси. Нажмите «Подключить» в Rafferty ещё раз.", "Telegram: wrong proxy key. Press “Connect” in Rafferty again."));
                return;
            }
            Count(+1);
            counted = true;
            await using var link = await _routes.ConnectAsync(cipher.Framing, cipher.Dc, ConnectTimeout, cts.Token).ConfigureAwait(false);
            var route = link.Way.ToString();
            if (Interlocked.Exchange(ref _lastRoute, route) is null) _log.Info(L.T($"Telegram подключён: {route}.", $"Telegram is connected: {route}."));

            var answered = false;
            var started = Environment.TickCount64;
            var up = UploadAsync(app, cipher, link, cts.Token);
            var down = DownloadAsync(link, cipher, app, () => answered = true, cts.Token);
            await Task.WhenAny(up, down).ConfigureAwait(false);
            await cts.CancelAsync().ConfigureAwait(false);
            try { await Task.WhenAll(up, down).ConfigureAwait(false); }
            catch (Exception) { }
            if (!answered && !stop.IsCancellationRequested && Environment.TickCount64 - started > SilenceLimit.TotalMilliseconds)
            {
                _routes.MarkBad(link.Way);
                Report(L.T($"Telegram: {route} не отвечает, пробую другой адрес.", $"Telegram: {route} does not respond, trying another address."));
            }
        }
        catch (Exception) when (stop.IsCancellationRequested) { }
        catch (EndOfStreamException) { }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Report($"Telegram: {ex.Message}");
        }
        finally
        {
            if (counted) Count(-1);
        }
    }

    /// <summary>From the app to Telegram, one whole packet at a time.</summary>
    internal static async Task UploadAsync(Stream app, TelegramCipher cipher, TelegramLink link, CancellationToken token)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        var filled = 0;
        try
        {
            while (true)
            {
                if (filled == buffer.Length)
                {
                    var larger = ArrayPool<byte>.Shared.Rent(buffer.Length * 2);
                    buffer.AsSpan(0, filled).CopyTo(larger);
                    ArrayPool<byte>.Shared.Return(buffer);
                    buffer = larger;
                }
                var got = await app.ReadAsync(buffer.AsMemory(filled), token).ConfigureAwait(false);
                if (got == 0) return;
                cipher.Incoming.Apply(buffer.AsSpan(filled, got));
                filled += got;
                var done = 0;
                while (TelegramPackets.Measure(cipher.Framing, buffer.AsSpan(done, filled - done)) is > 0 and var length)
                {
                    var packet = buffer.AsMemory(done, length);
                    link.Cipher.Outgoing.Apply(packet.Span);
                    await link.SendAsync(packet, token).ConfigureAwait(false);
                    done += length;
                }
                buffer.AsSpan(done, filled - done).CopyTo(buffer);
                filled -= done;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task DownloadAsync(TelegramLink link, TelegramCipher cipher, Stream app, Action answered, CancellationToken token)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            while (await link.ReceiveAsync(buffer, token).ConfigureAwait(false) is > 0 and var got)
            {
                answered();
                link.Cipher.Incoming.Apply(buffer.AsSpan(0, got));
                cipher.Outgoing.Apply(buffer.AsSpan(0, got));
                await app.WriteAsync(buffer.AsMemory(0, got), token).ConfigureAwait(false);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private void Count(int change)
    {
        var now = Interlocked.Add(ref _clients, change);
        if (now == 0) _lastRoute = null;
        // The page only shows whether Telegram is connected, not how many times.
        if (_listener is not null && (Status.Clients == 0) != (now == 0)) Set(Status with { Clients = now });
    }

    /// <summary>The app retries every second; the same trouble is written down once.</summary>
    private void Report(string problem)
    {
        if (Interlocked.Exchange(ref _lastProblem, problem) != problem) _log.Warning(problem);
    }

    private void Set(TelegramStatus status)
    {
        if (status == Status) return;
        Status = status;
        Changed?.Invoke();
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);
}

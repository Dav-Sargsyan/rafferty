using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;

namespace Rafferty2.Core;

/// <summary>One way to a data center: through the address of Telegram's web version, or straight to it when <see cref="Host"/> is null.</summary>
internal sealed record TelegramWay(string? Host, IPAddress Address)
{
    public override string ToString() => Host is null ? L.T($"напрямую {Address}", $"directly {Address}") : $"{Host} ({Address})";
}

/// <summary>An open connection to one of Telegram's data centers.</summary>
internal sealed class TelegramLink : IAsyncDisposable
{
    private readonly ClientWebSocket? _socket;
    private readonly NetworkStream? _stream;

    private TelegramLink(TelegramWay way, TelegramCipher cipher, ClientWebSocket? socket, NetworkStream? stream)
    {
        Way = way;
        Cipher = cipher;
        _socket = socket;
        _stream = stream;
    }

    public TelegramWay Way { get; }
    public TelegramCipher Cipher { get; }

    public static Task<TelegramLink> OpenAsync(TelegramWay way, TelegramFraming framing, short dc, CancellationToken token) =>
        way.Host is null ? OpenDirectAsync(way, framing, dc, token) : OpenWebAsync(way, framing, dc, token);

    private static async Task<TelegramLink> OpenWebAsync(TelegramWay way, TelegramFraming framing, short dc, CancellationToken token)
    {
        var socket = new ClientWebSocket();
        TelegramCipher? cipher = null;
        try
        {
            socket.Options.AddSubProtocol("binary");
            // Telegram's servers drop the connection on any WebSocket ping. The app checks it with its own.
            socket.Options.KeepAliveInterval = TimeSpan.Zero;
            var handler = new SocketsHttpHandler
            {
                UseProxy = false,
                ConnectCallback = async (_, t) => await ConnectAsync(way.Address, t).ConfigureAwait(false),
            };
            using var invoker = new HttpMessageInvoker(handler);
            var path = Math.Abs((int)dc) > TelegramCipher.TestOffset ? "apiws_test" : "apiws";
            await socket.ConnectAsync(new Uri($"wss://{way.Host}/{path}"), invoker, token).ConfigureAwait(false);
            cipher = TelegramCipher.Open(framing, dc, out var opening);
            var link = new TelegramLink(way, cipher, socket, null);
            await link.SendAsync(opening, token).ConfigureAwait(false);
            return link;
        }
        catch
        {
            cipher?.Dispose();
            socket.Dispose();
            throw;
        }
    }

    private static async Task<TelegramLink> OpenDirectAsync(TelegramWay way, TelegramFraming framing, short dc, CancellationToken token) =>
        await OverAsync(way, await ConnectAsync(way.Address, token).ConfigureAwait(false), framing, dc, token).ConfigureAwait(false);

    /// <summary>Begins a conversation over a plain connection that is already open.</summary>
    internal static async Task<TelegramLink> OverAsync(TelegramWay way, NetworkStream stream, TelegramFraming framing, short dc, CancellationToken token)
    {
        TelegramCipher? cipher = null;
        try
        {
            cipher = TelegramCipher.Open(framing, dc, out var opening);
            var link = new TelegramLink(way, cipher, null, stream);
            await link.SendAsync(opening, token).ConfigureAwait(false);
            return link;
        }
        catch
        {
            cipher?.Dispose();
            await stream.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async Task<NetworkStream> ConnectAsync(IPAddress address, CancellationToken token)
    {
        var tcp = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await tcp.ConnectAsync(new IPEndPoint(address, 443), token).ConfigureAwait(false);
            return new NetworkStream(tcp, ownsSocket: true);
        }
        catch
        {
            tcp.Dispose();
            throw;
        }
    }

    public async ValueTask SendAsync(ReadOnlyMemory<byte> data, CancellationToken token)
    {
        if (_socket is not null) await _socket.SendAsync(data, WebSocketMessageType.Binary, true, token).ConfigureAwait(false);
        else await _stream!.WriteAsync(data, token).ConfigureAwait(false);
    }

    /// <summary>Returns 0 when Telegram closed the connection.</summary>
    public async ValueTask<int> ReceiveAsync(Memory<byte> buffer, CancellationToken token)
    {
        if (_stream is not null) return await _stream.ReadAsync(buffer, token).ConfigureAwait(false);
        while (true)
        {
            var got = await _socket!.ReceiveAsync(buffer, token).ConfigureAwait(false);
            if (got.MessageType == WebSocketMessageType.Close) return 0;
            if (got.Count > 0) return got.Count;
        }
    }

    /// <summary>
    /// Asks the data center the very first question of Telegram's key exchange. An answer proves the
    /// whole way to Telegram works; no account is involved.
    /// </summary>
    public async Task<bool> GreetAsync(CancellationToken token)
    {
        var question = Greeting(Cipher.Framing, out var nonce);
        Cipher.Outgoing.Apply(question);
        await SendAsync(question, token).ConfigureAwait(false);
        var answer = new byte[4096];
        var length = 0;
        while (length < answer.Length)
        {
            var got = await ReceiveAsync(answer.AsMemory(length), token).ConfigureAwait(false);
            if (got == 0) return false;
            Cipher.Incoming.Apply(answer.AsSpan(length, got));
            length += got;
            if (answer.AsSpan(0, length).IndexOf(nonce) >= 0) return true;
        }
        return false;
    }

    internal static byte[] Greeting(TelegramFraming framing, out byte[] nonce)
    {
        nonce = RandomNumberGenerator.GetBytes(16);
        var message = new byte[40];
        BinaryPrimitives.WriteInt64LittleEndian(message.AsSpan(8), DateTimeOffset.UtcNow.ToUnixTimeSeconds() << 32);
        BinaryPrimitives.WriteInt32LittleEndian(message.AsSpan(16), 20);
        BinaryPrimitives.WriteUInt32LittleEndian(message.AsSpan(20), 0xbe7e8ef1); // req_pq_multi
        nonce.CopyTo(message, 24);
        if (framing == TelegramFraming.Abridged) return [(byte)(message.Length / 4), .. message];
        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, message.Length);
        return [.. header, .. message];
    }

    public async ValueTask DisposeAsync()
    {
        _socket?.Dispose();
        if (_stream is not null) await _stream.DisposeAsync().ConfigureAwait(false);
        Cipher.Dispose();
    }
}

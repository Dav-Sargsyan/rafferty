using System.Diagnostics;
using System.Net.Sockets;
using System.Net.WebSockets;

namespace Rafferty2.Core;

/// <summary>Checks the way to each of Telegram's data centers: an account lives in one of them, and files in all.</summary>
internal static class TelegramProbe
{
    public const string TargetId = "telegram";

    public static async Task<IReadOnlyList<HostCheck>> RunAsync(ProbeOptions options, IProgress<HostCheck>? progress, CancellationToken token, TelegramRoutes? routes = null) =>
        await Task.WhenAll(Enumerable.Range(1, 5).Select(async dc =>
        {
            var check = new HostCheck(TargetId, L.T($"Дата-центр {dc}", $"Data center {dc}"), [await CheckAsync(routes ?? TelegramRoutes.Shared, (short)dc, options.Handshake, token).ConfigureAwait(false)]);
            progress?.Report(check);
            return check;
        })).ConfigureAwait(false);

    private static async Task<ProtocolCheck> CheckAsync(TelegramRoutes routes, short dc, TimeSpan timeout, CancellationToken token)
    {
        const string protocol = "MTProto";
        var timer = Stopwatch.StartNew();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        cts.CancelAfter(timeout * 2);
        TelegramLink? link = null;
        try
        {
            link = await routes.ConnectAsync(TelegramFraming.Abridged, dc, timeout, cts.Token).ConfigureAwait(false);
            timer.Restart();
            if (await link.GreetAsync(cts.Token).ConfigureAwait(false))
                return new(protocol, CheckOutcome.Ok, timer.Elapsed.TotalMilliseconds, L.T($"через {link.Way}", $"via {link.Way}"));
            routes.MarkBad(link.Way);
            return new(protocol, CheckOutcome.Reset, null, L.T("Сервер закрыл соединение", "The server closed the connection"));
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            if (link is not null) routes.MarkBad(link.Way);
            return new(protocol, CheckOutcome.Timeout, null, L.T("Провайдер закрыл адреса Telegram", "Your provider blocks Telegram’s addresses"));
        }
        catch (Exception ex) when (ex is IOException or SocketException or WebSocketException or TimeoutException or HttpRequestException)
        {
            return new(protocol, CheckOutcome.Unreachable, null, L.T("Провайдер закрыл адреса Telegram", "Your provider blocks Telegram’s addresses"));
        }
        finally
        {
            if (link is not null) await link.DisposeAsync().ConfigureAwait(false);
        }
    }
}

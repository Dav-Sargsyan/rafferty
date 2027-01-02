using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;

namespace Rafferty2.Core;

/// <summary>
/// One address to test. With <see cref="ReadBytes"/> above zero the page body is downloaded too.
/// <see cref="Browser"/> adds a handshake laid out the way Chrome does it.
/// </summary>
public sealed record ProbeHost(string Host, int ReadBytes = 0, bool Browser = false);

/// <summary>A service as the user sees it. <see cref="Group"/> links it to a tuning group; null marks a control target.</summary>
/// <param name="Playback">YouTube only: ask for more after pauses, the way a player and an open page do. Takes about twenty seconds.</param>
public sealed record ProbeTarget(string Id, string Name, IReadOnlyList<ProbeHost> Hosts, string? Group, bool Playback = false)
{
    /// <summary>Set where the name differs by language; the targets themselves are made once.</summary>
    public string? EnglishName { get; init; }

    public string ShownName => EnglishName is null ? Name : L.T(Name, EnglishName);
}

public static class ProbeTargets
{
    /// <summary>
    /// Large pages are downloaded in part: some DPI lets the handshake through and freezes the
    /// connection after 16–20 KB, which a handshake-only test would report as working.
    /// </summary>
    public static readonly ProbeTarget Youtube = new("youtube", "YouTube",
        [new("www.youtube.com", 128 * 1024, Browser: true), new("i.ytimg.com"), new("yt3.ggpht.com")], TuneGroups.Youtube);

    /// <summary>YouTube's video servers, checked with a real download by <see cref="VideoProbe"/>.</summary>
    public static readonly ProbeTarget Video = new(VideoProbe.TargetId, "Видео YouTube", [], TuneGroups.Video) { EnglishName = "YouTube video" };

    /// <summary>Twitch's site and stream servers, checked by <see cref="TwitchProbe"/>.</summary>
    public static readonly ProbeTarget Twitch = new(TwitchProbe.TargetId, "Twitch", [], TuneGroups.Twitch);

    public static readonly ProbeTarget Discord = new("discord", "Discord",
        [new("discord.com", 128 * 1024, Browser: true), new("gateway.discord.gg"), new("cdn.discordapp.com"), new("updates.discord.com")], TuneGroups.Sites);

    /// <summary>Discord voice servers, found and checked by <see cref="VoiceProbe"/>.</summary>
    public static readonly ProbeTarget Voice = new(VoiceProbe.TargetId, "Голос Discord", [], TuneGroups.Voice) { EnglishName = "Discord voice" };

    /// <summary>Telegram's data centers, checked by <see cref="TelegramProbe"/>. Closed by address, so no tuning group.</summary>
    public static readonly ProbeTarget Telegram = new(TelegramProbe.TargetId, "Telegram", [], null);

    /// <summary>Sites that are never blocked: if they fail too, the problem is the connection itself.</summary>
    public static readonly ProbeTarget Internet = new("internet", "Интернет",
        [new("ya.ru"), new("www.google.com")], null) { EnglishName = "Internet" };

    public static readonly IReadOnlyList<ProbeTarget> All = [Youtube, Video, Discord, Voice, Twitch, Telegram, Internet];

    /// <summary>What an alt can repair, and the internet itself.</summary>
    public static readonly IReadOnlyList<ProbeTarget> Tunable = [Youtube, Video, Discord, Voice, Twitch, Internet];

    public static ProbeTarget ForGroup(string group) => group switch
    {
        TuneGroups.Youtube => Youtube,
        TuneGroups.Video => Video,
        TuneGroups.Voice => Voice,
        TuneGroups.Twitch => Twitch,
        _ => Discord
    };
}

/// <summary>Slow: everything arrives, but too slowly to watch. Unreachable: no TCP connection at all. Unsupported: the check could not be made here.</summary>
public enum CheckOutcome { Ok, Timeout, Stalled, Reset, Dns, Certificate, Unsupported, Error, Slow, Unreachable }

/// <param name="Mbps">Download speed, when enough was downloaded to tell.</param>
public sealed record ProtocolCheck(string Protocol, CheckOutcome Outcome, double? LatencyMs, string? Detail, long Bytes = 0, double? Mbps = null);

public sealed record HostCheck(string TargetId, string Host, IReadOnlyList<ProtocolCheck> Checks)
{
    public bool Ok => Checks.All(c => c.Outcome is CheckOutcome.Ok or CheckOutcome.Unsupported)
        && Checks.Any(c => c.Outcome == CheckOutcome.Ok);

    /// <summary>Opens, though possibly slowly.</summary>
    public bool Reached => Checks.All(c => c.Outcome is CheckOutcome.Ok or CheckOutcome.Unsupported or CheckOutcome.Slow)
        && Checks.Any(c => c.Outcome is CheckOutcome.Ok or CheckOutcome.Slow);

    public double? Mbps => Checks.Max(c => c.Mbps);

    public double? LatencyMs => Checks.Where(c => c.LatencyMs is not null).Select(c => c.LatencyMs).DefaultIfEmpty().Min();

    /// <summary>The first failure in words, for people rather than logs.</summary>
    public string? Problem => Checks.FirstOrDefault(c => c.Outcome is not (CheckOutcome.Ok or CheckOutcome.Unsupported))?.Detail;
}

public enum ServiceHealth { Unknown, Working, Partial, Blocked }

public sealed record TargetReport(string Id, string Name, ServiceHealth Health, IReadOnlyList<HostCheck> Hosts);

/// <param name="Download">A download is stopped after this long and judged by what arrived.</param>
/// <param name="VideoBytes">How much to download from the video servers.</param>
public sealed record ProbeOptions(TimeSpan Handshake, TimeSpan Stall, TimeSpan Download, int VideoBytes)
{
    /// <summary>One service after another, so that the check does not disturb a call or a game.</summary>
    public bool Quiet { get; init; }

    private const int VideoFile = 3 * 1024 * 1024;

    public static readonly ProbeOptions Normal = new(TimeSpan.FromSeconds(6), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(12), VideoFile);

    /// <summary>The quiet check every ten minutes: a small download that does not eat the user's traffic.</summary>
    public static readonly ProbeOptions Background = Normal with { VideoBytes = 256 * 1024, Quiet = true };

    /// <summary>Shorter waits while tuning: a blocked handshake shows up as a stall within a few seconds.</summary>
    public static readonly ProbeOptions Tuning = new(TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(3.5), TimeSpan.FromSeconds(8), VideoFile);
}

/// <summary>
/// Opens sites the way a browser would: TLS 1.3 (with part of the page downloaded where it matters)
/// and TLS 1.2 handshakes, all of browser length. DPI shows up as a stalled or reset connection.
/// </summary>
public sealed class Probe
{
    /// <summary>One speed measurement at a time, or they would take the line from each other.</summary>
    internal static readonly SemaphoreSlim SpeedGate = new(1, 1);

    /// <summary>Windows 10 has no TLS 1.3 of its own; there pages are downloaded over TLS 1.2.</summary>
    private static readonly bool Tls13Supported = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 20348);

    public async Task<IReadOnlyList<TargetReport>> RunAsync(
        IEnumerable<ProbeTarget> targets,
        IProgress<HostCheck>? progress = null,
        CancellationToken token = default,
        ProbeOptions? options = null)
    {
        options ??= ProbeOptions.Normal;
        using var tls12 = CreateClient(SslProtocols.Tls12, options);
        using var tls13 = CreateClient(SslProtocols.Tls13, options);
        var list = targets.ToArray();
        if (options.Quiet && list.Length > 1)
        {
            var reports = new List<TargetReport>();
            foreach (var target in list) reports.AddRange(await RunAsync([target], progress, token, options).ConfigureAwait(false));
            return reports;
        }
        var hostTasks = list.SelectMany(target => target.Hosts.Select(async host =>
        {
            var running = new List<Task<ProtocolCheck>>();
            if (Tls13Supported) running.Add(CheckAsync(tls13, "TLS 1.3", host, options, token));
            running.Add(CheckAsync(tls12, "TLS 1.2", Tls13Supported ? host with { ReadBytes = 0 } : host, options, token));
            if (host.Browser) running.Add(BrowserHello.CheckAsync(host.Host, options.Handshake, token));
            var checks = await Task.WhenAll(running).ConfigureAwait(false);
            // An open page keeps one connection and comes back to it with every click.
            if (target.Playback && host.Browser && checks.All(c => c.Outcome == CheckOutcome.Ok)
                && await VideoProbe.WatchAsync(host.Host, i => new HttpRequestMessage(HttpMethod.Get, $"https://{host.Host}{(i == 0 ? "/" : "/generate_204")}"), options, token, L.T("Сайт зависнет", "The site will freeze")).ConfigureAwait(false) is { } watched)
                checks = [.. checks, watched];
            var result = new HostCheck(target.Id, host.Host, checks);
            progress?.Report(result);
            return result;
        })).ToArray();
        var voice = list.Any(t => t.Id == VoiceProbe.TargetId)
            ? VoiceProbe.RunAsync(options, progress, token)
            : Task.FromResult<IReadOnlyList<HostCheck>>([]);
        var video = list.Any(t => t.Id == VideoProbe.TargetId)
            ? VideoProbe.RunAsync(Tls13Supported ? tls13 : tls12, options, list.Any(t => t is { Id: VideoProbe.TargetId, Playback: true }), progress, token)
            : Task.FromResult<IReadOnlyList<HostCheck>>([]);
        var twitch = list.Any(t => t.Id == TwitchProbe.TargetId)
            ? TwitchProbe.RunAsync(Tls13Supported ? tls13 : tls12, options, progress, token)
            : Task.FromResult<IReadOnlyList<HostCheck>>([]);
        var telegram = list.Any(t => t.Id == TelegramProbe.TargetId)
            ? TelegramProbe.RunAsync(options, progress, token)
            : Task.FromResult<IReadOnlyList<HostCheck>>([]);
        var results = (await Task.WhenAll(hostTasks).ConfigureAwait(false))
            .Concat(await voice.ConfigureAwait(false)).Concat(await video.ConfigureAwait(false))
            .Concat(await twitch.ConfigureAwait(false)).Concat(await telegram.ConfigureAwait(false)).ToArray();
        return list.Select(target =>
        {
            var hosts = results.Where(r => r.TargetId == target.Id).ToArray();
            return new TargetReport(target.Id, target.ShownName, Summarize(hosts), hosts);
        }).ToArray();
    }

    public static ServiceHealth Summarize(IReadOnlyCollection<HostCheck> hosts)
    {
        if (hosts.Count == 0) return ServiceHealth.Unknown;
        var ok = hosts.Count(h => h.Ok);
        return ok == hosts.Count ? ServiceHealth.Working : ok == 0 && !hosts.Any(h => h.Reached) ? ServiceHealth.Blocked : ServiceHealth.Partial;
    }

    /// <summary>A client that keeps its connection open between requests, like a player.</summary>
    internal static HttpClient CreatePlayer(ProbeOptions options) => CreateClient(Tls13Supported ? SslProtocols.Tls13 : SslProtocols.Tls12, options, keep: true);

    private static HttpClient CreateClient(SslProtocols protocols, ProbeOptions options, bool keep = false)
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = options.Handshake,
            PooledConnectionLifetime = keep ? Timeout.InfiniteTimeSpan : TimeSpan.Zero,
            ConnectCallback = (context, token) => ConnectAsync(context.DnsEndPoint, protocols, token),
        };
        var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0 Safari/537.36");
        client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("ru-RU,ru;q=0.9");
        return client;
    }

    /// <summary>The handshake is made here rather than by HttpClient, which does not allow a longer protocol list.</summary>
    private static async ValueTask<Stream> ConnectAsync(DnsEndPoint address, SslProtocols protocols, CancellationToken token)
    {
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(address, token).ConfigureAwait(false);
            var tls = new SslStream(new NetworkStream(socket, ownsSocket: true));
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = address.Host,
                EnabledSslProtocols = protocols,
                ApplicationProtocols = BrowserHello.PaddedProtocols,
            }, token).ConfigureAwait(false);
            return tls;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static Task<ProtocolCheck> CheckAsync(HttpClient client, string protocol, ProbeHost host, ProbeOptions options, CancellationToken token) =>
        DownloadAsync(client, protocol, new HttpRequestMessage(host.ReadBytes > 0 ? HttpMethod.Get : HttpMethod.Head, $"https://{host.Host}/"), host.ReadBytes, options, token);

    /// <summary>Sends a request and reads up to <paramref name="limit"/> bytes of the answer, copying them to <paramref name="sink"/>.</summary>
    internal static async Task<ProtocolCheck> DownloadAsync(HttpClient client, string protocol, HttpRequestMessage message, int limit, ProbeOptions options, CancellationToken token, Stream? sink = null, bool keep = false)
    {
        using var request = message;
        if (!keep) request.Headers.ConnectionClose = true;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        cts.CancelAfter(options.Handshake);
        var timer = Stopwatch.StartNew();
        HttpResponseMessage response;
        try
        {
            response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return new(protocol, CheckOutcome.Timeout, null, L.T("Нет ответа: соединение зависло", "No reply: the connection froze"));
        }
        catch (HttpRequestException ex)
        {
            return Classify(protocol, ex);
        }

        using (response)
        {
            var latency = timer.Elapsed.TotalMilliseconds;
            var status = $"HTTP {(int)response.StatusCode}";
            if (limit <= 0) return new(protocol, CheckOutcome.Ok, latency, status);
            return await ReadBodyAsync(protocol, response, limit, latency, status, options, token, sink).ConfigureAwait(false);
        }
    }

    /// <summary>A pause longer than <see cref="ProbeOptions.Stall"/> counts as a freeze.</summary>
    private static async Task<ProtocolCheck> ReadBodyAsync(string protocol, HttpResponseMessage response, int limit, double latency, string status, ProbeOptions options, CancellationToken token, Stream? sink)
    {
        long total = 0;
        var buffer = new byte[64 * 1024];
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            var timer = Stopwatch.StartNew();
            var late = false;
            while (total < limit)
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
                cts.CancelAfter(options.Stall);
                var read = await stream.ReadAsync(buffer, cts.Token).ConfigureAwait(false);
                if (read == 0) break;
                total += read;
                if (sink is not null) await sink.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                if (timer.Elapsed > options.Download) { late = true; break; }
            }
            var mbps = late || total >= VideoProbe.MinSpeedBytes ? total * 8 / 1e6 / Math.Max(0.001, timer.Elapsed.TotalSeconds) : (double?)null;
            return mbps < VideoProbe.MinMbps
                ? new(protocol, CheckOutcome.Slow, latency, L.T($"Слишком медленно: {mbps:0.0} Мбит/с", $"Too slow: {mbps:0.0} Mbps"), total, mbps)
                : new(protocol, CheckOutcome.Ok, latency, L.T($"{status}, получено {total / 1024} КБ{(mbps is null ? "" : $", {mbps:0} Мбит/с")}", $"{status}, received {total / 1024} KB{(mbps is null ? "" : $", {mbps:0} Mbps")}"), total, mbps);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return new(protocol, CheckOutcome.Stalled, null, L.T($"Загрузка остановилась на {total / 1024} КБ — так провайдер обрывает соединение", $"The download stopped at {total / 1024} KB: that’s how a provider cuts a connection"), total);
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException)
        {
            var classified = Classify(protocol, ex);
            return classified with { Detail = L.T($"{classified.Detail} на {total / 1024} КБ", $"{classified.Detail} at {total / 1024} KB"), Bytes = total };
        }
    }

    internal static ProtocolCheck Classify(string protocol, Exception ex)
    {
        for (Exception? inner = ex; inner is not null; inner = inner.InnerException)
        {
            switch (inner)
            {
                case SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain }:
                    return new(protocol, CheckOutcome.Dns, null, L.T("Адрес сайта не найден (DNS)", "Site address not found (DNS)"));
                case SocketException { SocketErrorCode: SocketError.ConnectionReset or SocketError.ConnectionAborted }:
                    return new(protocol, CheckOutcome.Reset, null, L.T("Соединение сброшено", "The connection was reset"));
                case SocketException { SocketErrorCode: SocketError.TimedOut }:
                    return new(protocol, CheckOutcome.Timeout, null, L.T("Нет ответа от сервера", "No reply from the server"));
                case SocketException { SocketErrorCode: SocketError.NetworkUnreachable or SocketError.HostUnreachable }:
                    return new(protocol, CheckOutcome.Error, null, L.T("Нет подключения к сети", "No network connection"));
                case AuthenticationException auth when auth.Message.Contains("certificate", StringComparison.OrdinalIgnoreCase)
                                                    || auth.Message.Contains("сертификат", StringComparison.OrdinalIgnoreCase):
                    return new(protocol, CheckOutcome.Certificate, null, L.T("Сайт подменён: провайдер или файл hosts перехватывают его", "The site is forged: your provider or the hosts file intercepts it"));
                case AuthenticationException:
                    return new(protocol, CheckOutcome.Reset, null, L.T("Защищённое соединение прервано", "The secure connection was cut off"));
                case IOException io when io.Message.Contains("forcibly closed", StringComparison.OrdinalIgnoreCase)
                                      || io.Message.Contains("принудительно", StringComparison.OrdinalIgnoreCase)
                                      || io.Message.Contains("unexpected EOF", StringComparison.OrdinalIgnoreCase)
                                      || io.Message.Contains("0 bytes", StringComparison.OrdinalIgnoreCase):
                    return new(protocol, CheckOutcome.Reset, null, L.T("Соединение сброшено", "The connection was reset"));
            }
        }
        if (ex is HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError })
            return new(protocol, CheckOutcome.Dns, null, L.T("Адрес сайта не найден (DNS)", "Site address not found (DNS)"));
        if (ex is HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError })
            return new(protocol, CheckOutcome.Reset, null, L.T("Защищённое соединение прервано", "The secure connection was cut off"));
        return new(protocol, CheckOutcome.Error, null, ex.GetBaseException().Message);
    }
}

using System.Net.Http;
using System.Text.RegularExpressions;

namespace Rafferty2.Core;

/// <summary>
/// Checks YouTube's video servers by really downloading from them. Some providers let the handshake
/// through and then squeeze the stream or cut it after about a megabyte, so a small page proves
/// nothing. YouTube's video files need a player's signature, but the same front servers hand out the
/// 3 MB player script; asking for it over a googlevideo.com connection looks like video to the provider.
/// A player takes about half a minute of video at once and then asks for a little more every few
/// seconds over the same connection. The playback check repeats that: a provider that freezes the
/// connection after the first piece passes every other test, and the video stops at its thirtieth second.
/// </summary>
public static partial class VideoProbe
{
    public const string TargetId = "video";
    public const string FrontHost = "redirector.googlevideo.com";

    /// <summary>Enough for 1080p without pauses.</summary>
    public const double MinMbps = 5;

    /// <summary>Below this size the speed says more about the connection warming up than about the line.</summary>
    internal const long MinSpeedBytes = 768 * 1024;

    /// <summary>Pauses between a player's requests were measured at three to nine seconds.</summary>
    private static readonly TimeSpan Pause = TimeSpan.FromSeconds(8);
    private const int Returns = 2;

    /// <summary>Different videos live on different servers, so several are asked for their addresses.</summary>
    private static readonly string[] Videos = ["aqz-KE-bpKQ", "jNQXAC9IVRw", "9bZkp7q19f0"];
    private const int MaxServers = 4;

    private const string SiteHost = "www.youtube.com";
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static (DateTimeOffset At, string Path)? _file;
    private static (DateTimeOffset At, string[] Hosts)? _nearest;

    public static async Task<IReadOnlyList<HostCheck>> RunAsync(HttpClient client, ProbeOptions options, bool playback, IProgress<HostCheck>? progress, CancellationToken token)
    {
        var hello = await BrowserHello.CheckAsync(FrontHost, options.Handshake, token).ConfigureAwait(false);
        // A blocked handshake is the usual case while tuning: do not waste time on the download.
        ProtocolCheck[] checks = hello.Outcome == CheckOutcome.Ok
            ? [hello, await DownloadAsync(client, options, token).ConfigureAwait(false)]
            : [hello];
        var front = new HostCheck(TargetId, FrontHost, checks);
        if (!playback || !front.Reached) progress?.Report(front);
        if (!front.Reached) return [front];

        var nearest = await NearestAsync(client, options, token).ConfigureAwait(false);
        var watching = playback && _file is { } file
            ? WatchAsync(FrontHost, _ => Request(file.Path), options, token)
            : Task.FromResult<ProtocolCheck?>(null);
        var servers = await Task.WhenAll(nearest.Select(async host =>
        {
            var first = await BrowserHello.CheckAsync(host, options.Handshake, token).ConfigureAwait(false);
            var later = playback && first.Outcome == CheckOutcome.Ok
                ? await WatchAsync(host, _ => new HttpRequestMessage(HttpMethod.Get, $"https://{host}/generate_204"), options, token).ConfigureAwait(false)
                : null;
            return new HostCheck(TargetId, host, later is null ? [first] : [first, later]);
        })).ConfigureAwait(false);
        if (await watching.ConfigureAwait(false) is { } watched) front = front with { Checks = [.. front.Checks, watched] };
        if (playback) progress?.Report(front);
        // A cache server that is down for everybody says nothing about the technique.
        var answered = servers.Where(s => s.Checks[0].Outcome is not (CheckOutcome.Unreachable or CheckOutcome.Dns)).ToArray();
        foreach (var server in answered) progress?.Report(server);
        return [front, .. answered];
    }

    /// <summary>Asks one server several times over one connection, with a player's pauses in between.</summary>
    internal static async Task<ProtocolCheck?> WatchAsync(string host, Func<int, HttpRequestMessage> request, ProbeOptions options, CancellationToken token, string? trouble = null)
    {
        var protocol = L.T("Просмотр", "Playback");
        trouble ??= L.T("Видео остановится", "The video will stop");
        using var player = Probe.CreatePlayer(options);
        var timer = System.Diagnostics.Stopwatch.StartNew();
        double? latency = null;
        for (var i = 0; i <= Returns; i++)
        {
            if (i > 0) await Task.Delay(Pause, token).ConfigureAwait(false);
            await Probe.SpeedGate.WaitAsync(token).ConfigureAwait(false);
            ProtocolCheck check;
            // Read to the end, or the connection would not be used again.
            try { check = await Probe.DownloadAsync(player, protocol, request(i), int.MaxValue, options, token, keep: true).ConfigureAwait(false); }
            finally { Probe.SpeedGate.Release(); }
            if (check.Outcome is not (CheckOutcome.Ok or CheckOutcome.Slow))
                return check with { Detail = i == 0 ? check.Detail : L.T($"{trouble}: сервер перестал отвечать через {timer.Elapsed.TotalSeconds:0} с", $"{trouble}: the server stopped replying after {timer.Elapsed.TotalSeconds:0} s"), Outcome = i == 0 ? check.Outcome : CheckOutcome.Stalled };
            if (check.Outcome == CheckOutcome.Slow) return check;
            latency ??= check.LatencyMs;
        }
        return new(protocol, CheckOutcome.Ok, latency, L.T($"{timer.Elapsed.TotalSeconds:0} с без остановок", $"{timer.Elapsed.TotalSeconds:0} s without stopping"));
    }

    private static async Task<ProtocolCheck> DownloadAsync(HttpClient client, ProbeOptions options, CancellationToken token)
    {
        var protocol = L.T("Загрузка", "Download");
        if (_file is not { } file || file.At < DateTimeOffset.Now.AddHours(-6))
        {
            var (text, problem) = await GetTextAsync(client, "/iframe_api", options, token).ConfigureAwait(false);
            if (text is null) return problem! with { Protocol = protocol };
            if (PlayerPath(text) is not { } path) return new(protocol, CheckOutcome.Unsupported, null, L.T("Скорость не измерена: YouTube изменил страницу", "Speed not measured: YouTube changed its page"));
            _file = file = (DateTimeOffset.Now, path);
        }
        await Probe.SpeedGate.WaitAsync(token).ConfigureAwait(false);
        ProtocolCheck check;
        try { check = await Probe.DownloadAsync(client, protocol, Request(file.Path), options.VideoBytes, options, token).ConfigureAwait(false); }
        finally { Probe.SpeedGate.Release(); }
        if (check.Outcome != CheckOutcome.Ok) return check;
        if (check.Detail?.StartsWith("HTTP 200", StringComparison.Ordinal) != true)
        {
            _file = null;
            return check with { Outcome = CheckOutcome.Unsupported, Detail = L.T("Скорость не измерена: файл не найден", "Speed not measured: file not found") };
        }
        return check;
    }

    /// <summary>The video servers YouTube gives this connection, read from a few public watch pages once an hour.</summary>
    private static async Task<string[]> NearestAsync(HttpClient client, ProbeOptions options, CancellationToken token)
    {
        await Gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (_nearest is { } cache && cache.At > DateTimeOffset.Now.AddHours(options.Quiet ? -24 : -1)) return cache.Hosts;
            var pages = await Task.WhenAll(Videos.Select(v => GetTextAsync(client, $"/watch?v={v}", options, token))).ConfigureAwait(false);
            var hosts = Servers(pages.Select(p => p.Text is null ? [] : VideoHosts(p.Text)));
            _nearest = (DateTimeOffset.Now, hosts);
            return hosts;
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>A new network may be served by other servers.</summary>
    public static void Forget() => _nearest = null;

    private static async Task<(string? Text, ProtocolCheck? Problem)> GetTextAsync(HttpClient client, string path, ProbeOptions options, CancellationToken token)
    {
        using var body = new MemoryStream();
        var check = await Probe.DownloadAsync(client, "TLS", Request(path), 4 * 1024 * 1024, options, token, body).ConfigureAwait(false);
        return check.Outcome is CheckOutcome.Ok or CheckOutcome.Slow ? (System.Text.Encoding.UTF8.GetString(body.ToArray()), null) : (null, check);
    }

    private static HttpRequestMessage Request(string path)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, $"https://{FrontHost}{path}");
        request.Headers.Host = SiteHost;
        return request;
    }

    internal static string? PlayerPath(string script) =>
        PlayerId().Match(script) is { Success: true } m ? $"/s/player/{m.Groups[1].Value}/player_ias.vflset/en_US/base.js" : null;

    /// <summary>The two servers the page mentions most.</summary>
    internal static string[] VideoHosts(string page) => VideoHost().Matches(page)
        .GroupBy(m => m.Value, StringComparer.Ordinal)
        .OrderByDescending(g => g.Count())
        .Take(2)
        .Select(g => g.Key)
        .ToArray();

    /// <summary>First the main server of every video, then the spare ones.</summary>
    internal static string[] Servers(IEnumerable<string[]> perVideo) => perVideo
        .SelectMany(hosts => hosts.Select((host, rank) => (host, rank)))
        .OrderBy(x => x.rank)
        .Select(x => x.host)
        .Distinct(StringComparer.Ordinal)
        .Take(MaxServers)
        .ToArray();

    [GeneratedRegex(@"player\\?/([0-9a-f]{8})\\?/")]
    private static partial Regex PlayerId();

    [GeneratedRegex(@"\brr\d+---sn-[a-z0-9-]+\.googlevideo\.com\b")]
    private static partial Regex VideoHost();
}

using System.Net.Http;
using System.Text.RegularExpressions;

namespace Rafferty2.Core;

/// <summary>
/// Checks Twitch piece by piece. Providers usually leave the site alone and cut the stream servers,
/// so the page opens while the player shows error 2000. The site is judged by a real download; the
/// stream servers only hand video to a player with a signed link, so there the check is whether they
/// answer a browser's handshake.
/// </summary>
public static partial class TwitchProbe
{
    public const string TargetId = "twitch";
    private const string Site = "www.twitch.tv";

    /// <summary>Where the player goes for a stream: the entry point, playlists, video pieces and the spare network.</summary>
    internal static readonly string[] StreamHosts =
    [
        "usher.ttvnw.net",
        "euc11.playlist.ttvnw.net",
        "94bffb5c3f23.j.cloudfront.hls.ttvnw.net",
        "152f42.rufio.hls.live-video.net",
        "gql.twitch.tv",
    ];

    private static (DateTimeOffset At, Uri File)? _file;

    public static async Task<IReadOnlyList<HostCheck>> RunAsync(HttpClient client, ProbeOptions options, IProgress<HostCheck>? progress, CancellationToken token)
    {
        async Task<HostCheck> Report(Task<HostCheck> running)
        {
            var host = await running.ConfigureAwait(false);
            // Twitch renames its servers now and then; a name that no longer exists says nothing about the provider.
            if (host.Host == Site || host.Checks[0].Outcome != CheckOutcome.Dns) progress?.Report(host);
            return host;
        }

        async Task<HostCheck> Hello(string host) =>
            new(TargetId, host, [await BrowserHello.CheckAsync(host, options.Handshake, token).ConfigureAwait(false)]);

        async Task<HostCheck> Page()
        {
            var hello = await BrowserHello.CheckAsync(Site, options.Handshake, token).ConfigureAwait(false);
            return new(TargetId, Site, hello.Outcome == CheckOutcome.Ok ? [hello, await DownloadAsync(client, options, token).ConfigureAwait(false)] : [hello]);
        }

        var checks = await Task.WhenAll(StreamHosts.Select(h => Report(Hello(h))).Prepend(Report(Page()))).ConfigureAwait(false);
        var known = checks.Where(c => c.Host == Site || c.Checks[0].Outcome != CheckOutcome.Dns).ToArray();
        // The entry point always exists: when no stream server has an address, DNS is what is being blocked.
        return known.Length > 1 ? known : checks;
    }

    private static async Task<ProtocolCheck> DownloadAsync(HttpClient client, ProbeOptions options, CancellationToken token)
    {
        var protocol = L.T("Загрузка", "Download");
        if (_file is not { } file || file.At < DateTimeOffset.Now.AddHours(-6))
        {
            using var body = new MemoryStream();
            var page = await Probe.DownloadAsync(client, protocol, new HttpRequestMessage(HttpMethod.Get, $"https://{Site}/"), 2 * 1024 * 1024, options, token, body).ConfigureAwait(false);
            if (page.Outcome != CheckOutcome.Ok) return page;
            // The page itself arrived; without the file only the speed stays unknown.
            if (FileUrl(System.Text.Encoding.UTF8.GetString(body.ToArray())) is not { } url) return page;
            _file = file = (DateTimeOffset.Now, url);
        }
        await Probe.SpeedGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var check = await Probe.DownloadAsync(client, protocol, new HttpRequestMessage(HttpMethod.Get, file.File), options.VideoBytes, options, token).ConfigureAwait(false);
            if (check.Outcome != CheckOutcome.Ok || check.Detail?.StartsWith("HTTP 200", StringComparison.Ordinal) == true) return check;
            _file = null;
            return check with { Outcome = CheckOutcome.Unsupported, Detail = L.T("Скорость не измерена: файл не найден", "Speed not measured: file not found") };
        }
        finally
        {
            Probe.SpeedGate.Release();
        }
    }

    /// <summary>The largest script every Twitch page names, about 1.8 MB.</summary>
    internal static Uri? FileUrl(string page) => LargeFile().Match(page) is { Success: true } m ? new Uri(m.Value) : null;

    [GeneratedRegex(@"https://assets\.twitch\.tv/assets/nomodulePolyfills-[0-9a-f]+\.js")]
    private static partial Regex LargeFile();
}

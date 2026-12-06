using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;

namespace Rafferty2.Core;

/// <summary>One address to test. With <see cref="ReadBytes"/> above zero the page body is downloaded too.</summary>
public sealed record ProbeHost(string Host, int ReadBytes = 0);

/// <summary>A service as the user sees it. <see cref="Group"/> links it to a tuning group; null marks a control target.</summary>
public sealed record ProbeTarget(string Id, string Name, IReadOnlyList<ProbeHost> Hosts, string? Group);

public static class ProbeTargets
{
    /// <summary>
    /// Large pages are downloaded in part: some DPI lets the handshake through and freezes the
    /// connection after 16–20 KB, which a handshake-only test would report as working.
    /// </summary>
    public static readonly ProbeTarget Youtube = new("youtube", "YouTube",
        [new("www.youtube.com", 128 * 1024), new("i.ytimg.com"), new("redirector.googlevideo.com"), new("yt3.ggpht.com")], TuneGroups.Youtube);

    public static readonly ProbeTarget Discord = new("discord", "Discord",
        [new("discord.com", 128 * 1024), new("gateway.discord.gg"), new("cdn.discordapp.com"), new("updates.discord.com")], TuneGroups.Sites);

    /// <summary>Discord voice servers, found and checked by <see cref="VoiceProbe"/>.</summary>
    public static readonly ProbeTarget Voice = new(VoiceProbe.TargetId, "Голос Discord", [], TuneGroups.Voice);

    /// <summary>Sites that are never blocked: if they fail too, the problem is the connection itself.</summary>
    public static readonly ProbeTarget Internet = new("internet", "Интернет",
        [new("ya.ru"), new("www.google.com")], null);

    public static readonly IReadOnlyList<ProbeTarget> All = [Youtube, Discord, Voice, Internet];

    public static ProbeTarget ForGroup(string group) => group switch
    {
        TuneGroups.Youtube => Youtube,
        TuneGroups.Voice => Voice,
        _ => Discord
    };
}

public enum CheckOutcome { Ok, Timeout, Stalled, Reset, Dns, Certificate, Unsupported, Error }

public sealed record ProtocolCheck(string Protocol, CheckOutcome Outcome, double? LatencyMs, string? Detail, long Bytes = 0);

public sealed record HostCheck(string TargetId, string Host, IReadOnlyList<ProtocolCheck> Checks)
{
    public bool Ok => Checks.All(c => c.Outcome is CheckOutcome.Ok or CheckOutcome.Unsupported)
        && Checks.Any(c => c.Outcome == CheckOutcome.Ok);

    public double? LatencyMs => Checks.Where(c => c.LatencyMs is not null).Select(c => c.LatencyMs).DefaultIfEmpty().Min();

    /// <summary>The first failure in words, for people rather than logs.</summary>
    public string? Problem => Checks.FirstOrDefault(c => c.Outcome is not (CheckOutcome.Ok or CheckOutcome.Unsupported))?.Detail;
}

public enum ServiceHealth { Unknown, Working, Partial, Blocked }

public sealed record TargetReport(string Id, string Name, ServiceHealth Health, IReadOnlyList<HostCheck> Hosts);

public sealed record ProbeOptions(TimeSpan Handshake, TimeSpan Stall)
{
    public static readonly ProbeOptions Normal = new(TimeSpan.FromSeconds(6), TimeSpan.FromSeconds(5));

    /// <summary>Shorter waits while tuning: a blocked handshake shows up as a stall within a few seconds.</summary>
    public static readonly ProbeOptions Tuning = new(TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(3.5));
}

/// <summary>
/// Opens sites the way a browser would: TLS 1.3 (with part of the page downloaded where it matters)
/// and TLS 1.2 handshakes. DPI shows up as a stalled or reset connection.
/// </summary>
public sealed class Probe
{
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
        var hostTasks = list.SelectMany(target => target.Hosts.Select(async host =>
        {
            var checks = await Task.WhenAll(
                CheckAsync(tls13, "TLS 1.3", host, options, token),
                CheckAsync(tls12, "TLS 1.2", host with { ReadBytes = 0 }, options, token)).ConfigureAwait(false);
            var result = new HostCheck(target.Id, host.Host, checks);
            progress?.Report(result);
            return result;
        })).ToArray();
        var voice = list.Any(t => t.Id == VoiceProbe.TargetId)
            ? VoiceProbe.RunAsync(options, progress, token)
            : Task.FromResult<IReadOnlyList<HostCheck>>([]);
        var results = (await Task.WhenAll(hostTasks).ConfigureAwait(false)).Concat(await voice.ConfigureAwait(false)).ToArray();
        return list.Select(target =>
        {
            var hosts = results.Where(r => r.TargetId == target.Id).ToArray();
            return new TargetReport(target.Id, target.Name, Summarize(hosts), hosts);
        }).ToArray();
    }

    public static ServiceHealth Summarize(IReadOnlyCollection<HostCheck> hosts)
    {
        if (hosts.Count == 0) return ServiceHealth.Unknown;
        var ok = hosts.Count(h => h.Ok);
        return ok == hosts.Count ? ServiceHealth.Working : ok == 0 ? ServiceHealth.Blocked : ServiceHealth.Partial;
    }

    private static HttpClient CreateClient(SslProtocols protocols, ProbeOptions options)
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = options.Handshake,
            PooledConnectionLifetime = TimeSpan.Zero,
            SslOptions = new SslClientAuthenticationOptions { EnabledSslProtocols = protocols },
        };
        var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0 Safari/537.36");
        client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("ru-RU,ru;q=0.9");
        return client;
    }

    private static async Task<ProtocolCheck> CheckAsync(HttpClient client, string protocol, ProbeHost host, ProbeOptions options, CancellationToken token)
    {
        using var request = new HttpRequestMessage(host.ReadBytes > 0 ? HttpMethod.Get : HttpMethod.Head, $"https://{host.Host}/");
        request.Headers.ConnectionClose = true;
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
            return new(protocol, CheckOutcome.Timeout, null, "Нет ответа: соединение зависло");
        }
        catch (HttpRequestException ex)
        {
            return Classify(protocol, ex);
        }

        using (response)
        {
            var latency = timer.Elapsed.TotalMilliseconds;
            if (host.ReadBytes <= 0) return new(protocol, CheckOutcome.Ok, latency, $"HTTP {(int)response.StatusCode}");
            return await ReadBodyAsync(protocol, response, host.ReadBytes, latency, options.Stall, token).ConfigureAwait(false);
        }
    }

    /// <summary>Reads up to <paramref name="limit"/> bytes; a pause longer than <paramref name="stall"/> counts as a freeze.</summary>
    private static async Task<ProtocolCheck> ReadBodyAsync(string protocol, HttpResponseMessage response, int limit, double latency, TimeSpan stall, CancellationToken token)
    {
        long total = 0;
        var buffer = new byte[16 * 1024];
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            while (total < limit)
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
                cts.CancelAfter(stall);
                var read = await stream.ReadAsync(buffer, cts.Token).ConfigureAwait(false);
                if (read == 0) break;
                total += read;
            }
            return new(protocol, CheckOutcome.Ok, latency, $"HTTP {(int)response.StatusCode}, получено {total / 1024} КБ", total);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return new(protocol, CheckOutcome.Stalled, null, $"Страница перестала грузиться на {total / 1024} КБ — так провайдер обрывает соединение", total);
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException)
        {
            var classified = Classify(protocol, ex);
            return classified with { Detail = $"{classified.Detail} на {total / 1024} КБ", Bytes = total };
        }
    }

    internal static ProtocolCheck Classify(string protocol, Exception ex)
    {
        for (Exception? inner = ex; inner is not null; inner = inner.InnerException)
        {
            switch (inner)
            {
                case SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain }:
                    return new(protocol, CheckOutcome.Dns, null, "Адрес сайта не найден (DNS)");
                case SocketException { SocketErrorCode: SocketError.ConnectionReset or SocketError.ConnectionAborted }:
                    return new(protocol, CheckOutcome.Reset, null, "Соединение сброшено");
                case SocketException { SocketErrorCode: SocketError.TimedOut }:
                    return new(protocol, CheckOutcome.Timeout, null, "Нет ответа от сервера");
                case SocketException { SocketErrorCode: SocketError.NetworkUnreachable or SocketError.HostUnreachable }:
                    return new(protocol, CheckOutcome.Error, null, "Нет подключения к сети");
                case AuthenticationException auth when auth.Message.Contains("certificate", StringComparison.OrdinalIgnoreCase)
                                                    || auth.Message.Contains("сертификат", StringComparison.OrdinalIgnoreCase):
                    return new(protocol, CheckOutcome.Certificate, null, "Сайт подменён: провайдер или файл hosts перехватывают его");
                case AuthenticationException:
                    return new(protocol, CheckOutcome.Reset, null, "Защищённое соединение прервано");
                case IOException io when io.Message.Contains("forcibly closed", StringComparison.OrdinalIgnoreCase)
                                      || io.Message.Contains("принудительно", StringComparison.OrdinalIgnoreCase)
                                      || io.Message.Contains("unexpected EOF", StringComparison.OrdinalIgnoreCase)
                                      || io.Message.Contains("0 bytes", StringComparison.OrdinalIgnoreCase):
                    return new(protocol, CheckOutcome.Reset, null, "Соединение сброшено");
            }
        }
        if (ex is HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError })
            return new(protocol, CheckOutcome.Dns, null, "Адрес сайта не найден (DNS)");
        if (ex is HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError })
            return new(protocol, CheckOutcome.Reset, null, "Защищённое соединение прервано");
        return new(protocol, CheckOutcome.Error, null, ex.GetBaseException().Message);
    }
}

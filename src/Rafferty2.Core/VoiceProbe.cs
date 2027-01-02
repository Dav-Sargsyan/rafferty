using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;

namespace Rafferty2.Core;

/// <summary>
/// Checks Discord voice the way the Discord app starts a call: it sends the voice server an
/// IP discovery packet over UDP and waits for the answer. The packet passes through the engine's
/// voice profile like a real call, so a reply means the voice technique gets through.
/// Discord voice servers answer discovery without a login on ports 19294–19344 or 50001–50008.
/// </summary>
public static class VoiceProbe
{
    public const string TargetId = "voice";

    /// <summary>Discord's public list of the voice regions nearest to the caller, with server addresses.</summary>
    private const string RegionsUrl = "https://latency.discord.media/rtc";

    /// <summary>
    /// Ports to try on every server: the first two of each range Discord uses. Many servers listen
    /// on eight ports only, so a port from the middle of a range would miss them.
    /// </summary>
    internal static readonly int[] Ports = [19294, 19295, 50001, 50002];

    /// <summary>Used when the region list cannot be fetched (for example while Discord's sites are blocked).</summary>
    private static readonly (string Region, string Ip)[] Fallback =
    [
        ("finland", "35.217.56.104"),
        ("warsaw", "104.29.148.59"),
        ("bucharest", "104.29.145.253"),
    ];

    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static (DateTimeOffset At, (string Region, IPAddress Ip)[] Servers)? _cache;

    public static async Task<IReadOnlyList<HostCheck>> RunAsync(ProbeOptions options, IProgress<HostCheck>? progress, CancellationToken token)
    {
        var servers = await ServersAsync(options, token).ConfigureAwait(false);
        var timeout = options.Handshake < TimeSpan.FromSeconds(5) ? TimeSpan.FromSeconds(2) : TimeSpan.FromSeconds(3);
        var checks = await Task.WhenAll(servers.Select(async server =>
        {
            var check = await PingAsync(server.Ip, timeout, token).ConfigureAwait(false);
            var host = new HostCheck(TargetId, L.T($"Сервер {server.Region}", $"Server {server.Region}"), [check]);
            progress?.Report(host);
            return host;
        })).ConfigureAwait(false);
        return checks;
    }

    private static async Task<(string Region, IPAddress Ip)[]> ServersAsync(ProbeOptions options, CancellationToken token)
    {
        await Gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (_cache is { } cache && cache.At > DateTimeOffset.Now.AddMinutes(-15)) return cache.Servers;
            try
            {
                using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false, ConnectTimeout = options.Handshake }) { Timeout = options.Handshake };
                await using var stream = await client.GetStreamAsync(RegionsUrl, token).ConfigureAwait(false);
                var regions = await JsonSerializer.DeserializeAsync<List<VoiceRegion>>(stream, TechniqueLibrary.Json, token).ConfigureAwait(false) ?? [];
                var servers = Parse(regions);
                if (servers.Length > 0)
                {
                    _cache = (DateTimeOffset.Now, servers);
                    return servers;
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException
                                          or OperationCanceledException && !token.IsCancellationRequested)
            {
                // The region list goes over HTTPS to a Discord site; when that is blocked, voice can still be checked.
            }
            return _cache?.Servers ?? Fallback.Select(f => (f.Region, IPAddress.Parse(f.Ip))).ToArray();
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>The three nearest regions, one IPv4 server each.</summary>
    internal static (string Region, IPAddress Ip)[] Parse(IEnumerable<VoiceRegion> regions) => regions
        .Select(r => (Region: r.Name, Ip: r.Ips.Select(i => IPAddress.TryParse(i, out var ip) ? ip : null)
            .FirstOrDefault(ip => ip?.AddressFamily == AddressFamily.InterNetwork)))
        .Where(r => !string.IsNullOrWhiteSpace(r.Region) && r.Ip is not null)
        .Take(3)
        .Select(r => (r.Region, r.Ip!))
        .ToArray();

    internal sealed record VoiceRegion([property: System.Text.Json.Serialization.JsonPropertyName("region")] string Name, IReadOnlyList<string> Ips);

    /// <summary>The 74-byte request a Discord client sends before a call: type 1, length 70, SSRC, empty address.</summary>
    internal static byte[] DiscoveryRequest(uint ssrc)
    {
        var packet = new byte[74];
        BinaryPrimitives.WriteUInt16BigEndian(packet, 1);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), 70);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(4), ssrc);
        return packet;
    }

    internal static bool IsDiscoveryReply(ReadOnlySpan<byte> packet, uint ssrc) =>
        packet.Length == 74
        && BinaryPrimitives.ReadUInt16BigEndian(packet) == 2
        && BinaryPrimitives.ReadUInt32BigEndian(packet[4..]) == ssrc;

    private static async Task<ProtocolCheck> PingAsync(IPAddress ip, TimeSpan timeout, CancellationToken token)
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        // Ports nobody listens on answer with ICMP; without this Windows turns that into a reset of the whole socket.
        const int SioUdpConnReset = unchecked((int)0x9800000C);
        socket.IOControl(SioUdpConnReset, [0, 0, 0, 0], null);
        socket.Bind(new IPEndPoint(IPAddress.Any, 0));

        var ssrc = BinaryPrimitives.ReadUInt32BigEndian(RandomNumberGenerator.GetBytes(4));
        var request = DiscoveryRequest(ssrc);
        var timer = Stopwatch.StartNew();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        cts.CancelAfter(timeout);

        async Task SendAllAsync()
        {
            foreach (var port in Ports)
            {
                try { await socket.SendToAsync(request, SocketFlags.None, new IPEndPoint(ip, port), cts.Token).ConfigureAwait(false); }
                catch (SocketException) { }
            }
        }

        try
        {
            await SendAllAsync().ConfigureAwait(false);
            // UDP may lose a packet: ask once more halfway through.
            _ = Task.Delay(timeout / 2, cts.Token).ContinueWith(_ => SendAllAsync(), cts.Token, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
            var buffer = new byte[2048];
            while (true)
            {
                SocketReceiveFromResult received;
                try { received = await socket.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), cts.Token).ConfigureAwait(false); }
                // Something else arrived, or one of the ports refused: the answer may still come.
                catch (SocketException ex) when (ex.SocketErrorCode is SocketError.MessageSize or SocketError.ConnectionReset) { continue; }
                if (IsDiscoveryReply(buffer.AsSpan(0, received.ReceivedBytes), ssrc))
                    return new("UDP", CheckOutcome.Ok, timer.Elapsed.TotalMilliseconds, L.T("Голосовой сервер ответил", "The voice server replied"));
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return new("UDP", CheckOutcome.Timeout, null, L.T("Голосовой сервер не отвечает — звонки не пройдут", "The voice server doesn’t respond, so calls won’t connect"));
        }
        catch (SocketException ex)
        {
            return new("UDP", CheckOutcome.Error, null, ex.Message);
        }
    }
}

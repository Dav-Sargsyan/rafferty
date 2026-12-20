using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Rafferty2.Core;

namespace Rafferty2.Core.Tests;

public sealed class TelegramTests
{
    private static AppLog NewLog() => new(Path.Combine(Path.GetTempPath(), "rafferty-tests-" + Guid.NewGuid().ToString("N")));

    [Fact]
    public void CounterModeMatchesThePublishedExample()
    {
        // NIST SP 800-38A, F.5.5 CTR-AES256.Encrypt
        var key = Convert.FromHexString("603deb1015ca71be2b73aef0857d77811f352c073b6108d72d9810a30914dff4");
        var data = Convert.FromHexString("6bc1bee22e409f96e93d7e117393172aae2d8a571e03ac9c9eb76fac45af8e5130c81c46a35ce411e5fbc1191a0a52eff69f2445df4f9b17ad2b417be66c3710");
        using var whole = new AesCtr(key, Convert.FromHexString("f0f1f2f3f4f5f6f7f8f9fafbfcfdfeff"));
        using var pieces = new AesCtr(key, Convert.FromHexString("f0f1f2f3f4f5f6f7f8f9fafbfcfdfeff"));
        var other = data.ToArray();
        whole.Apply(data);
        Assert.Equal("601ec313775789a5b7a7f504bbf3d228f443e3ca4d62b59aca84e990cacaf5c52b0930daa23de94ce87017ba2d84988ddfc9c58db67aada613c2dd08457941a6", Convert.ToHexStringLower(data));
        for (var i = 0; i < other.Length; i += 7) pieces.Apply(other.AsSpan(i, Math.Min(7, other.Length - i)));
        Assert.Equal(data, other);
    }

    [Fact]
    public void OpeningCarriesFramingAndCenterAndNeedsTheRightSecret()
    {
        // Without a secret both ends derive the same keys, which is how Telegram itself reads it.
        foreach (var (framing, dc) in new[] { (TelegramFraming.Abridged, (short)2), (TelegramFraming.Padded, (short)-4), (TelegramFraming.Intermediate, (short)203) })
        {
            using var ours = TelegramCipher.Open(framing, dc, out var opening);
            using var theirs = TelegramCipher.Accept(opening, []);
            Assert.NotNull(theirs);
            Assert.Equal((framing, dc), (theirs.Framing, theirs.Dc));
            var text = "туда"u8.ToArray();
            ours.Outgoing.Apply(text);
            theirs.Incoming.Apply(text);
            Assert.Equal("туда"u8.ToArray(), text);
            theirs.Outgoing.Apply(text);
            ours.Incoming.Apply(text);
            Assert.Equal("туда"u8.ToArray(), text);
            Assert.Null(TelegramCipher.Accept(opening, RandomNumberGenerator.GetBytes(16)));
        }
    }

    [Fact]
    public void PacketsAreCutWhole()
    {
        Assert.Equal(0, TelegramPackets.Measure(TelegramFraming.Abridged, []));
        Assert.Equal(0, TelegramPackets.Measure(TelegramFraming.Abridged, [2, 0, 0, 0]));
        Assert.Equal(9, TelegramPackets.Measure(TelegramFraming.Abridged, [2, 0, 0, 0, 0, 0, 0, 0, 0, 9]));
        // The quick-answer bit is not a length.
        Assert.Equal(5, TelegramPackets.Measure(TelegramFraming.Abridged, [0x81, 0, 0, 0, 0]));
        Assert.Equal(4 + 0x80 * 4, TelegramPackets.Measure(TelegramFraming.Abridged, [0x7f, 0x80, 0, 0, .. new byte[0x80 * 4]]));
        Assert.Equal(9, TelegramPackets.Measure(TelegramFraming.Padded, [5, 0, 0, 0x80, 1, 2, 3, 4, 5, 6]));
        Assert.Throws<InvalidDataException>(() => TelegramPackets.Measure(TelegramFraming.Intermediate, [0xff, 0xff, 0xff, 0x7f]));
    }

    [Fact]
    public void EachCenterGetsOnlyAddressesThatServeIt()
    {
        var routes = new TelegramRoutes();
        Assert.All(routes.Ways(-4).SkipLast(1), w => Assert.Equal("kws4-1.web.telegram.org", w.Host));
        Assert.Null(routes.Ways(5)[^1].Host);
        Assert.Empty(routes.Ways(1).Select(w => w.Address).Intersect(routes.Ways(2).Select(w => w.Address)));
        Assert.Single(routes.Ways(203));
        Assert.Empty(routes.Ways(77));
        var first = routes.Ways(2)[0];
        routes.MarkBad(first);
        Assert.Equal(first.Address, routes.Ways(2)[^1].Address);
        routes.Forget();
        Assert.Equal(first.Address, routes.Ways(2)[0].Address);
    }

    /// <summary>A pretend data center on this computer: answers with whatever it was sent.</summary>
    private sealed class Echo : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        public List<int> Centers { get; } = [];
        public Echo() { _listener.Start(); _ = Run(); }

        private async Task Run()
        {
            while (true)
            {
                var client = await _listener.AcceptTcpClientAsync();
                _ = Task.Run(async () =>
                {
                    var stream = client.GetStream();
                    var opening = new byte[64];
                    await stream.ReadExactlyAsync(opening);
                    var cipher = TelegramCipher.Accept(opening, [])!;
                    lock (Centers) Centers.Add(cipher.Dc);
                    var buffer = new byte[100_000];
                    while (await stream.ReadAsync(buffer) is > 0 and var got)
                    {
                        cipher.Incoming.Apply(buffer.AsSpan(0, got));
                        cipher.Outgoing.Apply(buffer.AsSpan(0, got));
                        await stream.WriteAsync(buffer.AsMemory(0, got));
                    }
                });
            }
        }

        public async Task<TelegramLink> Open(TelegramFraming framing, short dc, CancellationToken token)
        {
            var tcp = new Socket(SocketType.Stream, ProtocolType.Tcp);
            await tcp.ConnectAsync((IPEndPoint)_listener.LocalEndpoint, token);
            return await TelegramLink.OverAsync(new(null, IPAddress.Loopback), new NetworkStream(tcp, true), framing, dc, token);
        }

        public void Dispose() => _listener.Dispose();
    }

    [Fact]
    public async Task AppTalksToItsCenterThroughTheProxy()
    {
        using var center = new Echo();
        await using var proxy = new TelegramProxy(NewLog(), new TelegramRoutes((_, f, dc, t) => center.Open(f, dc, t)));
        var secret = TelegramProxy.NewSecret();
        Assert.True(await proxy.StartAsync(0, secret));
        using var app = new TcpClient();
        await app.ConnectAsync(IPAddress.Loopback, proxy.Port);
        // What Telegram Desktop does: the keys of the opening are mixed with the secret.
        var (opening, outgoing, incoming) = AppOpening(Convert.FromHexString(secret), TelegramFraming.Intermediate, -4);
        var stream = app.GetStream();
        await stream.WriteAsync(opening);
        // Several packets at once, the largest split in the middle by TCP.
        var sent = new List<byte>();
        foreach (var size in new[] { 40, 300_000, 8, 64 * 1024 }) { sent.AddRange(BitConverter.GetBytes(size)); sent.AddRange(RandomNumberGenerator.GetBytes(size)); }
        var wire = sent.ToArray();
        outgoing.Apply(wire);
        var writing = Task.Run(async () => { for (var i = 0; i < wire.Length; i += 50_001) await stream.WriteAsync(wire.AsMemory(i, Math.Min(50_001, wire.Length - i))); });
        var got = new byte[wire.Length];
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await stream.ReadExactlyAsync(got, limit.Token);
        await writing;
        incoming.Apply(got);
        Assert.Equal(sent, got);
        Assert.Equal([-4], center.Centers);
        Assert.True(proxy.Status.Clients > 0);
    }

    [Fact]
    public async Task StrangersAndWrongSecretsAreTurnedAway()
    {
        var opened = 0;
        await using var proxy = new TelegramProxy(NewLog(), new TelegramRoutes((_, _, _, _) => { opened++; throw new IOException(); }));
        Assert.True(await proxy.StartAsync(0, TelegramProxy.NewSecret()));
        using var app = new TcpClient();
        await app.ConnectAsync(IPAddress.Loopback, proxy.Port);
        await app.GetStream().WriteAsync(AppOpening(new byte[16], TelegramFraming.Abridged, 2).Opening);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try { Assert.Equal(0, await app.GetStream().ReadAsync(new byte[1], limit.Token)); } catch (IOException) { }
        Assert.Equal(0, opened);
        // The port stays busy for a second copy.
        await using var second = new TelegramProxy(NewLog(), new TelegramRoutes());
        Assert.False(await second.StartAsync(proxy.Port, TelegramProxy.NewSecret()));
        Assert.NotNull(second.Status.Problem);
    }

    [Fact]
    public async Task NextAddressIsTriedWhenOneIsSilentAndTheWinnerIsRemembered()
    {
        using var center = new Echo();
        var tried = new List<string>();
        async Task<TelegramLink> Open(TelegramWay way, TelegramFraming f, short dc, CancellationToken t)
        {
            lock (tried) tried.Add(way.Address.ToString());
            if (way.Address.ToString() == "149.154.167.220") await Task.Delay(Timeout.Infinite, t);
            if (way.Address.ToString() == "149.154.167.99") throw new SocketException();
            return await center.Open(f, dc, t);
        }
        var routes = new TelegramRoutes(Open, TimeSpan.FromMilliseconds(50));
        await using (await routes.ConnectAsync(TelegramFraming.Abridged, 2, TimeSpan.FromSeconds(5), default)) { }
        Assert.Equal("149.154.166.110", tried[2]);
        tried.Clear();
        await using (await routes.ConnectAsync(TelegramFraming.Abridged, 4, TimeSpan.FromSeconds(5), default)) { }
        await using (await routes.ConnectAsync(TelegramFraming.Abridged, 2, TimeSpan.FromSeconds(5), default)) { }
        Assert.Equal("149.154.166.110", tried[^1]);
    }

    [Fact]
    public async Task WithEveryAddressClosedTheAppIsNotKeptWaitingAgain()
    {
        var tries = 0;
        var routes = new TelegramRoutes((_, _, _, _) => { Interlocked.Increment(ref tries); return Task.FromException<TelegramLink>(new SocketException()); }, TimeSpan.FromMilliseconds(20));
        await Assert.ThrowsAsync<SocketException>(() => routes.ConnectAsync(TelegramFraming.Abridged, 5, TimeSpan.FromSeconds(5), default));
        var before = tries;
        Assert.Equal(3, before);
        await Assert.ThrowsAsync<IOException>(() => routes.ConnectAsync(TelegramFraming.Abridged, 5, TimeSpan.FromSeconds(5), default));
        Assert.Equal(before, tries);
    }

    [Fact]
    public void BrokenTelegramSettingsTurnItOff()
    {
        Assert.False(new AppSettings { Telegram = true }.Normalize().Telegram);
        Assert.False(new AppSettings { Telegram = true, TelegramPort = 14430, TelegramSecret = new string('x', 32) }.Normalize().Telegram);
        Assert.True(new AppSettings { Telegram = true, TelegramPort = 14430, TelegramSecret = TelegramProxy.NewSecret() }.Normalize().Telegram);
    }

    internal static (byte[] Opening, AesCtr Outgoing, AesCtr Incoming) AppOpening(byte[] secret, TelegramFraming framing, short dc)
    {
        var opening = RandomNumberGenerator.GetBytes(64);
        BitConverter.GetBytes((uint)framing).CopyTo(opening, 56);
        BitConverter.GetBytes(dc).CopyTo(opening, 60);
        var back = opening[8..56].Reverse().ToArray();
        var outgoing = new AesCtr(SHA256.HashData([.. opening[8..40], .. secret]), opening.AsSpan(40, 16));
        var incoming = new AesCtr(SHA256.HashData([.. back[..32], .. secret]), back.AsSpan(32));
        var encrypted = opening.ToArray();
        outgoing.Apply(encrypted);
        encrypted.AsSpan(56).CopyTo(opening.AsSpan(56));
        return (opening, outgoing, incoming);
    }
}

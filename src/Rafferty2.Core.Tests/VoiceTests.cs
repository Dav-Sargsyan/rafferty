using System.Text.Json;
using Rafferty2.Core;

namespace Rafferty2.Core.Tests;

public sealed class VoiceTests
{
    private static readonly TechniqueLibrary Library = TechniqueLibrary.LoadEmbedded();

    [Fact]
    public void DiscoveryRequestLooksLikeTheDiscordApps()
    {
        var packet = VoiceProbe.DiscoveryRequest(0xD5769767);
        Assert.Equal(74, packet.Length);
        Assert.Equal(new byte[] { 0, 1, 0, 70, 0xD5, 0x76, 0x97, 0x67 }, packet[..8]);
        Assert.All(packet[8..], b => Assert.Equal(0, b));
    }

    [Fact]
    public void OnlyAReplyWithOurSsrcCounts()
    {
        var reply = VoiceProbe.DiscoveryRequest(42);
        reply[1] = 2;
        Assert.True(VoiceProbe.IsDiscoveryReply(reply, 42));
        Assert.False(VoiceProbe.IsDiscoveryReply(reply, 43));
        Assert.False(VoiceProbe.IsDiscoveryReply(VoiceProbe.DiscoveryRequest(42), 42));
        Assert.False(VoiceProbe.IsDiscoveryReply(reply.AsSpan(0, 20), 42));
    }

    [Fact]
    public void ProbePortsAreInsideTheVoiceProfile()
    {
        bool Inside(int port) => CommandBuilder.VoicePorts.Split(',').Select(r => r.Split('-').Select(int.Parse).ToArray())
            .Any(r => port >= r[0] && port <= r[^1]);
        Assert.All(VoiceProbe.Ports, port => Assert.True(Inside(port), $"Порт {port} не попадает в голосовой профиль."));
    }

    [Fact]
    public void RegionListKeepsThreeNearestWithIpv4()
    {
        const string json = """
            [{"region":"finland","ips":["2001:db8::1","35.217.56.104"]},{"region":"warsaw","ips":["104.29.148.59"]},
             {"region":"empty","ips":[]},{"region":"dubai","ips":["104.29.146.13"]},{"region":"rotterdam","ips":["1.2.3.4"]}]
            """;
        var regions = JsonSerializer.Deserialize<List<VoiceProbe.VoiceRegion>>(json, TechniqueLibrary.Json)!;
        var servers = VoiceProbe.Parse(regions);
        Assert.Equal(["finland", "warsaw", "dubai"], servers.Select(s => s.Region));
        Assert.Equal("35.217.56.104", servers[0].Ip.ToString());
    }

    [Fact]
    public void VoiceIsATuningGroupWithItsOwnAlts()
    {
        Assert.Contains(TuneGroups.Voice, TuneGroups.All);
        Assert.Equal(Library.VoiceTechniques, Library.Candidates(TuneGroups.Voice));
        var recipe = AutoTuner.With(Library.Default, TuneGroups.Voice, "voice-wide");
        Assert.Equal("voice-wide", recipe.Voice);
        Assert.Equal("voice-wide", AutoTuner.TechniqueOf(recipe, TuneGroups.Voice));
        Assert.Equal(ProbeTargets.Voice, ProbeTargets.ForGroup(TuneGroups.Voice));
    }

    [Fact]
    public void EveryListIsNumberedAsAlts()
    {
        foreach (var list in new[] { Library.TlsTechniques.Where(t => t.Id != TechniqueLibrary.AsIs).ToArray(), Library.QuicTechniques, Library.VoiceTechniques, Library.GameUdpTechniques })
            Assert.Equal(Enumerable.Range(1, list.Count).Select(i => $"Альт {i}"), list.Select(t => t.Name));
    }
}

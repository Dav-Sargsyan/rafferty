using Rafferty2.Core;

namespace Rafferty2.Core.Tests;

public sealed class CommandBuilderTests
{
    private static readonly TechniqueLibrary Library = TechniqueLibrary.LoadEmbedded();
    private static readonly CommandBuilder Builder = new(Library, @"C:\data\lua", @"C:\data\lists");

    private static string[] Profiles(IReadOnlyList<string> args) =>
        args.Where(a => a.StartsWith("--name=", StringComparison.Ordinal)).Select(a => a["--name=".Length..]).ToArray();

    private static string[] ProfileArgs(IReadOnlyList<string> args, string name)
    {
        var start = args.ToList().IndexOf($"--name={name}");
        Assert.True(start >= 0, $"Нет профиля {name}.");
        return args.Skip(start + 1).TakeWhile(a => a != "--new").ToArray();
    }

    [Fact]
    public void ProfilesFollowAFixedOrder()
    {
        var args = Builder.Build(Library.Default, new AppSettings { GameFilter = GameFilterMode.All, IpSet = IpSetMode.Loaded, YoutubeWs = YoutubeWsMode.On });
        Assert.Equal(["YoutubeVideo", "YoutubeQuic", "TwitchQuic", "Twitch", "Quic", "Voice", "DiscordMedia", "Youtube", "Sites", "IpQuic", "IpSites", "GameTcp", "GameUdp"], Profiles(args));
    }

    [Fact]
    public void MinimalSettingsLeaveOnlyCoreProfiles()
    {
        var args = Builder.Build(Library.Default, new AppSettings { GameFilter = GameFilterMode.Off, IpSet = IpSetMode.None, YoutubeWs = YoutubeWsMode.Off });
        Assert.Equal(["YoutubeVideo", "YoutubeQuic", "TwitchQuic", "Twitch", "Quic", "Voice", "DiscordMedia", "Youtube", "Sites"], Profiles(args));
        Assert.Equal($"--wf-tcp-out={CommandBuilder.BaseTcpPorts}", args[0]);
        Assert.Equal($"--wf-raw-part={CommandBuilder.QuicCapture}", args[1]);
        Assert.Contains("50000", args[2]);
        // No UDP port is captured whole: sound and games pass by the engine.
        Assert.DoesNotContain(args, a => a.StartsWith("--wf-udp-out", StringComparison.Ordinal));
        Assert.DoesNotContain(args, a => a.Contains("wssize", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(YoutubeWsMode.Off)]
    [InlineData(YoutubeWsMode.On)]
    public void VideoServersGetTheirOwnTunedTechnique(YoutubeWsMode window)
    {
        var args = Builder.Build(Library.Default with { Youtube = "overlap", Video = "twin-reverse" }, new AppSettings { YoutubeWs = window });
        var video = ProfileArgs(args, "YoutubeVideo");
        Assert.Contains("--hostlist-domains=googlevideo.com", video);
        var own = Library.Tls("twin-reverse").Tls.Select(CommandBuilder.ZeroIpId).ToArray();
        Assert.Equal(own.Select(c => $"--lua-desync={CommandBuilder.Turn(1, c)}"), video.Where(a => a.StartsWith("--lua-desync=turn:n=1:", StringComparison.Ordinal)));
        Assert.DoesNotContain(video, a => a.Contains("multisplit", StringComparison.Ordinal));
        var tuning = ProfileArgs(Builder.Build(Library.Default with { Youtube = "overlap", Video = "twin-reverse" }, new AppSettings { YoutubeWs = window }, tuning: true), "YoutubeVideo");
        Assert.Equal(own.Select(c => $"--lua-desync={c}"), tuning.Where(a => a.StartsWith("--lua-desync=", StringComparison.Ordinal) && !a.Contains("wssize", StringComparison.Ordinal)));
        Assert.Equal(window == YoutubeWsMode.On, video.Any(a => a.Contains("wssize", StringComparison.Ordinal)));
    }

    [Fact]
    public void EngineNewsIsPlainAndStartupNoiseStaysOutOfReports()
    {
        Assert.Contains("rr1.googlevideo.com", Engine.Explain("@rafferty revive stalled rr1.googlevideo.com 2"));
        Assert.Null(Engine.Explain("windivert send error. win32 code 5"));
        Assert.True(Engine.IsRoutine("Loading hostlist /cygdrive/c/x.txt"));
        Assert.False(Engine.IsRoutine("windivert send error. win32 code 5"));
    }

    [Fact]
    public void FrozenVideoServersGetOtherAltsInTurn()
    {
        foreach (var alt in Library.Candidates(TuneGroups.Video))
        {
            var video = ProfileArgs(Builder.Build(Library.Default with { Video = alt.Id }, new AppSettings()), "YoutubeVideo").ToList();
            var revive = video.IndexOf("--lua-desync=revive:turns=4:group=video");
            Assert.True(revive > 0);
            Assert.Equal("--payload=all", video[revive - 1]);
            Assert.Equal("--payload=tls_client_hello", video[revive + 1]);
            var turns = video.Skip(revive + 2).ToArray();
            Assert.All(turns, a => Assert.Matches("^--lua-desync=turn:n=[1-4]:run=[a-z_]+(:|$)", a));
            // Every turn is a different way in.
            Assert.Equal(4, turns.GroupBy(a => a[18..25]).Select(g => string.Join('|', g.Select(a => a[25..]))).Distinct().Count());
        }
        Assert.DoesNotContain(Builder.Build(Library.Default, new AppSettings { ReviveVideo = false }), a => a.Contains("revive", StringComparison.Ordinal));
    }

    [Fact]
    public void YoutubeQuicIsBlockedByDefaultButOtherQuicIsNot()
    {
        var args = Builder.Build(Library.Default, new AppSettings());
        var youtube = ProfileArgs(args, "YoutubeQuic");
        Assert.Contains(@"--hostlist=C:\data\lists\youtube.txt", youtube);
        Assert.Contains("--lua-desync=refuse", youtube);
        Assert.DoesNotContain("--lua-desync=refuse", ProfileArgs(args, "Quic"));
    }

    [Theory]
    [InlineData(YoutubeWsMode.Fake)]
    [InlineData(YoutubeWsMode.Disorder)]
    [InlineData(YoutubeWsMode.Disorder2)]
    public void OldVideoWindowValuesReadAsOff(YoutubeWsMode legacy)
    {
        var settings = new AppSettings { YoutubeWs = legacy }.Normalize();
        Assert.Equal(YoutubeWsMode.Off, settings.YoutubeWs);
        Assert.DoesNotContain(Builder.Build(Library.Default, settings), a => a.Contains("wssize", StringComparison.Ordinal));
    }

    [Fact]
    public void GlobalsComeBeforeLuaAndTemplates()
    {
        var args = Builder.Build(new Recipe("deep-disorder", "zero-overlap", "quic-decoy", "voice-standard", "game-standard", "twin", "quic-off", "as-is"), new AppSettings());
        var list = args.ToList();
        // Both techniques need the same inline blob; it is declared once.
        Assert.Single(args, a => a == "--blob=zero4:0x00000000");
        Assert.True(list.IndexOf("--blob=zero4:0x00000000") < list.FindIndex(a => a.Contains("rafferty-blobs.lua", StringComparison.Ordinal)));
        Assert.Equal(@"--lua-init=@C:\data\lua\rafferty-blobs.lua", args[list.FindIndex(a => a.StartsWith("--lua-init", StringComparison.Ordinal) && !a.Contains("wssize", StringComparison.Ordinal))]);
        Assert.True(list.IndexOf("--template=i") < list.IndexOf("--template=h"));
    }

    [Fact]
    public void YoutubeCallsUseZeroIpIdAndSitesDoNot()
    {
        var recipe = Library.Default with { Youtube = "overlap", Sites = "overlap" };
        var args = Builder.Build(recipe, new AppSettings());
        Assert.Contains("--lua-desync=turn:n=1:run=multisplit:pos=1:seqovl=681:seqovl_pattern=tls_google:ip_id=zero", ProfileArgs(args, "Youtube"));
        Assert.Contains("--lua-desync=revive:turns=4:group=site:norest", ProfileArgs(args, "Youtube"));
        Assert.Contains("--lua-desync=multisplit:pos=1:seqovl=681:seqovl_pattern=tls_google", ProfileArgs(args, "Sites"));
        Assert.Equal("fake:ip_id=rnd", CommandBuilder.ZeroIpId("fake:ip_id=rnd"));
    }

    [Fact]
    public void SitesReuseTlsForHttpOnlyWhenTheTechniqueSaysSo()
    {
        var same = ProfileArgs(Builder.Build(Library.Default with { Sites = "overlap" }, new AppSettings()), "Sites");
        Assert.Contains("--payload=tls_client_hello,http_req", same);

        var separate = ProfileArgs(Builder.Build(Library.Default with { Sites = "decoy-badseq" }, new AppSettings()), "Sites");
        Assert.Contains("--payload=tls_client_hello", separate);
        Assert.Contains("--payload=http_req", separate);
    }

    [Fact]
    public void PreCallsComeBeforeThePayloadFilter()
    {
        var sites = ProfileArgs(Builder.Build(Library.Default with { Sites = "syn-disorder" }, new AppSettings()), "Sites").ToList();
        Assert.True(sites.IndexOf("--lua-desync=syndata") < sites.IndexOf("--payload=tls_client_hello,http_req"));
    }

    [Fact]
    public void SplitVoiceTechniqueTreatsDiscoveryAndStunSeparately()
    {
        var voice = ProfileArgs(Builder.Build(Library.Default with { Voice = "voice-stun" }, new AppSettings()), "Voice");
        Assert.Contains("--payload=discord_ip_discovery", voice);
        Assert.Contains("--payload=stun", voice);
        var wide = ProfileArgs(Builder.Build(Library.Default with { Voice = "voice-wide" }, new AppSettings()), "Voice");
        Assert.Contains("--filter-l7=discord,stun,unknown", wide);
        // Unrecognised packets only reach the call with payload=all at both levels.
        Assert.Contains("--payload=all", wide);
        Assert.Contains(wide, a => a.StartsWith("--lua-desync=", StringComparison.Ordinal) && a.EndsWith(":payload=all", StringComparison.Ordinal));
    }

    [Fact]
    public void WiderVoicePortsAreAlsoCaptured()
    {
        var args = Builder.Build(Library.Default with { Voice = "voice-all-ports" }, new AppSettings());
        Assert.Contains("--filter-udp=19294-19344,50000-65535", ProfileArgs(args, "Voice"));
        Assert.Contains("udp.DstPort<=65535", args[2]);
        Assert.Contains($"--filter-udp={CommandBuilder.VoicePorts}", ProfileArgs(Builder.Build(Library.Default, new AppSettings()), "Voice"));
    }

    [Fact]
    public void GameProfilesUseBundledRangesWithoutIpSet()
    {
        var args = Builder.Build(Library.Default, new AppSettings { GameFilter = GameFilterMode.Udp, GameUdpPorts = "27000-27100", IpSet = IpSetMode.None });
        Assert.DoesNotContain("--name=GameTcp", args);
        var game = ProfileArgs(args, "GameUdp");
        Assert.Contains("--filter-udp=27000-27100", game);
        Assert.Contains(@"--ipset=C:\data\lists\ip-ranges.txt", game);
        Assert.Contains("--out-range=-n2", game);
        Assert.Equal("--wf-udp-out=27000-27100", args[3]);
    }

    [Fact]
    public void PortListsAreNormalized()
    {
        Assert.Equal("80,443,1000-2000", PortRanges.Normalize(" 80, 0443 ,1000-2000"));
        Assert.Null(PortRanges.Normalize("70000"));
        Assert.Null(PortRanges.Normalize("2000-1000"));
        Assert.Null(PortRanges.Normalize("abc"));
    }

    [Fact]
    public void FormatQuotesArgumentsWithSpaces()
    {
        Assert.Equal("\"C:\\Program Files\\x.exe\" --a=1 \"--b=c d\"", CommandBuilder.Format(@"C:\Program Files\x.exe", ["--a=1", "--b=c d"]));
    }
}

using System.Text;
using Rafferty2.Core;

namespace Rafferty2.Core.Tests;

public sealed class VideoTests
{
    private static readonly TechniqueLibrary Library = TechniqueLibrary.LoadEmbedded();

    [Fact]
    public void ChromeHelloSpansTwoPacketsWithTheNameInTheSecond()
    {
        var hello = BrowserHello.Build("redirector.googlevideo.com");
        Assert.InRange(hello.Length, 1600, 2000);
        Assert.Equal(hello.Length - 5, hello[3] << 8 | hello[4]);
        Assert.Equal(hello.Length - 9, hello[6] << 16 | hello[7] << 8 | hello[8]);
        Assert.True(hello.AsSpan().IndexOf(Encoding.ASCII.GetBytes("redirector.googlevideo.com")) > 1460);
    }

    [Fact]
    public void EveryVideosMainServerIsCheckedBeforeSpareOnes() =>
        Assert.Equal(["a1", "b1", "c1", "a2"], VideoProbe.Servers([["a1", "a2"], ["b1", "b2"], ["c1", "a1"]]));

    [Fact]
    public async Task OnlyTheSecondCheckOfAVideoAltWatchesForAFreeze()
    {
        var watched = new List<bool>();
        var tuner = new AutoTuner((_, _) => Task.CompletedTask, (targets, _) =>
        {
            watched.Add(targets.Single().Playback);
            // The first alt opens video and then freezes.
            var ok = watched.Count != 2;
            HostCheck host = new("video", VideoProbe.FrontHost, [new("Загрузка", CheckOutcome.Ok, 20, null, 3_000_000, 50), new("Просмотр", ok ? CheckOutcome.Ok : CheckOutcome.Stalled, 20, null)]);
            return Task.FromResult<IReadOnlyList<TargetReport>>([new("video", "", ok ? ServiceHealth.Working : ServiceHealth.Partial, [host])]);
        }, Library, new AppLog(Path.Combine(Path.GetTempPath(), "rafferty-tests-" + Guid.NewGuid().ToString("N"))));
        var candidates = Library.Candidates(TuneGroups.Video);
        var result = await tuner.RunAsync(new TuneRequest(Library.Default, new Dictionary<string, IReadOnlyList<Technique>> { [TuneGroups.Video] = candidates }, TuneMode.Quick), new SyncProgress<TuneRound>(_ => { }), CancellationToken.None);
        Assert.Equal([false, true, false, true], watched);
        Assert.Equal(candidates[1].Id, result.Recipe.Video);
    }

    [Fact]
    public void PlayerFileAndServersAreReadFromThePage()
    {
        Assert.Equal("/s/player/1ba5f3ca/player_ias.vflset/en_US/base.js", VideoProbe.PlayerPath(@"a='https:\/\/www.youtube.com\/s\/player\/1ba5f3ca\/www-widgetapi.vflset'"));
        Assert.Null(VideoProbe.PlayerPath("<html></html>"));
        const string page = "https://rr2---sn-abc-x8ok.googlevideo.com/a https://rr1---sn-abc-x8od.googlevideo.com/ https://rr2---sn-abc-x8ok.googlevideo.com/b https://evil.com";
        Assert.Equal(["rr2---sn-abc-x8ok.googlevideo.com", "rr1---sn-abc-x8od.googlevideo.com"], VideoProbe.VideoHosts(page));
    }

    private static HostCheck Host(CheckOutcome outcome, double? mbps) =>
        new("video", VideoProbe.FrontHost, [new("Загрузка", outcome, 40, outcome == CheckOutcome.Ok ? null : "медленно", 3_000_000, mbps)]);

    [Fact]
    public void SlowVideoIsNeitherWorkingNorBlocked()
    {
        var slow = new[] { Host(CheckOutcome.Slow, 0.8) };
        Assert.Equal(ServiceHealth.Partial, Probe.Summarize(slow));
        var result = AutoTuner.Evaluate(TuneGroups.Video, "twin", new("video", "", ServiceHealth.Partial, slow));
        Assert.Equal(TuneStepState.Partial, result.State);
        Assert.True(result.Useful);
        Assert.Equal(0.8, result.Mbps);
    }

    [Fact]
    public void TheFastestAltWins()
    {
        GroupResult Alt(string id, TuneStepState state, int passed, double? mbps) => new(TuneGroups.Video, id, state, passed, 1, 40, null, mbps);
        Assert.Equal("b", AutoTuner.Pick([Alt("a", TuneStepState.Passed, 1, 12), Alt("b", TuneStepState.Passed, 1, 60)])?.TechniqueId);
        Assert.Equal("a", AutoTuner.Pick([Alt("a", TuneStepState.Partial, 0, 2.5), Alt("b", TuneStepState.Partial, 0, 0.4), Alt("c", TuneStepState.Failed, 0, null)])?.TechniqueId);
    }

    [Fact]
    public async Task ASlowLineDoesNotWalkThroughEveryAlt()
    {
        var tuner = new AutoTuner((_, _) => Task.CompletedTask,
            (targets, _) => Task.FromResult<IReadOnlyList<TargetReport>>(targets.Select(t => new TargetReport(t.Id, t.Name, ServiceHealth.Partial, [Host(CheckOutcome.Slow, 2)])).ToArray()),
            Library, new AppLog(Path.Combine(Path.GetTempPath(), "rafferty-tests-" + Guid.NewGuid().ToString("N"))));
        var request = new TuneRequest(Library.Default, new Dictionary<string, IReadOnlyList<Technique>> { [TuneGroups.Video] = Library.Candidates(TuneGroups.Video) }, TuneMode.Quick);
        var result = await tuner.RunAsync(request, new SyncProgress<TuneRound>(_ => { }), CancellationToken.None);
        Assert.Equal(AutoTuner.EnoughSlow, result.Rounds.Count);
        Assert.True(result.AnyWorking);
        Assert.False(result.FullyWorking);
    }

    [Fact]
    public void VideoTuningStartsWithTheAltsWrittenForIt()
    {
        var order = AutoTuner.Order(Library.Candidates(TuneGroups.Video), null, preferred: null, group: TuneGroups.Video);
        Assert.Equal("twin", order[0].Id);
        Assert.All(order.Take(8), t => Assert.Contains(TuneGroups.Video, t.First));
        Assert.Equal("overlap", AutoTuner.Order(Library.Candidates(TuneGroups.Youtube), null, null, group: TuneGroups.Youtube)[0].Id);
    }

    [Fact]
    public void RecipesFromOlderVersionsKeepTheirAltForVideo()
    {
        var old = System.Text.Json.JsonSerializer.Deserialize<Recipe>("""{"youtube":"decoy-google","sites":"overlap","quic":"quic-decoy","voice":"voice-wide","gameUdp":"game-standard"}""", TechniqueLibrary.Json);
        var repaired = Library.Repair(old);
        Assert.Equal("decoy-google", repaired.Video);
        Assert.Equal(TechniqueLibrary.QuicOff, repaired.YoutubeQuic);
        Assert.Equal("voice-wide", repaired.Voice);
    }

    [Fact]
    public void AltsThatNeverRanAreNotRememberedAsFailedAndYoutubeIsCheckedAgain()
    {
        TechniqueVerdict Verdict(int passed, int total) => new(passed, total, 0, DateTimeOffset.Now);
        var state = new AppState { Version = 3 };
        state.Networks["home"] = new NetworkMemory
        {
            Recipe = TechniqueLibrary.LoadEmbedded().Default,
            Verdicts = new()
            {
                [TuneGroups.Youtube] = new() { ["twin"] = Verdict(3, 3) },
                [TuneGroups.Video] = new() { ["twin"] = Verdict(8, 8), ["scatter"] = Verdict(0, 0) },
            },
        };
        var home = state.Upgrade().Networks["home"];
        Assert.NotNull(home.Recipe);
        Assert.Null(home.For(TuneGroups.Youtube));
        Assert.Equal(["twin"], home.For(TuneGroups.Video)!.Keys);
        Assert.Equal([TuneGroups.Youtube], home.Recheck);
    }

    [Fact]
    public void OldWebResultsAreForgottenButVoiceAndChosenAltsStay()
    {
        var memory = new NetworkMemory { Recipe = Library.Default };
        memory.Verdicts[TuneGroups.Youtube] = new() { ["overlap"] = new(4, 4, 10, DateTimeOffset.Now) };
        memory.Verdicts[TuneGroups.Voice] = new() { ["voice-wide"] = new(3, 3, 10, DateTimeOffset.Now) };
        var state = new AppState { Version = 2 };
        state.Networks["home"] = memory;
        var upgraded = state.Upgrade();
        Assert.Equal(AppState.CurrentVersion, upgraded.Version);
        Assert.Equal([TuneGroups.Voice], upgraded.Networks["home"].Verdicts.Keys);
        Assert.Equal(Library.Default, upgraded.Networks["home"].Recipe);
    }
}

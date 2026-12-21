using Rafferty2.Core;

namespace Rafferty2.Core.Tests;

public sealed class TwitchTests
{
    private static readonly TechniqueLibrary Library = TechniqueLibrary.LoadEmbedded();
    private static readonly CommandBuilder Builder = new(Library, @"C:\data\lua", @"C:\data\lists");

    private static string[] Profile(IReadOnlyList<string> args, string name) =>
        args.SkipWhile(a => a != $"--name={name}").Skip(1).TakeWhile(a => a != "--new").ToArray();

    [Fact]
    public void TwitchIsLeftAloneUntilAnAltIsNeeded()
    {
        var args = Builder.Build(Library.Default, new AppSettings());
        Assert.Equal(["--lua-desync=pass"], Profile(args, "Twitch").Where(a => a.StartsWith("--lua-desync", StringComparison.Ordinal)));
        Assert.Equal(["--lua-desync=pass"], Profile(args, "TwitchQuic").Where(a => a.StartsWith("--lua-desync", StringComparison.Ordinal)));
        Assert.Equal(TechniqueLibrary.AsIs, Library.Repair(Library.Default with { Twitch = "" }).Twitch);
    }

    [Fact]
    public void WithAnAltTwitchIsTreatedAndItsQuicIsOff()
    {
        var args = Builder.Build(Library.Default with { Twitch = "twitch-twin" }, new AppSettings());
        Assert.Contains(Profile(args, "Twitch"), a => a.StartsWith("--lua-desync=twin:host=www.amazon.com", StringComparison.Ordinal));
        Assert.Contains("--lua-desync=refuse", Profile(args, "TwitchQuic"));
        Assert.Contains(@"--hostlist=C:\data\lists\twitch.txt", Profile(args, "Twitch"));
    }

    [Fact]
    public void BuiltInListsDoNotFightOverTwitch()
    {
        string[] Read(string file)
        {
            var assembly = typeof(TechniqueLibrary).Assembly;
            var name = assembly.GetManifestResourceNames().Single(n => n.Replace('\\', '/') == $"runtime/lists/{file}");
            using var reader = new StreamReader(assembly.GetManifestResourceStream(name)!);
            return reader.ReadToEnd().Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        }
        var twitch = Read(ListFiles.Twitch);
        Assert.Contains("ttvnw.net", twitch);
        Assert.Empty(twitch.Intersect(Read(ListFiles.Exclude)));
        Assert.Empty(twitch.Intersect(Read(ListFiles.Sites)));
        // Every checked server is one the profile would treat.
        Assert.All(TwitchProbe.StreamHosts, h => Assert.Contains(twitch, d => h == d || h.EndsWith("." + d, StringComparison.Ordinal)));
    }

    [Fact]
    public void TuningTriesNoBypassThenTwitchsOwnAlts()
    {
        var order = AutoTuner.Order(Library.Candidates(TuneGroups.Twitch), null, null, group: TuneGroups.Twitch).Select(t => t.Id).ToArray();
        Assert.Equal(["as-is", "twitch-twin", "twitch-twin-reverse", "twitch-twin-md5", "twin"], order[..5]);
        Assert.DoesNotContain(Library.Candidates(TuneGroups.Youtube), t => t.Id == TechniqueLibrary.AsIs);
        // Where no bypass has already failed, it is not tried first again.
        var verdicts = new Dictionary<string, TechniqueVerdict> { ["as-is"] = new(0, 6, 0, DateTimeOffset.Now) };
        Assert.Equal("twitch-twin", AutoTuner.Order(Library.Candidates(TuneGroups.Twitch), verdicts, null, group: TuneGroups.Twitch)[0].Id);
    }

    [Fact]
    public async Task ServersClosedByAddressEndTheSearchEarly()
    {
        HostCheck[] hosts =
        [
            new("twitch", "www.twitch.tv", [new("Как Chrome", CheckOutcome.Ok, 20, null)]),
            new("twitch", "usher.ttvnw.net", [new("Как Chrome", CheckOutcome.Unreachable, null, "Сервер не отвечает по адресу")]),
        ];
        var tuner = new AutoTuner((_, _) => Task.CompletedTask,
            (targets, _) => Task.FromResult<IReadOnlyList<TargetReport>>(targets.Select(t => new TargetReport(t.Id, t.Name, ServiceHealth.Partial, hosts)).ToArray()),
            Library, new AppLog(Path.Combine(Path.GetTempPath(), "rafferty-tests-" + Guid.NewGuid().ToString("N"))));
        var request = new TuneRequest(Library.Default, new Dictionary<string, IReadOnlyList<Technique>> { [TuneGroups.Twitch] = Library.Candidates(TuneGroups.Twitch) }, TuneMode.Quick);
        var result = await tuner.RunAsync(request, new SyncProgress<TuneRound>(_ => { }), CancellationToken.None);
        Assert.Equal(2, result.Rounds.Count);
        Assert.False(result.FullyWorking);
    }

    [Fact]
    public async Task SearchStopsWhenTheEngineDoesNotStartAtAll()
    {
        var starts = 0;
        var tuner = new AutoTuner((_, _) => { starts++; throw new InvalidOperationException("Работает другая программа обхода"); },
            (_, _) => throw new InvalidOperationException("must not be checked"),
            Library, new AppLog(Path.Combine(Path.GetTempPath(), "rafferty-tests-" + Guid.NewGuid().ToString("N"))));
        var request = new TuneRequest(Library.Default, TuneGroups.All.ToDictionary(g => g, Library.Candidates), TuneMode.Quick);
        var problem = await Assert.ThrowsAsync<InvalidOperationException>(() => tuner.RunAsync(request, new SyncProgress<TuneRound>(_ => { }), CancellationToken.None));
        Assert.Contains("другая программа", problem.Message);
        Assert.Equal(3, starts);
    }

    [Fact]
    public void TheSpeedFileIsFoundOnThePage()
    {
        Assert.Equal("https://assets.twitch.tv/assets/nomodulePolyfills-5b9e5fd5fe9dac64283b.js",
            TwitchProbe.FileUrl("""<script noModule src="https://assets.twitch.tv/assets/nomodulePolyfills-5b9e5fd5fe9dac64283b.js">""")?.ToString());
        Assert.Null(TwitchProbe.FileUrl("<html></html>"));
    }
}

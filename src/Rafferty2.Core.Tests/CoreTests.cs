using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Authentication;
using Rafferty2.Core;

namespace Rafferty2.Core.Tests;

public sealed class CoreTests
{
    private static readonly TechniqueLibrary Library = TechniqueLibrary.LoadEmbedded();

    [Theory]
    [InlineData("example.com", true)]
    [InlineData("https://www.Example.com/path", true)]
    [InlineData("example.com:8443", true)]
    [InlineData("sub.domain.co.uk", true)]
    [InlineData("not a domain", false)]
    [InlineData("localhost", false)]
    [InlineData("-bad.com", false)]
    public void ValidatesDomains(string value, bool expected) => Assert.Equal(expected, Lists.IsDomain(value));

    [Theory]
    [InlineData("1.2.3.4", true)]
    [InlineData("10.0.0.0/8", true)]
    [InlineData("2001:db8::/32", true)]
    [InlineData("1.2.3.4/33", false)]
    [InlineData("example.com", false)]
    public void ValidatesIpEntries(string value, bool expected) => Assert.Equal(expected, Lists.IsIpOrCidr(value));

    [Fact]
    public void ClassifiesResetAndDnsFailures()
    {
        var reset = Probe.Classify("TLS 1.3", new HttpRequestException("x", new SocketException((int)SocketError.ConnectionReset)));
        Assert.Equal(CheckOutcome.Reset, reset.Outcome);
        var dns = Probe.Classify("TLS 1.3", new HttpRequestException("x", new SocketException((int)SocketError.HostNotFound)));
        Assert.Equal(CheckOutcome.Dns, dns.Outcome);
        var cert = Probe.Classify("TLS 1.3", new HttpRequestException("x", new AuthenticationException("The remote certificate is invalid")));
        Assert.Equal(CheckOutcome.Certificate, cert.Outcome);
    }

    [Fact]
    public void HostIsOkOnlyWhenEveryProtocolOpens()
    {
        var ok = new HostCheck("t", "h", [new("TLS 1.3", CheckOutcome.Ok, 40, null), new("TLS 1.2", CheckOutcome.Ok, 50, null)]);
        var frozen = new HostCheck("t", "h", [new("TLS 1.3", CheckOutcome.Stalled, null, "Страница перестала грузиться на 16 КБ", 16384), new("TLS 1.2", CheckOutcome.Ok, 50, null)]);
        Assert.True(ok.Ok);
        Assert.False(frozen.Ok);
        Assert.Equal("Страница перестала грузиться на 16 КБ", frozen.Problem);
        Assert.Equal(ServiceHealth.Partial, Probe.Summarize([ok, frozen]));
        Assert.Equal(ServiceHealth.Working, Probe.Summarize([ok]));
        Assert.Equal(ServiceHealth.Blocked, Probe.Summarize([frozen]));
    }

    [Fact]
    public void TunerPrefersMoreOpenSitesThenLowerLatency()
    {
        GroupResult Result(string id, int passed, double latency) => new("youtube", id, TuneStepState.Partial, passed, 4, latency, null);
        Assert.Equal("b", AutoTuner.Pick([Result("a", 3, 10), Result("b", 4, 90), Result("c", 4, 120)])?.TechniqueId);
        Assert.Null(AutoTuner.Pick([Result("a", 0, 0)]));
    }

    [Fact]
    public void TunerOrderPutsKnownGoodFirstAndKnownBadLast()
    {
        var candidates = Library.Candidates(TuneGroups.Sites);
        var verdicts = new Dictionary<string, TechniqueVerdict>
        {
            ["md5-disorder"] = new(4, 4, 50, DateTimeOffset.Now),
            [candidates[0].Id] = new(0, 4, 0, DateTimeOffset.Now),
        };
        var order = AutoTuner.Order(candidates, verdicts, preferred: "host-mask-ru");
        Assert.Equal("host-mask-ru", order[0].Id);
        Assert.Equal("md5-disorder", order[1].Id);
        Assert.Equal(candidates[0].Id, order[^1].Id);
        Assert.Equal(candidates.Count, order.Count);

        var avoiding = AutoTuner.Order(candidates, verdicts, preferred: "md5-disorder", avoid: "md5-disorder");
        Assert.Equal("md5-disorder", avoiding[^1].Id);
    }

    /// <summary>A pretend network: each group opens only with the techniques listed for it.</summary>
    private static (AutoTuner Tuner, List<Recipe> Started) FakeTuner(Dictionary<string, string[]> working, string? brokenTechnique = null)
    {
        var started = new List<Recipe>();
        Recipe? current = null;
        var tuner = new AutoTuner(
            (recipe, _) =>
            {
                if (recipe.Youtube == brokenTechnique || recipe.Sites == brokenTechnique) throw new InvalidOperationException("движок не запустился");
                started.Add(recipe);
                current = recipe;
                return Task.CompletedTask;
            },
            (targets, _) => Task.FromResult<IReadOnlyList<TargetReport>>(targets.Select(target =>
            {
                var technique = AutoTuner.TechniqueOf(current!, target.Group!);
                var ok = working[target.Group!].Contains(technique);
                var hosts = target.Hosts.Select(h => new HostCheck(target.Id, h.Host,
                    [new ProtocolCheck("TLS 1.3", ok ? CheckOutcome.Ok : CheckOutcome.Timeout, ok ? 30 : null, ok ? null : "Нет ответа")])).ToArray();
                return new TargetReport(target.Id, target.Name, Probe.Summarize(hosts), hosts);
            }).ToArray()),
            Library,
            new AppLog(Path.Combine(Path.GetTempPath(), "rafferty2-tests", "log")));
        return (tuner, started);
    }

    [Fact]
    public async Task QuickTuningSearchesGroupsInParallelAndLocksWinners()
    {
        var youtube = Library.Candidates(TuneGroups.Youtube);
        var sites = Library.Candidates(TuneGroups.Sites);
        var (tuner, started) = FakeTuner(new()
        {
            [TuneGroups.Youtube] = [youtube[1].Id],
            [TuneGroups.Sites] = [sites[4].Id],
        });
        var request = new TuneRequest(Library.Default, new Dictionary<string, IReadOnlyList<Technique>>
        {
            [TuneGroups.Youtube] = youtube,
            [TuneGroups.Sites] = sites,
        }, TuneMode.Quick);

        var result = await tuner.RunAsync(request, new SyncProgress<TuneRound>(_ => { }), CancellationToken.None);

        Assert.True(result.FullyWorking);
        Assert.Equal(youtube[1].Id, result.Recipe.Youtube);
        Assert.Equal(sites[4].Id, result.Recipe.Sites);
        // Six rounds, not 3 + 6: YouTube kept its winner while sites kept searching, and each
        // winner was checked twice before it counted.
        Assert.Equal(6, started.Count);
        Assert.All(started.Skip(1), r => Assert.Equal(youtube[1].Id, r.Youtube));
        Assert.Equal(sites[4].Id, started[^1].Sites);
        Assert.Equal(sites[4].Id, started[^2].Sites);
    }

    [Fact]
    public async Task ALuckyPassIsNotEnough()
    {
        var sites = Library.Candidates(TuneGroups.Sites);
        var flaky = sites[0].Id;
        var stable = sites[2].Id;
        var tests = 0;
        Recipe? current = null;
        var tuner = new AutoTuner(
            (recipe, _) => { current = recipe; return Task.CompletedTask; },
            (targets, _) => Task.FromResult<IReadOnlyList<TargetReport>>(targets.Select(target =>
            {
                var technique = AutoTuner.TechniqueOf(current!, target.Group!);
                // The first technique opens the sites only the first time it is tried.
                var ok = technique == stable || (technique == flaky && tests++ == 0);
                var hosts = target.Hosts.Select(h => new HostCheck(target.Id, h.Host,
                    [new ProtocolCheck("TLS 1.3", ok ? CheckOutcome.Ok : CheckOutcome.Timeout, ok ? 30 : null, ok ? null : "Нет ответа")])).ToArray();
                return new TargetReport(target.Id, target.Name, Probe.Summarize(hosts), hosts);
            }).ToArray()),
            Library,
            new AppLog(Path.Combine(Path.GetTempPath(), "rafferty2-tests", "log")));
        var request = new TuneRequest(Library.Default, new Dictionary<string, IReadOnlyList<Technique>> { [TuneGroups.Sites] = sites }, TuneMode.Quick);

        var result = await tuner.RunAsync(request, new SyncProgress<TuneRound>(_ => { }), CancellationToken.None);

        Assert.Equal(stable, result.Recipe.Sites);
        Assert.Equal(TuneStepState.Passed, result.Best[TuneGroups.Sites]!.State);
    }

    [Fact]
    public async Task TuningSurvivesTechniquesTheEngineRejects()
    {
        var youtube = Library.Candidates(TuneGroups.Youtube);
        var (tuner, _) = FakeTuner(new() { [TuneGroups.Youtube] = [youtube[1].Id] }, brokenTechnique: youtube[0].Id);
        var request = new TuneRequest(Library.Default with { Sites = "md5-disorder" },
            new Dictionary<string, IReadOnlyList<Technique>> { [TuneGroups.Youtube] = youtube }, TuneMode.Quick);
        var rounds = new List<TuneRound>();

        var result = await tuner.RunAsync(request, new SyncProgress<TuneRound>(rounds.Add), CancellationToken.None);

        Assert.Equal(youtube[1].Id, result.Recipe.Youtube);
        Assert.Contains(rounds, r => r.State == TuneStepState.Failed && r.Error == "движок не запустился");
        // Groups that were not tuned keep the base recipe.
        Assert.Equal("md5-disorder", result.Recipe.Sites);
    }

    [Fact]
    public async Task NothingWorkingLeavesTheRecipeUnchanged()
    {
        var (tuner, _) = FakeTuner(new() { [TuneGroups.Sites] = [] });
        var sites = Library.Candidates(TuneGroups.Sites);
        var request = new TuneRequest(Library.Default, new Dictionary<string, IReadOnlyList<Technique>> { [TuneGroups.Sites] = sites }, TuneMode.Quick);
        var result = await tuner.RunAsync(request, new SyncProgress<TuneRound>(_ => { }), CancellationToken.None);
        Assert.False(result.AnyWorking);
        Assert.Equal(Library.Default, result.Recipe);
        Assert.Equal(sites.Count, result.Rounds.Count);
    }

    [Fact]
    public async Task InstallerWritesIpSetModesAndUserLists()
    {
        var root = Path.Combine(Path.GetTempPath(), "rafferty2-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            var installer = new RuntimeInstaller(paths);
            await installer.EnsureAsync(new AppSettings { IpSet = IpSetMode.None });
            Assert.True(File.Exists(paths.Engine));
            Assert.True(File.Exists(Path.Combine(paths.Lua, "rafferty-blobs.lua")));
            var active = Path.Combine(paths.Lists, ListFiles.IpActive);
            Assert.Equal(RuntimeInstaller.IpPlaceholder, File.ReadAllText(active).Trim());
            Assert.All(new[] { ListFiles.MySites, ListFiles.MyExclude, ListFiles.MyIpExclude }, name => Assert.True(File.Exists(Path.Combine(paths.Lists, name))));

            await installer.ApplyAsync(new AppSettings { IpSet = IpSetMode.Any });
            Assert.Equal(0, new FileInfo(active).Length);

            await installer.ApplyAsync(new AppSettings { IpSet = IpSetMode.Loaded });
            Assert.True(File.ReadAllLines(active).Length > 1000);

            await installer.VerifyEngineAsync();
            File.AppendAllText(Path.Combine(paths.Lua, "engine-lib.lua"), "-- tampered");
            await Assert.ThrowsAsync<InvalidDataException>(() => installer.VerifyEngineAsync());
        }
        finally
        {
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task UserListsRejectGarbageAndKeepAPlaceholder()
    {
        var root = Path.Combine(Path.GetTempPath(), "rafferty2-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root);
            await new RuntimeInstaller(paths).EnsureAsync(new AppSettings());
            var lists = new Lists(paths, new AppLog(paths.Logs));
            await Assert.ThrowsAsync<ArgumentException>(() => lists.SaveAsync(Lists.MySites, "not a domain"));
            var saved = await lists.SaveAsync(Lists.MySites, "https://www.rutracker.org/forum\n# comment\nrutracker.org\n");
            Assert.Equal(1, saved.Entries);

            Assert.True(await lists.AddAsync(Lists.MySites, "https://Example.com/page"));
            Assert.False(await lists.AddAsync(Lists.MySites, "example.com"));
            Assert.True(lists.Contains(Lists.MySites, "www.example.com"));
            Assert.Equal(["rutracker.org", "example.com"], lists.Entries(Lists.MySites));

            Assert.True(await lists.RemoveAsync(Lists.MySites, "rutracker.org"));
            Assert.True(await lists.RemoveAsync(Lists.MySites, "example.com"));
            Assert.Empty(lists.Entries(Lists.MySites));
            Assert.Contains(RuntimeInstaller.DomainPlaceholder, File.ReadAllText(Path.Combine(paths.Lists, ListFiles.MySites)));
            await Assert.ThrowsAsync<InvalidOperationException>(() => lists.SaveAsync("sites", "x.com"));
        }
        finally
        {
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("0.0.0.0", true)]
    [InlineData("10.10.34.35", true)]
    [InlineData("192.168.1.1", true)]
    [InlineData("142.250.74.110", false)]
    [InlineData("162.159.135.232", false)]
    public void RecognizesStubDnsAnswers(string address, bool bogus) => Assert.Equal(bogus, SystemChecks.IsBogus(IPAddress.Parse(address)));

    [Theory]
    [InlineData("Timestamps                          : enabled", true)]
    [InlineData("Timestamps                          : allowed", false)]
    [InlineData("Метки времени RFC 1323                 : disabled ", false)]
    [InlineData("Временные метки RFC 1323 : enabled \r", true)]
    [InlineData("ECN Capability : enabled", null)]
    public void TimestampsRowIsReadInAnyLanguage(string row, bool? expected) =>
        Assert.Equal(expected, SystemChecks.ParseTimestamps("TCP Global Parameters\n" + row + "\nInitial RTO : 1000"));
}

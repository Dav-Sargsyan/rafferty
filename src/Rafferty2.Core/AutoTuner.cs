using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Text;

namespace Rafferty2.Core;

public enum TuneMode { Quick, Full }

public enum TuneStepState { Testing, Passed, Partial, Failed }

/// <summary>How one technique did for one group in one round.</summary>
/// <param name="Closed">Everything that failed refuses connections by address, before any technique can act.</param>
public sealed record GroupResult(string Group, string TechniqueId, TuneStepState State, int Passed, int Checks, double? LatencyMs, string? Problem, double? Mbps = null, bool Closed = false)
{
    /// <summary>Something opened, even if too slowly.</summary>
    public bool Useful => Passed > 0 || Mbps > 0;
}

/// <summary>One engine start during tuning: every group still searching gets its next candidate.</summary>
public sealed record TuneRound(int Index, int Total, TuneStepState State, IReadOnlyList<GroupResult> Groups, string? Error);

public sealed record TuneRequest(
    Recipe Base,
    IReadOnlyDictionary<string, IReadOnlyList<Technique>> Candidates,
    TuneMode Mode,
    IReadOnlyList<ProbeHost>? ExtraSiteHosts = null);

public sealed record TuneResult(
    Recipe Recipe,
    IReadOnlyDictionary<string, GroupResult?> Best,
    IReadOnlyList<TuneRound> Rounds,
    bool Cancelled)
{
    public bool FullyWorking => Best.Count > 0 && Best.Values.All(b => b?.State == TuneStepState.Passed);
    public bool AnyWorking => Best.Values.Any(b => b is { Useful: true });
}

/// <summary>
/// Searches techniques for several kinds of traffic at once. Each round starts the engine with the
/// next candidate for every group that has not found a working technique yet, then checks each
/// group's own sites. Groups never wait on each other, so a full search takes as many rounds as
/// the longest candidate list, not the product of all lists.
/// </summary>
public sealed class AutoTuner(
    Func<Recipe, CancellationToken, Task> start,
    Func<IReadOnlyList<ProbeTarget>, CancellationToken, Task<IReadOnlyList<TargetReport>>> probe,
    TechniqueLibrary library,
    AppLog log)
{
    /// <summary>After this many alts that open video but slowly, the line itself is slow: take the fastest one.</summary>
    internal const int EnoughSlow = 5;

    public async Task<TuneResult> RunAsync(TuneRequest request, IProgress<TuneRound> progress, CancellationToken token)
    {
        var groups = request.Candidates.Keys.ToArray();
        var results = groups.ToDictionary(g => g, _ => new List<GroupResult>());
        var locked = new Dictionary<string, GroupResult>();
        // Each group walks its own list. In quick mode a pass is only provisional: the same technique
        // is checked once more in the next round, because some providers let a blocked connection
        // through now and then and a single lucky pass must not decide the recipe.
        var position = groups.ToDictionary(g => g, _ => 0);
        var confirming = new HashSet<string>();
        var rounds = new List<TuneRound>();
        var refused = 0;
        log.Info(L.T($"Подбор ({(request.Mode == TuneMode.Quick ? "быстрый" : "полный")}): {string.Join(", ", groups.Select(g => $"{GroupName(g)} — {request.Candidates[g].Count} приёмов"))}.", $"Tuning ({(request.Mode == TuneMode.Quick ? "quick" : "full")}): {string.Join(", ", groups.Select(g => $"{GroupName(g)} — {L.Count(request.Candidates[g].Count, "method")}"))}."));

        int Remaining(string g) => locked.ContainsKey(g) ? 0
            : request.Candidates[g].Count - position[g] + (request.Mode == TuneMode.Quick && !confirming.Contains(g) ? 1 : 0);

        try
        {
            for (var index = 0; ; index++)
            {
                token.ThrowIfCancellationRequested();
                var testing = groups.Where(g => !locked.ContainsKey(g) && position[g] < request.Candidates[g].Count).ToArray();
                if (testing.Length == 0) break;
                var total = index + Math.Max(1, testing.Max(Remaining));

                var recipe = request.Base;
                foreach (var group in groups)
                {
                    var candidates = request.Candidates[group];
                    var id = locked.TryGetValue(group, out var winner) ? winner.TechniqueId
                        : candidates[Math.Min(position[group], candidates.Count - 1)].Id;
                    recipe = With(recipe, group, id);
                }

                progress.Report(new(index, total, TuneStepState.Testing,
                    testing.Select(g => new GroupResult(g, TechniqueOf(recipe, g), TuneStepState.Testing, 0, 0, null, null)).ToArray(), null));

                var round = await RunRoundAsync(index, total, recipe, testing, confirming, request, token).ConfigureAwait(false);
                // The engine itself does not start: another alt will not change that, and nothing was learned about this one.
                refused = round.Error is null ? 0 : refused + 1;
                if (refused >= 3) throw new InvalidOperationException(round.Error);
                rounds.Add(round);
                progress.Report(round);
                foreach (var result in round.Groups)
                {
                    var group = result.Group;
                    results[group].Add(result);
                    var again = confirming.Contains(group);
                    log.Write(result.State == TuneStepState.Passed ? LogLevel.Success : LogLevel.Info,
                        $"  {GroupName(group)} · {library.ForGroup(group, result.TechniqueId).Name}{(again ? L.T(" (повтор)", " (again)") : "")}: {result.Passed}/{result.Checks}{(result.Mbps is { } mbps ? L.T($", {mbps:0.0} Мбит/с", $", {mbps:0.0} Mbps") : "")}{(result.Problem is null ? "" : $" — {result.Problem}")}");

                    if (request.Mode == TuneMode.Quick && result.State == TuneStepState.Passed)
                    {
                        if (again) locked[group] = result;
                        else confirming.Add(group);
                        continue;
                    }
                    confirming.Remove(group);
                    position[group]++;
                    // Twice in a row, because right after a start the network may need a moment.
                    if (results[group].TakeLast(2).Count(r => r.Closed) == 2)
                    {
                        log.Info(L.T($"  {GroupName(group)}: серверы закрыты по адресу, альты тут не помогают.", $"  {GroupName(group)}: the servers are blocked by address, alts can’t help."));
                        position[group] = request.Candidates[group].Count;
                    }
                    if (request.Mode == TuneMode.Quick && results[group].Count(r => r.State != TuneStepState.Passed && r.Mbps > 0) >= EnoughSlow)
                        position[group] = request.Candidates[group].Count;
                }
            }
        }
        catch (OperationCanceledException)
        {
            return Finish(request, results, rounds, cancelled: true);
        }
        return Finish(request, results, rounds, cancelled: false);
    }

    private async Task<TuneRound> RunRoundAsync(int index, int total, Recipe recipe, string[] testing, IReadOnlySet<string> confirming, TuneRequest request, CancellationToken token)
    {
        try
        {
            await start(recipe, token).ConfigureAwait(false);
            // Let the packet filter settle before measuring.
            await Task.Delay(300, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var failed = testing.Select(g => new GroupResult(g, TechniqueOf(recipe, g), TuneStepState.Failed, 0, 0, null, ex.Message)).ToArray();
            return new(index, total, TuneStepState.Failed, failed, ex.Message);
        }

        var targets = testing.Select(g =>
        {
            var target = ProbeTargets.ForGroup(g);
            // The second check of a YouTube alt lasts as long as it takes a frozen connection to show itself.
            if (g is TuneGroups.Video or TuneGroups.Youtube && confirming.Contains(g)) return target with { Playback = true };
            return g == TuneGroups.Sites && request.ExtraSiteHosts is { Count: > 0 } extra
                ? target with { Hosts = target.Hosts.Concat(extra).ToArray() }
                : target;
        }).ToArray();
        var reports = await probe(targets, token).ConfigureAwait(false);
        var groups = testing.Select((g, i) => Evaluate(g, TechniqueOf(recipe, g), reports[i])).ToArray();
        var state = groups.All(r => r.State == TuneStepState.Passed) ? TuneStepState.Passed
            : groups.All(r => r.State == TuneStepState.Failed) ? TuneStepState.Failed : TuneStepState.Partial;
        return new(index, total, state, groups, null);
    }

    internal static GroupResult Evaluate(string group, string techniqueId, TargetReport report)
    {
        var passed = report.Hosts.Count(h => h.Ok);
        var latency = report.Hosts.Where(h => h.Ok && h.LatencyMs is not null).Select(h => h.LatencyMs!.Value).DefaultIfEmpty(0).Average();
        var state = passed > 0 && passed == report.Hosts.Count ? TuneStepState.Passed : report.Hosts.Any(h => h.Reached) ? TuneStepState.Partial : TuneStepState.Failed;
        var closed = passed < report.Hosts.Count && report.Hosts.Where(h => !h.Ok).All(h => h.Checks.Any(c => c.Outcome == CheckOutcome.Unreachable));
        var problem = report.Hosts.FirstOrDefault(h => !h.Ok) is { } bad ? $"{bad.Host}: {bad.Problem}" : null;
        return new(group, techniqueId, state, passed, report.Hosts.Count, passed > 0 ? latency : null, problem, report.Hosts.Max(h => h.Mbps), closed);
    }

    private static TuneResult Finish(TuneRequest request, Dictionary<string, List<GroupResult>> results, List<TuneRound> rounds, bool cancelled)
    {
        var best = results.ToDictionary(r => r.Key, r => Pick(Combine(r.Value)));
        var recipe = request.Base;
        foreach (var (group, winner) in best)
            if (winner is not null) recipe = With(recipe, group, winner.TechniqueId);
        return new(recipe, best, rounds, cancelled);
    }

    /// <summary>
    /// Merges repeated checks of one technique into one result, so a technique that passed once
    /// and failed its second check scores below one that passed both.
    /// </summary>
    public static IEnumerable<GroupResult> Combine(IEnumerable<GroupResult> results) => results
        .GroupBy(r => r.TechniqueId, StringComparer.Ordinal)
        .Select(g =>
        {
            if (g.Count() == 1) return g.First();
            var passed = g.Sum(r => r.Passed);
            var checks = g.Sum(r => r.Checks);
            var latencies = g.Where(r => r.LatencyMs is not null).Select(r => r.LatencyMs!.Value).ToArray();
            var state = g.All(r => r.State == TuneStepState.Passed) ? TuneStepState.Passed
                : g.Any(r => r.Useful) ? TuneStepState.Partial : TuneStepState.Failed;
            return new GroupResult(g.First().Group, g.Key, state, passed, checks,
                latencies.Length > 0 ? latencies.Average() : null, g.LastOrDefault(r => r.Problem is not null)?.Problem, g.Average(r => r.Mbps), g.All(r => r.Closed));
        });

    /// <summary>Most sites opened wins, then the faster download, then the lower latency.</summary>
    public static GroupResult? Pick(IEnumerable<GroupResult> results) => results
        .Where(r => r.Useful)
        .OrderByDescending(r => (double)r.Passed / Math.Max(1, r.Checks))
        .ThenByDescending(r => r.Mbps ?? 0)
        .ThenBy(r => r.LatencyMs ?? double.MaxValue)
        .FirstOrDefault();

    /// <summary>
    /// Candidate order for one group: what worked on this network before comes first, then
    /// untested techniques in library order, then those that failed here.
    /// </summary>
    public static IReadOnlyList<Technique> Order(IReadOnlyList<Technique> candidates, IReadOnlyDictionary<string, TechniqueVerdict>? verdicts, string? preferred, string? avoid = null, string? group = null)
    {
        double Score(Technique t) => verdicts is not null && verdicts.TryGetValue(t.Id, out var v) ? v.Ratio : 0.5;
        // A technique written for this group names it first in its list.
        int Rank(Technique t) => group is not null && t.First.ToList().IndexOf(group) is >= 0 and var i ? i : int.MaxValue;
        var ordered = candidates
            .Select((t, i) => (t, i))
            .OrderByDescending(x => x.t.Id == preferred && x.t.Id != avoid)
            .ThenByDescending(x => Score(x.t))
            .ThenByDescending(x => x.t.Id == TechniqueLibrary.AsIs)
            .ThenBy(x => Rank(x.t))
            // A voice alt that has to look at unknown packets also slows those of games down a little.
            .ThenBy(x => group == TuneGroups.Voice && x.t.Range is not null)
            .ThenBy(x => x.i)
            .Select(x => x.t)
            .ToList();
        if (avoid is not null && ordered.FirstOrDefault(t => t.Id == avoid) is { } last)
        {
            // The technique the user says stopped working goes to the end, not away: it may still be the best of a bad lot.
            ordered.Remove(last);
            ordered.Add(last);
        }
        return ordered;
    }

    public static Recipe With(Recipe recipe, string group, string techniqueId) => group switch
    {
        TuneGroups.Youtube => recipe with { Youtube = techniqueId },
        TuneGroups.Video => recipe with { Video = techniqueId },
        TuneGroups.Sites => recipe with { Sites = techniqueId },
        TuneGroups.Voice => recipe with { Voice = techniqueId },
        TuneGroups.Twitch => recipe with { Twitch = techniqueId },
        _ => throw new ArgumentOutOfRangeException(nameof(group))
    };

    public static string TechniqueOf(Recipe recipe, string group) => group switch
    {
        TuneGroups.Youtube => recipe.Youtube,
        TuneGroups.Video => recipe.Video,
        TuneGroups.Sites => recipe.Sites,
        TuneGroups.Voice => recipe.Voice,
        TuneGroups.Twitch => recipe.Twitch,
        _ => throw new ArgumentOutOfRangeException(nameof(group))
    };

    public static string GroupName(string group) => group switch
    {
        TuneGroups.Youtube => "YouTube",
        TuneGroups.Video => L.T("Видео YouTube", "YouTube video"),
        TuneGroups.Voice => L.T("Голос Discord", "Discord voice"),
        TuneGroups.Twitch => "Twitch",
        _ => L.T("Сайты и Discord", "Sites and Discord")
    };
}

public static class NetworkId
{
    /// <summary>A stable, non-identifying fingerprint of the current network (default gateways).</summary>
    public static string Current()
    {
        try
        {
            var gateways = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .SelectMany(n => n.GetIPProperties().GatewayAddresses.Select(g => $"{n.Id}|{g.Address}"))
                .Order(StringComparer.Ordinal)
                .ToArray();
            if (gateways.Length == 0) return "offline";
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join(';', gateways))))[..16];
        }
        catch (NetworkInformationException)
        {
            return "unknown";
        }
    }
}

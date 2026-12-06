using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Text;

namespace Rafferty2.Core;

public enum TuneMode { Quick, Full }

public enum TuneStepState { Testing, Passed, Partial, Failed }

/// <summary>How one technique did for one group in one round.</summary>
public sealed record GroupResult(string Group, string TechniqueId, TuneStepState State, int Passed, int Checks, double? LatencyMs, string? Problem);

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
    public bool AnyWorking => Best.Values.Any(b => b is { Passed: > 0 });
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
        log.Info($"Подбор ({(request.Mode == TuneMode.Quick ? "быстрый" : "полный")}): {string.Join(", ", groups.Select(g => $"{GroupName(g)} — {request.Candidates[g].Count} приёмов"))}.");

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

                var round = await RunRoundAsync(index, total, recipe, testing, request, token).ConfigureAwait(false);
                rounds.Add(round);
                progress.Report(round);
                foreach (var result in round.Groups)
                {
                    var group = result.Group;
                    results[group].Add(result);
                    var again = confirming.Contains(group);
                    log.Write(result.State == TuneStepState.Passed ? LogLevel.Success : LogLevel.Info,
                        $"  {GroupName(group)} · {library.ForGroup(group, result.TechniqueId).Name}{(again ? " (повтор)" : "")}: {result.Passed}/{result.Checks}{(result.Problem is null ? "" : $" — {result.Problem}")}");

                    if (request.Mode == TuneMode.Quick && result.State == TuneStepState.Passed)
                    {
                        if (again) locked[group] = result;
                        else confirming.Add(group);
                        continue;
                    }
                    confirming.Remove(group);
                    position[group]++;
                }
            }
        }
        catch (OperationCanceledException)
        {
            return Finish(request, results, rounds, cancelled: true);
        }
        return Finish(request, results, rounds, cancelled: false);
    }

    private async Task<TuneRound> RunRoundAsync(int index, int total, Recipe recipe, string[] testing, TuneRequest request, CancellationToken token)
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
        var state = passed == report.Hosts.Count ? TuneStepState.Passed : passed == 0 ? TuneStepState.Failed : TuneStepState.Partial;
        var problem = report.Hosts.FirstOrDefault(h => !h.Ok) is { } bad ? $"{bad.Host}: {bad.Problem}" : null;
        return new(group, techniqueId, state, passed, report.Hosts.Count, passed > 0 ? latency : null, problem);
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
                : passed == 0 ? TuneStepState.Failed : TuneStepState.Partial;
            return new GroupResult(g.First().Group, g.Key, state, passed, checks,
                latencies.Length > 0 ? latencies.Average() : null, g.LastOrDefault(r => r.Problem is not null)?.Problem);
        });

    /// <summary>Most sites opened wins; ties go to the lower latency.</summary>
    public static GroupResult? Pick(IEnumerable<GroupResult> results) => results
        .Where(r => r.Passed > 0)
        .OrderByDescending(r => (double)r.Passed / Math.Max(1, r.Checks))
        .ThenBy(r => r.LatencyMs ?? double.MaxValue)
        .FirstOrDefault();

    /// <summary>
    /// Candidate order for one group: what worked on this network before comes first, then
    /// untested techniques in library order, then those that failed here.
    /// </summary>
    public static IReadOnlyList<Technique> Order(IReadOnlyList<Technique> candidates, IReadOnlyDictionary<string, TechniqueVerdict>? verdicts, string? preferred, string? avoid = null)
    {
        double Score(Technique t) => verdicts is not null && verdicts.TryGetValue(t.Id, out var v) ? v.Ratio : 0.5;
        var ordered = candidates
            .Select((t, i) => (t, i))
            .OrderByDescending(x => x.t.Id == preferred && x.t.Id != avoid)
            .ThenByDescending(x => Score(x.t))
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
        TuneGroups.Sites => recipe with { Sites = techniqueId },
        TuneGroups.Voice => recipe with { Voice = techniqueId },
        _ => throw new ArgumentOutOfRangeException(nameof(group))
    };

    public static string TechniqueOf(Recipe recipe, string group) => group switch
    {
        TuneGroups.Youtube => recipe.Youtube,
        TuneGroups.Sites => recipe.Sites,
        TuneGroups.Voice => recipe.Voice,
        _ => throw new ArgumentOutOfRangeException(nameof(group))
    };

    public static string GroupName(string group) => group switch
    {
        TuneGroups.Youtube => "YouTube",
        TuneGroups.Voice => "Голос Discord",
        _ => "Сайты и Discord"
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

using System.Net.NetworkInformation;
using System.Text;

namespace Rafferty2.Core;

public sealed record CoreSnapshot(
    EngineStatus Engine,
    AppSettings Settings,
    string NetworkId,
    Recipe Recipe,
    bool Manual,
    string? Activity,
    bool Tuning,
    bool Checking,
    bool IsAdministrator,
    IReadOnlyList<TargetReport>? LastReports,
    DateTimeOffset? LastCheckedAt,
    DateTimeOffset? TunedAt);

public sealed record TechniqueInfo(string Id, string Name, string About, IReadOnlyList<string> Groups, IReadOnlyDictionary<string, TechniqueVerdict> Verdicts);

public sealed record TechniqueCatalog(
    IReadOnlyList<TechniqueInfo> Tls,
    IReadOnlyList<TechniqueInfo> Quic,
    IReadOnlyList<TechniqueInfo> Voice,
    IReadOnlyList<TechniqueInfo> GameUdp);

public sealed record Notice(string Kind, string Text);

/// <summary>Outcome of a "something does not work" action. <see cref="AskFeedback"/> asks the user to try again and report back.</summary>
public sealed record RepairResult(string Kind, string Message, bool AskFeedback = false);

public sealed record SelfTestResult(string Label, bool Ok, string? Error);

public static class Activities
{
    public const string Tuning = "tuning";
    public const string Repair = "repair";
    public const string SelfTest = "selftest";
}

/// <summary>
/// The application model: settings, engine lifecycle, tuning, repair and checks.
/// The UI talks only to this class.
/// </summary>
public sealed class RaffertyCore : IAsyncDisposable
{
    private static readonly TimeSpan WatchdogPeriod = TimeSpan.FromMinutes(10);

    private readonly AppPaths _paths;
    private readonly JsonStore<AppSettings> _settingsStore;
    private readonly JsonStore<AppState> _stateStore;
    private readonly RuntimeInstaller _installer;
    private readonly CommandBuilder _builder;
    private readonly Probe _probe = new();
    private readonly AutoTuner _tuner;
    private readonly SemaphoreSlim _operation = new(1, 1);
    private readonly Queue<DateTimeOffset> _crashes = new();
    private readonly Dictionary<string, int> _failStreak = new(StringComparer.Ordinal);
    private readonly Timer _watchdog;
    private AppSettings _settings = new();
    private AppState _state = new();
    private CancellationTokenSource? _activityCts;
    private string? _activity;
    private bool _checking;
    private IReadOnlyList<TargetReport>? _lastReports;
    private DateTimeOffset? _lastCheckedAt;
    private string _networkId = "unknown";
    private CancellationTokenSource? _networkDebounce;
    private bool _disposed;

    public RaffertyCore(AppPaths paths)
    {
        _paths = paths;
        Log = new AppLog(paths.Logs);
        _settingsStore = new JsonStore<AppSettings>(paths.SettingsFile, () => new AppSettings());
        _stateStore = new JsonStore<AppState>(paths.StateFile, () => new AppState());
        _installer = new RuntimeInstaller(paths);
        Library = TechniqueLibrary.LoadEmbedded();
        _builder = CommandBuilder.For(Library, paths);
        Engine = new Engine(paths, Log);
        _tuner = new AutoTuner(
            (recipe, token) => Engine.StartAsync(recipe, _builder.Build(recipe, _settings), token),
            (targets, token) => _probe.RunAsync(targets, null, token, ProbeOptions.Tuning),
            Library, Log);
        Checks = new SystemChecks(paths);
        Lists = new Lists(paths, Log);
        Engine.StatusChanged += _ => Publish();
        Engine.Crashed += OnCrashed;
        _watchdog = new Timer(_ => _ = WatchdogAsync(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    public AppLog Log { get; }
    public TechniqueLibrary Library { get; }
    public Engine Engine { get; }
    public SystemChecks Checks { get; }
    public Lists Lists { get; }
    public AppPaths Paths => _paths;
    public AppSettings Settings => _settings;

    public event Action<CoreSnapshot>? Changed;
    public event Action<TuneRound>? TuneProgress;
    public event Action<HostCheck>? CheckProgress;
    public event Action<Notice>? Noticed;

    public async Task InitializeAsync()
    {
        _settings = _settingsStore.Load().Normalize();
        if (_settings.ManualRecipe is not null) _settings = _settings with { ManualRecipe = Library.Repair(_settings.ManualRecipe) };
        _state = _stateStore.Load().Upgrade();
        _networkId = NetworkId.Current();
        await _installer.EnsureAsync(_settings).ConfigureAwait(false);
        NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
        _watchdog.Change(WatchdogPeriod, WatchdogPeriod);
        Log.Info($"Rafferty {typeof(RaffertyCore).Assembly.GetName().Version?.ToString(3)} готов. Приёмов: {Library.TlsTechniques.Count}.");
    }

    public CoreSnapshot Snapshot() => new(
        Engine.Status,
        _settings,
        _networkId,
        Recipe(),
        _settings.ManualRecipe is not null,
        _activity,
        _activity == Activities.Tuning,
        _checking,
        WindowsSystem.IsAdministrator(),
        _lastReports,
        _lastCheckedAt,
        Memory()?.TunedAt);

    /// <summary>The recipe in force: chosen by hand, learned on this network, or the default.</summary>
    public Recipe Recipe() => _settings.ManualRecipe ?? Library.Repair(Memory()?.Recipe);

    public TechniqueCatalog Techniques()
    {
        var memory = Memory();
        TechniqueInfo Info(Technique t, IReadOnlyList<string> groups) => new(t.Id, t.Name, t.About, groups,
            groups.Where(g => memory?.For(g)?.ContainsKey(t.Id) == true).ToDictionary(g => g, g => memory!.For(g)![t.Id]));
        return new(
            Library.TlsTechniques.Select(t => Info(t, TuneGroups.Tls.Where(t.OfferedTo).ToArray())).ToArray(),
            Library.QuicTechniques.Select(t => Info(t, [])).ToArray(),
            Library.VoiceTechniques.Select(t => Info(t, [TuneGroups.Voice])).ToArray(),
            Library.GameUdpTechniques.Select(t => Info(t, [])).ToArray());
    }

    public IReadOnlyList<string> Arguments(Recipe recipe) => _builder.Build(recipe, _settings);

    public string CommandLine() => CommandBuilder.Format(_paths.Engine, Arguments(Recipe()));

    /// <summary>Turns the bypass on. On a network it has not seen, it tunes first.</summary>
    public async Task ConnectAsync()
    {
        await _operation.WaitAsync().ConfigureAwait(false);
        try
        {
            _networkId = NetworkId.Current();
            if (_settings.ManualRecipe is null && Memory()?.Recipe is null && _settings.AutoTuneOnNewNetwork)
            {
                Notify("info", "Эта сеть ещё не проверялась — подбираю способ обхода.");
                await TuneCoreAsync(TuneMode.Quick, TuneGroups.All, null, null).ConfigureAwait(false);
                return;
            }
            await StartCoreAsync(Recipe()).ConfigureAwait(false);
        }
        finally
        {
            _operation.Release();
        }
        _ = CheckAfterStartAsync(autoRepair: _settings.ManualRecipe is null);
    }

    public async Task DisconnectAsync()
    {
        _activityCts?.Cancel();
        await Engine.StopAsync().ConfigureAwait(false);
    }

    public async Task<TuneResult> TuneAsync(TuneMode mode)
    {
        if (_activity is not null) throw new InvalidOperationException("Rafferty уже занят: дождитесь окончания.");
        await _operation.WaitAsync().ConfigureAwait(false);
        try
        {
            return await TuneCoreAsync(mode, TuneGroups.All, null, null).ConfigureAwait(false);
        }
        finally
        {
            _operation.Release();
        }
    }

    public void CancelActivity() => _activityCts?.Cancel();

    /// <summary>
    /// Searches techniques for the given groups and applies the result. Groups not being tuned keep
    /// their current technique. Assumes the operation gate is held.
    /// </summary>
    private async Task<TuneResult> TuneCoreAsync(TuneMode mode, IReadOnlyList<string> groups, string? avoidCurrent, IReadOnlyList<ProbeHost>? extraHosts)
    {
        if (!WindowsSystem.IsAdministrator()) throw new UnauthorizedAccessException("Нужны права администратора: перезапустите Rafferty.");
        using var cts = new CancellationTokenSource();
        _activityCts = cts;
        _activity = Activities.Tuning;
        Publish();
        try
        {
            await _installer.VerifyEngineAsync(cts.Token).ConfigureAwait(false);
            if (_settings.ManualRecipe is not null)
            {
                // Tuning hands control back to automatic choice.
                _settings = _settings with { ManualRecipe = null };
                await _settingsStore.SaveAsync(_settings).ConfigureAwait(false);
            }
            var memory = Memory();
            var current = Recipe();
            var candidates = groups.ToDictionary(g => g, g => AutoTuner.Order(
                Library.Candidates(g), memory?.For(g), AutoTuner.TechniqueOf(current, g),
                avoidCurrent is not null && groups.Count == 1 ? AutoTuner.TechniqueOf(current, g) : null));
            var request = new TuneRequest(current, candidates, mode, extraHosts);
            var result = await _tuner.RunAsync(request, new SyncProgress<TuneRound>(r => TuneProgress?.Invoke(r)), cts.Token).ConfigureAwait(false);
            await RememberTuneAsync(result).ConfigureAwait(false);

            if (result.Cancelled)
            {
                if (Engine.Status.State != EngineState.Off) await Engine.StopAsync().ConfigureAwait(false);
                return result;
            }
            if (result.AnyWorking)
            {
                await StartCoreAsync(result.Recipe).ConfigureAwait(false);
                var names = string.Join(", ", groups.Select(g => AutoTuner.GroupName(g)));
                Notify(result.FullyWorking ? "success" : "warning", result.FullyWorking
                    ? $"Готово: {names} — всё работает."
                    : $"Нашёл лучший вариант, но открывается не всё: {Describe(result)}. Попробуйте «Диагностику».");
            }
            else
            {
                await Engine.StopAsync().ConfigureAwait(false);
                Notify("error", "Ни один способ не помог. Откройте «Диагностику» — там видно, что мешает.");
            }
            return result;
        }
        finally
        {
            _activity = null;
            _activityCts = null;
            Publish();
        }
    }

    private static string Describe(TuneResult result) => string.Join(", ", result.Best.Select(b =>
        $"{AutoTuner.GroupName(b.Key)} — {(b.Value is null ? "не открывается" : $"{b.Value.Passed} из {b.Value.Checks}")}"));

    public async Task<IReadOnlyList<TargetReport>> RunChecksAsync(IReadOnlyList<string>? customHosts = null, CancellationToken token = default)
    {
        if (_checking) return _lastReports ?? [];
        _checking = true;
        Publish();
        try
        {
            var targets = ProbeTargets.All.ToList();
            var custom = (customHosts ?? []).Select(h => h.Trim()).Where(Core.Lists.IsDomain).Select(Core.Lists.NormalizeDomain)
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(10).Select(h => new ProbeHost(h, 64 * 1024)).ToArray();
            if (custom.Length > 0) targets.Add(new ProbeTarget("custom", "Свои сайты", custom, null));
            var reports = await _probe.RunAsync(targets, new SyncProgress<HostCheck>(h => CheckProgress?.Invoke(h)), token).ConfigureAwait(false);
            _lastReports = reports;
            _lastCheckedAt = DateTimeOffset.Now;
            return reports;
        }
        finally
        {
            _checking = false;
            Publish();
        }
    }

    public async Task SaveSettingsAsync(AppSettings settings)
    {
        var previous = _settings;
        _settings = settings.Normalize() with { ManualRecipe = settings.ManualRecipe is null ? null : Library.Repair(settings.ManualRecipe) };
        await _settingsStore.SaveAsync(_settings).ConfigureAwait(false);

        if (previous.StartWithWindows != _settings.StartWithWindows)
            await Autostart.SetAsync(_settings.StartWithWindows, Environment.ProcessPath!).ConfigureAwait(false);

        var engineChanged = previous.GameFilter != _settings.GameFilter || previous.GameTcpPorts != _settings.GameTcpPorts
            || previous.GameUdpPorts != _settings.GameUdpPorts || previous.IpSet != _settings.IpSet || previous.YoutubeWs != _settings.YoutubeWs
            || previous.ManualRecipe != _settings.ManualRecipe;
        if (previous.IpSet != _settings.IpSet) await _installer.ApplyAsync(_settings).ConfigureAwait(false);
        if (engineChanged) await RestartIfRunningAsync("Настройки применены.").ConfigureAwait(false);
        Publish();
    }

    /// <summary>Pins a recipe by hand (professional settings) or, with null, returns to automatic choice.</summary>
    public Task SetManualRecipeAsync(Recipe? recipe) => SaveSettingsAsync(_settings with { ManualRecipe = recipe });

    public async Task<ListInfo> SaveListAsync(string id, string content)
    {
        var info = await Lists.SaveAsync(id, content).ConfigureAwait(false);
        await RestartIfRunningAsync("Список сохранён.").ConfigureAwait(false);
        return info;
    }

    public async Task<bool> AddToListAsync(string id, string domain)
    {
        var added = await Lists.AddAsync(id, domain).ConfigureAwait(false);
        if (added) await RestartIfRunningAsync(null).ConfigureAwait(false);
        return added;
    }

    public async Task<bool> RemoveFromListAsync(string id, string domain)
    {
        var removed = await Lists.RemoveAsync(id, domain).ConfigureAwait(false);
        if (removed) await RestartIfRunningAsync(null).ConfigureAwait(false);
        return removed;
    }

    /// <summary>
    /// Handles one of the plain-language problems from the "something does not work" sheet.
    /// Issues: youtube, discord, voice, game, site (value = address), exclude (value = address), everything.
    /// </summary>
    public async Task<RepairResult> RepairAsync(string issue, string? value)
    {
        if (_activity is not null) throw new InvalidOperationException("Rafferty уже занят: дождитесь окончания.");
        if (!WindowsSystem.IsAdministrator()) return new("error", "Сначала перезапустите Rafferty с правами администратора — без них обход не работает.");
        await _operation.WaitAsync().ConfigureAwait(false);
        try
        {
            switch (issue)
            {
                case "youtube":
                case "discord":
                case "voice":
                {
                    var group = issue switch { "youtube" => TuneGroups.Youtube, "voice" => TuneGroups.Voice, _ => TuneGroups.Sites };
                    var result = await TuneCoreAsync(TuneMode.Quick, [group], avoidCurrent: "yes", null).ConfigureAwait(false);
                    return Explain(result, group);
                }
                case "game":
                {
                    if (_settings.GameFilter == GameFilterMode.Off)
                    {
                        _settings = _settings with { GameFilter = GameFilterMode.All };
                        await _settingsStore.SaveAsync(_settings).ConfigureAwait(false);
                        await ApplyRecipeAsync(Recipe()).ConfigureAwait(false);
                        return new("info", "Включил режим для игр. Перезапустите игру и проверьте.", AskFeedback: true);
                    }
                    var next = Next(Library.GameUdpTechniques, Recipe().GameUdp);
                    await ApplyRecipeAsync(Recipe() with { GameUdp = next.Id }).ConfigureAwait(false);
                    return new("info", "Включил другой способ для игр. Перезапустите игру и проверьте.", AskFeedback: true);
                }
                case "site":
                {
                    var domain = Core.Lists.NormalizeDomain(value ?? "");
                    if (!Core.Lists.IsDomain(domain)) return new("error", "Введите адрес сайта, например example.com.");
                    await Lists.AddAsync(Core.Lists.MySites, domain).ConfigureAwait(false);
                    await ApplyRecipeAsync(Recipe()).ConfigureAwait(false);
                    var host = new ProbeHost(domain, 64 * 1024);
                    var report = await _probe.RunAsync([new ProbeTarget("custom", domain, [host], null)]).ConfigureAwait(false);
                    if (report[0].Health == ServiceHealth.Working) return new("success", $"{domain} теперь открывается.");
                    var result = await TuneCoreAsync(TuneMode.Quick, [TuneGroups.Sites], null, [host]).ConfigureAwait(false);
                    return result.Best.GetValueOrDefault(TuneGroups.Sites)?.State == TuneStepState.Passed
                        ? new("success", $"Подобрал способ, с которым {domain} открывается.")
                        : new("warning", $"{domain} добавлен в «Мои сайты», но открыть его не удалось. Возможно, он не работает сам по себе или заблокирован по адресу, а не по имени.");
                }
                case "exclude":
                {
                    var domain = Core.Lists.NormalizeDomain(value ?? "");
                    if (!Core.Lists.IsDomain(domain)) return new("error", "Введите адрес сайта, например bank.ru.");
                    await Lists.AddAsync(Core.Lists.MyExclude, domain).ConfigureAwait(false);
                    await Lists.RemoveAsync(Core.Lists.MySites, domain).ConfigureAwait(false);
                    if (Engine.Status.State == EngineState.Running) await StartCoreAsync(Recipe()).ConfigureAwait(false);
                    return new("success", $"Rafferty больше не трогает {domain}. Обновите страницу.");
                }
                case "everything":
                {
                    var fixedCount = 0;
                    foreach (var check in await Checks.RunAsync().ConfigureAwait(false))
                    {
                        if (check.FixLabel is null || check.Severity is not (CheckSeverity.Problem or CheckSeverity.Warning) || check.Id == "admin") continue;
                        try { Log.Info(await Checks.FixAsync(check.Id).ConfigureAwait(false)); fixedCount++; }
                        catch (Exception ex) { Log.Warning($"{check.Title}: {ex.Message}"); }
                    }
                    var result = await TuneCoreAsync(TuneMode.Quick, TuneGroups.All, null, null).ConfigureAwait(false);
                    var prefix = fixedCount > 0 ? $"Исправлено проблем в системе: {fixedCount}. " : "";
                    return result.FullyWorking
                        ? new("success", prefix + "YouTube и Discord открываются.")
                        : result.AnyWorking
                            ? new("warning", prefix + $"Открывается не всё: {Describe(result)}. Сохраните отчёт и отправьте его разработчику.")
                            : new("error", prefix + "Ни один способ не помог. Сохраните отчёт и отправьте его разработчику.");
                }
                default:
                    throw new ArgumentException($"Неизвестная проблема: {issue}");
            }
        }
        finally
        {
            _operation.Release();
        }
    }

    private RepairResult Explain(TuneResult result, string group)
    {
        var best = result.Best.GetValueOrDefault(group);
        var name = AutoTuner.GroupName(group);
        if (result.Cancelled) return new("info", "Подбор остановлен.");
        if (group == TuneGroups.Voice)
            return best?.State switch
            {
                TuneStepState.Passed => new("success", $"Включил {Library.Voice(best.TechniqueId).Name}: голосовые серверы Discord отвечают. Перезайдите в голосовой канал."),
                TuneStepState.Partial => new("warning", $"Включил {Library.Voice(best.TechniqueId).Name}: отвечают не все голосовые серверы ({best.Passed} из {best.Checks}). Перезайдите в голосовой канал и проверьте."),
                _ => new("error", "Голосовые серверы Discord не отвечают ни с одним альтом. Возможно, провайдер закрыл их по адресу — тогда поможет только VPN.")
            };
        return best?.State switch
        {
            TuneStepState.Passed => new("success", $"Подобрал {Library.ForGroup(group, best.TechniqueId).Name}: {name} открывается. Обновите страницу."),
            TuneStepState.Partial => new("warning", $"{name} открывается частично ({best.Passed} из {best.Checks}). Это лучший вариант на вашей сети."),
            _ => new("error", $"{name} не удалось открыть ни одним способом. Откройте «Диагностику».")
        };
    }

    private static Technique Next(IReadOnlyList<Technique> list, string currentId)
    {
        var index = list.ToList().FindIndex(t => t.Id == currentId);
        return list[(index + 1) % list.Count];
    }

    /// <summary>
    /// The arrows on the home page: switches one group to the previous or next alt and checks the
    /// sites right away. Works in manual and automatic mode; the watchdog may still replace an alt
    /// that keeps failing in automatic mode.
    /// </summary>
    public async Task StepTechniqueAsync(string group, int delta)
    {
        if (_activity is not null) throw new InvalidOperationException("Rafferty уже занят: дождитесь окончания.");
        if (!TuneGroups.All.Contains(group)) throw new ArgumentException($"Неизвестная группа: {group}");
        bool running;
        await _operation.WaitAsync().ConfigureAwait(false);
        try
        {
            var list = Library.Candidates(group);
            var index = list.ToList().FindIndex(t => t.Id == AutoTuner.TechniqueOf(Recipe(), group));
            var next = list[((index + Math.Sign(delta)) % list.Count + list.Count) % list.Count];
            var recipe = AutoTuner.With(Recipe(), group, next.Id);
            running = Engine.Status.State == EngineState.Running;
            await RememberRecipeAsync(recipe).ConfigureAwait(false);
            Log.Info($"{AutoTuner.GroupName(group)}: включён {next.Name}.");
            if (running) await StartCoreAsync(recipe).ConfigureAwait(false);
        }
        finally
        {
            _operation.Release();
            Publish();
        }
        if (running) _ = CheckAfterStartAsync(autoRepair: false);
    }

    /// <summary>Starts every technique once to prove the engine accepts it. Professional settings use this after updates.</summary>
    public async Task<IReadOnlyList<SelfTestResult>> SelfTestAsync()
    {
        if (_activity is not null) throw new InvalidOperationException("Rafferty уже занят: дождитесь окончания.");
        if (!WindowsSystem.IsAdministrator()) throw new UnauthorizedAccessException("Нужны права администратора: перезапустите Rafferty.");
        await _operation.WaitAsync().ConfigureAwait(false);
        using var cts = new CancellationTokenSource();
        _activityCts = cts;
        _activity = Activities.SelfTest;
        Publish();
        var wasRunning = Engine.Status.State == EngineState.Running;
        var results = new List<SelfTestResult>();
        try
        {
            // Every profile on, so every kind of technique is parsed by the engine.
            var settings = _settings with { GameFilter = GameFilterMode.All, IpSet = IpSetMode.Loaded, YoutubeWs = YoutubeWsMode.On };
            var youtube = Library.Candidates(TuneGroups.Youtube);
            var sites = Library.Candidates(TuneGroups.Sites);
            var rounds = new[] { youtube.Count, sites.Count, Library.QuicTechniques.Count, Library.VoiceTechniques.Count, Library.GameUdpTechniques.Count }.Max();
            for (var i = 0; i < rounds; i++)
            {
                cts.Token.ThrowIfCancellationRequested();
                var recipe = new Recipe(youtube[i % youtube.Count].Id, sites[i % sites.Count].Id,
                    Library.QuicTechniques[i % Library.QuicTechniques.Count].Id, Library.VoiceTechniques[i % Library.VoiceTechniques.Count].Id,
                    Library.GameUdpTechniques[i % Library.GameUdpTechniques.Count].Id);
                var label = $"{Library.Tls(recipe.Youtube).Name} / {Library.Tls(recipe.Sites).Name} / {Library.Quic(recipe.Quic).Name} / {Library.Voice(recipe.Voice).Name} / {Library.GameUdp(recipe.GameUdp).Name}";
                try
                {
                    await Engine.StartAsync(recipe, _builder.Build(recipe, settings), cts.Token).ConfigureAwait(false);
                    results.Add(new(label, true, null));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    results.Add(new(label, false, ex.Message));
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            _activity = null;
            _activityCts = null;
            try
            {
                if (wasRunning) await StartCoreAsync(Recipe()).ConfigureAwait(false);
                else await Engine.StopAsync().ConfigureAwait(false);
            }
            catch (Exception ex) { Log.Warning($"После самопроверки: {ex.Message}"); }
            _operation.Release();
            Publish();
        }
        var failed = results.Count(r => !r.Ok);
        Notify(failed == 0 ? "success" : "error", failed == 0 ? $"Самопроверка: все {results.Count} наборов приёмов запускаются." : $"Самопроверка: не запустилось {failed} из {results.Count}. Подробности в журнале.");
        return results;
    }

    /// <summary>Writes a plain-text report to the desktop for sending to the developer.</summary>
    public async Task<string> SaveReportAsync()
    {
        var text = new StringBuilder();
        text.AppendLine($"Отчёт Rafferty {typeof(RaffertyCore).Assembly.GetName().Version?.ToString(3)} — {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}");
        text.AppendLine($"Windows: {Environment.OSVersion.VersionString}, права администратора: {(WindowsSystem.IsAdministrator() ? "да" : "нет")}");
        text.AppendLine($"Сеть: {_networkId}, движок: {Engine.Status.State}{(Engine.Status.Error is { } error ? $" ({error})" : "")}");
        var recipe = Recipe();
        text.AppendLine($"Способы ({(_settings.ManualRecipe is null ? "автоматически" : "вручную")}): YouTube — {Library.Tls(recipe.Youtube).Name}, сайты — {Library.Tls(recipe.Sites).Name}, QUIC — {Library.Quic(recipe.Quic).Name}, голос — {Library.Voice(recipe.Voice).Name}, игры — {Library.GameUdp(recipe.GameUdp).Name}");
        text.AppendLine($"Настройки: игры {_settings.GameFilter}, подсети {_settings.IpSet}, видео YouTube {_settings.YoutubeWs}, сторож {_settings.Watchdog}");
        text.AppendLine();
        text.AppendLine("Проверка сайтов:");
        foreach (var report in await RunChecksAsync().ConfigureAwait(false))
        {
            text.AppendLine($"  {report.Name}: {report.Health}");
            foreach (var host in report.Hosts)
                text.AppendLine($"    {host.Host}: {string.Join("; ", host.Checks.Select(c => $"{c.Protocol} {c.Outcome}{(c.LatencyMs is { } ms ? $" {ms:0} мс" : "")} {c.Detail}"))}");
        }
        text.AppendLine();
        text.AppendLine("Система:");
        foreach (var check in await Checks.RunAsync().ConfigureAwait(false))
            text.AppendLine($"  {check.Title}: {check.Severity} — {check.Detail}");
        var memory = Memory();
        if (memory is not null)
        {
            text.AppendLine();
            text.AppendLine($"Результаты подбора ({memory.TunedAt:yyyy-MM-dd HH:mm}):");
            foreach (var (group, verdicts) in memory.Verdicts)
                foreach (var (id, verdict) in verdicts.OrderByDescending(v => v.Value.Ratio))
                    text.AppendLine($"  {AutoTuner.GroupName(group)} · {Library.Candidates(group).FirstOrDefault(t => t.Id == id)?.Name ?? id}: {verdict.Passed}/{verdict.Total}{(verdict.Problem is null ? "" : $" — {verdict.Problem}")}");
        }
        text.AppendLine();
        text.AppendLine("Журнал:");
        foreach (var line in Log.Snapshot().TakeLast(400))
            text.AppendLine($"  {line.Time:HH:mm:ss} [{line.Level}] {line.Text}");

        var folder = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder)) folder = _paths.Root;
        var path = Path.Combine(folder, $"Rafferty-отчёт-{DateTime.Now:yyyyMMdd-HHmm}.txt");
        await File.WriteAllTextAsync(path, text.ToString(), Encoding.UTF8).ConfigureAwait(false);
        Log.Info($"Отчёт сохранён: {path}");
        return path;
    }

    /// <summary>Starts the engine with a recipe, remembering it for this network (or as the manual choice). Assumes the gate is held.</summary>
    private async Task ApplyRecipeAsync(Recipe recipe)
    {
        await RememberRecipeAsync(recipe).ConfigureAwait(false);
        await StartCoreAsync(recipe).ConfigureAwait(false);
    }

    private async Task RememberRecipeAsync(Recipe recipe)
    {
        if (_settings.ManualRecipe is not null)
        {
            _settings = _settings with { ManualRecipe = recipe };
            await _settingsStore.SaveAsync(_settings).ConfigureAwait(false);
        }
        else
        {
            _state.Networks[_networkId] = (Memory() ?? new NetworkMemory()) with { Recipe = recipe };
            await _stateStore.SaveAsync(_state).ConfigureAwait(false);
        }
    }

    private async Task StartCoreAsync(Recipe recipe)
    {
        await _installer.VerifyEngineAsync().ConfigureAwait(false);
        await Engine.StartAsync(recipe, Arguments(recipe)).ConfigureAwait(false);
        Log.Info(recipe.Describe(Library));
    }

    private async Task RestartIfRunningAsync(string? message)
    {
        if (Engine.Status.State != EngineState.Running || _activity is not null) return;
        await _operation.WaitAsync().ConfigureAwait(false);
        try
        {
            await StartCoreAsync(Recipe()).ConfigureAwait(false);
        }
        finally
        {
            _operation.Release();
        }
        if (message is not null) Notify("info", message);
    }

    private async Task RememberTuneAsync(TuneResult result)
    {
        var memory = Memory() ?? new NetworkMemory();
        foreach (var byGroup in result.Rounds.SelectMany(r => r.Groups).Where(g => g.State != TuneStepState.Testing).GroupBy(g => g.Group))
        {
            if (!memory.Verdicts.TryGetValue(byGroup.Key, out var verdicts))
                memory.Verdicts[byGroup.Key] = verdicts = new Dictionary<string, TechniqueVerdict>(StringComparer.Ordinal);
            foreach (var group in AutoTuner.Combine(byGroup))
                verdicts[group.TechniqueId] = new TechniqueVerdict(group.Passed, group.Checks, group.LatencyMs ?? 0, DateTimeOffset.Now, group.Problem);
        }
        _state.Networks[_networkId] = memory with
        {
            Recipe = result.AnyWorking && !result.Cancelled ? result.Recipe : memory.Recipe,
            TunedAt = result.Cancelled ? memory.TunedAt : DateTimeOffset.Now
        };
        await _stateStore.SaveAsync(_state).ConfigureAwait(false);
    }

    /// <summary>
    /// Checks the sites after the engine starts. If a remembered technique stopped working on this
    /// network (providers change their rules), the affected group is tuned again right away.
    /// </summary>
    private async Task CheckAfterStartAsync(bool autoRepair)
    {
        try
        {
            await Task.Delay(500).ConfigureAwait(false);
            var reports = await RunChecksAsync().ConfigureAwait(false);
            if (autoRepair) await RepairBrokenGroupsAsync(reports, threshold: 1).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Warning($"Проверка после запуска: {ex.Message}");
        }
    }

    private async Task WatchdogAsync()
    {
        if (_disposed || !_settings.Watchdog || _settings.ManualRecipe is not null || Engine.Status.State != EngineState.Running || _activity is not null || _checking) return;
        try
        {
            var reports = await _probe.RunAsync(ProbeTargets.All).ConfigureAwait(false);
            await RepairBrokenGroupsAsync(reports, threshold: 2).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Warning($"Фоновая проверка: {ex.Message}");
        }
    }

    private async Task RepairBrokenGroupsAsync(IReadOnlyList<TargetReport> reports, int threshold)
    {
        // Without internet nothing can be judged.
        if (reports.FirstOrDefault(r => r.Id == ProbeTargets.Internet.Id)?.Health is ServiceHealth.Blocked) return;
        var broken = new List<string>();
        foreach (var group in TuneGroups.All)
        {
            // Voice servers can be closed by address, which no alt fixes. Re-tune voice only on a
            // network where some alt has reached them before, so the engine is not restarted for nothing.
            if (group == TuneGroups.Voice && Memory()?.For(group)?.Values.Any(v => v.Passed > 0) != true) continue;
            var health = reports.FirstOrDefault(r => r.Id == ProbeTargets.ForGroup(group).Id)?.Health;
            _failStreak[group] = health is ServiceHealth.Blocked or ServiceHealth.Partial ? _failStreak.GetValueOrDefault(group) + 1 : 0;
            if (_failStreak[group] >= threshold) broken.Add(group);
        }
        if (broken.Count == 0 || _activity is not null || Engine.Status.State != EngineState.Running) return;
        if (!await _operation.WaitAsync(0).ConfigureAwait(false)) return;
        try
        {
            Notify("warning", $"{string.Join(" и ", broken.Select(AutoTuner.GroupName))} перестал открываться — подбираю новый способ.");
            foreach (var group in broken) _failStreak[group] = 0;
            await TuneCoreAsync(TuneMode.Quick, broken, avoidCurrent: broken.Count == 1 ? "yes" : null, null).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Warning($"Автопочинка: {ex.Message}");
        }
        finally
        {
            _operation.Release();
        }
    }

    private void OnNetworkAddressChanged(object? sender, EventArgs e)
    {
        _networkDebounce?.Cancel();
        var debounce = _networkDebounce = new CancellationTokenSource();
        _ = Task.Delay(TimeSpan.FromSeconds(5), debounce.Token).ContinueWith(async t =>
        {
            if (t.IsCanceled || _disposed) return;
            var id = NetworkId.Current();
            if (id == _networkId || id == "offline") return;
            _networkId = id;
            Log.Info("Сеть изменилась.");
            Publish();
            if (Engine.Status.State != EngineState.Running || _activity is not null || _settings.ManualRecipe is not null) return;
            try
            {
                if (Memory()?.Recipe is null && _settings.AutoTuneOnNewNetwork)
                {
                    if (!await _operation.WaitAsync(0).ConfigureAwait(false)) return;
                    try
                    {
                        Notify("info", "Новая сеть — подбираю способ обхода.");
                        await TuneCoreAsync(TuneMode.Quick, TuneGroups.All, null, null).ConfigureAwait(false);
                    }
                    finally { _operation.Release(); }
                }
                else
                {
                    await RestartIfRunningAsync("Сеть изменилась — включены способы, которые работали в ней раньше.").ConfigureAwait(false);
                }
            }
            catch (Exception ex) { Log.Warning($"Смена сети: {ex.Message}"); }
        }, TaskScheduler.Default);
    }

    private async void OnCrashed(EngineStatus status)
    {
        if (_activity is not null || !_settings.RestartOnCrash || status.Recipe is null) return;
        _crashes.Enqueue(DateTimeOffset.Now);
        while (_crashes.Count > 0 && _crashes.Peek() < DateTimeOffset.Now.AddMinutes(-2)) _crashes.Dequeue();
        if (_crashes.Count > 3)
        {
            Notify("error", "Движок падает слишком часто. Нажмите «Что-то не работает?» → «Исправить всё».");
            return;
        }
        try
        {
            await Task.Delay(1000).ConfigureAwait(false);
            await Engine.StartAsync(status.Recipe, Arguments(status.Recipe)).ConfigureAwait(false);
            Notify("warning", "Движок перезапущен после сбоя.");
        }
        catch (Exception ex)
        {
            Notify("error", $"Не удалось перезапустить движок: {ex.Message}");
        }
    }

    private NetworkMemory? Memory() => _state.Networks.GetValueOrDefault(_networkId);

    private void Notify(string kind, string text) => Noticed?.Invoke(new Notice(kind, text));

    private void Publish() => Changed?.Invoke(Snapshot());

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
        await _watchdog.DisposeAsync().ConfigureAwait(false);
        _activityCts?.Cancel();
        await Engine.DisposeAsync().ConfigureAwait(false);
    }
}

/// <summary>IProgress that reports synchronously on the caller's thread (no SynchronizationContext capture).</summary>
public sealed class SyncProgress<T>(Action<T> handler) : IProgress<T>
{
    public void Report(T value) => handler(value);
}

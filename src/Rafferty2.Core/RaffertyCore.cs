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
    IReadOnlyList<string> CheckingTargets,
    bool IsAdministrator,
    IReadOnlyList<TargetReport>? LastReports,
    DateTimeOffset? LastCheckedAt,
    DateTimeOffset? TunedAt,
    UpdateInfo Update,
    TelegramStatus Telegram);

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
    private static readonly TimeSpan RepairPause = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan UpdatePeriod = TimeSpan.FromHours(6);

    private readonly AppPaths _paths;
    private readonly JsonStore<AppSettings> _settingsStore;
    private readonly JsonStore<AppState> _stateStore;
    private readonly RuntimeInstaller _installer;
    private readonly CommandBuilder _builder;
    private readonly Probe _probe = new();
    private readonly AutoTuner _tuner;
    private readonly SemaphoreSlim _operation = new(1, 1);
    private readonly SemaphoreSlim _telegramGate = new(1, 1);
    private readonly Queue<DateTimeOffset> _crashes = new();
    private readonly Dictionary<string, int> _failStreak = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (int Times, DateTimeOffset NotBefore)> _repairs = new(StringComparer.Ordinal);
    private bool _foreignSeen;
    private readonly Timer _watchdog;
    private readonly Timer _updateTimer;
    private AppSettings _settings = new();
    private AppState _state = new();
    private CancellationTokenSource? _activityCts;
    private string? _activity;
    private readonly CheckQueue _checkQueue = new();
    private IReadOnlyList<TargetReport>? _lastReports;
    private DateTimeOffset? _lastCheckedAt;
    private string _networkId = "unknown";
    private bool _timestampsReady;
    private CancellationTokenSource? _networkDebounce;
    private bool _disposed;

    /// <summary>The user switched the bypass off; nothing may switch it back on by itself.</summary>
    private volatile bool _turnedOff;

    public RaffertyCore(AppPaths paths)
    {
        _paths = paths;
        Log = new AppLog(paths.Logs);
        _settingsStore = new JsonStore<AppSettings>(paths.SettingsFile, () => new AppSettings { Language = L.OfWindows() });
        _stateStore = new JsonStore<AppState>(paths.StateFile, () => new AppState());
        _installer = new RuntimeInstaller(paths);
        Library = TechniqueLibrary.LoadEmbedded();
        _builder = CommandBuilder.For(Library, paths);
        Engine = new Engine(paths, Log);
        _tuner = new AutoTuner(
            (recipe, token) => Engine.StartAsync(recipe, _builder.Build(recipe, _settings, tuning: true), token),
            (targets, token) => _probe.RunAsync(targets, null, token, ProbeOptions.Tuning),
            Library, Log);
        Checks = new SystemChecks(paths);
        Lists = new Lists(paths, Log);
        Engine.StatusChanged += _ => Publish();
        Engine.Crashed += OnCrashed;
        _watchdog = new Timer(_ => _ = WatchdogAsync(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        Updater = new Updater(paths, Environment.ProcessPath!, typeof(RaffertyCore).Assembly.GetName().Version!, Log);
        Updater.Changed += Publish;
        Telegram = new TelegramProxy(Log);
        Telegram.Changed += Publish;
        _updateTimer = new Timer(_ => _ = AutoUpdateAsync(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    public AppLog Log { get; }
    public TechniqueLibrary Library { get; }
    public Engine Engine { get; }
    public SystemChecks Checks { get; }
    public Lists Lists { get; }
    public Updater Updater { get; }
    public TelegramProxy Telegram { get; }
    public AppPaths Paths => _paths;
    public AppSettings Settings => _settings;

    public event Action<CoreSnapshot>? Changed;
    public event Action<TuneRound>? TuneProgress;
    public event Action<HostCheck>? CheckProgress;
    public event Action<Notice>? Noticed;

    public async Task InitializeAsync()
    {
        _settings = _settingsStore.Load().Normalize();
        L.Use(_settings.Language);
        if (_settings.ManualRecipe is not null) _settings = _settings with { ManualRecipe = Library.Repair(_settings.ManualRecipe) };
        _state = _stateStore.Load().Upgrade();
        _networkId = NetworkId.Current();
        await _installer.EnsureAsync(_settings).ConfigureAwait(false);
        if (_settings.SuggestedSites < Core.Lists.SuggestedVersion)
        {
            foreach (var site in Core.Lists.Suggested)
                if (!Lists.Contains(Core.Lists.MyExclude, site)) await Lists.AddAsync(Core.Lists.MySites, site).ConfigureAwait(false);
            _settings = _settings with { SuggestedSites = Core.Lists.SuggestedVersion };
            await _settingsStore.SaveAsync(_settings).ConfigureAwait(false);
        }
        // Telegram does not need the engine, so it works with the bypass off too.
        if (_settings.Telegram) await Telegram.StartAsync(_settings.TelegramPort, _settings.TelegramSecret).ConfigureAwait(false);
        NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
        _watchdog.Change(WatchdogPeriod, WatchdogPeriod);
#if !DEBUG
        _ = Updater.CleanUpAsync(_paths, Environment.ProcessPath!);
        _updateTimer.Change(TimeSpan.FromMinutes(1), UpdatePeriod);
#endif
        Log.Info(L.T($"Rafferty {typeof(RaffertyCore).Assembly.GetName().Version?.ToString(3)} готов. Приёмов: {Library.TlsTechniques.Count}.", $"Rafferty {typeof(RaffertyCore).Assembly.GetName().Version?.ToString(3)} is ready. Methods: {Library.TlsTechniques.Count}."));
    }

    public CoreSnapshot Snapshot() => new(
        Engine.Status,
        _settings,
        _networkId,
        Recipe(),
        _settings.ManualRecipe is not null,
        _activity,
        _activity == Activities.Tuning,
        _checkQueue.Running.Count > 0,
        _checkQueue.Running,
        WindowsSystem.IsAdministrator(),
        _lastReports,
        _lastCheckedAt,
        Memory()?.TunedAt,
        Updater.Info,
        Telegram.Status);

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
        _turnedOff = false;
        await _operation.WaitAsync().ConfigureAwait(false);
        try
        {
            _networkId = NetworkId.Current();
            if (_settings.ManualRecipe is null && Memory()?.Recipe is null && _settings.AutoTuneOnNewNetwork)
            {
                Notify("info", L.T("Эта сеть ещё не проверялась — подбираю способ обхода.", "This network is new to me, so I’m looking for a method that works."));
                await TuneCoreAsync(TuneMode.Quick, TuneGroups.All, [], null).ConfigureAwait(false);
                return;
            }
            await StartCoreAsync(Recipe()).ConfigureAwait(false);
            if (!_turnedOff && _settings.ManualRecipe is null && Memory() is { Recheck.Length: > 0 } memory)
            {
                Notify("info", L.T("После обновления один раз перепроверю YouTube. Это займёт около минуты.", "After the update I’ll check YouTube once more. It takes about a minute."));
                _state.Networks[_networkId] = memory with { Recheck = [] };
                await TuneCoreAsync(TuneMode.Quick, memory.Recheck, [], null).ConfigureAwait(false);
            }
        }
        finally
        {
            _operation.Release();
        }
        if (Engine.Status.State == EngineState.Running) _ = CheckAfterStartAsync(ProbeTargets.All, autoRepair: _settings.ManualRecipe is null);
    }

    public async Task DisconnectAsync()
    {
        _turnedOff = true;
        _activityCts?.Cancel();
        _checkQueue.Interrupt();
        await Engine.StopAsync().ConfigureAwait(false);
        // "Works" was true of the bypass. Telegram has a way of its own, and its result still stands.
        _lastReports = _lastReports?.Where(r => r.Id == ProbeTargets.Telegram.Id).ToArray() is { Length: > 0 } rest ? rest : null;
        Publish();
    }

    public async Task<TuneResult> TuneAsync(TuneMode mode)
    {
        if (_activity is not null) throw new InvalidOperationException(L.T("Rafferty уже занят: дождитесь окончания.", "Rafferty is busy. Wait until it finishes."));
        await _operation.WaitAsync().ConfigureAwait(false);
        try
        {
            return await TuneCoreAsync(mode, TuneGroups.All, [], null).ConfigureAwait(false);
        }
        finally
        {
            _operation.Release();
        }
    }

    public void CancelActivity() => _activityCts?.Cancel();

    /// <summary>
    /// Searches techniques for the given groups and applies the result. Groups not being tuned keep
    /// their current technique; for groups in <paramref name="avoidCurrent"/> the current technique is
    /// tried last. Assumes the operation gate is held.
    /// </summary>
    private async Task<TuneResult> TuneCoreAsync(TuneMode mode, IReadOnlyList<string> groups, IReadOnlyCollection<string> avoidCurrent, IReadOnlyList<ProbeHost>? extraHosts)
    {
        if (!WindowsSystem.IsAdministrator()) throw new UnauthorizedAccessException(L.T("Нужны права администратора: перезапустите Rafferty.", "Administrator rights needed: restart Rafferty."));
        // Nothing can be learned next to another bypass: every alt would fail.
        if (Core.Engine.FindForeignEngines(_paths.Engine) is { Count: > 0 } foreign) throw new InvalidOperationException(Core.Engine.ForeignMessage(foreign));
        var wasRunning = Engine.Status.State == EngineState.Running;
        _turnedOff = false;
        using var cts = new CancellationTokenSource();
        _activityCts = cts;
        _activity = Activities.Tuning;
        _checkQueue.Interrupt();
        Publish();
        try
        {
            await _installer.VerifyEngineAsync().ConfigureAwait(false);
            await EnsureTimestampsAsync().ConfigureAwait(false);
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
                avoidCurrent.Contains(g) ? AutoTuner.TechniqueOf(current, g) : null, g));
            var request = new TuneRequest(current, candidates, mode, extraHosts);
            var result = await _tuner.RunAsync(request, new SyncProgress<TuneRound>(r => TuneProgress?.Invoke(r)), cts.Token).ConfigureAwait(false);
            await RememberTuneAsync(result).ConfigureAwait(false);

            if (result.Cancelled)
            {
                // Stopping a search is not switching the bypass off: what worked before it works again.
                if (wasRunning && !_turnedOff && !_disposed)
                {
                    await StartCoreAsync(current).ConfigureAwait(false);
                    _ = CheckAfterStartAsync(groups.Select(ProbeTargets.ForGroup).ToArray(), autoRepair: false);
                }
                else if (Engine.Status.State != EngineState.Off) await Engine.StopAsync().ConfigureAwait(false);
                return result;
            }
            if (result.AnyWorking)
            {
                await StartCoreAsync(result.Recipe).ConfigureAwait(false);
                _ = CheckAfterStartAsync(groups.Count == TuneGroups.All.Count ? ProbeTargets.All : groups.Select(ProbeTargets.ForGroup).ToArray(), autoRepair: false);
                var names = string.Join(", ", groups.Select(g => AutoTuner.GroupName(g)));
                Notify(result.FullyWorking ? "success" : "warning", result.FullyWorking
                    ? L.T($"Готово: {names} — всё работает.", $"Done. Everything works: {names}.")
                    : L.T($"Нашёл лучший вариант, но открывается не всё: {Describe(result)}. Попробуйте «Диагностику».", $"This is the best option found, but not everything opens: {Describe(result)}. Try Diagnostics."));
            }
            else if (groups.Count < TuneGroups.All.Count)
            {
                // The other services were fine before and must stay that way.
                await StartCoreAsync(current).ConfigureAwait(false);
                _ = CheckAfterStartAsync(groups.Select(ProbeTargets.ForGroup).ToArray(), autoRepair: false);
                Notify("error", L.T($"{string.Join(", ", groups.Select(AutoTuner.GroupName))}: ни один альт не помог. Остальное работает как раньше.", $"{string.Join(", ", groups.Select(AutoTuner.GroupName))}: no alt helped. Everything else works as before."));
            }
            else
            {
                await Engine.StopAsync().ConfigureAwait(false);
                Notify("error", L.T("Ни один способ не помог. Откройте «Диагностику» — там видно, что мешает.", "No method helped. Open Diagnostics to see what is in the way."));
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
        $"{AutoTuner.GroupName(b.Key)} — {(b.Value is null ? L.T("не открывается", "won’t open") : b.Value.State == TuneStepState.Passed ? L.T("работает", "works") : b.Value.Mbps is { } mbps ? L.T($"медленно, {mbps:0.0} Мбит/с", $"slow, {mbps:0.0} Mbps") : L.T($"{b.Value.Passed} из {b.Value.Checks}", $"{b.Value.Passed} of {b.Value.Checks}"))}"));

    /// <summary>Checks every service, plus addresses typed by the user.</summary>
    /// <param name="playback">Also watch YouTube and its video servers for twenty seconds; used for the report.</param>
    public Task<IReadOnlyList<TargetReport>> RunChecksAsync(IReadOnlyList<string>? customHosts = null, CancellationToken token = default, bool playback = false)
    {
        if (_checkQueue.Running.Count > 0) return Task.FromResult(_lastReports ?? []);
        var targets = ProbeTargets.All.Select(t => t.Id is VideoProbe.TargetId or "youtube" ? t with { Playback = playback } : t).ToList();
        var custom = (customHosts ?? []).Select(h => h.Trim()).Where(Core.Lists.IsDomain).Select(Core.Lists.NormalizeDomain)
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(10).Select(h => new ProbeHost(h, 64 * 1024)).ToArray();
        if (custom.Length > 0) targets.Add(new ProbeTarget("custom", L.T("Свои сайты", "Your sites"), custom, null));
        return CheckTargetsAsync(targets, token);
    }

    /// <summary>Checks the given services and keeps the last known results of the others.</summary>
    private async Task<IReadOnlyList<TargetReport>> CheckTargetsAsync(IReadOnlyList<ProbeTarget> targets, CancellationToken token = default)
    {
        var run = _checkQueue.Begin(targets.Select(t => t.Id).ToArray());
        Publish();
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, run.Token);
            var progress = new SyncProgress<HostCheck>(h => { if (_checkQueue.IsCurrent(run)) CheckProgress?.Invoke(h); });
            var reports = await _probe.RunAsync(targets, progress, linked.Token).ConfigureAwait(false);
            if (!_checkQueue.IsCurrent(run)) return _lastReports ?? [];
            _lastReports = MergeReports(_lastReports, reports);
            _lastCheckedAt = DateTimeOffset.Now;
            return _lastReports;
        }
        catch (Exception) when (!_checkQueue.IsCurrent(run))
        {
            // The alt changed while this check was running: its results describe the old one.
            return _lastReports ?? [];
        }
        finally
        {
            if (_checkQueue.End(run)) Publish();
        }
    }

    internal static IReadOnlyList<TargetReport> MergeReports(IReadOnlyList<TargetReport>? known, IReadOnlyList<TargetReport> fresh)
    {
        var order = ProbeTargets.All.Select(t => t.Id).ToList();
        int Place(TargetReport r) => order.IndexOf(r.Id) is var i && i >= 0 ? i : order.Count;
        // Addresses typed by hand belong to the check they were typed for.
        return (known ?? []).Where(k => order.Contains(k.Id) && fresh.All(f => f.Id != k.Id)).Concat(fresh).OrderBy(Place).ToArray();
    }

    private const int TelegramFirstPort = 14430;

    /// <summary>
    /// Turns the Telegram proxy on and returns the link that tells Telegram Desktop to use it.
    /// Telegram shows its own question before it agrees.
    /// </summary>
    public async Task<string> ConnectTelegramAsync()
    {
        await _telegramGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!Telegram.Status.Listening)
            {
                var secret = _settings.TelegramSecret.Length == 32 ? _settings.TelegramSecret : TelegramProxy.NewSecret();
                int[] ports = [.. _settings.TelegramPort > 0 ? new[] { _settings.TelegramPort } : [], .. Enumerable.Range(TelegramFirstPort, 10)];
                var port = 0;
                foreach (var candidate in ports.Distinct())
                    if (await Telegram.StartAsync(candidate, secret).ConfigureAwait(false)) { port = candidate; break; }
                if (port == 0) throw new InvalidOperationException(L.T("Не удалось включить Telegram: все порты заняты. Перезагрузите компьютер и попробуйте снова.", "Couldn’t turn Telegram on: every port is in use. Restart the computer and try again."));
                _settings = _settings with { Telegram = true, TelegramPort = port, TelegramSecret = secret };
                await _settingsStore.SaveAsync(_settings).ConfigureAwait(false);
                Log.Info(L.T($"Telegram: прокси включён, порт {port}.", $"Telegram: the proxy is on, port {port}."));
                Publish();
            }
        }
        finally
        {
            _telegramGate.Release();
        }
        if (_checkQueue.Running.Count == 0) _ = CheckAfterStartAsync([ProbeTargets.Telegram], autoRepair: false);
        return TelegramProxy.Link(_settings.TelegramPort, _settings.TelegramSecret);
    }

    public async Task DisconnectTelegramAsync()
    {
        await _telegramGate.WaitAsync().ConfigureAwait(false);
        try
        {
            // The port and the key stay, so the proxy already saved in Telegram works again later.
            _settings = _settings with { Telegram = false };
            await _settingsStore.SaveAsync(_settings).ConfigureAwait(false);
            await Telegram.StopAsync().ConfigureAwait(false);
            Log.Info(L.T("Telegram: прокси выключен.", "Telegram: the proxy is off."));
            Publish();
        }
        finally
        {
            _telegramGate.Release();
        }
    }

    private async Task<RepairResult> RepairTelegramAsync()
    {
        TelegramRoutes.Shared.Forget();
        var report = (await _probe.RunAsync([ProbeTargets.Telegram]).ConfigureAwait(false))[0];
        _lastReports = MergeReports(_lastReports, [report]);
        Publish();
        if (report.Health == ServiceHealth.Blocked)
            return new("error", L.T("Провайдер закрыл все адреса Telegram, которые знает Rafferty. Альты тут не помогают. Попробуйте позже: блокировки часто идут волнами. Если не пройдёт, поможет только VPN.", "Your provider has blocked every Telegram address Rafferty knows. Alts can’t help here. Try again later: blocks often come in waves. If it doesn’t pass, only a VPN will help."));
        var closed = report.Hosts.Count(h => !h.Ok);
        var partly = closed > 0 ? L.T($" Но {closed} из {report.Hosts.Count} дата-центров не отвечают: часть фото и видео может не грузиться.", $" However, {closed} of {report.Hosts.Count} data centers are not responding, so some photos and videos may not load.") : "";
        if (!_settings.Telegram || !Telegram.Status.Listening)
            return new("info", L.T($"Серверы Telegram доступны через Rafferty.{partly} Нажмите «Подключить» у Telegram на главной.", $"Telegram’s servers can be reached through Rafferty.{partly} Press “Connect” next to Telegram on the Home page."));
        return Telegram.Status.Clients > 0
            ? new(closed > 0 ? "warning" : "success", L.T($"Telegram подключён через Rafferty.{partly}", $"Telegram is connected through Rafferty.{partly}"))
            : new("info", L.T($"Серверы Telegram доступны, но само приложение не подключено.{partly} Нажмите «Подключить» у Telegram на главной и согласитесь в Telegram.", $"Telegram’s servers can be reached, but the app itself is not connected.{partly} Press “Connect” next to Telegram on the Home page and agree in Telegram."));
    }

    public async Task SaveSettingsAsync(AppSettings settings)
    {
        var previous = _settings;
        // Telegram is switched only by its own buttons; a page that was open before must not undo that.
        settings = settings with { Language = L.Known(settings.Language) ?? previous.Language, Telegram = previous.Telegram, TelegramPort = previous.TelegramPort, TelegramSecret = previous.TelegramSecret };
        _settings = settings.Normalize() with { ManualRecipe = settings.ManualRecipe is null ? null : Library.Repair(settings.ManualRecipe) };
        await _settingsStore.SaveAsync(_settings).ConfigureAwait(false);
        // The page sends all settings at once, so it has to know these before the next switch is pressed.
        if (L.Code == _settings.Language) Publish();

        if (L.Code != _settings.Language)
        {
            L.Use(_settings.Language);
            Updater.ForgetMessage();
            // Results of the last check are worded in the old language.
            if (_lastReports is not null && _activity is null) _ = CheckAfterStartAsync(_lastReports.Select(r => ProbeTargets.All.FirstOrDefault(t => t.Id == r.Id)).OfType<ProbeTarget>().ToArray(), autoRepair: false);
            Publish();
        }

        if (previous.StartWithWindows != _settings.StartWithWindows)
        {
            try
            {
                await Autostart.SetAsync(_settings.StartWithWindows, Environment.ProcessPath!).ConfigureAwait(false);
            }
            catch (InvalidOperationException)
            {
                // The switch must not show what Windows has refused.
                _settings = _settings with { StartWithWindows = previous.StartWithWindows };
                await _settingsStore.SaveAsync(_settings).ConfigureAwait(false);
                Publish();
                throw;
            }
        }

        var engineChanged = previous.GameFilter != _settings.GameFilter || previous.GameTcpPorts != _settings.GameTcpPorts
            || previous.GameUdpPorts != _settings.GameUdpPorts || previous.IpSet != _settings.IpSet || previous.YoutubeWs != _settings.YoutubeWs
            || previous.ReviveVideo != _settings.ReviveVideo || previous.ManualRecipe != _settings.ManualRecipe;
        if (previous.IpSet != _settings.IpSet) await _installer.ApplyAsync(_settings).ConfigureAwait(false);
        if (engineChanged) await RestartIfRunningAsync(L.T("Настройки применены.", "Settings applied.")).ConfigureAwait(false);
        Publish();
    }

    /// <summary>Pins a recipe by hand (professional settings) or, with null, returns to automatic choice.</summary>
    public Task SetManualRecipeAsync(Recipe? recipe) => SaveSettingsAsync(_settings with { ManualRecipe = recipe });

    public async Task<ListInfo> SaveListAsync(string id, string content)
    {
        var info = await Lists.SaveAsync(id, content).ConfigureAwait(false);
        await RestartIfRunningAsync(L.T("Список сохранён.", "List saved.")).ConfigureAwait(false);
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
    /// Issues: youtube, discord, voice, twitch, telegram, game, site (value = address), exclude (value = address), everything.
    /// </summary>
    public async Task<RepairResult> RepairAsync(string issue, string? value)
    {
        if (_activity is not null) throw new InvalidOperationException(L.T("Rafferty уже занят: дождитесь окончания.", "Rafferty is busy. Wait until it finishes."));
        if (issue == "telegram") return await RepairTelegramAsync().ConfigureAwait(false);
        if (!WindowsSystem.IsAdministrator()) return new("error", L.T("Сначала перезапустите Rafferty с правами администратора — без них обход не работает.", "Restart Rafferty as administrator first: the bypass doesn’t work without those rights."));
        await _operation.WaitAsync().ConfigureAwait(false);
        try
        {
            switch (issue)
            {
                case "youtube":
                case "discord":
                case "voice":
                case "twitch":
                {
                    if (issue == "youtube")
                    {
                        // The site and the video are tuned apart; keep the alt of the half that is fine.
                        string[] both = [TuneGroups.Youtube, TuneGroups.Video];
                        var failing = both.Where(g => _lastReports?.FirstOrDefault(r => r.Id == ProbeTargets.ForGroup(g).Id)?.Health != ServiceHealth.Working).ToArray();
                        var explained = ExplainYoutube(await TuneCoreAsync(TuneMode.Quick, both, failing.Length > 0 ? failing : both, null).ConfigureAwait(false));
                        if (explained.Kind != "stalls") return explained;
                        await ApplyRecipeAsync(Recipe() with { YoutubeQuic = "quic-heavy" }).ConfigureAwait(false);
                        return new("info", L.T("Видео начинается, но дальше часть серверов YouTube перестаёт отвечать. Включил для видео ещё и QUIC — проверить его сам Rafferty не может. Полностью закройте браузер, откройте видео и посмотрите хотя бы минуту.", "Videos start, but then some YouTube servers stop replying. I’ve turned on QUIC for video as well, which Rafferty can’t test by itself. Close your browser completely, open a video and watch for at least a minute."), AskFeedback: true);
                    }
                    var group = issue switch { "voice" => TuneGroups.Voice, "twitch" => TuneGroups.Twitch, _ => TuneGroups.Sites };
                    return Explain(await TuneCoreAsync(TuneMode.Quick, [group], [group], null).ConfigureAwait(false), group);
                }
                case "game":
                {
                    if (_settings.GameFilter == GameFilterMode.Off)
                    {
                        _settings = _settings with { GameFilter = GameFilterMode.All };
                        await _settingsStore.SaveAsync(_settings).ConfigureAwait(false);
                        await ApplyRecipeAsync(Recipe()).ConfigureAwait(false);
                        return new("info", L.T("Включил режим для игр. Перезапустите игру и проверьте.", "Game mode is on. Restart the game and try again."), AskFeedback: true);
                    }
                    var next = Next(Library.GameUdpTechniques, Recipe().GameUdp);
                    await ApplyRecipeAsync(Recipe() with { GameUdp = next.Id }).ConfigureAwait(false);
                    return new("info", L.T("Включил другой способ для игр. Перезапустите игру и проверьте.", "I’ve switched to another method for games. Restart the game and try again."), AskFeedback: true);
                }
                case "site":
                {
                    var domain = Core.Lists.NormalizeDomain(value ?? "");
                    if (!Core.Lists.IsDomain(domain)) return new("error", L.T("Введите адрес сайта, например example.com.", "Enter a site address, for example example.com."));
                    await Lists.AddAsync(Core.Lists.MySites, domain).ConfigureAwait(false);
                    await ApplyRecipeAsync(Recipe()).ConfigureAwait(false);
                    var host = new ProbeHost(domain, 64 * 1024);
                    var report = await _probe.RunAsync([new ProbeTarget("custom", domain, [host], null)]).ConfigureAwait(false);
                    if (report[0].Health == ServiceHealth.Working) return new("success", L.T($"{domain} теперь открывается.", $"{domain} opens now."));
                    var result = await TuneCoreAsync(TuneMode.Quick, [TuneGroups.Sites], [], [host]).ConfigureAwait(false);
                    return result.Best.GetValueOrDefault(TuneGroups.Sites)?.State == TuneStepState.Passed
                        ? new("success", L.T($"Подобрал способ, с которым {domain} открывается.", $"Found a method that opens {domain}."))
                        : new("warning", L.T($"{domain} добавлен в «Мои сайты», но открыть его не удалось. Возможно, он не работает сам по себе или заблокирован по адресу, а не по имени.", $"{domain} is now in “My sites”, but it still won’t open. The site itself may be down, or it may be blocked by address rather than by name."));
                }
                case "exclude":
                {
                    var domain = Core.Lists.NormalizeDomain(value ?? "");
                    if (!Core.Lists.IsDomain(domain)) return new("error", L.T("Введите адрес сайта, например bank.ru.", "Enter a site address, for example mybank.com."));
                    await Lists.AddAsync(Core.Lists.MyExclude, domain).ConfigureAwait(false);
                    await Lists.RemoveAsync(Core.Lists.MySites, domain).ConfigureAwait(false);
                    if (Engine.Status.State == EngineState.Running) await StartCoreAsync(Recipe()).ConfigureAwait(false);
                    return new("success", L.T($"Rafferty больше не трогает {domain}. Обновите страницу.", $"Rafferty now leaves {domain} alone. Refresh the page."));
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
                    var result = await TuneCoreAsync(TuneMode.Quick, TuneGroups.All, [], null).ConfigureAwait(false);
                    var prefix = fixedCount > 0 ? L.T($"Исправлено проблем в системе: {fixedCount}. ", $"System problems fixed: {fixedCount}. ") : "";
                    return result.FullyWorking
                        ? new("success", prefix + L.T("YouTube, Discord и Twitch открываются.", "YouTube, Discord and Twitch open."))
                        : result.AnyWorking
                            ? new("warning", prefix + L.T($"Открывается не всё: {Describe(result)}. Сохраните отчёт и отправьте его разработчику.", $"Not everything opens: {Describe(result)}. Save a report and send it to the developer."))
                            : new("error", prefix + L.T("Ни один способ не помог. Сохраните отчёт и отправьте его разработчику.", "No method helped. Save a report and send it to the developer."));
                }
                default:
                    throw new ArgumentException(L.T($"Неизвестная проблема: {issue}", $"Unknown issue: {issue}"));
            }
        }
        finally
        {
            _operation.Release();
        }
    }

    private RepairResult ExplainYoutube(TuneResult result)
    {
        if (result.Cancelled) return new("info", L.T("Подбор остановлен.", "Search stopped."));
        var site = result.Best.GetValueOrDefault(TuneGroups.Youtube);
        var video = result.Best.GetValueOrDefault(TuneGroups.Video);
        if (site?.State == TuneStepState.Passed && video?.State == TuneStepState.Passed)
            return new("success", L.T($"YouTube открывается, видео загружается{(video.Mbps is { } fast ? $" со скоростью {fast:0} Мбит/с" : "")}. Перезапустите браузер: он может держать старые соединения.", $"YouTube opens and video loads{(video.Mbps is { } speed ? $" at {speed:0} Mbps" : "")}. Restart your browser: it may be holding on to old connections."));
        if (video is null)
            return new("error", L.T("Видео YouTube не загружается ни с одним альтом. Сохраните отчёт в «Диагностике» и отправьте его разработчику.", "YouTube video won’t load with any alt. Save a report in Diagnostics and send it to the developer."));
        // Every fast alt starts the video and then loses it: what is left is the other protocol, which can only be judged by eye.
        if (video.State != TuneStepState.Passed && video.Mbps >= VideoProbe.MinMbps && Recipe().YoutubeQuic == TechniqueLibrary.QuicOff)
            return new("stalls", L.T("Видео начинается, но дальше часть серверов перестаёт отвечать.", "Videos start, but then some servers stop replying."));
        if (video.State != TuneStepState.Passed && video.Mbps is < VideoProbe.MinMbps and var slow)
            return new("warning", L.T($"Видео загружается медленно: {slow:0.0} Мбит/с. Это самый быстрый из проверенных альтов — {Library.Tls(video.TechniqueId).Name}.", $"Video loads slowly: {slow:0.0} Mbps. {Library.Tls(video.TechniqueId).Name} is the fastest of the alts tested."));
        return new("warning", L.T($"YouTube открывается частично: {Describe(result)}. Это лучший вариант на вашей сети.", $"YouTube partly opens: {Describe(result)}. This is the best option on your network."));
    }

    private RepairResult Explain(TuneResult result, string group)
    {
        var best = result.Best.GetValueOrDefault(group);
        var name = AutoTuner.GroupName(group);
        if (result.Cancelled) return new("info", L.T("Подбор остановлен.", "Search stopped."));
        if (group == TuneGroups.Voice)
            return best?.State switch
            {
                TuneStepState.Passed => new("success", L.T($"Включил {Library.Voice(best.TechniqueId).Name}: голосовые серверы Discord отвечают. Перезайдите в голосовой канал.", $"{Library.Voice(best.TechniqueId).Name} is on and Discord’s voice servers reply. Rejoin the voice channel.")),
                TuneStepState.Partial => new("warning", L.T($"Включил {Library.Voice(best.TechniqueId).Name}: отвечают не все голосовые серверы ({best.Passed} из {best.Checks}). Перезайдите в голосовой канал и проверьте.", $"{Library.Voice(best.TechniqueId).Name} is on, but not every voice server replies ({best.Passed} of {best.Checks}). Rejoin the voice channel and check.")),
                _ => new("error", L.T("Голосовые серверы Discord не отвечают ни с одним альтом. Возможно, провайдер закрыл их по адресу — тогда поможет только VPN.", "Discord’s voice servers don’t reply with any alt. Your provider may have blocked them by address, and then only a VPN will help."))
            };
        if (group == TuneGroups.Twitch)
        {
            if (best?.State == TuneStepState.Passed)
                return new("success", best.TechniqueId == TechniqueLibrary.AsIs
                    ? L.T("Серверы Twitch отвечают и без обхода, поэтому Rafferty его не трогает. Обновите страницу стрима. Если не поможет, переключите альт у Twitch стрелкой.", "Twitch’s servers reply without a bypass, so Rafferty leaves it alone. Refresh the stream page. If that doesn’t help, switch the Twitch alt with the arrow.")
                    : L.T($"Включил {Library.Tls(best.TechniqueId).Name}: серверы стримов Twitch отвечают. Обновите страницу стрима.", $"{Library.Tls(best.TechniqueId).Name} is on and Twitch’s stream servers reply. Refresh the stream page."));
            if (result.Rounds.Count > 0 && result.Rounds[^1].Groups.All(g => g.Closed))
                return new("error", L.T("Провайдер закрыл часть серверов Twitch по адресу. Альты тут не помогают: поможет только VPN. Иногда такие сбои проходят сами за несколько часов.", "Your provider has blocked some Twitch servers by address. Alts can’t help here, only a VPN can. Sometimes this clears up by itself within a few hours."));
            return best is null
                ? new("error", L.T("Twitch не открывается ни с одним альтом. Сохраните отчёт в «Диагностике» и отправьте его разработчику.", "Twitch won’t open with any alt. Save a report in Diagnostics and send it to the developer."))
                : new("warning", L.T($"Включил {Library.Tls(best.TechniqueId).Name}: Twitch работает не полностью ({best.Passed} из {best.Checks}). Это лучший вариант на вашей сети.", $"{Library.Tls(best.TechniqueId).Name} is on, but Twitch only partly works ({best.Passed} of {best.Checks}). This is the best option on your network."));
        }
        return best?.State switch
        {
            TuneStepState.Passed => new("success", L.T($"Подобрал {Library.ForGroup(group, best.TechniqueId).Name}: {name} открывается. Обновите страницу.", $"Found {Library.ForGroup(group, best.TechniqueId).Name}, which works for {name}. Refresh the page.")),
            TuneStepState.Partial => new("warning", L.T($"{name} открывается частично ({best.Passed} из {best.Checks}). Это лучший вариант на вашей сети.", $"{name}: partly working ({best.Passed} of {best.Checks}). This is the best option on your network.")),
            _ => new("error", L.T($"{name} не удалось открыть ни одним способом. Откройте «Диагностику».", $"{name}: no method worked. Open Diagnostics."))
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
        if (_activity is not null) throw new InvalidOperationException(L.T("Rafferty уже занят: дождитесь окончания.", "Rafferty is busy. Wait until it finishes."));
        if (!TuneGroups.All.Contains(group)) throw new ArgumentException(L.T($"Неизвестная группа: {group}", $"Unknown group: {group}"));
        bool running;
        await _operation.WaitAsync().ConfigureAwait(false);
        try
        {
            var list = Library.Candidates(group);
            var index = list.ToList().FindIndex(t => t.Id == AutoTuner.TechniqueOf(Recipe(), group));
            var next = list[((index + Math.Sign(delta)) % list.Count + list.Count) % list.Count];
            var recipe = AutoTuner.With(Recipe(), group, next.Id);
            running = Engine.Status.State == EngineState.Running;
            if (running) _checkQueue.Interrupt();
            await RememberRecipeAsync(recipe).ConfigureAwait(false);
            Log.Info(L.T($"{AutoTuner.GroupName(group)}: включён {next.Name}.", $"{AutoTuner.GroupName(group)}: {next.Name} is on."));
            if (running) await StartCoreAsync(recipe).ConfigureAwait(false);
        }
        finally
        {
            _operation.Release();
            Publish();
        }
        // Only the service whose alt changed: the others keep their alt and their last result.
        if (running) _ = CheckAfterStartAsync([ProbeTargets.ForGroup(group)], autoRepair: false);
    }

    /// <summary>Starts every technique once to prove the engine accepts it. Professional settings use this after updates.</summary>
    public async Task<IReadOnlyList<SelfTestResult>> SelfTestAsync()
    {
        if (_activity is not null) throw new InvalidOperationException(L.T("Rafferty уже занят: дождитесь окончания.", "Rafferty is busy. Wait until it finishes."));
        if (!WindowsSystem.IsAdministrator()) throw new UnauthorizedAccessException(L.T("Нужны права администратора: перезапустите Rafferty.", "Administrator rights needed: restart Rafferty."));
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
            var video = Library.Candidates(TuneGroups.Video);
            var twitch = Library.Candidates(TuneGroups.Twitch);
            var rounds = new[] { youtube.Count, video.Count, twitch.Count, sites.Count, Library.QuicTechniques.Count, Library.VoiceTechniques.Count, Library.GameUdpTechniques.Count }.Max();
            for (var i = 0; i < rounds; i++)
            {
                cts.Token.ThrowIfCancellationRequested();
                var recipe = new Recipe(youtube[i % youtube.Count].Id, sites[i % sites.Count].Id,
                    Library.QuicTechniques[i % Library.QuicTechniques.Count].Id, Library.VoiceTechniques[i % Library.VoiceTechniques.Count].Id,
                    Library.GameUdpTechniques[i % Library.GameUdpTechniques.Count].Id,
                    video[i % video.Count].Id, Library.QuicTechniques[(i + 1) % Library.QuicTechniques.Count].Id,
                    twitch[i % twitch.Count].Id);
                var label = $"{Library.Tls(recipe.Youtube).Name} / {Library.Tls(recipe.Video).Name} / {Library.Tls(recipe.Twitch).Name} / {Library.Tls(recipe.Sites).Name} / {Library.Quic(recipe.Quic).Name} / {Library.Voice(recipe.Voice).Name} / {Library.GameUdp(recipe.GameUdp).Name}";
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
            catch (Exception ex) { Log.Warning(L.T($"После самопроверки: {ex.Message}", $"After the self-test: {ex.Message}")); }
            _operation.Release();
            Publish();
        }
        var failed = results.Count(r => !r.Ok);
        Notify(failed == 0 ? "success" : "error", failed == 0 ? L.T($"Самопроверка: все {results.Count} наборов приёмов запускаются.", $"Self-test: all {results.Count} sets of methods start.") : L.T($"Самопроверка: не запустилось {failed} из {results.Count}. Подробности в журнале.", $"Self-test: {failed} of {results.Count} did not start. See the log for details."));
        return results;
    }

    /// <summary>Writes a plain-text report to the desktop for sending to the developer.</summary>
    public async Task<string> SaveReportAsync()
    {
        var text = new StringBuilder();
        text.AppendLine(L.T($"Отчёт Rafferty {typeof(RaffertyCore).Assembly.GetName().Version?.ToString(3)} — {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}", $"Rafferty report {typeof(RaffertyCore).Assembly.GetName().Version?.ToString(3)} — {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}"));
        text.AppendLine(L.T($"Windows: {Environment.OSVersion.VersionString}, права администратора: {(WindowsSystem.IsAdministrator() ? "да" : "нет")}", $"Windows: {Environment.OSVersion.VersionString}, administrator rights: {(WindowsSystem.IsAdministrator() ? "yes" : "no")}"));
        text.AppendLine(L.T("Сеть", "Network") + $": {_networkId}, " + L.T("движок", "engine") + $": {Engine.Status.State}{(Engine.Status.Error is { } error ? $" ({error})" : "")}{(Engine.ProcessorTime is { } used && Engine.Status.Since is { } since ? L.T($", работает {(DateTimeOffset.Now - since).TotalMinutes:0} мин, занял процессор на {used.TotalSeconds:0.0} с", $", running for {(DateTimeOffset.Now - since).TotalMinutes:0} min, used {used.TotalSeconds:0.0} s of processor time") : "")}");
        var recipe = Recipe();
        text.AppendLine($"{L.T("Способы", "Methods")} ({(_settings.ManualRecipe is null ? L.T("автоматически", "automatic") : L.T("вручную", "by hand"))}): YouTube — {Library.Tls(recipe.Youtube).Name}, {L.T("видео", "video")} — {Library.Tls(recipe.Video).Name}, QUIC YouTube — {Library.Quic(recipe.YoutubeQuic).Name}, Twitch — {Library.Tls(recipe.Twitch).Name}, {L.T("сайты", "sites")} — {Library.Tls(recipe.Sites).Name}, QUIC — {Library.Quic(recipe.Quic).Name}, {L.T("голос", "voice")} — {Library.Voice(recipe.Voice).Name}, {L.T("игры", "games")} — {Library.GameUdp(recipe.GameUdp).Name}");
        text.AppendLine(L.T($"Настройки: игры {_settings.GameFilter}, подсети {_settings.IpSet}, окно TCP для видео {_settings.YoutubeWs}, оживление видео {_settings.ReviveVideo}, сторож {_settings.Watchdog}", $"Settings: games {_settings.GameFilter}, subnets {_settings.IpSet}, TCP window for video {_settings.YoutubeWs}, video revival {_settings.ReviveVideo}, watchdog {_settings.Watchdog}"));
        text.AppendLine(L.T($"Telegram: {(_settings.Telegram ? $"прокси {(Telegram.Status.Listening ? "включён" : "не запустился")}, {(Telegram.Status.Clients > 0 ? "приложение подключено" : "приложение не подключено")}" : "выключен")}", $"Telegram: {(_settings.Telegram ? $"proxy {(Telegram.Status.Listening ? "on" : "did not start")}, {(Telegram.Status.Clients > 0 ? "app connected" : "app not connected")}" : "off")}"));
        text.AppendLine();
        text.AppendLine(L.T("Проверка сайтов:", "Site check:"));
        foreach (var report in await RunChecksAsync(playback: true).ConfigureAwait(false))
        {
            text.AppendLine($"  {report.Name}: {report.Health}");
            foreach (var host in report.Hosts)
                text.AppendLine($"    {host.Host}: {string.Join("; ", host.Checks.Select(c => $"{c.Protocol} {c.Outcome}{(c.LatencyMs is { } ms ? L.T($" {ms:0} мс", $" {ms:0} ms") : "")} {c.Detail}"))}");
        }
        text.AppendLine();
        text.AppendLine(L.T("Система:", "System:"));
        foreach (var check in await Checks.RunAsync().ConfigureAwait(false))
            text.AppendLine($"  {check.Title}: {check.Severity} — {check.Detail}");
        var memory = Memory();
        if (memory is not null)
        {
            text.AppendLine();
            text.AppendLine(L.T($"Результаты подбора ({memory.TunedAt:yyyy-MM-dd HH:mm}):", $"Tuning results ({memory.TunedAt:yyyy-MM-dd HH:mm}):"));
            foreach (var (group, verdicts) in memory.Verdicts)
                foreach (var (id, verdict) in verdicts.OrderByDescending(v => v.Value.Ratio))
                    text.AppendLine($"  {AutoTuner.GroupName(group)} · {Library.Candidates(group).FirstOrDefault(t => t.Id == id)?.Name ?? id}: {verdict.Passed}/{verdict.Total}{(verdict.Mbps is { } mbps ? L.T($", {mbps:0.0} Мбит/с", $", {mbps:0.0} Mbps") : "")}{(verdict.Problem is null ? "" : $" — {verdict.Problem}")}");
        }
        text.AppendLine();
        text.AppendLine(L.T("Журнал:", "Log:"));
        foreach (var line in Log.Snapshot().Where(l => l.Level != LogLevel.Engine || !Engine.IsRoutine(l.Text)).TakeLast(400))
            text.AppendLine($"  {line.Time:HH:mm:ss} [{line.Level}] {line.Text}");

        var folder = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder)) folder = _paths.Root;
        var path = Path.Combine(folder, L.T($"Rafferty-отчёт-{DateTime.Now:yyyyMMdd-HHmm}.txt", $"Rafferty-report-{DateTime.Now:yyyyMMdd-HHmm}.txt"));
        await File.WriteAllTextAsync(path, text.ToString(), Encoding.UTF8).ConfigureAwait(false);
        Log.Info(L.T($"Отчёт сохранён: {path}", $"Report saved: {path}"));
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

    private async Task EnsureTimestampsAsync()
    {
        if (_timestampsReady) return;
        try
        {
            if (await SystemChecks.EnableTimestampsAsync().ConfigureAwait(false))
                Log.Info(L.T("Включены метки времени TCP в Windows: без них часть альтов не работает.", "TCP timestamps are now on in Windows: some alts don’t work without them."));
            _timestampsReady = true;
        }
        catch (Exception ex)
        {
            Log.Warning(L.T($"Метки времени TCP: {ex.Message}", $"TCP timestamps: {ex.Message}"));
        }
    }

    private async Task StartCoreAsync(Recipe recipe)
    {
        await _installer.VerifyEngineAsync().ConfigureAwait(false);
        await EnsureTimestampsAsync().ConfigureAwait(false);
        await Engine.StartAsync(recipe, Arguments(recipe)).ConfigureAwait(false);
        Log.Info(recipe.Describe(Library));
    }

    private async Task RestartIfRunningAsync(string? message)
    {
        if (Engine.Status.State != EngineState.Running || _activity is not null) return;
        await _operation.WaitAsync().ConfigureAwait(false);
        try
        {
            // It may have been switched off while this waited.
            if (_turnedOff || Engine.Status.State != EngineState.Running) return;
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
        foreach (var byGroup in result.Rounds.SelectMany(r => r.Groups).Where(g => g.State != TuneStepState.Testing && g.Checks > 0).GroupBy(g => g.Group))
        {
            if (!memory.Verdicts.TryGetValue(byGroup.Key, out var verdicts))
                memory.Verdicts[byGroup.Key] = verdicts = new Dictionary<string, TechniqueVerdict>(StringComparer.Ordinal);
            foreach (var group in AutoTuner.Combine(byGroup))
                verdicts[group.TechniqueId] = new TechniqueVerdict(group.Passed, group.Checks, group.LatencyMs ?? 0, DateTimeOffset.Now, group.Problem, group.Mbps);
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
    private async Task CheckAfterStartAsync(IReadOnlyList<ProbeTarget> targets, bool autoRepair)
    {
        try
        {
            var ticket = _checkQueue.Schedule(targets.Select(t => t.Id));
            await Task.Delay(500).ConfigureAwait(false);
            // A newer switch took over; it also checks whatever was waiting here.
            if (_checkQueue.Take(ticket) is not { } ids) return;
            var reports = await CheckTargetsAsync(ProbeTargets.All.Where(t => ids.Contains(t.Id)).ToArray()).ConfigureAwait(false);
            if (autoRepair) await RepairBrokenGroupsAsync(reports, threshold: 1).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Warning(L.T($"Проверка после запуска: {ex.Message}", $"Check after start: {ex.Message}"));
        }
    }

    private async Task AutoUpdateAsync()
    {
        if (_disposed || !_settings.AutoUpdate || Updater.Info.State is UpdateState.Ready) return;
        await Updater.CheckAsync().ConfigureAwait(false);
        if (Updater.Info is { State: UpdateState.Ready, Version: { } version })
            Notify("info", L.T($"Версия {version} скачана. Она включится при следующем запуске Rafferty.", $"Version {version} is downloaded. It takes over the next time you start Rafferty."));
    }

    private async Task WatchdogAsync()
    {
        if (_disposed || !_settings.Watchdog || _settings.ManualRecipe is not null || Engine.Status.State != EngineState.Running || _activity is not null || _checkQueue.Running.Count > 0) return;
        // A check opens dozens of connections and a repair restarts the engine: not in the middle of a game.
        if (WindowsSystem.IsFullScreenBusy()) return;
        try
        {
            if (Core.Engine.FindForeignEngines(_paths.Engine) is { Count: > 0 } foreign)
            {
                if (!_foreignSeen) Notify("warning", Core.Engine.ForeignMessage(foreign));
                _foreignSeen = true;
                return;
            }
            _foreignSeen = false;
            var reports = await _probe.RunAsync(ProbeTargets.Tunable, options: ProbeOptions.Background).ConfigureAwait(false);
            await RepairBrokenGroupsAsync(reports, threshold: 2).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Warning(L.T($"Фоновая проверка: {ex.Message}", $"Background check: {ex.Message}"));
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
            // The same goes for Twitch once a search there has come back empty.
            if (group == TuneGroups.Twitch && Memory()?.For(group) is { Count: > 0 } known && known.Values.All(v => v.Passed < v.Total)) continue;
            if (group == TuneGroups.Voice && Memory()?.For(group)?.Values.Any(v => v.Passed > 0) != true) continue;
            var report = reports.FirstOrDefault(r => r.Id == ProbeTargets.ForGroup(group).Id);
            // Slow video is a fault only where this alt used to be fast; on a slow line tuning would never end.
            var onlySlow = report is not null && report.Hosts.All(h => h.Reached)
                && Memory()?.For(group)?.GetValueOrDefault(AutoTuner.TechniqueOf(Recipe(), group)) is { Ratio: < 1 };
            _failStreak[group] = report?.Health is ServiceHealth.Blocked or ServiceHealth.Partial && !onlySlow ? _failStreak.GetValueOrDefault(group) + 1 : 0;
            var now = DateTimeOffset.Now;
            var repaired = _repairs.GetValueOrDefault(group);
            if (_failStreak[group] == 0 && now >= repaired.NotBefore) _repairs.Remove(group);
            if (_failStreak[group] >= threshold && now >= repaired.NotBefore) broken.Add(group);
        }
        if (broken.Count == 0 || _activity is not null || Engine.Status.State != EngineState.Running) return;
        if (!await _operation.WaitAsync(0).ConfigureAwait(false)) return;
        try
        {
            Notify("warning", L.T($"{string.Join(" и ", broken.Select(AutoTuner.GroupName))} перестал открываться — подбираю новый способ.", $"No longer opening: {string.Join(" and ", broken.Select(AutoTuner.GroupName))}. Looking for a new method."));
            foreach (var group in broken)
            {
                _failStreak[group] = 0;
                // When a search did not help for long, the next one waits: half an hour, an hour, up to four.
                var times = _repairs.GetValueOrDefault(group).Times;
                _repairs[group] = (times + 1, DateTimeOffset.Now + RepairPause * Math.Min(8, 1 << Math.Min(times, 3)));
            }
            await TuneCoreAsync(TuneMode.Quick, broken, broken, null).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Warning(L.T($"Автопочинка: {ex.Message}", $"Automatic repair: {ex.Message}"));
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
            VideoProbe.Forget();
            TelegramRoutes.Shared.Forget();
            Log.Info(L.T("Сеть изменилась.", "The network has changed."));
            Publish();
            if (Engine.Status.State != EngineState.Running || _activity is not null || _settings.ManualRecipe is not null) return;
            try
            {
                if (Memory()?.Recipe is null && _settings.AutoTuneOnNewNetwork)
                {
                    if (!await _operation.WaitAsync(0).ConfigureAwait(false)) return;
                    try
                    {
                        Notify("info", L.T("Новая сеть — подбираю способ обхода.", "New network: looking for a method that works."));
                        await TuneCoreAsync(TuneMode.Quick, TuneGroups.All, [], null).ConfigureAwait(false);
                    }
                    finally { _operation.Release(); }
                }
                else
                {
                    await RestartIfRunningAsync(L.T("Сеть изменилась — включены способы, которые работали в ней раньше.", "The network has changed. The methods that worked here before are on.")).ConfigureAwait(false);
                }
            }
            catch (Exception ex) { Log.Warning(L.T($"Смена сети: {ex.Message}", $"Network change: {ex.Message}")); }
        }, TaskScheduler.Default);
    }

    private async void OnCrashed(EngineStatus status)
    {
        if (_activity is not null || !_settings.RestartOnCrash || status.Recipe is null) return;
        _crashes.Enqueue(DateTimeOffset.Now);
        while (_crashes.Count > 0 && _crashes.Peek() < DateTimeOffset.Now.AddMinutes(-2)) _crashes.Dequeue();
        if (_crashes.Count > 3)
        {
            Notify("error", L.T("Движок падает слишком часто. Нажмите «Что-то не работает?» → «Исправить всё».", "The engine keeps crashing. Press “Something not working?”, then “Nothing works: fix everything”."));
            return;
        }
        try
        {
            await Task.Delay(1000).ConfigureAwait(false);
            // In that second the user may have switched it off, or started something else.
            if (_disposed || _turnedOff || _activity is not null || Engine.Status.State != EngineState.Failed) return;
            await Engine.StartAsync(status.Recipe, Arguments(status.Recipe)).ConfigureAwait(false);
            Notify("warning", L.T("Движок перезапущен после сбоя.", "The engine was restarted after a crash."));
        }
        catch (Exception ex)
        {
            Notify("error", L.T($"Не удалось перезапустить движок: {ex.Message}", $"Couldn’t restart the engine: {ex.Message}"));
        }
    }

    private NetworkMemory? Memory() => _state.Networks.GetValueOrDefault(_networkId);

    public void Notify(string kind, string text) => Noticed?.Invoke(new Notice(kind, text));

    private void Publish() => Changed?.Invoke(Snapshot());

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
        await _watchdog.DisposeAsync().ConfigureAwait(false);
        await _updateTimer.DisposeAsync().ConfigureAwait(false);
        await Telegram.DisposeAsync().ConfigureAwait(false);
        _activityCts?.Cancel();
        await Engine.DisposeAsync().ConfigureAwait(false);
    }
}

/// <summary>IProgress that reports synchronously on the caller's thread (no SynchronizationContext capture).</summary>
public sealed class SyncProgress<T>(Action<T> handler) : IProgress<T>
{
    public void Report(T value) => handler(value);
}

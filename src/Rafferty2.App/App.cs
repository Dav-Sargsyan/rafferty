using System.ComponentModel;
using System.Diagnostics;
using Microsoft.Web.WebView2.Core;
using Rafferty2.Core;
using static Rafferty2.App.Native;

namespace Rafferty2.App;

/// <summary>Application lifetime: core, window, tray icon and exit.</summary>
internal sealed class App(AppPaths paths, bool autostart, bool connect)
{
    private readonly HostWindow _window = new();
    private RaffertyCore? _core;
    private TrayIcon? _tray;
    private bool _exiting;
    private bool _trayHintShown;

    public nint WindowHandle => _window.Handle;
    public AppLog? Log => _core?.Log;

    public async Task StartAsync()
    {
        try
        {
            _core = new RaffertyCore(paths);
            await _core.InitializeAsync();
        }
        catch (Exception ex)
        {
            MessageBox(L.T($"Rafferty не смог подготовить свои файлы:\n\n{ex.Message}", $"Rafferty couldn’t prepare its files:\n\n{ex.Message}"), MB_ICONERROR);
            _window.Destroy();
            return;
        }

        _ = new Bridge(_core, _window, this);
        _window.CloseRequested += RequestClose;
        _window.SessionEnding += EndSession;

        _tray = new TrayIcon(_window.Handle) { MenuFactory = TrayMenu };
        _tray.Clicked += _window.Show;
        _tray.BalloonClicked += _window.Show;
        _window.ExtraMessageHandler = _tray.HandleMessage;
        _core.Changed += snapshot => UiThread.Current.Run(() => UpdateTray(snapshot));
        _core.Noticed += notice =>
        {
            if (_core.Settings.Notifications) UiThread.Current.Run(() => { if (!_window.IsVisible) _tray?.Balloon(notice.Kind, notice.Text); });
        };
        UpdateTray(_core.Snapshot());

        // Autostart at logon goes straight to the tray.
        if (_core.Settings.StartMinimized || autostart) _window.Hide();
        else _window.Show();

        try
        {
            await _window.InitializeWebAsync();
        }
        catch (WebView2RuntimeNotFoundException)
        {
            _window.Hide();
            MessageBox(L.T("Для окна Rafferty нужен компонент Microsoft Edge WebView2. Обычно он уже есть в Windows 10 и 11, но здесь его нет.\n\n" +
                "Обход всё равно работает: управлять им можно из значка Rafferty рядом с часами. Чтобы вернуть окно, установите WebView2 Runtime с сайта Microsoft.",
                "Rafferty’s window needs Microsoft Edge WebView2. Windows 10 and 11 usually have it, but this computer doesn’t.\n\n" +
                "The bypass still works: control it from the Rafferty icon next to the clock. To get the window back, install WebView2 Runtime from Microsoft’s website."),
                MB_ICONWARNING);
        }

        if ((_core.Settings.ConnectOnLaunch || connect) && _core.Snapshot().IsAdministrator)
        {
            try { await _core.ConnectAsync(); }
            catch (Exception ex)
            {
                _core.Log.Error(L.T($"Автовключение: {ex.Message}", $"Turning on at launch: {ex.Message}"));
                _core.Notify("error", ex.Message);
            }
        }
    }

    public void ShowWindow() => _window.Show();

    /// <summary>The window's close button: hide to the tray or exit, as the user chose.</summary>
    public void RequestClose()
    {
        if (_core?.Settings.CloseToTray == true)
        {
            _window.Hide();
            if (!_trayHintShown && _core.Engine.Status.State == EngineState.Running)
            {
                _trayHintShown = true;
                _tray?.Balloon("info", L.T("Rafferty продолжает работать в трее. Обход включён.", "Rafferty keeps running in the tray. The bypass is on."));
            }
        }
        else
        {
            _ = ExitAsync();
        }
    }

    /// <summary>Starts an elevated copy and exits once Windows has accepted the request.</summary>
    public void RelaunchElevated()
    {
        try
        {
            Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--relaunch") { UseShellExecute = true, Verb = "runas" });
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            throw new InvalidOperationException(L.T("Запуск отменён. Без прав администратора обход не заработает.", "Start cancelled. The bypass can’t work without administrator rights."));
        }
        UiThread.Current.Run(() => _ = ExitAsync());
    }

    /// <summary>Hands over to the downloaded version, which installs itself once this process has exited.</summary>
    public void RestartForUpdate()
    {
        var target = Environment.ProcessPath!;
        if (Updater.TakePending(paths, target, typeof(App).Assembly.GetName().Version!) is not { } file)
            throw new InvalidOperationException(L.T("Скачанное обновление не найдено. Проверьте обновления ещё раз.", "The downloaded update is missing. Check for updates again."));
        Updater.Launch(file, target, _core?.Engine.Status.State == EngineState.Running ? [Updater.ConnectArgument] : []);
        UiThread.Current.Run(() => _ = ExitAsync());
    }

    public async Task ExitAsync()
    {
        if (_exiting) return;
        _exiting = true;
        _window.Hide();
        _tray?.Dispose();
        if (_core is not null)
        {
            try { await _core.DisposeAsync(); }
            catch (Exception ex) { Program.Report(ex); }
        }
        _window.Destroy();
    }

    private void EndSession()
    {
        // Windows is shutting down: stop the engine within the few seconds it allows.
        _exiting = true;
        _tray?.Dispose();
        if (_core is { } core) Task.Run(() => core.DisposeAsync().AsTask()).Wait(TimeSpan.FromSeconds(3));
    }

    private IReadOnlyList<TrayMenuItem> TrayMenu()
    {
        var snapshot = _core!.Snapshot();
        var on = snapshot.Engine.State is EngineState.Running or EngineState.Starting;
        var busy = snapshot.Activity is not null;
        return
        [
            new(L.T("Открыть Rafferty", "Open Rafferty"), _window.Show, Default: true),
            TrayMenuItem.Separator,
            new(on ? L.T("Выключить обход", "Turn the bypass off") : L.T("Включить обход", "Turn the bypass on"), () => Run(on ? _core.DisconnectAsync : _core.ConnectAsync), !busy || on),
            new(L.T("Починить всё", "Fix everything"), () => Run(async () => { var r = await _core.RepairAsync("everything", null); _tray?.Balloon(r.Kind, r.Message); }), !busy && snapshot.IsAdministrator),
            TrayMenuItem.Separator,
            new(L.T("Выход", "Quit"), () => _ = ExitAsync()),
        ];
    }

    private void UpdateTray(CoreSnapshot snapshot)
    {
        if (_tray is null || _exiting) return;
        var state = snapshot.Activity is not null || snapshot.Engine.State is EngineState.Starting or EngineState.Stopping ? TrayState.Busy
            : snapshot.Engine.State == EngineState.Running ? TrayState.On
            : snapshot.Engine.State == EngineState.Failed ? TrayState.Trouble
            : TrayState.Off;
        var tip = state switch
        {
            TrayState.Busy when snapshot.Activity == Activities.Tuning => L.T("Rafferty — подбираю настройки", "Rafferty: finding what works"),
            TrayState.Busy when snapshot.Activity == Activities.Repair => L.T("Rafferty — чиню", "Rafferty: fixing"),
            TrayState.Busy => L.T("Rafferty — подождите", "Rafferty: please wait"),
            TrayState.On => L.T("Rafferty — обход включён", "Rafferty: the bypass is on"),
            TrayState.Trouble => L.T("Rafferty — ошибка, откройте окно", "Rafferty: something went wrong, open the window"),
            _ => L.T("Rafferty — обход выключен", "Rafferty: the bypass is off"),
        };
        _tray.Update(state, tip);
    }

    private async void Run(Func<Task> action)
    {
        try { await action(); }
        catch (Exception ex) { _tray?.Balloon("error", ex.Message); }
    }

    private void MessageBox(string text, uint icon) =>
        Native.MessageBox(_window.Handle, text, "Rafferty", MB_OK | icon | MB_SETFOREGROUND);
}

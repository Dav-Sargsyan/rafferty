using Rafferty2.Core;

namespace Rafferty2.App;

public static class Program
{
#if DEVBUILD
    // A development build can run next to an installed copy.
    private const string MutexName = @"Global\Rafferty2.Dev.SingleInstance";
    private const string ShowEventName = @"Global\Rafferty2.Dev.Show";
#else
    private const string MutexName = @"Global\Rafferty2.SingleInstance";
    private const string ShowEventName = @"Global\Rafferty2.Show";
#endif
    private static App? _app;

    [STAThread]
    public static int Main(string[] args)
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Report(e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) => { Report(e.Exception); e.SetObserved(); };

        using var mutex = new Mutex(false, MutexName);
        bool owned;
        // A copy relaunched with administrator rights waits for the old one to finish exiting.
        try { owned = mutex.WaitOne(args.Contains("--relaunch") ? TimeSpan.FromSeconds(20) : TimeSpan.Zero); }
        catch (AbandonedMutexException) { owned = true; }
        if (!owned)
        {
            // Another copy is running: bring its window forward instead of starting a second engine.
            // A copy running with different rights may refuse the signal; then there is nothing more to do.
            try { EventWaitHandle.OpenExisting(ShowEventName).Set(); }
            catch (WaitHandleCannotBeOpenedException) { }
            catch (UnauthorizedAccessException) { }
            return 0;
        }

        try
        {
            using var showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
            var ui = UiThread.Install();
            _app = new App(AppPaths.Default, args.Contains("--autostart"));
            ui.Attach(_app.WindowHandle);
            ui.Run(() => _ = _app.StartAsync());

            new Thread(() =>
            {
                while (showSignal.WaitOne()) ui.Run(_app.ShowWindow);
            }) { IsBackground = true, Name = "single-instance" }.Start();

            return UiThread.Loop();
        }
        finally
        {
            mutex.ReleaseMutex();
        }
    }

    /// <summary>Records an unexpected error without bringing the app down.</summary>
    public static void Report(Exception? ex)
    {
        if (ex is null) return;
        try
        {
            if (_app?.Log is { } log) log.Error($"Необработанная ошибка: {ex}");
            else
            {
                Directory.CreateDirectory(AppPaths.Default.Logs);
                File.AppendAllText(Path.Combine(AppPaths.Default.Logs, "crash.log"), $"{DateTimeOffset.Now:O} {ex}{Environment.NewLine}");
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

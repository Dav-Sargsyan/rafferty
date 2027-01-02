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
#if DEVBUILD
    // Tests must not change the settings of the installed copy.
    private static AppPaths Data => Environment.GetEnvironmentVariable("RAFFERTY_DATA") is { Length: > 0 } root ? new(root) : AppPaths.Default;
#else
    private static AppPaths Data => AppPaths.Default;
#endif

    [STAThread]
    public static int Main(string[] args)
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Report(e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) => { Report(e.Exception); e.SetObserved(); };

        // Until the settings are read.
        L.Use(L.OfWindows());
        var updating = args.Length >= 2 && args[0] == Updater.ApplyArgument;
        using var mutex = new Mutex(false, MutexName);
        bool owned;
        // A copy relaunched with administrator rights waits for the old one to finish exiting.
        try { owned = mutex.WaitOne(updating || args.Contains("--relaunch") ? TimeSpan.FromSeconds(20) : TimeSpan.Zero); }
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
            if (updating) return InstallUpdate(args[1], args.Skip(2));
#if !DEBUG
            // A version downloaded earlier takes over before anything else starts.
            if (!args.Contains(Updater.UpdatedArgument)
                && Updater.TakePending(AppPaths.Default, Environment.ProcessPath!, typeof(Program).Assembly.GetName().Version!) is { } update)
            {
                Updater.Launch(update, Environment.ProcessPath!, args.Where(a => a == "--autostart"));
                return 0;
            }
#endif
            using var showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
            var ui = UiThread.Install();
            _app = new App(Data, args.Contains("--autostart"), args.Contains(Updater.ConnectArgument));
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

    /// <summary>This process is the new version, running from its download: put it in place of the old file and start that.</summary>
    private static int InstallUpdate(string target, IEnumerable<string> extraArguments)
    {
        var installed = Updater.Apply(Environment.ProcessPath!, target);
        if (!installed) Report(new IOException(L.T($"Обновление не установлено: файл {target} занят или защищён от записи.", $"The update was not installed: {target} is in use or write-protected.")));
        // Either way the user gets a working program back.
        var start = new System.Diagnostics.ProcessStartInfo(target) { UseShellExecute = false };
        foreach (var argument in new[] { "--relaunch", Updater.UpdatedArgument }.Concat(extraArguments)) start.ArgumentList.Add(argument);
        System.Diagnostics.Process.Start(start)?.Dispose();
        return installed ? 0 : 1;
    }

    /// <summary>Records an unexpected error without bringing the app down.</summary>
    public static void Report(Exception? ex)
    {
        if (ex is null) return;
        try
        {
            if (_app?.Log is { } log) log.Error(L.T($"Необработанная ошибка: {ex}", $"Unhandled error: {ex}"));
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

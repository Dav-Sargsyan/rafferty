using System.Diagnostics;

namespace Rafferty2.Core;

public enum EngineState { Off, Starting, Running, Stopping, Failed }

public sealed record EngineStatus(
    EngineState State,
    Recipe? Recipe,
    int? ProcessId,
    DateTimeOffset? Since,
    string? Error,
    string? CommandLine);

/// <summary>Owns the single engine process.</summary>
public sealed class Engine : IAsyncDisposable
{
    private static readonly string[] ForeignEngines = ["winws", "winws2", "goodbyedpi"];
    private readonly AppPaths _paths;
    private readonly AppLog _log;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly JobObject _job = new();
    private Process? _process;
    private bool _stopping;
    private EngineStatus _status = new(EngineState.Off, null, null, null, null, null);
    private string? _lastEngineError;

    public Engine(AppPaths paths, AppLog log)
    {
        _paths = paths;
        _log = log;
    }

    public event Action<EngineStatus>? StatusChanged;

    /// <summary>Raised when the engine exits without being asked to.</summary>
    public event Action<EngineStatus>? Crashed;

    public EngineStatus Status => _status;

    public async Task<EngineStatus> StartAsync(Recipe recipe, IReadOnlyList<string> arguments, CancellationToken token = default)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await StopCoreAsync().ConfigureAwait(false);
            Publish(new(EngineState.Starting, recipe, null, null, null, null));

            if (!WindowsSystem.IsAdministrator())
                throw new UnauthorizedAccessException(L.T("Нужны права администратора: перезапустите Rafferty от имени администратора.", "Administrator rights needed: restart Rafferty as administrator."));
            if (WindowsSystem.QueryService("BFE") != ServiceStatus.Running)
                throw new InvalidOperationException(L.T("Служба «Base Filtering Engine» (BFE) остановлена. Без неё перехват трафика невозможен.", "The Base Filtering Engine (BFE) service is stopped. Traffic can’t be handled without it."));
            var foreign = FindForeignEngines(_paths.Engine);
            if (foreign.Count > 0)
                throw new InvalidOperationException(ForeignMessage(foreign));
            if (!File.Exists(_paths.Engine)) throw new FileNotFoundException(L.T("Файл движка не найден. Перезапустите программу.", "The engine file is missing. Restart the program."), _paths.Engine);

            var info = new ProcessStartInfo(_paths.Engine)
            {
                WorkingDirectory = _paths.Bin,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WindowStyle = ProcessWindowStyle.Hidden,
            };
            info.Environment["EXEDIR"] = _paths.Bin.Replace('\\', '/');
            foreach (var argument in arguments) info.ArgumentList.Add(argument);
            var commandLine = CommandBuilder.Format(_paths.Engine, arguments);
            _log.Info(L.T($"Запуск движка: {arguments.Count} аргументов, {arguments.Count(a => a == "--new") - 1} профилей.", $"Starting the engine: {arguments.Count} arguments, {arguments.Count(a => a == "--new") - 1} profiles."));

            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var process = new Process { StartInfo = info, EnableRaisingEvents = true };
            process.OutputDataReceived += (_, e) => OnEngineLine(e.Data, ready);
            process.ErrorDataReceived += (_, e) => OnEngineLine(e.Data, ready);
            process.Exited += (_, _) => { ready.TrySetResult(); OnExited(process); };
            _stopping = false;
            _lastEngineError = null;
            if (!process.Start()) throw new InvalidOperationException(L.T("Движок не запустился.", "The engine did not start."));
            try { _job.Add(process); } catch (Exception ex) { _log.Warning(L.T($"Не удалось привязать движок к приложению: {ex.Message}", $"Couldn’t tie the engine to the program: {ex.Message}")); }
            // Packets wait for the engine. A game that takes the whole processor must not make them wait longer.
            WindowsSystem.KeepResponsive(process);
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            _process = process;

            await Task.WhenAny(ready.Task, Task.Delay(TimeSpan.FromSeconds(4), token)).ConfigureAwait(false);
            if (process.HasExited)
                throw new InvalidOperationException(L.T($"Движок завершился при запуске (код {process.ExitCode}). {_lastEngineError ?? "Подробности в журнале."}", $"The engine quit while starting (code {process.ExitCode}). {_lastEngineError ?? "See the log for details."}"));
            if (!await WaitForDriverAsync(token).ConfigureAwait(false))
                throw new InvalidOperationException(L.T("Драйвер WinDivert не запустился. Проверьте, не блокирует ли его антивирус.", "The WinDivert driver did not start. Check whether your antivirus is blocking it."));

            _log.Success(L.T($"Обход работает, PID {process.Id}.", $"The bypass is running, PID {process.Id}."));
            return Publish(new(EngineState.Running, recipe, process.Id, DateTimeOffset.Now, null, commandLine));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.Error(ex.Message);
            await StopCoreAsync().ConfigureAwait(false);
            Publish(new(EngineState.Failed, recipe, null, null, ex.Message, null));
            throw;
        }
        catch (OperationCanceledException)
        {
            await StopCoreAsync().ConfigureAwait(false);
            Publish(new(EngineState.Off, null, null, null, null, null));
            throw;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<EngineStatus> StopAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_process is not null) Publish(_status with { State = EngineState.Stopping });
            var wasRunning = await StopCoreAsync().ConfigureAwait(false);
            if (wasRunning) _log.Info(L.T("Обход выключен.", "The bypass is off."));
            return Publish(new(EngineState.Off, null, null, null, null, null));
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>How much processor time the engine has used, for the report.</summary>
    public TimeSpan? ProcessorTime
    {
        get
        {
            try { return _process?.TotalProcessorTime; }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { return null; }
        }
    }

    public static string ForeignMessage(IEnumerable<string> engines) =>
        L.T($"Работает другая программа обхода: {string.Join(", ", engines)}. Вдвоём они мешают друг другу. Закройте её: «Диагностика» → «Закрыть их».", $"Another bypass program is running: {string.Join(", ", engines)}. The two get in each other’s way. To close it, go to Diagnostics and press “Close them”.");

    public static IReadOnlyList<string> FindForeignEngines(string? ownExecutable = null)
    {
        var found = new List<string>();
        foreach (var name in ForeignEngines)
        {
            foreach (var process in Process.GetProcessesByName(name))
            {
                using (process)
                {
                    string? path = null;
                    try { path = process.MainModule?.FileName; } catch (Exception) { }
                    if (ownExecutable is not null && string.Equals(path, ownExecutable, StringComparison.OrdinalIgnoreCase)) continue;
                    found.Add($"{name}.exe (PID {process.Id})");
                }
            }
        }
        return found;
    }

    private async Task<bool> StopCoreAsync()
    {
        var process = _process;
        if (process is null) return false;
        _stopping = true;
        _process = null;
        try
        {
            if (!process.HasExited)
            {
                process.Kill(true);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or OperationCanceledException or System.ComponentModel.Win32Exception)
        {
            _log.Warning(L.T($"Остановка движка: {ex.Message}", $"Stopping the engine: {ex.Message}"));
        }
        finally
        {
            process.Dispose();
        }
        // Give WinDivert a moment to release its filter before another start.
        await Task.Delay(200).ConfigureAwait(false);
        return true;
    }

    private static async Task<bool> WaitForDriverAsync(CancellationToken token)
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            if (WindowsSystem.QueryService("WinDivert") == ServiceStatus.Running) return true;
            await Task.Delay(200, token).ConfigureAwait(false);
        }
        return false;
    }

    /// <summary>What our own Lua functions report while the engine runs, in plain words.</summary>
    internal static string? Explain(string line) => line.Trim().Split(' ') switch
    {
        ["@rafferty", "revive", var state, var host, var turn] when !host.EndsWith("googlevideo.com", StringComparison.Ordinal) =>
            L.T($"YouTube {(state == "stalled" ? "завис, соединение открыто заново" : "не ответил, пробуем иначе")}: {host}, способ {turn}.", $"YouTube {(state == "stalled" ? "froze, so the connection was reopened" : "did not reply, trying another way")}: {host}, method {turn}."),
        ["@rafferty", "revive", "stalled", var host, var turn] => L.T($"Видео зависло посреди просмотра, соединение открыто заново: {host}, способ {turn}.", $"Video froze while playing, so the connection was reopened: {host}, method {turn}."),
        ["@rafferty", "revive", "silent", var host, var turn] => L.T($"Видеосервер не ответил, пробуем иначе: {host}, способ {turn}.", $"The video server did not reply, trying another way: {host}, method {turn}."),
        _ => null,
    };

    /// <summary>Lines the engine prints at every start. They say nothing about a problem.</summary>
    internal static bool IsRoutine(string line) => Routine.Any(start => line.StartsWith(start, StringComparison.OrdinalIgnoreCase));

    private static readonly string[] Routine = ["Loading ", "Loaded ", "LUA v", "JIT:", "github version", "we have ", "windivert initialized"];

    private void OnEngineLine(string? line, TaskCompletionSource ready)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        if (Explain(line) is { } news)
        {
            _log.Info(news);
            return;
        }
        _log.Engine(line);
        if (line.Contains("error", StringComparison.OrdinalIgnoreCase) || line.Contains("invalid", StringComparison.OrdinalIgnoreCase))
            _lastEngineError = line.Trim();
        if (line.Contains("capture is started", StringComparison.OrdinalIgnoreCase)
            || line.Contains("windivert initialized", StringComparison.OrdinalIgnoreCase))
            ready.TrySetResult();
    }

    private void OnExited(Process process)
    {
        if (_stopping || !ReferenceEquals(process, _process)) return;
        int? code = null;
        try { code = process.ExitCode; } catch (InvalidOperationException) { }
        var message = L.T($"Движок неожиданно завершился (код {code?.ToString() ?? "?"}).", $"The engine quit unexpectedly (code {code?.ToString() ?? "?"}).");
        _log.Error(message);
        var status = Publish(_status with { State = EngineState.Failed, ProcessId = null, Error = message });
        Crashed?.Invoke(status);
    }

    private EngineStatus Publish(EngineStatus status)
    {
        _status = status;
        StatusChanged?.Invoke(status);
        return status;
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _job.Dispose();
        _gate.Dispose();
    }
}

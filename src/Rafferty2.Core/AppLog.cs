using System.Collections.Concurrent;
using System.Text;

namespace Rafferty2.Core;

public enum LogLevel { Info, Success, Warning, Error, Engine }

public sealed record LogLine(DateTimeOffset Time, LogLevel Level, string Text);

/// <summary>In-memory ring buffer for the UI, mirrored to a daily file.</summary>
public sealed class AppLog
{
    private const int Capacity = 3000;
    private readonly ConcurrentQueue<LogLine> _lines = new();
    private readonly string _directory;
    private readonly object _fileGate = new();

    public AppLog(string directory)
    {
        _directory = directory;
        Directory.CreateDirectory(directory);
        foreach (var old in Directory.EnumerateFiles(directory, "rafferty-*.log").Where(f => File.GetLastWriteTimeUtc(f) < DateTime.UtcNow.AddDays(-7)))
        {
            try { File.Delete(old); } catch (IOException) { }
        }
    }

    public event Action<LogLine>? Written;

    public string CurrentFile => Path.Combine(_directory, $"rafferty-{DateTime.Now:yyyy-MM-dd}.log");

    public IReadOnlyList<LogLine> Snapshot() => _lines.ToArray();

    public void Info(string text) => Write(LogLevel.Info, text);
    public void Success(string text) => Write(LogLevel.Success, text);
    public void Warning(string text) => Write(LogLevel.Warning, text);
    public void Error(string text) => Write(LogLevel.Error, text);
    public void Engine(string text) => Write(LogLevel.Engine, text);

    public void Write(LogLevel level, string text)
    {
        var line = new LogLine(DateTimeOffset.Now, level, text);
        _lines.Enqueue(line);
        while (_lines.Count > Capacity) _lines.TryDequeue(out _);
        lock (_fileGate)
        {
            try
            {
                File.AppendAllText(CurrentFile, $"{line.Time:HH:mm:ss.fff} [{level.ToString().ToUpperInvariant()}] {text}{Environment.NewLine}", Encoding.UTF8);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Logging must never break the engine.
            }
        }
        Written?.Invoke(line);
    }
}

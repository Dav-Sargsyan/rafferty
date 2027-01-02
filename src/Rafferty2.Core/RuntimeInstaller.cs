using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

namespace Rafferty2.Core;

/// <summary>
/// Extracts the embedded engine, Lua modules and lists, and keeps the generated
/// list files (active IP set, user lists) in sync with settings.
/// </summary>
public sealed class RuntimeInstaller(AppPaths paths)
{
    public const string IpPlaceholder = "203.0.113.113/32";
    public const string DomainPlaceholder = "domain.example.abc";
    private const char Backslash = (char)92;

    public async Task EnsureAsync(AppSettings settings, CancellationToken token = default)
    {
        Directory.CreateDirectory(paths.Bin);
        Directory.CreateDirectory(paths.Lua);
        Directory.CreateDirectory(paths.Lists);
        Directory.CreateDirectory(paths.Licenses);
        Directory.CreateDirectory(paths.Logs);

        var assembly = typeof(RuntimeInstaller).Assembly;
        var previous = await ReadManifestAsync(token).ConfigureAwait(false);
        var manifest = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in assembly.GetManifestResourceNames().Where(n => n.StartsWith("runtime/", StringComparison.Ordinal)))
        {
            // MSBuild keeps Windows separators from RecursiveDir in resource names.
            var relative = name["runtime/".Length..].Replace(Backslash, '/');
            var target = Resolve(relative);
            if (target is null) continue;
            manifest[relative] = await ExtractIfChangedAsync(assembly, name, target, token).ConfigureAwait(false);
        }
        // Files shipped by an older version and no longer part of the runtime are removed.
        foreach (var stale in previous.Keys.Where(k => !manifest.ContainsKey(k)))
            if (Resolve(stale) is { } path && File.Exists(path))
                try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        await File.WriteAllTextAsync(paths.RuntimeManifest, JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }), token).ConfigureAwait(false);

        EnsureUserLists();
        await ApplyAsync(settings, token).ConfigureAwait(false);
    }

    /// <summary>Re-applies settings that are expressed as files rather than arguments.</summary>
    public Task ApplyAsync(AppSettings settings, CancellationToken token = default) => WriteIpSetAsync(settings.IpSet, token);

    /// <summary>Checks the extracted engine files against the hashes written at extraction time.</summary>
    public async Task VerifyEngineAsync(CancellationToken token = default)
    {
        if (!File.Exists(paths.RuntimeManifest)) throw new FileNotFoundException(L.T("Файлы движка не установлены.", "The engine files are not installed."));
        var manifest = JsonSerializer.Deserialize<Dictionary<string, string>>(await File.ReadAllTextAsync(paths.RuntimeManifest, token).ConfigureAwait(false))!;
        foreach (var (relative, hash) in manifest.Where(e => e.Key.StartsWith("bin/", StringComparison.Ordinal) || e.Key.StartsWith("lua/", StringComparison.Ordinal)))
        {
            var path = Resolve(relative)!;
            if (!File.Exists(path) || !string.Equals(await HashFileAsync(path, token).ConfigureAwait(false), hash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(L.T($"Файл движка повреждён или изменён: {relative}. Перезапустите приложение, чтобы восстановить его.", $"An engine file is damaged or changed: {relative}. Restart the program to restore it."));
        }
    }

    private async Task<Dictionary<string, string>> ReadManifestAsync(CancellationToken token)
    {
        try
        {
            if (File.Exists(paths.RuntimeManifest))
                return JsonSerializer.Deserialize<Dictionary<string, string>>(await File.ReadAllTextAsync(paths.RuntimeManifest, token).ConfigureAwait(false)) ?? [];
        }
        catch (JsonException) { }
        return [];
    }

    private string? Resolve(string relative)
    {
        var parts = relative.Split('/', 2);
        if (parts.Length != 2 || parts[1].Contains("..", StringComparison.Ordinal)) return null;
        var dir = parts[0] switch
        {
            "bin" => paths.Bin,
            "lua" => paths.Lua,
            "lists" => paths.Lists,
            "licenses" => paths.Licenses,
            _ => null
        };
        return dir is null ? null : Path.Combine(dir, parts[1].Replace('/', Path.DirectorySeparatorChar));
    }

    private static async Task<string> ExtractIfChangedAsync(Assembly assembly, string resource, string target, CancellationToken token)
    {
        await using var source = assembly.GetManifestResourceStream(resource)!;
        var buffer = new MemoryStream();
        await source.CopyToAsync(buffer, token).ConfigureAwait(false);
        var hash = Convert.ToHexString(SHA256.HashData(buffer.ToArray()));
        if (File.Exists(target) && string.Equals(await HashFileAsync(target, token).ConfigureAwait(false), hash, StringComparison.OrdinalIgnoreCase))
            return hash;

        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var temp = target + ".new";
        await File.WriteAllBytesAsync(temp, buffer.ToArray(), token).ConfigureAwait(false);
        try
        {
            File.Move(temp, target, true);
        }
        catch (IOException) when (target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || target.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || target.EndsWith(".sys", StringComparison.OrdinalIgnoreCase))
        {
            // The engine is still running from a previous instance; keep the old copy for now.
            File.Delete(temp);
        }
        return hash;
    }

    private static async Task<string> HashFileAsync(string path, CancellationToken token)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false));
    }

    private void EnsureUserLists()
    {
        // The engine refuses empty list files, so every user list starts with a harmless entry.
        CreateIfMissing(ListFiles.MySites, DomainPlaceholder + "\n");
        CreateIfMissing(ListFiles.MyExclude, DomainPlaceholder + "\n");
        CreateIfMissing(ListFiles.MyIpExclude, IpPlaceholder + "\n");
    }

    private void CreateIfMissing(string name, string content)
    {
        var path = Path.Combine(paths.Lists, name);
        if (!File.Exists(path)) File.WriteAllText(path, content);
    }

    private async Task WriteIpSetAsync(IpSetMode mode, CancellationToken token)
    {
        var target = Path.Combine(paths.Lists, ListFiles.IpActive);
        var content = mode switch
        {
            // "Any": an empty IP set matches every address.
            IpSetMode.Any => string.Empty,
            IpSetMode.Loaded => await File.ReadAllTextAsync(Path.Combine(paths.Lists, ListFiles.IpRanges), token).ConfigureAwait(false),
            _ => IpPlaceholder + "\n"
        };
        var temp = target + ".new";
        await File.WriteAllTextAsync(temp, content, token).ConfigureAwait(false);
        File.Move(temp, target, true);
    }
}

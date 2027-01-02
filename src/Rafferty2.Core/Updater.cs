using System.Diagnostics;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Rafferty2.Core;

public enum UpdateState { Idle, Checking, Downloading, Ready, Failed }

/// <param name="Version">The newer version being downloaded or waiting to be installed.</param>
/// <param name="Message">Outcome of the last check in words.</param>
public sealed record UpdateInfo(UpdateState State, string? Version = null, int Percent = 0, string? Message = null);

/// <summary>A downloaded update waiting for the next start.</summary>
public sealed record PendingUpdate(string Version, string Sha256);

/// <summary>
/// Downloads new releases and installs them at the next start. The running program loads parts of
/// itself from its own file, so that file is never replaced under it: the new version is saved next
/// to it, checked against the SHA-256 published with the release, and started instead of the old one.
/// It then copies itself over the old file and starts from there.
/// </summary>
public sealed class Updater
{
    public const string ApplyArgument = "--apply-update";
    public const string UpdatedArgument = "--updated";

    /// <summary>The bypass was on before the update, so it is switched on again.</summary>
    public const string ConnectArgument = "--connect";

    private const string Repository = "Dav-Sargsyan/rafferty";
    private const string AssetName = "Rafferty.exe";
    private const long MaxSize = 200L * 1024 * 1024;
    private static readonly TimeSpan Stall = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan PageTimeout = TimeSpan.FromSeconds(15);

    private readonly string _target;
    private readonly string _recordFile;
    private readonly Version _current;
    private readonly AppLog _log;
    private readonly Func<HttpClient> _createClient;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public Updater(AppPaths paths, string target, Version current, AppLog log, Func<HttpClient>? createClient = null)
    {
        _target = target;
        _recordFile = RecordFile(paths);
        _current = Normalize(current);
        _log = log;
        _createClient = createClient ?? CreateClient;
    }

    public UpdateInfo Info { get; private set; } = new(UpdateState.Idle);

    public event Action? Changed;

    /// <summary>The outcome of the last check was worded in another language.</summary>
    public void ForgetMessage()
    {
        if (Info.State is UpdateState.Idle or UpdateState.Failed) Set(new(UpdateState.Idle));
    }

    /// <summary>Looks for a newer release and downloads it. Failures are reported in <see cref="Info"/>.</summary>
    public async Task CheckAsync(CancellationToken token = default)
    {
        if (!await _gate.WaitAsync(0, token).ConfigureAwait(false)) return;
        try
        {
            if (Info.State == UpdateState.Ready) return;
            Set(new(UpdateState.Checking));
            using var client = _createClient();
            if (await FindAsync(client, token).ConfigureAwait(false) is not { } release || release.Version <= _current)
            {
                Set(new(UpdateState.Idle, Message: L.T("У вас последняя версия.", "You have the latest version.")));
                return;
            }

            var version = release.Version.ToString(3);
            _log.Info(L.T($"Найдена новая версия {version}, скачиваю.", $"Found a new version, {version}. Downloading."));
            Set(new(UpdateState.Downloading, version));
            await DownloadAsync(client, release, version, token).ConfigureAwait(false);
            await File.WriteAllTextAsync(_recordFile, JsonSerializer.Serialize(new PendingUpdate(version, release.Sha256)), token).ConfigureAwait(false);
            _log.Success(L.T($"Версия {version} скачана и проверена. Она включится при следующем запуске.", $"Version {version} is downloaded and verified. It takes over at the next start."));
            Set(new(UpdateState.Ready, version, 100));
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            var message = ex switch
            {
                InvalidDataException => ex.Message,
                UnauthorizedAccessException or IOException when Info.State == UpdateState.Downloading => L.T("Не удалось сохранить новую версию рядом с программой.", "Couldn’t save the new version next to the program."),
                _ => L.T("Не удалось связаться с сервером обновлений. Попробую позже.", "Couldn’t reach the update server. I’ll try again later."),
            };
            _log.Warning(L.T($"Обновление: {message} ({ex.Message})", $"Update: {message} ({ex.Message})"));
            Set(new(UpdateState.Failed, Message: message));
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// GitHub answers only 60 questions an hour from one address through its API, and providers often put
    /// hundreds of people behind one. The ordinary release pages have no such limit, so they are asked
    /// first, and the API only when they do not tell enough.
    /// </summary>
    private async Task<Release?> FindAsync(HttpClient client, CancellationToken token)
    {
        try
        {
            using var page = CancellationTokenSource.CreateLinkedTokenSource(token);
            page.CancelAfter(PageTimeout);
            using var head = new HttpRequestMessage(HttpMethod.Head, $"https://github.com/{Repository}/releases/latest");
            using var latest = await client.SendAsync(head, page.Token).ConfigureAwait(false);
            // The page sends on to the one of the newest version.
            if (latest.IsSuccessStatusCode && TagOf(latest.RequestMessage?.RequestUri) is var (tag, version))
            {
                if (version <= _current) return new(version, "", "", 0);
                var url = $"https://github.com/{Repository}/releases/download/{tag}/{AssetName}";
                using var sums = await client.GetAsync($"{url}.sha256", page.Token).ConfigureAwait(false);
                if (sums.IsSuccessStatusCode && HashOf(await sums.Content.ReadAsStringAsync(page.Token).ConfigureAwait(false)) is { } hash)
                    return new(version, url, hash, 0);
            }
        }
        catch (Exception ex) when (!token.IsCancellationRequested && ex is HttpRequestException or OperationCanceledException or IOException) { }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        cts.CancelAfter(Stall);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{Repository}/releases/latest");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var answer = await client.SendAsync(request, cts.Token).ConfigureAwait(false);
        answer.EnsureSuccessStatusCode();
        return Parse(await answer.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false));
    }

    /// <summary>The tag and version a release page belongs to; null for any other address.</summary>
    internal static (string Tag, Version Version)? TagOf(Uri? page)
    {
        var start = $"https://github.com/{Repository}/releases/tag/";
        if (page?.AbsoluteUri is not { } address || !address.StartsWith(start, StringComparison.OrdinalIgnoreCase)) return null;
        var tag = address[start.Length..];
        return Version.TryParse(tag.TrimStart('v'), out var version) ? (tag, Normalize(version)) : null;
    }

    /// <summary>Reads the file published next to the program: "hash  name".</summary>
    internal static string? HashOf(string sums)
    {
        var hash = sums.Trim().Split(' ', 2)[0];
        return hash.Length == 64 && hash.All(char.IsAsciiHexDigit) ? hash.ToLowerInvariant() : null;
    }

    private async Task DownloadAsync(HttpClient client, Release release, string version, CancellationToken token)
    {
        var file = UpdateFile(_target);
        DeleteQuietly(file);
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
            cts.CancelAfter(Stall);
            using var response = await client.GetAsync(release.Url, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var size = release.Size > 0 ? release.Size : response.Content.Headers.ContentLength ?? 0;
            if (size is <= 0 or > MaxSize) throw new InvalidDataException(L.T("Сервер обновлений ответил непонятно. Попробую позже.", "The update server gave an unexpected answer. I’ll try again later."));
            await using var source = await response.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long total = 0;
            await using (var output = new FileStream(file, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                var buffer = new byte[128 * 1024];
                var shown = 0;
                while (true)
                {
                    cts.CancelAfter(Stall);
                    var read = await source.ReadAsync(buffer, cts.Token).ConfigureAwait(false);
                    if (read == 0) break;
                    total += read;
                    if (total > size) break;
                    hash.AppendData(buffer, 0, read);
                    await output.WriteAsync(buffer.AsMemory(0, read), cts.Token).ConfigureAwait(false);
                    var percent = (int)(total * 100 / size);
                    if (percent >= shown + 5) Set(new(UpdateState.Downloading, version, shown = percent));
                }
            }
            if (total != size || Convert.ToHexStringLower(hash.GetHashAndReset()) != release.Sha256)
                throw new InvalidDataException(L.T("Скачанный файл повреждён и удалён.", "The downloaded file was damaged and has been deleted."));
            File.SetAttributes(file, File.GetAttributes(file) | FileAttributes.Hidden);
        }
        catch
        {
            DeleteQuietly(file);
            throw;
        }
    }

    /// <param name="Size">Zero when it is known only from the download itself.</param>
    internal sealed record Release(Version Version, string Url, string Sha256, long Size);

    /// <summary>Accepts only a release of this program with a published SHA-256.</summary>
    internal static Release? Parse(string json)
    {
        var release = JsonSerializer.Deserialize<GitHubRelease>(json);
        if (release is null || release.Draft || release.Prerelease) return null;
        if (!Version.TryParse(release.Tag?.TrimStart('v'), out var version)) return null;
        var asset = release.Assets?.FirstOrDefault(a => a.Name == AssetName);
        if (asset?.Digest is null || asset.Url is null || asset.Size is <= 0 or > MaxSize) return null;
        if (!asset.Digest.StartsWith("sha256:", StringComparison.Ordinal) || asset.Digest.Length != 71) return null;
        if (!asset.Url.StartsWith($"https://github.com/{Repository}/releases/download/", StringComparison.OrdinalIgnoreCase)) return null;
        return new(Normalize(version), asset.Url, asset.Digest[7..].ToLowerInvariant(), asset.Size);
    }

    private sealed record GitHubRelease(
        [property: JsonPropertyName("tag_name")] string? Tag,
        [property: JsonPropertyName("draft")] bool Draft,
        [property: JsonPropertyName("prerelease")] bool Prerelease,
        [property: JsonPropertyName("assets")] IReadOnlyList<GitHubAsset>? Assets);

    private sealed record GitHubAsset(
        [property: JsonPropertyName("name")] string? Name,
        [property: JsonPropertyName("size")] long Size,
        [property: JsonPropertyName("digest")] string? Digest,
        [property: JsonPropertyName("browser_download_url")] string? Url);

    /// <summary>
    /// Returns the downloaded newer version if it is intact. Each download gets one attempt: the record
    /// is removed first, so a failed installation can never turn into a restart loop.
    /// </summary>
    public static string? TakePending(AppPaths paths, string target, Version current)
    {
        var record = RecordFile(paths);
        var file = UpdateFile(target);
        try
        {
            if (!File.Exists(record)) return null;
            var pending = JsonSerializer.Deserialize<PendingUpdate>(File.ReadAllText(record));
            File.Delete(record);
            if (pending is not null && File.Exists(file)
                && Version.TryParse(pending.Version, out var version) && Normalize(version) > Normalize(current)
                && HashFile(file) == pending.Sha256)
                return file;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        DeleteQuietly(file);
        return null;
    }

    /// <summary>Starts the downloaded version, which replaces the old file once this process has exited.</summary>
    public static void Launch(string updateFile, string target, IEnumerable<string> extraArguments)
    {
        var start = new ProcessStartInfo(updateFile) { UseShellExecute = false };
        foreach (var argument in new[] { ApplyArgument, target }.Concat(extraArguments)) start.ArgumentList.Add(argument);
        Process.Start(start)?.Dispose();
    }

    /// <summary>Runs inside the new version: copies it over the old file. The old program may need a moment to let go.</summary>
    public static bool Apply(string source, string target)
    {
        if (!string.Equals(source, UpdateFile(target), StringComparison.OrdinalIgnoreCase)) return false;
        var temporary = target + ".tmp";
        for (var attempt = 0; attempt < 20; attempt++)
        {
            try
            {
                File.Copy(source, temporary, overwrite: true);
                File.SetAttributes(temporary, FileAttributes.Normal);
                File.Move(temporary, target, overwrite: true);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(500);
            }
        }
        DeleteQuietly(temporary);
        return false;
    }

    /// <summary>Removes the installer copy left by a finished update. It may still be exiting.</summary>
    public static async Task CleanUpAsync(AppPaths paths, string target)
    {
        var file = UpdateFile(target);
        for (var attempt = 0; attempt < 10 && File.Exists(file) && !File.Exists(RecordFile(paths)); attempt++)
        {
            DeleteQuietly(file);
            await Task.Delay(1000).ConfigureAwait(false);
        }
    }

    internal static string UpdateFile(string target) =>
        Path.Combine(Path.GetDirectoryName(target)!, Path.GetFileNameWithoutExtension(target) + ".update.exe");

    internal static string RecordFile(AppPaths paths) => Path.Combine(paths.Root, "update.json");

    internal static string HashFile(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    private static Version Normalize(Version v) => new(v.Major, v.Minor, Math.Max(0, v.Build));

    private static void DeleteQuietly(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Rafferty");
        return client;
    }

    private void Set(UpdateInfo info)
    {
        Info = info;
        Changed?.Invoke();
    }
}

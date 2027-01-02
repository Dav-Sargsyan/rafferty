using System.Net;
using System.Text.RegularExpressions;

namespace Rafferty2.Core;

public sealed record ListInfo(string Id, string Title, string Description, bool Editable, int Entries, string? Content);

/// <summary>Host and IP lists used by the profiles. The user's own lists are editable; the bundled ones are not.</summary>
public sealed partial class Lists(AppPaths paths, AppLog log)
{
    public const string MySites = "my-sites";
    public const string MyExclude = "my-exclude";
    public const string MyIpExclude = "my-ip-exclude";

    /// <summary>Put into "My sites" once; after that the list belongs to the user. Their media servers are in the built-in list.</summary>
    public static readonly IReadOnlyList<string> Suggested = ["instagram.com", "tiktok.com"];
    public const int SuggestedVersion = 1;

    private static (string Id, string File, string Title, string Description, bool Editable)[] Known =>
    [
        (MySites, ListFiles.MySites, L.T("Мои сайты", "My sites"), L.T("Сайты, которые нужно открывать через Rafferty. Поддомены подхватываются сами.", "Sites to open through Rafferty. Subdomains are included automatically."), true),
        (MyExclude, ListFiles.MyExclude, L.T("Не трогать", "Leave alone"), L.T("Сайты, которые Rafferty пропускает как есть: банки, госуслуги, игры с античитом.", "Sites Rafferty lets through untouched: banks, government services, games with anti-cheat."), true),
        (MyIpExclude, ListFiles.MyIpExclude, L.T("Не трогать (IP)", "Leave alone (IP)"), L.T("Адреса и подсети, которые обход пропускает без изменений.", "Addresses and subnets the bypass lets through unchanged."), true),
        ("sites", ListFiles.Sites, L.T("Встроенный список сайтов", "Built-in site list"), L.T("Discord, медиасерверы Instagram и TikTok и другие сервисы.", "Discord, the Instagram and TikTok media servers, and other services."), false),
        ("youtube", ListFiles.Youtube, L.T("Встроенный список YouTube", "Built-in YouTube list"), L.T("Домены YouTube и Google, которые обрабатываются отдельно.", "YouTube and Google domains that are handled separately."), false),
        ("twitch", ListFiles.Twitch, L.T("Встроенный список Twitch", "Built-in Twitch list"), L.T("Сайт Twitch и серверы стримов.", "The Twitch site and its stream servers."), false),
        ("exclude", ListFiles.Exclude, L.T("Встроенные исключения", "Built-in exceptions"), L.T("Сервисы, которые ломаются от обхода.", "Services that a bypass breaks."), false),
        ("ip-ranges", ListFiles.IpRanges, L.T("Подсети", "Subnets"), L.T("Адреса для режима «по списку подсетей» и для игр.", "Addresses for the “Subnet list” mode and for games."), false),
    ];

    public IReadOnlyList<ListInfo> All(bool includeContent) => Known.Select(k =>
    {
        var lines = Read(k.File);
        var content = includeContent && k.Editable ? string.Join('\n', lines) : null;
        return new ListInfo(k.Id, k.Title, k.Description, k.Editable, lines.Count(IsEntry), content);
    }).ToArray();

    /// <summary>Entries of an editable list, without comments and placeholders.</summary>
    public IReadOnlyList<string> Entries(string id) => Read(Editable(id).File).Where(IsEntry).ToArray();

    public bool Contains(string id, string domain)
    {
        var normalized = NormalizeDomain(domain);
        return Entries(id).Any(e => string.Equals(e, normalized, StringComparison.OrdinalIgnoreCase));
    }

    public async Task<ListInfo> SaveAsync(string id, string content)
    {
        var known = Editable(id);
        var isIp = known.Id == MyIpExclude;
        var lines = content.Replace("\r", "", StringComparison.Ordinal).Split('\n').Select(l => l.Trim()).ToList();
        var invalid = lines.Where(IsEntry).Where(l => isIp ? !IsIpOrCidr(l) : !IsDomain(l)).Take(3).ToArray();
        if (invalid.Length > 0) throw new ArgumentException(L.T($"Не похоже на {(isIp ? "IP-адрес" : "адрес сайта")}: {string.Join(", ", invalid)}", $"This doesn’t look like {(isIp ? "an IP address" : "a site address")}: {string.Join(", ", invalid)}"));
        lines = lines.Select(l => IsEntry(l) && !isIp ? NormalizeDomain(l) : l).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        await WriteAsync(known.File, lines, isIp).ConfigureAwait(false);
        log.Info(L.T($"Список «{known.Title}» сохранён.", $"The list “{known.Title}” is saved."));
        return All(true).First(l => l.Id == id);
    }

    /// <summary>Adds a site; returns false when it was already there.</summary>
    public async Task<bool> AddAsync(string id, string domain)
    {
        var known = Editable(id);
        if (!IsDomain(domain)) throw new ArgumentException(L.T($"Не похоже на адрес сайта: {domain}", $"This doesn’t look like a site address: {domain}"));
        var normalized = NormalizeDomain(domain);
        var lines = Read(known.File).ToList();
        if (lines.Any(l => string.Equals(l, normalized, StringComparison.OrdinalIgnoreCase))) return false;
        lines.Add(normalized);
        await WriteAsync(known.File, lines, false).ConfigureAwait(false);
        log.Info(L.T($"«{normalized}» добавлен в список «{known.Title}».", $"{normalized} was added to “{known.Title}”."));
        return true;
    }

    public async Task<bool> RemoveAsync(string id, string domain)
    {
        var known = Editable(id);
        var normalized = NormalizeDomain(domain);
        var lines = Read(known.File).ToList();
        if (lines.RemoveAll(l => string.Equals(l, normalized, StringComparison.OrdinalIgnoreCase)) == 0) return false;
        await WriteAsync(known.File, lines, known.Id == MyIpExclude).ConfigureAwait(false);
        log.Info(L.T($"«{normalized}» убран из списка «{known.Title}».", $"{normalized} was removed from “{known.Title}”."));
        return true;
    }

    private (string Id, string File, string Title, string Description, bool Editable) Editable(string id)
    {
        var known = Known.FirstOrDefault(k => k.Id == id);
        if (known.Id is null || !known.Editable) throw new InvalidOperationException(L.T("Этот список нельзя изменить.", "This list can’t be changed."));
        return known;
    }

    private IReadOnlyList<string> Read(string file)
    {
        var path = Path.Combine(paths.Lists, file);
        return File.Exists(path) ? File.ReadAllLines(path).Select(l => l.Trim()).Where(l => !IsPlaceholder(l)).ToArray() : [];
    }

    private async Task WriteAsync(string file, List<string> lines, bool isIp)
    {
        // The engine refuses an empty list, so keep a harmless placeholder entry.
        if (!lines.Any(IsEntry)) lines.Add(isIp ? RuntimeInstaller.IpPlaceholder : RuntimeInstaller.DomainPlaceholder);
        var path = Path.Combine(paths.Lists, file);
        await File.WriteAllLinesAsync(path + ".tmp", lines).ConfigureAwait(false);
        File.Move(path + ".tmp", path, true);
    }

    private static bool IsEntry(string line) => line.Length > 0 && !line.StartsWith('#');

    private static bool IsPlaceholder(string line) => line is RuntimeInstaller.DomainPlaceholder or RuntimeInstaller.IpPlaceholder;

    internal static bool IsDomain(string value)
    {
        var domain = NormalizeDomain(value);
        return domain.Length <= 253 && DomainPattern().IsMatch(domain);
    }

    internal static string NormalizeDomain(string value)
    {
        var domain = value.Trim().ToLowerInvariant();
        if (domain.Contains("://", StringComparison.Ordinal)) domain = domain[(domain.IndexOf("://", StringComparison.Ordinal) + 3)..];
        domain = domain.Split('/')[0].Split('?')[0].Split(':')[0].TrimStart('.').TrimEnd('.');
        if (domain.StartsWith("www.", StringComparison.Ordinal)) domain = domain[4..];
        return domain;
    }

    internal static bool IsIpOrCidr(string value)
    {
        var parts = value.Split('/');
        if (parts.Length > 2 || !IPAddress.TryParse(parts[0], out var address)) return false;
        if (parts.Length == 1) return true;
        var max = address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? 128 : 32;
        return int.TryParse(parts[1], out var prefix) && prefix >= 0 && prefix <= max;
    }

    [GeneratedRegex(@"^(?!-)[a-z0-9-]{1,63}(?<!-)(\.(?!-)[a-z0-9-]{1,63}(?<!-))*\.[a-z0-9-]{2,63}$")]
    private static partial Regex DomainPattern();
}

public static class Autostart
{
    private const string TaskName = "Rafferty";

    /// <summary>A scheduled task, because a Run key cannot start an elevated app without a UAC prompt.</summary>
    public static async Task SetAsync(bool enabled, string executable)
    {
        var (code, output) = enabled
            ? await WindowsSystem.RunAsync("schtasks", $"/Create /TN \"{TaskName}\" /TR \"\\\"{executable}\\\" --autostart\" /SC ONLOGON /RL HIGHEST /F").ConfigureAwait(false)
            : await WindowsSystem.RunAsync("schtasks", $"/Delete /TN \"{TaskName}\" /F").ConfigureAwait(false);
        if (code != 0 && enabled) throw new InvalidOperationException(L.T($"Не удалось настроить автозапуск: {output.Trim()}", $"Couldn’t set up starting with Windows: {output.Trim()}"));
    }
}

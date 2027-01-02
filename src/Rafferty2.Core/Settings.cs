using System.Text.Json;
using System.Text.Json.Serialization;

namespace Rafferty2.Core;

public enum GameFilterMode { Off, Tcp, Udp, All }

public enum IpSetMode { None, Loaded, Any }

/// <summary>
/// Whether YouTube's video servers also get a shrunken server window. Fake, Disorder and Disorder2
/// are 2.0.0 values that carried their own fixed technique; they now read as Off.
/// </summary>
public enum YoutubeWsMode { Off, On, Fake, Disorder, Disorder2 }

public sealed record AppSettings
{
    /// <summary>
    /// Language of the program, "ru" or "en". Missing in files written before 2.0.8, when there was only
    /// Russian: those users keep it. A new installation takes the language of Windows.
    /// </summary>
    public string Language { get; init; } = "";

    /// <summary>A recipe chosen by hand in the professional settings; null lets tuning decide.</summary>
    public Recipe? ManualRecipe { get; init; }
    public bool ConnectOnLaunch { get; init; } = true;
    public bool StartWithWindows { get; init; }
    public bool StartMinimized { get; init; }
    public bool CloseToTray { get; init; } = true;
    public bool Notifications { get; init; } = true;
    public bool AutoTuneOnNewNetwork { get; init; } = true;
    public bool RestartOnCrash { get; init; } = true;

    /// <summary>Looks for new versions in the background and installs them at the next start.</summary>
    public bool AutoUpdate { get; init; } = true;

    /// <summary>Re-checks the sites in the background and re-tunes a group that stopped working.</summary>
    public bool Watchdog { get; init; } = true;
    public GameFilterMode GameFilter { get; init; } = GameFilterMode.Off;
    public string GameTcpPorts { get; init; } = "1024-65535";
    public string GameUdpPorts { get; init; } = "1024-65535";
    public IpSetMode IpSet { get; init; } = IpSetMode.None;
    public YoutubeWsMode YoutubeWs { get; init; } = YoutubeWsMode.Off;

    /// <summary>Resets video connections that stopped answering, so the browser opens new ones at once.</summary>
    public bool ReviveVideo { get; init; } = true;

    /// <summary>Which set of suggested sites was already put into the user's list; see <see cref="Lists.Suggested"/>.</summary>
    public int SuggestedSites { get; init; }

    /// <summary>Carries Telegram Desktop through Rafferty; see <see cref="TelegramProxy"/>.</summary>
    public bool Telegram { get; init; }

    /// <summary>Both are written into Telegram when the user connects it, so they must stay the same.</summary>
    public int TelegramPort { get; init; }
    public string TelegramSecret { get; init; } = "";

    public AppSettings Normalize() => this with
    {
        Language = L.Known(Language) ?? L.Russian,
        Telegram = Telegram && TelegramPort is > 0 and <= 65535 && TelegramSecret.Length == 32 && TelegramSecret.All(char.IsAsciiHexDigit),
        GameTcpPorts = PortRanges.Normalize(GameTcpPorts) ?? "1024-65535",
        GameUdpPorts = PortRanges.Normalize(GameUdpPorts) ?? "1024-65535",
        YoutubeWs = YoutubeWs == YoutubeWsMode.On ? YoutubeWsMode.On : YoutubeWsMode.Off,
    };
}

public static class PortRanges
{
    /// <summary>Returns a canonical "a,b-c" list, or null when the input is not a valid port list.</summary>
    public static string? Normalize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var parts = new List<string>();
        foreach (var raw in text.Replace(" ", "", StringComparison.Ordinal).Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var bounds = raw.Split('-');
            if (bounds.Length is < 1 or > 2) return null;
            if (!bounds.All(b => int.TryParse(b, out var port) && port is >= 1 and <= 65535)) return null;
            if (bounds.Length == 2 && int.Parse(bounds[0]) > int.Parse(bounds[1])) return null;
            parts.Add(string.Join('-', bounds.Select(b => int.Parse(b).ToString())));
        }
        return parts.Count == 0 ? null : string.Join(',', parts);
    }
}

/// <summary>Small JSON file store with atomic replace.</summary>
public sealed class JsonStore<T>(string path, Func<T> fallback) where T : class
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };
    private readonly SemaphoreSlim _gate = new(1, 1);

    public T Load()
    {
        try
        {
            if (File.Exists(path))
                return JsonSerializer.Deserialize<T>(File.ReadAllText(path), Options) ?? fallback();
        }
        catch (JsonException)
        {
            // A damaged file must never prevent the app from starting.
            File.Copy(path, path + ".broken", true);
        }
        return fallback();
    }

    public async Task SaveAsync(T value)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + ".tmp";
            await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(value, Options)).ConfigureAwait(false);
            File.Move(temp, path, true);
        }
        finally
        {
            _gate.Release();
        }
    }
}

/// <summary>What the app learned about techniques, per network.</summary>
public sealed record AppState
{
    /// <summary>
    /// Bumped when results stored by an older version can no longer be trusted. 2.0.0 tested
    /// YouTube with a fixed technique on the video servers, so its verdicts are wrong. 2.0.1 and 2.0.2
    /// used a short handshake and ran some techniques without TCP timestamps, which broke them.
    /// 2.0.5 could store "failed" for alts that never ran because another bypass was open, and checked
    /// YouTube's site only on a fresh connection.
    /// </summary>
    public const int CurrentVersion = 4;

    /// <summary>Missing in files written by 2.0.0, which reads as 0.</summary>
    public int Version { get; init; }
    public Dictionary<string, NetworkMemory> Networks { get; init; } = new(StringComparer.Ordinal);

    public AppState Upgrade() => Version switch
    {
        >= CurrentVersion => this,
        3 => new AppState
        {
            Version = CurrentVersion,
            Networks = Networks.ToDictionary(n => n.Key, n => n.Value with
            {
                Verdicts = n.Value.Verdicts.Where(v => v.Key != TuneGroups.Youtube).ToDictionary(v => v.Key,
                    v => v.Value.Where(t => t.Value.Total > 0).ToDictionary(t => t.Key, t => t.Value, StringComparer.Ordinal), StringComparer.Ordinal),
                Recheck = n.Value.Recipe is null ? [] : [TuneGroups.Youtube],
            }, StringComparer.Ordinal)
        },
        // The chosen alts stay: the check after the start re-tunes whatever does not really work.
        2 => new AppState
        {
            Version = CurrentVersion,
            Networks = Networks.ToDictionary(n => n.Key, n => n.Value with
            {
                Verdicts = n.Value.Verdicts.Where(v => v.Key == TuneGroups.Voice).ToDictionary(v => v.Key, v => v.Value, StringComparer.Ordinal)
            }, StringComparer.Ordinal)
        },
        _ => new AppState { Version = CurrentVersion }
    };
}

public sealed record NetworkMemory
{
    public Recipe? Recipe { get; init; }
    public DateTimeOffset? TunedAt { get; init; }

    /// <summary>Groups whose alt has to pass a newer, stricter check once.</summary>
    public string[] Recheck { get; init; } = [];

    /// <summary>Results per tuning group, then per technique id.</summary>
    public Dictionary<string, Dictionary<string, TechniqueVerdict>> Verdicts { get; init; } = new(StringComparer.Ordinal);

    public IReadOnlyDictionary<string, TechniqueVerdict>? For(string group) => Verdicts.GetValueOrDefault(group);
}

public sealed record TechniqueVerdict(int Passed, int Total, double LatencyMs, DateTimeOffset TestedAt, string? Problem = null, double? Mbps = null)
{
    public double Ratio => Total == 0 ? 0 : (double)Passed / Total;
}

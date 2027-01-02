using System.Text.Json;
using System.Text.Json.Serialization;

namespace Rafferty2.Core;

/// <summary>A way of disguising one kind of traffic. Actions are Lua desync calls without the "--lua-desync=" prefix.</summary>
public sealed record Technique
{
    public required string Id { get; init; }

    [JsonPropertyName("name")] public required string RussianName { get; init; }
    [JsonPropertyName("nameEn")] public string? EnglishName { get; init; }
    [JsonPropertyName("about")] public string RussianAbout { get; init; } = "";
    [JsonPropertyName("aboutEn")] public string EnglishAbout { get; init; } = "";

    /// <summary>Alts are numbered, so most of them need no English name of their own.</summary>
    [JsonIgnore] public string Name => L.T(RussianName, EnglishName ?? RussianName.Replace("Альт", "Alt", StringComparison.Ordinal));
    [JsonIgnore] public string About => L.T(RussianAbout, EnglishAbout);

    /// <summary>Tuning groups this technique is offered to; empty means every group.</summary>
    public IReadOnlyList<string> Groups { get; init; } = [];

    /// <summary>Tuning groups that try this technique before the others.</summary>
    public IReadOnlyList<string> First { get; init; } = [];

    /// <summary>Extra engine options the technique needs, such as inline blobs.</summary>
    public IReadOnlyList<string> Globals { get; init; } = [];

    /// <summary>Calls applied to the connection before any payload (for example syndata).</summary>
    public IReadOnlyList<string> Pre { get; init; } = [];

    /// <summary>Calls for the TLS ClientHello.</summary>
    public IReadOnlyList<string> Tls { get; init; } = [];

    /// <summary>"same" to reuse <see cref="Tls"/> for plain HTTP; null for the default HTTP treatment.</summary>
    public string? Http { get; init; }

    /// <summary>Calls for UDP techniques (QUIC, voice, games).</summary>
    public IReadOnlyList<string> Actions { get; init; } = [];

    /// <summary>Voice: apply <see cref="Actions"/> to IP discovery and <see cref="StunActions"/> to STUN separately.</summary>
    public bool Split { get; init; }
    public IReadOnlyList<string> StunActions { get; init; } = [];

    /// <summary>Voice: protocols matched on the voice ports.</summary>
    public string? L7 { get; init; }

    /// <summary>Voice: UDP ports to watch instead of the usual voice ports.</summary>
    public string? Ports { get; init; }

    /// <summary>Games and voice: how many first packets to touch, as an --out-range value. Voice techniques with a range touch every payload type.</summary>
    public string? Range { get; init; }

    public bool OfferedTo(string group) => Groups.Count == 0 || Groups.Contains(group, StringComparer.Ordinal);

    public IEnumerable<string> AllCalls() => Pre.Concat(Tls).Concat(Actions).Concat(StunActions);
}

/// <summary>
/// Which technique handles each kind of traffic. <see cref="Video"/>, <see cref="YoutubeQuic"/> and
/// <see cref="Twitch"/> are empty in files written before 2.0.3; <see cref="TechniqueLibrary.Repair"/> fills them in.
/// </summary>
public sealed record Recipe(string Youtube, string Sites, string Quic, string Voice, string GameUdp, string Video = "", string YoutubeQuic = "", string Twitch = "")
{
    public string Describe(TechniqueLibrary library) =>
        L.T($"YouTube: {library.Tls(Youtube).Name}; видео: {library.Tls(Video).Name}; сайты: {library.Tls(Sites).Name}; голос: {library.Voice(Voice).Name}; Twitch: {library.Tls(Twitch).Name}", $"YouTube: {library.Tls(Youtube).Name}; video: {library.Tls(Video).Name}; sites: {library.Tls(Sites).Name}; voice: {library.Voice(Voice).Name}; Twitch: {library.Tls(Twitch).Name}");
}

public static class TuneGroups
{
    public const string Youtube = "youtube";
    /// <summary>YouTube's video servers. Providers often treat them differently from the site itself.</summary>
    public const string Video = "video";
    public const string Sites = "sites";
    public const string Voice = "voice";
    public const string Twitch = "twitch";

    /// <summary>Every group that is tuned and checked.</summary>
    public static readonly IReadOnlyList<string> All = [Youtube, Video, Sites, Voice, Twitch];

    /// <summary>Groups whose techniques come from the shared TLS list.</summary>
    public static readonly IReadOnlyList<string> Tls = [Youtube, Video, Sites, Twitch];
}

public sealed record TechniqueLibrary
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    /// <summary>
    /// The QUIC technique that blocks QUIC. It is the default for YouTube: a browser then opens video
    /// over TLS, where the result can be measured. A QUIC check would prove little, because a browser's
    /// first QUIC message is longer than any we can send, and providers judge exactly that message.
    /// </summary>
    public const string QuicOff = "quic-off";

    /// <summary>
    /// The entry that leaves traffic alone. Twitch is not blocked everywhere, and where it is not,
    /// a bypass can only break it, so this is its default and the first thing tuning tries.
    /// </summary>
    public const string AsIs = "as-is";

    public int Schema { get; init; }
    [JsonPropertyName("tls")] public IReadOnlyList<Technique> TlsTechniques { get; init; } = [];
    [JsonPropertyName("quic")] public IReadOnlyList<Technique> QuicTechniques { get; init; } = [];
    [JsonPropertyName("voice")] public IReadOnlyList<Technique> VoiceTechniques { get; init; } = [];
    [JsonPropertyName("gameUdp")] public IReadOnlyList<Technique> GameUdpTechniques { get; init; } = [];

    public Recipe Default => new(
        Candidates(TuneGroups.Youtube)[0].Id,
        Candidates(TuneGroups.Sites)[0].Id,
        QuicTechniques[0].Id,
        VoiceTechniques[0].Id,
        GameUdpTechniques[0].Id,
        Candidates(TuneGroups.Video).OrderByDescending(t => t.First.Contains(TuneGroups.Video)).First().Id,
        QuicOff,
        AsIs);

    public Technique Tls(string id) => Find(TlsTechniques, id, L.T("приём", "method"));
    public Technique Quic(string id) => Find(QuicTechniques, id, L.T("приём QUIC", "QUIC method"));
    public Technique Voice(string id) => Find(VoiceTechniques, id, L.T("приём для голоса", "voice method"));
    public Technique GameUdp(string id) => Find(GameUdpTechniques, id, L.T("приём для игр", "game method"));

    public IReadOnlyList<Technique> Candidates(string group) => group == TuneGroups.Voice
        ? VoiceTechniques
        : TlsTechniques.Where(t => t.OfferedTo(group)).ToArray();

    /// <summary>A technique of one tuning group by id.</summary>
    public Technique ForGroup(string group, string id) => group == TuneGroups.Voice ? Voice(id) : Tls(id);

    /// <summary>Replaces unknown ids (for example after an update removed a technique) with defaults.</summary>
    public Recipe Repair(Recipe? recipe)
    {
        var fallback = Default;
        if (recipe is null) return fallback;
        return new(
            Known(TlsTechniques, recipe.Youtube) && Tls(recipe.Youtube).OfferedTo(TuneGroups.Youtube) ? recipe.Youtube : fallback.Youtube,
            Known(TlsTechniques, recipe.Sites) && Tls(recipe.Sites).OfferedTo(TuneGroups.Sites) ? recipe.Sites : fallback.Sites,
            Known(QuicTechniques, recipe.Quic) ? recipe.Quic : fallback.Quic,
            Known(VoiceTechniques, recipe.Voice) ? recipe.Voice : fallback.Voice,
            Known(GameUdpTechniques, recipe.GameUdp) ? recipe.GameUdp : fallback.GameUdp,
            Video(recipe.Video) ?? Video(recipe.Youtube) ?? fallback.Video,
            Known(QuicTechniques, recipe.YoutubeQuic) ? recipe.YoutubeQuic : fallback.YoutubeQuic,
            Known(TlsTechniques, recipe.Twitch) && Tls(recipe.Twitch).OfferedTo(TuneGroups.Twitch) ? recipe.Twitch : fallback.Twitch);

        // Before 2.0.3 the video servers used the same technique as the site.
        string? Video(string id) => Known(TlsTechniques, id) && Tls(id).OfferedTo(TuneGroups.Video) ? id : null;
    }

    public static TechniqueLibrary LoadEmbedded()
    {
        using var stream = typeof(TechniqueLibrary).Assembly.GetManifestResourceStream("techniques.json")
            ?? throw new InvalidOperationException(L.T("Встроенная библиотека приёмов отсутствует.", "The built-in method library is missing."));
        return Parse(stream);
    }

    public static TechniqueLibrary Parse(Stream stream)
    {
        var library = JsonSerializer.Deserialize<TechniqueLibrary>(stream, Json) ?? throw new InvalidDataException(L.T("Библиотека приёмов пуста.", "The method library is empty."));
        library.Validate();
        return library;
    }

    private void Validate()
    {
        if (Schema != 2) throw new InvalidDataException(L.T($"Неподдерживаемая версия библиотеки приёмов: {Schema}.", $"Unsupported method library version: {Schema}."));
        if (QuicTechniques.Count == 0 || VoiceTechniques.Count == 0 || GameUdpTechniques.Count == 0)
            throw new InvalidDataException(L.T("В библиотеке нет приёмов для QUIC, голоса или игр.", "The library has no methods for QUIC, voice or games."));
        foreach (var group in TuneGroups.All)
            if (Candidates(group).Count == 0) throw new InvalidDataException(L.T($"Нет приёмов для группы {group}.", $"No methods for the group {group}."));

        if (!Known(QuicTechniques, QuicOff)) throw new InvalidDataException(L.T("В библиотеке нет приёма, выключающего QUIC.", "The library has no method that turns QUIC off."));
        if (!Known(TlsTechniques, AsIs)) throw new InvalidDataException(L.T("В библиотеке нет варианта «Без обхода».", "The library has no “No bypass” option."));

        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var technique in TlsTechniques.Concat(QuicTechniques).Concat(VoiceTechniques).Concat(GameUdpTechniques))
        {
            if (!ids.Add(technique.Id)) throw new InvalidDataException(L.T($"Повторяющийся id приёма: {technique.Id}.", $"Duplicate method id: {technique.Id}."));
            if (!technique.AllCalls().Any()) throw new InvalidDataException(L.T($"У приёма {technique.Id} нет действий.", $"The method {technique.Id} has no actions."));
            foreach (var call in technique.AllCalls())
                if (call.Length == 0 || call.StartsWith('-') || call.Any(c => char.IsWhiteSpace(c) || c == '"'))
                    throw new InvalidDataException(L.T($"{technique.Id}: недопустимое действие «{call}».", $"{technique.Id}: invalid action “{call}”."));
            foreach (var global in technique.Globals)
                if (!global.StartsWith("--", StringComparison.Ordinal) || global.Any(c => char.IsWhiteSpace(c) || c == '"'))
                    throw new InvalidDataException(L.T($"{technique.Id}: недопустимый параметр «{global}».", $"{technique.Id}: invalid option “{global}”."));
            foreach (var group in technique.Groups.Concat(technique.First))
                if (!TuneGroups.Tls.Contains(group)) throw new InvalidDataException(L.T($"{technique.Id}: неизвестная группа {group}.", $"{technique.Id}: unknown group {group}."));
            if (technique.Http is not null and not "same") throw new InvalidDataException(L.T($"{technique.Id}: http может быть только \"same\".", $"{technique.Id}: http can only be \"same\"."));
        }
        foreach (var technique in TlsTechniques)
            if (technique.Tls.Count == 0) throw new InvalidDataException(L.T($"{technique.Id}: нет действий для TLS.", $"{technique.Id}: no actions for TLS."));
        foreach (var technique in GameUdpTechniques)
            if (technique.Range is null) throw new InvalidDataException(L.T($"{technique.Id}: не указан диапазон пакетов.", $"{technique.Id}: no packet range."));
        foreach (var technique in VoiceTechniques)
            if (technique.Ports is not null && PortRanges.Normalize(technique.Ports) != technique.Ports)
                throw new InvalidDataException(L.T($"{technique.Id}: неверный список портов «{technique.Ports}».", $"{technique.Id}: invalid port list “{technique.Ports}”."));
    }

    private static bool Known(IEnumerable<Technique> list, string id) => list.Any(t => t.Id == id);

    private static Technique Find(IEnumerable<Technique> list, string id, string kind) =>
        list.FirstOrDefault(t => t.Id == id) ?? throw new KeyNotFoundException(L.T($"Не найден {kind} «{id}».", $"{kind} “{id}” not found."));
}

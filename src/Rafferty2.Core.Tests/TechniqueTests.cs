using System.Text.RegularExpressions;
using Rafferty2.Core;

namespace Rafferty2.Core.Tests;

/// <summary>
/// The engine silently ignores unknown arguments, so a typo in a technique would quietly weaken it.
/// These tests read the engine's own Lua code and check every call the app can produce against it.
/// </summary>
public sealed partial class TechniqueTests
{
    private static readonly string Runtime = FindRuntime();
    private static readonly TechniqueLibrary Library = TechniqueLibrary.LoadEmbedded();
    private static readonly HashSet<string> BuiltinBlobs = ["fake_default_tls", "fake_default_http", "fake_default_quic"];
    private static readonly HashSet<string> StandardArgs = ["payload", "dir", "repeats", "ip_id", "ip_id_conn"];

    [Fact]
    public void LibraryOffersSeveralTechniquesToEveryGroup()
    {
        Assert.True(Library.Candidates(TuneGroups.Youtube).Count >= 15);
        Assert.True(Library.Candidates(TuneGroups.Sites).Count >= 15);
        Assert.True(Library.VoiceTechniques.Count >= 4);
        Assert.Equal(Library.Default, Library.Repair(null));
    }

    [Fact]
    public void UnknownTechniqueIdsFallBackToDefaults()
    {
        var repaired = Library.Repair(new Recipe("gone", "syn-disorder", "quic-pair", "nope", "game-heavy"));
        Assert.Equal(Library.Default.Youtube, repaired.Youtube);
        Assert.Equal("syn-disorder", repaired.Sites);
        Assert.Equal("quic-pair", repaired.Quic);
        Assert.Equal(Library.Default.Voice, repaired.Voice);
        // A technique offered only to sites cannot be used for YouTube.
        Assert.Equal(Library.Default.Youtube, Library.Repair(repaired with { Youtube = "syn-disorder" }).Youtube);
    }

    public static TheoryData<string> AllCommands()
    {
        var data = new TheoryData<string>();
        var builder = new CommandBuilder(Library, @"C:\lua", @"C:\lists");
        var settings = new AppSettings { GameFilter = GameFilterMode.All, IpSet = IpSetMode.Loaded };
        foreach (var ws in Enum.GetValues<YoutubeWsMode>())
        {
            var count = new[] { Library.TlsTechniques.Count, Library.QuicTechniques.Count, Library.VoiceTechniques.Count, Library.GameUdpTechniques.Count }.Max();
            for (var i = 0; i < count; i++)
            {
                var youtube = Library.Candidates(TuneGroups.Youtube);
                var sites = Library.Candidates(TuneGroups.Sites);
                var recipe = new Recipe(youtube[i % youtube.Count].Id, sites[i % sites.Count].Id,
                    Library.QuicTechniques[i % Library.QuicTechniques.Count].Id, Library.VoiceTechniques[i % Library.VoiceTechniques.Count].Id,
                    Library.GameUdpTechniques[i % Library.GameUdpTechniques.Count].Id,
                    Library.Candidates(TuneGroups.Video)[i % Library.Candidates(TuneGroups.Video).Count].Id, Library.QuicTechniques[i % Library.QuicTechniques.Count].Id,
                    Library.Candidates(TuneGroups.Twitch)[i % Library.Candidates(TuneGroups.Twitch).Count].Id);
                // The command used while tuning differs: there every alt stands alone.
                foreach (var arg in new[] { false, true }.SelectMany(tuning => builder.Build(recipe, settings with { YoutubeWs = ws }, tuning))
                    .Where(a => a.StartsWith("--lua-desync=", StringComparison.Ordinal)).Distinct(StringComparer.Ordinal))
                    data.Add(arg["--lua-desync=".Length..]);
            }
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(AllCommands))]
    public void EveryCallIsUnderstoodByTheEngine(string call)
    {
        var parts = call.Split(':');
        Assert.Contains(parts[0], Functions.Value);
        foreach (var part in parts.Skip(1))
        {
            var name = part.Split('=', 2)[0];
            var value = part.Contains('=') ? part.Split('=', 2)[1] : null;
            Assert.True(Args.Value.Contains(name), $"«{call}»: движок не знает параметр «{name}».");
            if (name is "blob" or "seqovl_pattern" or "pattern")
                Assert.True(Blobs.Value.Contains(value!) || value!.StartsWith("0x", StringComparison.Ordinal), $"«{call}»: нет подделки «{value}».");
            if (name is "pos" or "midhost")
                Assert.All(value!.Split(','), marker => Assert.Matches(PositionMarker(), marker));
            if (name is "repeats" or "seqovl" or "increment" or "min" or "max" or "ip_ttl")
                Assert.True(int.TryParse(value, out _), $"«{call}»: «{name}» должен быть числом.");
        }
    }

    [Fact]
    public void BlobLoaderPointsAtShippedFiles()
    {
        var loader = File.ReadAllText(Path.Combine(Runtime, "lua", "rafferty-blobs.lua"));
        var files = LoaderEntry().Matches(loader).Select(m => m.Groups[2].Value).ToArray();
        Assert.NotEmpty(files);
        Assert.All(files, file => Assert.True(File.Exists(Path.Combine(Runtime, "bin", file)), $"Нет файла {file}."));
    }

    [Fact]
    public void TechniqueNamesAreUniqueAndPlain()
    {
        var all = Library.TlsTechniques.Concat(Library.QuicTechniques).Concat(Library.VoiceTechniques).Concat(Library.GameUdpTechniques).ToArray();
        Assert.Equal(all.Length, all.Select(t => t.Id).Distinct().Count());
        Assert.All(Library.TlsTechniques, t => Assert.False(string.IsNullOrWhiteSpace(t.About)));
        Assert.Equal(Library.TlsTechniques.Count, Library.TlsTechniques.Select(t => t.Name).Distinct().Count());
    }

    private static readonly Lazy<HashSet<string>> Functions = new(() =>
        LuaFiles().SelectMany(text => FunctionDefinition().Matches(text).Select(m => m.Groups[1].Value)).ToHashSet(StringComparer.Ordinal));

    private static readonly Lazy<HashSet<string>> Args = new(() =>
    {
        var names = LuaFiles().SelectMany(text => ArgUse().Matches(text).Select(m => m.Groups[1].Value)).ToHashSet(StringComparer.Ordinal);
        // Header-rewriting options are read through a shared table and documented in comments.
        var lib = File.ReadAllText(Path.Combine(Runtime, "lua", "engine-lib.lua"));
        names.UnionWith(DocumentedOption().Matches(lib).Select(m => m.Groups[1].Value));
        // Function arguments are documented as "-- arg : name=..." above each function.
        names.UnionWith(LuaFiles().SelectMany(text => DocumentedArg().Matches(text).Select(m => m.Groups[1].Value)));
        names.UnionWith(StandardArgs);
        return names;
    });

    private static readonly Lazy<HashSet<string>> Blobs = new(() =>
    {
        var loader = File.ReadAllText(Path.Combine(Runtime, "lua", "rafferty-blobs.lua"));
        var names = LoaderEntry().Matches(loader).Select(m => m.Groups[1].Value).ToHashSet(StringComparer.Ordinal);
        names.UnionWith(BuiltinBlobs);
        foreach (var global in Library.TlsTechniques.SelectMany(t => t.Globals).Append("--blob=gz:0x00000000"))
            if (global.StartsWith("--blob=", StringComparison.Ordinal)) names.Add(global["--blob=".Length..].Split(':')[0]);
        return names;
    });

    private static IEnumerable<string> LuaFiles() => Directory.EnumerateFiles(Path.Combine(Runtime, "lua"), "*.lua").Select(File.ReadAllText);

    private static string FindRuntime()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "runtime");
            if (Directory.Exists(Path.Combine(candidate, "lua"))) return candidate;
        }
        throw new DirectoryNotFoundException("Папка runtime не найдена.");
    }

    [GeneratedRegex(@"^function\s+([a-z0-9_]+)\s*\(\s*ctx\s*,\s*desync\s*\)", RegexOptions.Multiline)]
    private static partial Regex FunctionDefinition();

    [GeneratedRegex(@"desync\.arg\.([a-z0-9_]+)")]
    private static partial Regex ArgUse();

    [GeneratedRegex(@"^--\s+([a-z0-9_]+)(?:\[?=| - )", RegexOptions.Multiline)]
    private static partial Regex DocumentedOption();

    [GeneratedRegex(@"^--\s*arg\s*:\s*([a-z0-9_]+)", RegexOptions.Multiline)]
    private static partial Regex DocumentedArg();

    [GeneratedRegex(@"^\s*([A-Za-z0-9_]+)\s*=\s*""([^""]+\.bin)""", RegexOptions.Multiline)]
    private static partial Regex LoaderEntry();

    [GeneratedRegex(@"^(-?\d+|(host|endhost|sld|midsld|endsld|method|sniext)([+-]\d+)?)$")]
    private static partial Regex PositionMarker();
}

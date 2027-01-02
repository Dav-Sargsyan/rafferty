using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Rafferty2.Core;

namespace Rafferty2.Core.Tests;

/// <summary>The language is one for the whole program, so these tests must not run next to others.</summary>
[CollectionDefinition(nameof(LanguageTests), DisableParallelization = true)]
public sealed class LanguageCollection;

[Collection(nameof(LanguageTests))]
public sealed partial class LanguageTests : IDisposable
{
    public void Dispose() => L.Use(L.Russian);

    [Theory]
    [InlineData("ru-RU", "ru")]
    [InlineData("en-US", "en")]
    [InlineData("hy-AM", "en")]
    [InlineData("de-DE", "en")]
    public void ANewInstallationSpeaksTheLanguageOfWindows(string windows, string expected) =>
        Assert.Equal(expected, L.OfWindows(CultureInfo.GetCultureInfo(windows)));

    [Fact]
    public void SettingsFromBeforeEnglishStayRussian()
    {
        Assert.Equal("ru", JsonSerializer.Deserialize<AppSettings>("{}")!.Normalize().Language);
        Assert.Equal("ru", new AppSettings { Language = "xx" }.Normalize().Language);
        Assert.Equal("en", new AppSettings { Language = "en" }.Normalize().Language);
    }

    [Fact]
    public void AltsAndServicesAreNamedInEnglish()
    {
        var library = TechniqueLibrary.LoadEmbedded();
        var all = library.TlsTechniques.Concat(library.QuicTechniques).Concat(library.VoiceTechniques).Concat(library.GameUdpTechniques).ToArray();
        var russian = all.Select(t => t.Name).ToArray();
        L.Use(L.English);
        Assert.All(all, t =>
        {
            Assert.DoesNotMatch(Cyrillic(), t.Name + t.About);
            Assert.NotEqual("", t.About);
        });
        Assert.Equal("Alt 1", library.Tls("overlap").Name);
        Assert.Equal("No bypass", library.Tls(TechniqueLibrary.AsIs).Name);
        Assert.All(ProbeTargets.All, t => Assert.DoesNotMatch(Cyrillic(), t.ShownName));
        L.Use(L.Russian);
        Assert.Equal(russian, all.Select(t => t.Name));
        Assert.Contains("Альт 1", russian);
    }

    [Fact]
    public async Task NumbersFollowTheLanguage()
    {
        L.Use(L.English);
        Assert.Equal("35.5", await Task.Run(() => $"{35.5:0.0}"));
    }

    /// <summary>A Russian text in the code without its English half would be shown to English users as it is.</summary>
    [Fact]
    public void EveryRussianTextHasAnEnglishPair()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "Rafferty2.sln"))) root = root.Parent!;
        var files = new[] { "src/Rafferty2.Core", "src/Rafferty2.App", "ui/src" }
            .SelectMany(folder => Directory.EnumerateFiles(Path.Combine(root.FullName, folder), "*.*", SearchOption.AllDirectories))
            .Where(f => Path.GetExtension(f) is ".cs" or ".ts" or ".tsx" && !f.Contains(@"\obj\", StringComparison.Ordinal) && !f.Contains(@"\bin\", StringComparison.Ordinal));
        var missing = new List<string>();
        foreach (var file in files)
        {
            var text = Comments().Replace(File.ReadAllText(file), "");
            foreach (var (call, english) in Pairs(text))
                if (Cyrillic().IsMatch(english) && !english.Contains("Replace(\"Альт\", \"Alt\"", StringComparison.Ordinal)) missing.Add($"{Path.GetFileName(file)}: {call}");
            foreach (var (call, _) in Pairs(text).OrderByDescending(p => p.Call.Length)) text = text.Replace(call, "", StringComparison.Ordinal);
            missing.AddRange(text.Split('\n').Where(l => Cyrillic().IsMatch(l) && !Allowed.Any(l.Contains)).Select(l => $"{Path.GetFileName(file)}: {l.Trim()}"));
        }
        Assert.Empty(missing);
    }

    /// <summary>Names of languages, English names kept in a field of their own, and messages of Windows itself.</summary>
    private static readonly string[] Allowed = ["Язык / Language", "'Русский'", "EnglishName = ", "nameEn ??", "auth.Message", "io.Message", "new(\"internet\", "];

    /// <summary>Every call of t(…) and L.T(…) in full, with the part after its first argument.</summary>
    private static IEnumerable<(string Call, string English)> Pairs(string text)
    {
        foreach (Match start in Call().Matches(text))
        {
            var depth = 0;
            var comma = -1;
            var i = start.Index + start.Length - 1;
            for (; i < text.Length; i++)
            {
                if (text[i] is '"' or '\'' or '`') { i = SkipText(text, i); continue; }
                if (text[i] is '(' or '[' or '{') depth++;
                if (text[i] is ')' or ']' or '}' && --depth == 0) break;
                if (text[i] == ',' && depth == 1 && comma < 0) comma = i;
            }
            if (comma > 0) yield return (text[start.Index..(i + 1)], text[comma..i]);
        }
    }

    /// <summary>Jumps to the closing quote, over inserted expressions with quotes of their own.</summary>
    private static int SkipText(string text, int open)
    {
        var inserts = text[open] == '`' || open > 0 && text[open - 1] == '$';
        for (var i = open + 1; i < text.Length; i++)
        {
            if (text[i] == '\\') { i++; continue; }
            if (text[i] == text[open]) return i;
            if (!inserts || text[i] != '{') continue;
            var depth = 1;
            for (i++; depth > 0; i++)
            {
                if (text[i] is '"' or '`' || text[i] == '\'' && text[open] == '`') { i = SkipText(text, i); continue; }
                if (text[i] == '{') depth++;
                if (text[i] == '}') depth--;
            }
            i--;
        }
        return text.Length;
    }

    [GeneratedRegex("[А-Яа-яЁё]")] private static partial Regex Cyrillic();
    [GeneratedRegex(@"\b(?:L\.T|(?<![\w.])t)\(")] private static partial Regex Call();
    [GeneratedRegex(@"^\s*(?://|/?\*).*$", RegexOptions.Multiline)] private static partial Regex Comments();
}

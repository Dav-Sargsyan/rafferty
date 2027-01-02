using System.Globalization;

namespace Rafferty2.Core;

/// <summary>
/// The language of everything the program says. Every text is written as a pair, side by side, so
/// neither half can be forgotten: L.T("Готово.", "Done.").
/// </summary>
public static class L
{
    public const string Russian = "ru";
    public const string English = "en";

    public static string Code { get; private set; } = Russian;

    public static string T(string russian, string english) => Code == English ? english : russian;

    /// <summary>"1 server", "5 servers".</summary>
    public static string Count(int n, string one, string? many = null) => $"{n} {(n == 1 ? one : many ?? one + "s")}";

    /// <summary>The language Windows itself is shown in: Russian for a Russian system, otherwise English.</summary>
    public static string OfWindows(CultureInfo? windows = null) =>
        (windows ?? CultureInfo.CurrentUICulture).TwoLetterISOLanguageName == Russian ? Russian : English;

    public static string? Known(string? code) => code is Russian or English ? code : null;

    public static void Use(string code)
    {
        Code = Known(code) ?? Russian;
        // English text with "35,5 Mbps" would look like a mistake on a computer with Russian number formats.
        // Null is the format chosen in Windows. Only the default is set: a culture set on one thread would
        // live on in timers and tasks started from it after the language has changed again.
        CultureInfo.DefaultThreadCurrentCulture = Code == English ? CultureInfo.GetCultureInfo("en-US") : null;
    }
}

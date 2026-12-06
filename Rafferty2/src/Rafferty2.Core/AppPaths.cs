namespace Rafferty2.Core;

/// <summary>
/// File system layout. Everything lives under ProgramData: the app always runs
/// elevated, and the path stays ASCII-only even for Cyrillic user names, which
/// the cygwin-based engine does not handle reliably.
/// </summary>
public sealed class AppPaths
{
    public AppPaths(string root)
    {
        Root = root;
    }

    public static AppPaths Default { get; } = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Rafferty2"));

    public string Root { get; }
    public string Bin => Path.Combine(Root, "engine", "bin");
    public string Lua => Path.Combine(Root, "engine", "lua");
    public string Lists => Path.Combine(Root, "lists");
    public string Licenses => Path.Combine(Root, "licenses");
    public string Logs => Path.Combine(Root, "logs");
    public string Engine => Path.Combine(Bin, "rafferty-engine.exe");
    public string SettingsFile => Path.Combine(Root, "settings.json");
    public string StateFile => Path.Combine(Root, "state.json");
    public string RuntimeManifest => Path.Combine(Root, "engine", "manifest.json");
}

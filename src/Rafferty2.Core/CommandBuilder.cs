namespace Rafferty2.Core;

/// <summary>
/// Turns a recipe (one technique per kind of traffic) plus settings into the engine's argument list.
/// Profiles are emitted in a fixed order; the engine applies the first profile that matches a flow.
/// </summary>
public sealed class CommandBuilder(TechniqueLibrary library, string luaDir, string listsDir)
{
    public const string BaseTcpPorts = "80,443,2053,2083,2087,2096,8443";
    public const string BaseUdpPorts = "443,19294-19344,50000-50100";
    public const string VoicePorts = "19294-19344,50000-50100";
    public const string DiscordMediaPorts = "2053,2083,2087,2096,8443";

    /// <summary>HTTP treatment for techniques that only describe TLS.</summary>
    private static readonly IReadOnlyList<string> DefaultHttp = ["multisplit:pos=1:seqovl=681:seqovl_pattern=tls_google"];

    public static CommandBuilder For(TechniqueLibrary library, AppPaths paths) => new(library, paths.Lua, paths.Lists);

    public TechniqueLibrary Library => library;

    /// <summary>Other ways in for a video server that does not answer with the chosen alt, each built on a different idea.</summary>
    private static readonly string[] SpareVideo = ["twin-reverse", "scatter", "twin-md5", "twin"];
    private const int SpareTurns = 3;

    /// <param name="tuning">While tuning every alt is judged on its own, so frozen connections are not helped along.</param>
    public IReadOnlyList<string> Build(Recipe recipe, AppSettings settings, bool tuning = false)
    {
        var youtube = library.Tls(recipe.Youtube);
        var video = library.Tls(recipe.Video);
        var twitch = library.Tls(recipe.Twitch);
        var sites = library.Tls(recipe.Sites);
        var quic = library.Quic(recipe.Quic);
        var youtubeQuic = library.Quic(recipe.YoutubeQuic);
        var voice = library.Voice(recipe.Voice);
        var gameUdp = library.GameUdp(recipe.GameUdp);
        var gameTcpPorts = settings.GameFilter is GameFilterMode.Tcp or GameFilterMode.All ? settings.GameTcpPorts : null;
        var gameUdpPorts = settings.GameFilter is GameFilterMode.Udp or GameFilterMode.All ? settings.GameUdpPorts : null;
        var ipSet = settings.IpSet != IpSetMode.None;

        var args = new List<string>
        {
            $"--wf-tcp-out={Join(BaseTcpPorts, gameTcpPorts)}",
            $"--wf-udp-out={Join(Join(BaseUdpPorts, voice.Ports), gameUdpPorts)}",
        };

        var window = settings.YoutubeWs == YoutubeWsMode.On;
        if (window)
        {
            args.Add("--wf-tcp-empty=1");
            args.Add("--ipcache-hostname=1");
            args.Add(Lua("wssize-compensate.lua"));
            args.Add(Lua("wssize-retry.lua"));
        }

        args.AddRange(youtube.Globals.Concat(video.Globals).Concat(twitch.Globals).Concat(sites.Globals).Distinct(StringComparer.Ordinal));
        args.Add(Lua("rafferty-blobs.lua"));
        args.Add(Lua("engine-lib.lua"));
        args.Add(Lua("engine-desync.lua"));
        args.Add(Lua("rafferty-desync.lua"));

        // Shared exclusion templates imported by the profiles below.
        args.AddRange(["--template=i", $"--ipset-exclude={List(ListFiles.IpExclude)}", $"--ipset-exclude={List(ListFiles.MyIpExclude)}"]);
        args.AddRange(["--new", "--template=h", $"--hostlist-exclude={List(ListFiles.Exclude)}", $"--hostlist-exclude={List(ListFiles.MyExclude)}", "--import=i"]);

        // Video comes before everything else: its servers are also covered by the wider lists below.
        Profile(args, "YoutubeVideo", ["--filter-tcp=443", "--hostlist-domains=googlevideo.com"]);
        if (window)
            args.AddRange(["--payload=all", "--in-range=-s1", "--lua-desync=wssize_first_retry", "--lua-desync=wssize_compensate",
                "--in-range=x", "--lua-desync=wssize:wsize=1:scale=1"]);
        args.AddRange(Calls(video.Pre.Select(ZeroIpId)));
        if (settings.ReviveVideo && !tuning)
        {
            var turns = new[] { video }.Concat(SpareVideo.Where(id => id != video.Id).Take(SpareTurns).Select(library.Tls)).ToArray();
            args.Add("--payload=all");
            args.Add($"--lua-desync=revive:turns={turns.Length}");
            args.Add("--payload=tls_client_hello");
            args.AddRange(Calls(turns.SelectMany((t, i) => t.Tls.Select(c => Turn(i + 1, ZeroIpId(c))))));
        }
        else
        {
            args.Add("--payload=tls_client_hello");
            args.AddRange(Calls(video.Tls.Select(ZeroIpId)));
        }

        Profile(args, "YoutubeQuic", ["--filter-udp=443", $"--hostlist={List(ListFiles.Youtube)}"]);
        args.Add("--payload=quic_initial");
        args.AddRange(Calls(youtubeQuic.Actions));

        // Left alone, Twitch still needs its own profiles, or the lists below would pick it up by address.
        Profile(args, "TwitchQuic", ["--filter-udp=443", $"--hostlist={List(ListFiles.Twitch)}", "--import=h"]);
        args.Add("--payload=quic_initial");
        // With an alt in use browsers are sent over TLS, where the alt works.
        args.AddRange(Calls(twitch.Id == TechniqueLibrary.AsIs ? twitch.Tls : library.Quic(TechniqueLibrary.QuicOff).Actions));

        Profile(args, "Twitch", ["--filter-tcp=443", $"--hostlist={List(ListFiles.Twitch)}", "--import=h"]);
        args.AddRange(Calls(twitch.Pre));
        args.Add("--payload=tls_client_hello");
        args.AddRange(Calls(twitch.Tls));

        Profile(args, "Quic", ["--filter-udp=443", $"--hostlist={List(ListFiles.Sites)}", $"--hostlist={List(ListFiles.MySites)}", "--import=h"]);
        args.Add("--payload=quic_initial");
        args.AddRange(Calls(quic.Actions));

        Profile(args, "Voice", [$"--filter-udp={voice.Ports ?? VoicePorts}", $"--filter-l7={voice.L7 ?? "discord,stun"}"]);
        if (voice.Range is not null)
        {
            // Packets the engine does not recognise only reach the technique with payload=all.
            args.Add($"--out-range={voice.Range}");
            args.Add("--payload=all");
            args.AddRange(Calls(voice.Actions));
        }
        else if (voice.Split)
        {
            args.Add("--payload=discord_ip_discovery");
            args.AddRange(Calls(voice.Actions));
            args.Add("--payload=stun");
            args.AddRange(Calls(voice.StunActions));
        }
        else
        {
            args.Add("--payload=discord_ip_discovery,stun");
            args.AddRange(Calls(voice.Actions));
        }

        Profile(args, "DiscordMedia", [$"--filter-tcp={DiscordMediaPorts}", "--hostlist-domains=discord.media"]);
        args.AddRange(Calls(sites.Pre));
        args.Add("--payload=tls_client_hello");
        args.AddRange(Calls(sites.Tls));

        Profile(args, "Youtube", ["--filter-tcp=443", $"--hostlist={List(ListFiles.Youtube)}"]);
        args.AddRange(Calls(youtube.Pre.Select(ZeroIpId)));
        args.Add("--payload=tls_client_hello");
        args.AddRange(Calls(youtube.Tls.Select(ZeroIpId)));

        Profile(args, "Sites", ["--filter-tcp=80,443", $"--hostlist={List(ListFiles.Sites)}", $"--hostlist={List(ListFiles.MySites)}", "--import=h"]);
        AddTcpTechnique(args, sites);

        if (ipSet)
        {
            Profile(args, "IpQuic", ["--filter-udp=443", $"--ipset={List(ListFiles.IpActive)}", "--import=h"]);
            args.Add("--payload=quic_initial");
            args.AddRange(Calls(quic.Actions));

            Profile(args, "IpSites", ["--filter-tcp=80,443,8443", $"--ipset={List(ListFiles.IpActive)}", "--import=h"]);
            AddTcpTechnique(args, sites);
        }

        // Game servers are only reachable through an IP list; without IPSet use the bundled ranges.
        var gameIps = List(ipSet ? ListFiles.IpActive : ListFiles.IpRanges);
        if (gameTcpPorts is not null)
        {
            Profile(args, "GameTcp", [$"--filter-tcp={gameTcpPorts}", $"--ipset={gameIps}", "--import=i"]);
            args.AddRange(["--out-range=-n3", "--payload=all", "--lua-desync=multisplit:pos=1:seqovl=568:seqovl_pattern=tls_4pda:payload=all"]);
        }
        if (gameUdpPorts is not null)
        {
            Profile(args, "GameUdp", [$"--filter-udp={gameUdpPorts}", $"--ipset={gameIps}", "--import=i"]);
            args.Add($"--out-range={gameUdp.Range}");
            args.Add("--payload=all");
            args.AddRange(Calls(gameUdp.Actions));
        }
        return args;
    }

    private static void AddTcpTechnique(List<string> args, Technique technique)
    {
        args.AddRange(Calls(technique.Pre));
        if (technique.Http == "same")
        {
            args.Add("--payload=tls_client_hello,http_req");
            args.AddRange(Calls(technique.Tls));
        }
        else
        {
            args.Add("--payload=tls_client_hello");
            args.AddRange(Calls(technique.Tls));
            args.Add("--payload=http_req");
            args.AddRange(Calls(DefaultHttp));
        }
    }

    private static void Profile(List<string> args, string name, IEnumerable<string> match)
    {
        args.Add("--new");
        args.Add($"--name={name}");
        args.AddRange(match);
    }

    private static IEnumerable<string> Calls(IEnumerable<string> calls) => calls.Select(c => $"--lua-desync={c}");

    /// <summary>Wraps a call so that it runs only on its turn; see "revive" in rafferty-desync.lua.</summary>
    internal static string Turn(int number, string call) => $"turn:n={number}:run={call}";

    /// <summary>YouTube's servers accept zeroed IP ids, which makes injected packets harder to tell apart.</summary>
    internal static string ZeroIpId(string call) => call.Contains("ip_id=", StringComparison.Ordinal) ? call : call + ":ip_id=zero";

    private string Lua(string module) => $"--lua-init=@{Path.Combine(luaDir, module)}";

    private string List(string name) => Path.Combine(listsDir, name);

    private static string Join(string basePorts, string? extra) => extra is null ? basePorts : $"{basePorts},{extra}";

    /// <summary>Quotes an argument list the way CreateProcess parses it, for logs and copy-paste.</summary>
    public static string Format(string executable, IEnumerable<string> args) =>
        string.Join(' ', new[] { executable }.Concat(args).Select(Quote));

    private static string Quote(string value) =>
        value.Length > 0 && !value.Any(char.IsWhiteSpace) ? value : $"\"{value}\"";
}

/// <summary>File names of the host and IP lists inside the lists folder.</summary>
public static class ListFiles
{
    public const string Sites = "sites.txt";
    public const string Youtube = "youtube.txt";
    public const string Twitch = "twitch.txt";
    public const string Exclude = "exclude.txt";
    public const string IpExclude = "ip-exclude.txt";
    public const string IpRanges = "ip-ranges.txt";
    public const string IpActive = "ip-active.txt";
    public const string MySites = "my-sites.txt";
    public const string MyExclude = "my-exclude.txt";
    public const string MyIpExclude = "my-ip-exclude.txt";
}

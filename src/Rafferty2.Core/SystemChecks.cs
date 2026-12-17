using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Win32;

namespace Rafferty2.Core;

public enum CheckSeverity { Ok, Info, Warning, Problem }

/// <summary>One finding, written for people who do not know networking terms.</summary>
public sealed record SystemCheck(string Id, string Title, CheckSeverity Severity, string Detail, string? FixLabel = null);

/// <summary>
/// Looks for the usual reasons a bypass silently fails on Windows and fixes the ones that can be fixed
/// safely: stopped filtering service, another bypass, a proxy, hosts overrides, DNS spoofing.
/// </summary>
public sealed class SystemChecks(AppPaths paths)
{
    private static readonly (string Process, string Name)[] Interfering =
    [
        ("AdguardSvc", "AdGuard"),
        ("KillerNetworkService", "Killer Network Service"),
        ("IntelConnectivityNetworkService", "Intel Connectivity Network Service"),
        ("SmartByteNetworkService", "SmartByte"),
        ("TracSrvWrapper", "Check Point Endpoint"),
        ("vsmon", "ZoneAlarm"),
        // Game route optimisers send game and Discord voice traffic through their own servers.
        ("ExitLag", "ExitLag"),
        ("NoPing", "NoPing"),
    ];

    private static readonly string[] ForeignEngines = ["winws", "winws2", "goodbyedpi"];
    private static readonly string[] ForeignServices = ["zapret", "winws1", "winws2", "GoodbyeDPI"];
    private static readonly string[] SecureDns = ["1.1.1.1", "1.0.0.1"];
    private static readonly string[] HostsKeywords = ["youtube", "youtu.be", "discord", "googlevideo", "ytimg", "twitch", "ttvnw", "jtvnw", "live-video.net"];

    private string HostsPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "drivers", "etc", "hosts");

    public async Task<IReadOnlyList<SystemCheck>> RunAsync(CancellationToken token = default)
    {
        var checks = new List<SystemCheck>
        {
            WindowsSystem.IsAdministrator()
                ? new("admin", "Права администратора", CheckSeverity.Ok, "Есть")
                : new("admin", "Права администратора", CheckSeverity.Problem, "Без них Rafferty не может обходить блокировки. Перезапустите программу — Windows спросит разрешение.", "Перезапустить"),
            WindowsSystem.QueryService("BFE") == ServiceStatus.Running
                ? new("bfe", "Служба фильтрации Windows", CheckSeverity.Ok, "Работает")
                : new("bfe", "Служба фильтрации Windows", CheckSeverity.Problem, "Служба «Base Filtering Engine» выключена, без неё обход не работает.", "Запустить"),
        };

        var foreign = Engine.FindForeignEngines(paths.Engine);
        var services = ForeignServices.Where(s => WindowsSystem.QueryService(s) == ServiceStatus.Running).ToArray();
        checks.Add(foreign.Count == 0 && services.Length == 0
            ? new("foreign", "Другие программы обхода", CheckSeverity.Ok, "Не найдены")
            : new("foreign", "Другие программы обхода", CheckSeverity.Problem,
                $"Работает {string.Join(", ", foreign.Concat(services))}. Две программы обхода мешают друг другу.", "Закрыть их"));

        var interfering = Interfering.Where(i => Process.GetProcessesByName(i.Process).Length > 0).Select(i => i.Name).ToArray();
        checks.Add(interfering.Length == 0
            ? new("interfering", "Программы, которые могут мешать", CheckSeverity.Ok, "Не найдены")
            : new("interfering", "Программы, которые могут мешать", CheckSeverity.Warning,
                $"Запущен {string.Join(", ", interfering)}. Если сайты не открываются, временно выключите его."));

        checks.Add(Proxy());
        checks.Add(await DnsAsync(token).ConfigureAwait(false));
        checks.Add(Hosts());
        checks.Add(await TcpTimestampsAsync(token).ConfigureAwait(false));
        checks.Add(Vpn());
        return checks;
    }

    public async Task<string> FixAsync(string id, CancellationToken token = default)
    {
        switch (id)
        {
            case "bfe":
                var (bfe, _) = await WindowsSystem.RunAsync("net", "start BFE", token).ConfigureAwait(false);
                return bfe == 0 ? "Служба фильтрации запущена." : "Не удалось запустить службу фильтрации. Перезагрузите компьютер.";
            case "foreign":
                var stopped = 0;
                foreach (var name in ForeignEngines)
                {
                    foreach (var process in Process.GetProcessesByName(name))
                    {
                        using (process)
                        {
                            try
                            {
                                if (string.Equals(process.MainModule?.FileName, paths.Engine, StringComparison.OrdinalIgnoreCase)) continue;
                                process.Kill(true);
                                stopped++;
                            }
                            catch (Exception) { }
                        }
                    }
                }
                stopped += ForeignServices.Count(WindowsSystem.StopService);
                return stopped == 0 ? "Не удалось закрыть другие программы обхода. Закройте их вручную." : "Другие программы обхода закрыты. Чтобы они не запускались снова, удалите их.";
            case "proxy":
                using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Internet Settings", writable: true))
                    key?.SetValue("ProxyEnable", 0, RegistryValueKind.DWord);
                return "Прокси выключен.";
            case "dns":
                return await EnableSecureDnsAsync(token).ConfigureAwait(false);
            case "dns-reset":
                foreach (var adapter in ActiveAdapters())
                    await WindowsSystem.RunAsync("netsh", $"interface ipv4 set dnsservers name=\"{adapter.Name}\" source=dhcp", token).ConfigureAwait(false);
                await WindowsSystem.RunAsync("ipconfig", "/flushdns", token).ConfigureAwait(false);
                return "DNS снова выдаёт провайдер.";
            case "hosts":
                return FixHosts();
            case "tcp-timestamps":
                var (code, _) = await WindowsSystem.RunAsync("netsh", "interface tcp set global timestamps=enabled", token).ConfigureAwait(false);
                return code == 0 ? "Настройка TCP включена." : "Не удалось включить настройку TCP.";
            default:
                throw new ArgumentException($"Для «{id}» нет исправления.");
        }
    }

    private static SystemCheck Proxy()
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Internet Settings");
        var enabled = key?.GetValue("ProxyEnable") is int value && value == 1;
        var server = key?.GetValue("ProxyServer") as string;
        return enabled
            ? new("proxy", "Прокси", CheckSeverity.Warning, $"Включён прокси {server}. Браузер идёт через него, а не через Rafferty.", "Выключить")
            : new("proxy", "Прокси", CheckSeverity.Ok, "Выключен");
    }

    /// <summary>
    /// Compares what Windows resolves with an encrypted lookup through Cloudflare. A provider that
    /// answers with a local stub address or "no such site" for YouTube or Discord is spoofing DNS.
    /// </summary>
    private static async Task<SystemCheck> DnsAsync(CancellationToken token)
    {
        const string title = "Адреса сайтов (DNS)";
        if (UsesSecureDns())
            return new("dns-reset", title, CheckSeverity.Ok, "Используется безопасный DNS Cloudflare.", "Вернуть как было");
        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            foreach (var name in new[] { "www.youtube.com", "discord.com" })
            {
                var trusted = await ResolveOverHttpsAsync(client, name, token).ConfigureAwait(false);
                if (trusted.Count == 0) continue;
                IPAddress[] system;
                try { system = await Dns.GetHostAddressesAsync(name, AddressFamily.InterNetwork, token).ConfigureAwait(false); }
                catch (SocketException) { system = []; }
                if (system.Length == 0 || system.All(IsBogus))
                    return new("dns", title, CheckSeverity.Problem, $"Провайдер подменяет адрес {name}. Включите безопасный DNS — это решает проблему.", "Включить безопасный DNS");
            }
            return new("dns", title, CheckSeverity.Ok, "Провайдер не подменяет адреса.");
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException)
        {
            if (token.IsCancellationRequested) throw;
            return new("dns", title, CheckSeverity.Info, "Не удалось проверить.", null);
        }
    }

    internal static bool IsBogus(IPAddress address)
    {
        var b = address.GetAddressBytes();
        if (b.Length != 4) return false;
        return b[0] is 0 or 10 or 127
            || (b[0] == 192 && b[1] == 168)
            || (b[0] == 172 && b[1] is >= 16 and <= 31)
            || (b[0] == 100 && b[1] is >= 64 and <= 127)
            || (b[0] == 169 && b[1] == 254);
    }

    private static async Task<IReadOnlyList<IPAddress>> ResolveOverHttpsAsync(HttpClient client, string name, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://1.1.1.1/dns-query?name={Uri.EscapeDataString(name)}&type=A");
        request.Headers.Accept.ParseAdd("application/dns-json");
        using var response = await client.SendAsync(request, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token).ConfigureAwait(false));
        if (!json.RootElement.TryGetProperty("Answer", out var answers)) return [];
        return answers.EnumerateArray()
            .Where(a => a.GetProperty("type").GetInt32() == 1)
            .Select(a => IPAddress.TryParse(a.GetProperty("data").GetString(), out var ip) ? ip : null)
            .OfType<IPAddress>()
            .ToArray();
    }

    private static bool UsesSecureDns() => ActiveAdapters()
        .SelectMany(a => a.GetIPProperties().DnsAddresses)
        .Any(d => SecureDns.Contains(d.ToString()));

    private static IEnumerable<NetworkInterface> ActiveAdapters() => NetworkInterface.GetAllNetworkInterfaces()
        .Where(n => n.OperationalStatus == OperationalStatus.Up
                 && n.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel or NetworkInterfaceType.Ppp)
                 && n.GetIPProperties().GatewayAddresses.Count > 0);

    private static async Task<string> EnableSecureDnsAsync(CancellationToken token)
    {
        var adapters = ActiveAdapters().ToArray();
        if (adapters.Length == 0) return "Нет активного подключения к сети.";
        var changed = 0;
        foreach (var adapter in adapters)
        {
            var (code, _) = await WindowsSystem.RunAsync("netsh", $"interface ipv4 set dnsservers name=\"{adapter.Name}\" source=static address=1.1.1.1 register=primary validate=no", token).ConfigureAwait(false);
            if (code != 0) continue;
            await WindowsSystem.RunAsync("netsh", $"interface ipv4 add dnsservers name=\"{adapter.Name}\" address=1.0.0.1 index=2 validate=no", token).ConfigureAwait(false);
            changed++;
        }
        // Windows 11 can also encrypt DNS to these servers; older systems simply skip this step.
        foreach (var server in SecureDns)
            await WindowsSystem.RunAsync("netsh", $"dns add encryption server={server} dohtemplate=https://cloudflare-dns.com/dns-query autoupgrade=yes udpfallback=no", token).ConfigureAwait(false);
        await WindowsSystem.RunAsync("ipconfig", "/flushdns", token).ConfigureAwait(false);
        return changed > 0 ? "Включён безопасный DNS Cloudflare." : "Не удалось изменить DNS.";
    }

    private SystemCheck Hosts()
    {
        try
        {
            var hits = ReadHostsLines().Select(l => l.Trim()).Where(IsBlockingHostsLine).Take(3).ToArray();
            return hits.Length == 0
                ? new("hosts", "Файл hosts", CheckSeverity.Ok, "Ничего лишнего")
                : new("hosts", "Файл hosts", CheckSeverity.Warning, $"В нём есть строки для YouTube, Discord или Twitch, они мешают: {string.Join("; ", hits)}", "Убрать эти строки");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ex is FileNotFoundException or DirectoryNotFoundException
                ? new("hosts", "Файл hosts", CheckSeverity.Ok, "Файла нет — ничего не мешает")
                : new("hosts", "Файл hosts", CheckSeverity.Info, "Не удалось прочитать: файл закрыт антивирусом или другой программой");
        }
    }

    /// <summary>Antivirus and hosts editors often keep the file open, so it is read without locking them out.</summary>
    private List<string> ReadHostsLines()
    {
        using var stream = new FileStream(HostsPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        var lines = new List<string>();
        while (reader.ReadLine() is { } line) lines.Add(line);
        return lines;
    }

    private static bool IsBlockingHostsLine(string line) =>
        line.Length > 0 && !line.StartsWith('#') && HostsKeywords.Any(k => line.Contains(k, StringComparison.OrdinalIgnoreCase));

    /// <summary>Comments out the offending lines after keeping a copy of the original file.</summary>
    private string FixHosts()
    {
        var lines = ReadHostsLines().ToArray();
        File.Copy(HostsPath, HostsPath + ".rafferty-backup", true);
        var changed = 0;
        for (var i = 0; i < lines.Length; i++)
        {
            if (!IsBlockingHostsLine(lines[i].Trim())) continue;
            lines[i] = "# rafferty: " + lines[i];
            changed++;
        }
        File.WriteAllLines(HostsPath, lines);
        return $"Строк убрано: {changed}. Копия старого файла — hosts.rafferty-backup.";
    }

    /// <summary>
    /// Switches TCP timestamps on. Windows leaves them off by default, and several techniques mark
    /// their decoys with a stale timestamp. Returns true when the setting was changed.
    /// </summary>
    public static async Task<bool> EnableTimestampsAsync(CancellationToken token = default)
    {
        var (_, output) = await WindowsSystem.RunAsync("netsh", "interface tcp show global", token).ConfigureAwait(false);
        if (ParseTimestamps(output) != false) return false;
        var (code, _) = await WindowsSystem.RunAsync("netsh", "interface tcp set global timestamps=enabled", token).ConfigureAwait(false);
        return code == 0;
    }

    private static async Task<SystemCheck> TcpTimestampsAsync(CancellationToken token)
    {
        const string title = "Настройка TCP";
        try
        {
            var (_, output) = await WindowsSystem.RunAsync("netsh", "interface tcp show global", token).ConfigureAwait(false);
            return ParseTimestamps(output) switch
            {
                true => new("tcp-timestamps", title, CheckSeverity.Ok, "В порядке"),
                false => new("tcp-timestamps", title, CheckSeverity.Warning, "Выключены метки времени, которые нужны части способов обхода.", "Включить"),
                null => new("tcp-timestamps", title, CheckSeverity.Info, "Не удалось проверить"),
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new("tcp-timestamps", title, CheckSeverity.Info, "Не удалось проверить");
        }
    }

    /// <summary>
    /// Reads the timestamps row of "netsh interface tcp show global". The label is localized
    /// ("Timestamps", "Метки времени RFC 1323") but always mentions RFC 1323 or timestamps,
    /// and the value itself stays English: enabled, disabled or allowed.
    /// </summary>
    internal static bool? ParseTimestamps(string output)
    {
        var line = output.Split('\n').FirstOrDefault(l =>
            l.Contains("RFC 1323", StringComparison.OrdinalIgnoreCase) || l.Contains("timestamp", StringComparison.OrdinalIgnoreCase));
        var colon = line?.LastIndexOf(':') ?? -1;
        if (line is null || colon < 0) return null;
        var value = line[(colon + 1)..].Trim();
        return value.Length == 0 ? null : value.Equals("enabled", StringComparison.OrdinalIgnoreCase);
    }

    private static readonly string[] VpnMarks = ["TAP", "WireGuard", "Wintun", "VPN", "OpenVPN", "Outline", "AmneziaWG", "sing-box", "Xray", "Hiddify"];

    /// <summary>Virtual LANs for games and remote access: they never carry the internet, so they do not matter here.</summary>
    private static readonly string[] LanOnlyMarks = ["Radmin", "Hamachi", "ZeroTier", "Tailscale", "ExitLag", "VirtualBox", "VMware", "Hyper-V"];

    /// <summary>
    /// A VPN only matters when the internet actually goes through it. Many people keep a game LAN
    /// such as Radmin VPN switched on, which does not touch YouTube or Discord at all.
    /// </summary>
    private static SystemCheck Vpn()
    {
        var adapters = NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up)
            // Windows also lists driver filters bound to an adapter ("…-QoS Packet Scheduler-0000"); they are not adapters.
            .Where(n => !n.Name.Contains("Filter", StringComparison.OrdinalIgnoreCase) && !n.Name.Contains("Scheduler", StringComparison.OrdinalIgnoreCase))
            .Where(n => n.NetworkInterfaceType == NetworkInterfaceType.Ppp
                     || VpnMarks.Any(m => n.Description.Contains(m, StringComparison.OrdinalIgnoreCase) || n.Name.Contains(m, StringComparison.OrdinalIgnoreCase)))
            .ToArray();
        if (adapters.Length == 0) return new("vpn", "VPN", CheckSeverity.Ok, "Выключен");

        var internet = InternetAdapter();
        var carrying = adapters.FirstOrDefault(n => n.Id == internet?.Id);
        if (carrying is not null && !IsLanOnly(carrying))
            return new("vpn", "VPN", CheckSeverity.Info, $"Интернет идёт через {carrying.Name}. Пока он включён, Rafferty не нужен, а проверка показывает работу VPN, а не обхода.");

        var names = string.Join(", ", adapters.Select(n => n.Name).Distinct(StringComparer.OrdinalIgnoreCase));
        return new("vpn", "VPN", CheckSeverity.Ok, $"Есть {names}, но интернет идёт мимо — не мешает");
    }

    private static bool IsLanOnly(NetworkInterface n) =>
        LanOnlyMarks.Any(m => n.Description.Contains(m, StringComparison.OrdinalIgnoreCase) || n.Name.Contains(m, StringComparison.OrdinalIgnoreCase));

    /// <summary>The adapter Windows would use to reach the internet. Connecting a UDP socket sends nothing.</summary>
    private static NetworkInterface? InternetAdapter()
    {
        try
        {
            using var socket = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork, System.Net.Sockets.SocketType.Dgram, System.Net.Sockets.ProtocolType.Udp);
            socket.Connect(System.Net.IPAddress.Parse("1.1.1.1"), 53);
            var local = ((System.Net.IPEndPoint)socket.LocalEndPoint!).Address;
            return NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(n =>
                n.GetIPProperties().UnicastAddresses.Any(a => a.Address.Equals(local)));
        }
        catch (Exception ex) when (ex is System.Net.Sockets.SocketException or NetworkInformationException)
        {
            return null;
        }
    }
}

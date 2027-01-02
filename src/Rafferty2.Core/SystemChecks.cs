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
                ? new("admin", L.T("Права администратора", "Administrator rights"), CheckSeverity.Ok, L.T("Есть", "Granted"))
                : new("admin", L.T("Права администратора", "Administrator rights"), CheckSeverity.Problem, L.T("Без них Rafferty не может обходить блокировки. Перезапустите программу — Windows спросит разрешение.", "Rafferty can’t bypass blocks without them. Restart the program and Windows will ask for permission."), L.T("Перезапустить", "Restart")),
            WindowsSystem.QueryService("BFE") == ServiceStatus.Running
                ? new("bfe", L.T("Служба фильтрации Windows", "Windows filtering service"), CheckSeverity.Ok, L.T("Работает", "Running"))
                : new("bfe", L.T("Служба фильтрации Windows", "Windows filtering service"), CheckSeverity.Problem, L.T("Служба «Base Filtering Engine» выключена, без неё обход не работает.", "The Base Filtering Engine service is off, and the bypass doesn’t work without it."), L.T("Запустить", "Start")),
        };

        var foreign = Engine.FindForeignEngines(paths.Engine);
        var services = ForeignServices.Where(s => WindowsSystem.QueryService(s) == ServiceStatus.Running).ToArray();
        checks.Add(foreign.Count == 0 && services.Length == 0
            ? new("foreign", L.T("Другие программы обхода", "Other bypass programs"), CheckSeverity.Ok, L.T("Не найдены", "None found"))
            : new("foreign", L.T("Другие программы обхода", "Other bypass programs"), CheckSeverity.Problem,
                L.T($"Работает {string.Join(", ", foreign.Concat(services))}. Две программы обхода мешают друг другу.", $"Running: {string.Join(", ", foreign.Concat(services))}. Two bypass programs get in each other’s way."), L.T("Закрыть их", "Close them")));

        var interfering = Interfering.Where(i => Process.GetProcessesByName(i.Process).Length > 0).Select(i => i.Name).ToArray();
        checks.Add(interfering.Length == 0
            ? new("interfering", L.T("Программы, которые могут мешать", "Programs that may interfere"), CheckSeverity.Ok, L.T("Не найдены", "None found"))
            : new("interfering", L.T("Программы, которые могут мешать", "Programs that may interfere"), CheckSeverity.Warning,
                L.T($"Запущен {string.Join(", ", interfering)}. Если сайты не открываются, временно выключите его.", $"Running: {string.Join(", ", interfering)}. If sites won’t open, turn it off for a while.")));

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
                return bfe == 0 ? L.T("Служба фильтрации запущена.", "The filtering service is running.") : L.T("Не удалось запустить службу фильтрации. Перезагрузите компьютер.", "Couldn’t start the filtering service. Restart the computer.");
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
                return stopped == 0 ? L.T("Не удалось закрыть другие программы обхода. Закройте их вручную.", "Couldn’t close the other bypass programs. Close them yourself.") : L.T("Другие программы обхода закрыты. Чтобы они не запускались снова, удалите их.", "The other bypass programs are closed. Uninstall them to keep them from starting again.");
            case "proxy":
                using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Internet Settings", writable: true))
                    key?.SetValue("ProxyEnable", 0, RegistryValueKind.DWord);
                return L.T("Прокси выключен.", "The proxy is off.");
            case "dns":
                return await EnableSecureDnsAsync(token).ConfigureAwait(false);
            case "dns-reset":
                foreach (var adapter in ActiveAdapters())
                    await WindowsSystem.RunAsync("netsh", $"interface ipv4 set dnsservers name=\"{adapter.Name}\" source=dhcp", token).ConfigureAwait(false);
                await WindowsSystem.RunAsync("ipconfig", "/flushdns", token).ConfigureAwait(false);
                return L.T("DNS снова выдаёт провайдер.", "DNS comes from your provider again.");
            case "hosts":
                return FixHosts();
            case "tcp-timestamps":
                var (code, _) = await WindowsSystem.RunAsync("netsh", "interface tcp set global timestamps=enabled", token).ConfigureAwait(false);
                return code == 0 ? L.T("Настройка TCP включена.", "The TCP setting is on.") : L.T("Не удалось включить настройку TCP.", "Couldn’t turn the TCP setting on.");
            default:
                throw new ArgumentException(L.T($"Для «{id}» нет исправления.", $"There is no fix for “{id}”."));
        }
    }

    private static SystemCheck Proxy()
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Internet Settings");
        var enabled = key?.GetValue("ProxyEnable") is int value && value == 1;
        var server = key?.GetValue("ProxyServer") as string;
        return enabled
            ? new("proxy", L.T("Прокси", "Proxy"), CheckSeverity.Warning, L.T($"Включён прокси {server}. Браузер идёт через него, а не через Rafferty.", $"The proxy {server} is on. Your browser goes through it instead of Rafferty."), L.T("Выключить", "Turn off"))
            : new("proxy", L.T("Прокси", "Proxy"), CheckSeverity.Ok, L.T("Выключен", "Off"));
    }

    /// <summary>
    /// Compares what Windows resolves with an encrypted lookup through Cloudflare. A provider that
    /// answers with a local stub address or "no such site" for YouTube or Discord is spoofing DNS.
    /// </summary>
    private static async Task<SystemCheck> DnsAsync(CancellationToken token)
    {
        var title = L.T("Адреса сайтов (DNS)", "Site addresses (DNS)");
        if (UsesSecureDns())
            return new("dns-reset", title, CheckSeverity.Ok, L.T("Используется безопасный DNS Cloudflare.", "Cloudflare’s secure DNS is in use."), L.T("Вернуть как было", "Undo"));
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
                    return new("dns", title, CheckSeverity.Problem, L.T($"Провайдер подменяет адрес {name}. Включите безопасный DNS — это решает проблему.", $"Your provider forges the address of {name}. Secure DNS solves this."), L.T("Включить безопасный DNS", "Turn on secure DNS"));
            }
            return new("dns", title, CheckSeverity.Ok, L.T("Провайдер не подменяет адреса.", "Your provider doesn’t forge addresses."));
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException)
        {
            if (token.IsCancellationRequested) throw;
            return new("dns", title, CheckSeverity.Info, L.T("Не удалось проверить.", "Couldn’t check."), null);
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
        if (adapters.Length == 0) return L.T("Нет активного подключения к сети.", "There is no active network connection.");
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
        return changed > 0 ? L.T("Включён безопасный DNS Cloudflare.", "Cloudflare’s secure DNS is on.") : L.T("Не удалось изменить DNS.", "Couldn’t change DNS.");
    }

    private SystemCheck Hosts()
    {
        try
        {
            var hits = ReadHostsLines().Select(l => l.Trim()).Where(IsBlockingHostsLine).Take(3).ToArray();
            return hits.Length == 0
                ? new("hosts", L.T("Файл hosts", "Hosts file"), CheckSeverity.Ok, L.T("Ничего лишнего", "Nothing unusual"))
                : new("hosts", L.T("Файл hosts", "Hosts file"), CheckSeverity.Warning, L.T($"В нём есть строки для YouTube, Discord или Twitch, они мешают: {string.Join("; ", hits)}", $"It has lines for YouTube, Discord or Twitch that get in the way: {string.Join("; ", hits)}"), L.T("Убрать эти строки", "Remove these lines"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ex is FileNotFoundException or DirectoryNotFoundException
                ? new("hosts", L.T("Файл hosts", "Hosts file"), CheckSeverity.Ok, L.T("Файла нет — ничего не мешает", "There is no such file, so nothing is in the way"))
                : new("hosts", L.T("Файл hosts", "Hosts file"), CheckSeverity.Info, L.T("Не удалось прочитать: файл закрыт антивирусом или другой программой", "Couldn’t read it: the file is locked by an antivirus or another program"));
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
        return L.T($"Строк убрано: {changed}. Копия старого файла — hosts.rafferty-backup.", $"Lines removed: {changed}. The old file is saved as hosts.rafferty-backup.");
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
        var title = L.T("Настройка TCP", "TCP setting");
        try
        {
            var (_, output) = await WindowsSystem.RunAsync("netsh", "interface tcp show global", token).ConfigureAwait(false);
            return ParseTimestamps(output) switch
            {
                true => new("tcp-timestamps", title, CheckSeverity.Ok, L.T("В порядке", "OK")),
                false => new("tcp-timestamps", title, CheckSeverity.Warning, L.T("Выключены метки времени, которые нужны части способов обхода.", "Timestamps are off, and some bypass methods need them."), L.T("Включить", "Turn on")),
                null => new("tcp-timestamps", title, CheckSeverity.Info, L.T("Не удалось проверить", "Couldn’t check")),
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new("tcp-timestamps", title, CheckSeverity.Info, L.T("Не удалось проверить", "Couldn’t check"));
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
        if (adapters.Length == 0) return new("vpn", "VPN", CheckSeverity.Ok, L.T("Выключен", "Off"));

        var internet = InternetAdapter();
        var carrying = adapters.FirstOrDefault(n => n.Id == internet?.Id);
        if (carrying is not null && !IsLanOnly(carrying))
            return new("vpn", "VPN", CheckSeverity.Info, L.T($"Интернет идёт через {carrying.Name}. Пока он включён, Rafferty не нужен, а проверка показывает работу VPN, а не обхода.", $"Your internet goes through {carrying.Name}. While it is on you don’t need Rafferty, and checks show how the VPN works, not the bypass."));

        var names = string.Join(", ", adapters.Select(n => n.Name).Distinct(StringComparer.OrdinalIgnoreCase));
        return new("vpn", "VPN", CheckSeverity.Ok, L.T($"Есть {names}, но интернет идёт мимо — не мешает", $"{names} is installed, but your internet doesn’t go through it, so it’s not in the way"));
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

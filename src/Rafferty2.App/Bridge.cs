using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Rafferty2.Core;

namespace Rafferty2.App;

/// <summary>
/// JSON message bridge between the page and the core.
/// Page → host: {type:"call", id, method, params}. Host → page: {type:"result", id, ok, result|error}
/// or {type:"event", name, data}.
/// </summary>
internal sealed class Bridge
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    private readonly RaffertyCore _core;
    private readonly HostWindow _window;
    private readonly App _app;

    public Bridge(RaffertyCore core, HostWindow window, App app)
    {
        _core = core;
        _window = window;
        _app = app;
        core.Changed += snapshot => Emit("snapshot", snapshot);
        core.TuneProgress += round => Emit("tune", round);
        core.CheckProgress += host => Emit("check", host);
        core.Noticed += notice => Emit("notice", notice);
        core.Log.Written += line => Emit("log", line);
        window.MaximizedChanged += maximized => Emit("window", new { maximized });
        window.MessageReceived += message => _ = HandleAsync(message);
    }

    public void Emit(string name, object data) =>
        _window.Post(JsonSerializer.Serialize(new { type = "event", name, data }, Json));

    private async Task HandleAsync(string message)
    {
        var id = 0;
        try
        {
            using var document = JsonDocument.Parse(message);
            var root = document.RootElement;
            if (root.GetProperty("type").GetString() != "call") return;
            id = root.GetProperty("id").GetInt32();
            var method = root.GetProperty("method").GetString() ?? "";
            var parameters = root.TryGetProperty("params", out var p) ? p.Clone() : default;
            var result = await DispatchAsync(method, parameters);
            _window.Post(JsonSerializer.Serialize(new { type = "result", id, ok = true, result }, Json));
        }
        catch (Exception ex)
        {
            var text = ex is AggregateException { InnerException: { } inner } ? inner.Message : ex.Message;
            _window.Post(JsonSerializer.Serialize(new { type = "result", id, ok = false, error = text }, Json));
        }
    }

    private async Task<object?> DispatchAsync(string method, JsonElement p)
    {
        string Str(string name) => p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var v) && v.GetString() is { } s
            ? s : throw new ArgumentException(L.T($"Нет параметра {name}.", $"Missing parameter {name}."));
        string? OptionalStr(string name) => p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        switch (method)
        {
            case "getSnapshot": return _core.Snapshot();
            case "getTechniques": return _core.Techniques();
            case "connect": await _core.ConnectAsync(); return null;
            case "disconnect": await _core.DisconnectAsync(); return null;
            case "tune":
                // Tuning reports through events; the call returns at once so the page stays responsive.
                var mode = Str("mode") == "full" ? TuneMode.Full : TuneMode.Quick;
                _ = Task.Run(async () =>
                {
                    try { await _core.TuneAsync(mode); }
                    catch (Exception ex) { Emit("notice", new Notice("error", ex.Message)); }
                });
                return null;
            case "cancel": _core.CancelActivity(); return null;
            case "runChecks":
                var hosts = p.ValueKind == JsonValueKind.Object && p.TryGetProperty("customHosts", out var h) && h.ValueKind == JsonValueKind.Array
                    ? h.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Length > 0).ToArray() : [];
                return await _core.RunChecksAsync(hosts);
            case "getSystemChecks": return await _core.Checks.RunAsync();
            case "fixSystemCheck":
                var check = Str("id");
                if (check == "admin")
                {
                    _app.RelaunchElevated();
                    return L.T("Windows спросит разрешение на запуск.", "Windows will ask for permission.");
                }
                return await _core.Checks.FixAsync(check);
            case "saveSettings":
                await _core.SaveSettingsAsync(p.Deserialize<AppSettings>(Json) ?? throw new ArgumentException(L.T("Пустые настройки.", "Empty settings.")));
                return null;
            case "setManualRecipe":
                var recipe = p.ValueKind == JsonValueKind.Object && p.TryGetProperty("recipe", out var r) && r.ValueKind == JsonValueKind.Object
                    ? r.Deserialize<Recipe>(Json) : null;
                await _core.SetManualRecipeAsync(recipe is null ? null : _core.Library.Repair(recipe));
                return null;
            case "connectTelegram":
                var link = await _core.ConnectTelegramAsync();
                // Through Explorer, so Telegram does not inherit the administrator rights of Rafferty.
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{link}\"") { UseShellExecute = true });
                return link;
            case "disconnectTelegram": await _core.DisconnectTelegramAsync(); return null;
            case "checkUpdate": await _core.Updater.CheckAsync(); return null;
            case "installUpdate": _app.RestartForUpdate(); return null;
            case "getLists": return _core.Lists.All(includeContent: true);
            case "saveList": return await _core.SaveListAsync(Str("id"), Str("content"));
            case "addToList": return await _core.AddToListAsync(Str("id"), Str("value"));
            case "removeFromList": return await _core.RemoveFromListAsync(Str("id"), Str("value"));
            case "repair": return await _core.RepairAsync(Str("issue"), OptionalStr("value"));
            case "stepTechnique":
                var delta = p.ValueKind == JsonValueKind.Object && p.TryGetProperty("delta", out var d) && d.ValueKind == JsonValueKind.Number ? d.GetInt32() : 1;
                await _core.StepTechniqueAsync(Str("group"), delta);
                return null;
            case "selfTest": return await _core.SelfTestAsync();
            case "saveReport":
                var report = await _core.SaveReportAsync();
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{report}\"") { UseShellExecute = true });
                return report;
            case "getLog": return _core.Log.Snapshot();
            case "getCommandLine": return _core.CommandLine();
            case "getAbout":
                return new
                {
                    version = typeof(Bridge).Assembly.GetName().Version?.ToString(3) ?? "2.0.3",
                    dataFolder = _core.Paths.Root,
                    techniques = _core.Library.TlsTechniques.Count + _core.Library.QuicTechniques.Count + _core.Library.VoiceTechniques.Count + _core.Library.GameUdpTechniques.Count,
                };
            case "openDataFolder": OpenFolder(_core.Paths.Root); return null;
            case "openLicenses": OpenFolder(_core.Paths.Licenses); return null;
            case "getWindowState": return new { maximized = _window.Maximized };
            case "minimize": _window.Minimize(); return null;
            case "toggleMaximize": _window.ToggleMaximize(); return null;
            case "close": _app.RequestClose(); return null;
            case "startResize": _window.StartResize(Str("edge")); return null;
            default: throw new NotSupportedException(L.T($"Неизвестная команда: {method}", $"Unknown command: {method}"));
        }
    }

    private static void OpenFolder(string path)
    {
        Directory.CreateDirectory(path);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
    }
}

using System.Runtime.InteropServices;
using Microsoft.Web.WebView2.Core;
using Rafferty2.Core;
using static Rafferty2.App.Native;

namespace Rafferty2.App;

/// <summary>
/// A frameless top-level window that hosts the web UI. The page draws its own title bar; Windows still
/// provides snapping, the shadow, rounded corners and resizing, because the window keeps its normal
/// styles and only the non-client area is folded into the client area.
/// </summary>
internal sealed class HostWindow
{
    public const string Origin = "https://rafferty.app";
    private const string ClassName = "Rafferty.Window";
    private const int LogicalWidth = 1000, LogicalHeight = 680, LogicalMinWidth = 860, LogicalMinHeight = 580;
    // The page's background, so a resize never flashes a different colour.
    private static readonly (byte R, byte G, byte B) Background = (0x1D, 0x1A, 0x22);
    private static HostWindow? _instance;

    private readonly Dictionary<string, string> _resources;
    private CoreWebView2Controller? _controller;
    private CoreWebView2? _web;
    private bool _maximized;

    public unsafe HostWindow()
    {
        _instance = this;
        var assembly = typeof(HostWindow).Assembly;
        _resources = assembly.GetManifestResourceNames()
            .Where(n => n.StartsWith("ui/", StringComparison.Ordinal) || n.StartsWith("ui\\", StringComparison.Ordinal))
            .ToDictionary(n => n.Replace('\\', '/')[3..], n => n, StringComparer.OrdinalIgnoreCase);

        var instance = GetModuleHandle(0);
        fixed (char* name = ClassName)
        {
            var wc = new WNDCLASSEXW
            {
                cbSize = (uint)sizeof(WNDCLASSEXW),
                style = 0x0003, // CS_HREDRAW | CS_VREDRAW
                lpfnWndProc = &WndProc,
                hInstance = instance,
                hCursor = LoadCursor(0, IDC_ARROW),
                hbrBackground = CreateSolidBrush((uint)(Background.R | Background.G << 8 | Background.B << 16)),
                lpszClassName = name,
                // The SDK stores ApplicationIcon as icon group 32512.
                hIcon = LoadImage(instance, 32512, 1, IconSize(11), IconSize(11), 0x8000 /* LR_SHARED */),
                hIconSm = LoadImage(instance, 32512, 1, IconSize(49), IconSize(49), 0x8000),
            };
            if (RegisterClassEx(&wc) == 0) throw new InvalidOperationException(L.T("Не удалось зарегистрировать окно.", "Couldn’t register the window."));
        }

        var dpi = GetDpiForSystem();
        var width = Scale(LogicalWidth, dpi);
        var height = Scale(LogicalHeight, dpi);
        Handle = CreateWindowEx(WS_EX_APPWINDOW, ClassName, "Rafferty", WS_OVERLAPPEDWINDOW | WS_CLIPCHILDREN,
            unchecked((int)0x80000000), unchecked((int)0x80000000), width, height, 0, 0, instance, 0);
        if (Handle == 0) throw new InvalidOperationException(L.T($"Не удалось создать окно (код {Marshal.GetLastPInvokeError()}).", $"Couldn’t create the window (code {Marshal.GetLastPInvokeError()})."));

        Center();
        ApplyDwmStyling();
        // Recalculate the frame now that WM_NCCALCSIZE folds it away.
        SetWindowPos(Handle, 0, 0, 0, 0, 0, SWP_FRAMECHANGED | SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
    }

    public nint Handle { get; }
    public bool IsVisible => IsWindowVisible(Handle);

    public event Action<string>? MessageReceived;
    public event Action<bool>? MaximizedChanged;
    public event Action? CloseRequested;
    public event Action? SessionEnding;
    /// <summary>Messages for the tray icon arrive at this window too.</summary>
    public Func<uint, nint, nint, nint?>? ExtraMessageHandler { get; set; }

    public async Task InitializeWebAsync()
    {
#if DEVBUILD
        const string folderName = "WebView2-dev";
        var options = Environment.GetEnvironmentVariable("RAFFERTY_DEBUG_PORT") is { Length: > 0 } port
            ? new CoreWebView2EnvironmentOptions($"--remote-debugging-port={port}") : null;
#else
        const string folderName = "WebView2";
        CoreWebView2EnvironmentOptions? options = null;
#endif
        var dataFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Rafferty2", folderName);
        var environment = await CoreWebView2Environment.CreateAsync(null, dataFolder, options);
        _controller = await environment.CreateCoreWebView2ControllerAsync(Handle);
        _controller.DefaultBackgroundColor = System.Drawing.Color.FromArgb(Background.R, Background.G, Background.B);
        Resize();
        _web = _controller.CoreWebView2;

        var settings = _web.Settings;
        settings.IsNonClientRegionSupportEnabled = true;
        settings.IsStatusBarEnabled = false;
        settings.IsZoomControlEnabled = false;
        settings.IsPinchZoomEnabled = false;
        settings.IsSwipeNavigationEnabled = false;
        settings.IsGeneralAutofillEnabled = false;
        settings.IsPasswordAutosaveEnabled = false;
#if !DEBUG
        settings.AreDevToolsEnabled = false;
        settings.AreDefaultContextMenusEnabled = false;
        settings.AreBrowserAcceleratorKeysEnabled = false;
#endif
        _web.AddWebResourceRequestedFilter($"{Origin}/*", CoreWebView2WebResourceContext.All);
        _web.WebResourceRequested += (_, e) => Serve(environment, e);
        _web.NavigationStarting += (_, e) => { if (!e.Uri.StartsWith(Origin, StringComparison.Ordinal)) e.Cancel = true; };
        _web.NewWindowRequested += (_, e) => e.Handled = true;
        _web.WebMessageReceived += (_, e) => MessageReceived?.Invoke(e.WebMessageAsJson);
        _web.ProcessFailed += (_, e) =>
        {
            // A crashed renderer would leave a blank window; reload it instead.
            if (e.ProcessFailedKind is CoreWebView2ProcessFailedKind.RenderProcessExited or CoreWebView2ProcessFailedKind.RenderProcessUnresponsive)
                _web?.Reload();
        };
        _web.Navigate($"{Origin}/index.html?lang={L.Code}");
        SetPageActive(IsVisible);
    }

    /// <summary>Sends a message to the page. Safe to call from any thread.</summary>
    public void Post(string json)
    {
        if (!UiThread.Current.IsCurrent)
        {
            UiThread.Current.Run(() => Post(json));
            return;
        }
        try { _web?.PostWebMessageAsJson(json); }
        catch (COMException) { } // The page is reloading.
    }

    public void Show()
    {
        if (IsIconic(Handle)) ShowWindow(Handle, SW_RESTORE);
        else ShowWindow(Handle, IsVisible ? SW_SHOW : SW_SHOWNORMAL);
        SetPageActive(true);
        SetForegroundWindow(Handle);
        _controller?.MoveFocus(CoreWebView2MoveFocusReason.Programmatic);
    }

    /// <summary>11 is the size of the taskbar icon, 49 of the small one; both grow with the screen scale.</summary>
    private static int IconSize(int metric) => GetSystemMetricsForDpi(metric, GetDpiForSystem());

    public void Hide()
    {
        ShowWindow(Handle, SW_HIDE);
        SetPageActive(false);
    }

    /// <summary>In the tray or minimized the page draws nothing and gives its memory back.</summary>
    private void SetPageActive(bool active)
    {
        if (_controller is null || _web is null) return;
        _controller.IsVisible = active;
        _web.MemoryUsageTargetLevel = active ? CoreWebView2MemoryUsageTargetLevel.Normal : CoreWebView2MemoryUsageTargetLevel.Low;
    }

    public void Minimize() => ShowWindow(Handle, SW_MINIMIZE);
    public void ToggleMaximize() => ShowWindow(Handle, IsZoomed(Handle) ? SW_RESTORE : SW_MAXIMIZE);
    public bool Maximized => IsZoomed(Handle);

    /// <summary>Hands a resize drag to Windows, as if it had started on a native border.</summary>
    public void StartResize(string edge)
    {
        var hit = edge switch { "w" => 10, "e" => 11, "n" => 12, "nw" => 13, "ne" => 14, "s" => 15, "sw" => 16, "se" => 17, _ => 0 };
        if (hit == 0 || IsZoomed(Handle)) return;
        ReleaseCapture();
        SendMessage(Handle, WM_NCLBUTTONDOWN, hit, 0);
    }

    public void Destroy()
    {
        _controller?.Close();
        _controller = null;
        _web = null;
        DestroyWindow(Handle);
    }

    private static int Scale(int value, uint dpi) => (int)Math.Round(value * dpi / 96.0);

    private void Center()
    {
        GetWindowRect(Handle, out var rect);
        var screen = GetWorkArea(Handle);
        SetWindowPos(Handle, 0, screen.Left + (screen.Width - rect.Width) / 2, screen.Top + (screen.Height - rect.Height) / 2, 0, 0,
            SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
    }

    private static unsafe RECT GetWorkArea(nint hwnd)
    {
        var monitor = MonitorFromWindow(hwnd, 2 /* MONITOR_DEFAULTTONEAREST */);
        var info = new MONITORINFO { cbSize = (uint)sizeof(MONITORINFO) };
        GetMonitorInfo(monitor, &info);
        return info.rcWork;
    }

    private unsafe void ApplyDwmStyling()
    {
        int dark = 1, round = 2 /* DWMWCP_ROUND */, border = unchecked((int)0xFFFFFFFE) /* DWMWA_COLOR_NONE */;
        DwmSetWindowAttribute(Handle, 20, &dark, sizeof(int));
        DwmSetWindowAttribute(Handle, 33, &round, sizeof(int));
        DwmSetWindowAttribute(Handle, 34, &border, sizeof(int));
        // A one-pixel glass frame keeps the system shadow; the page covers it.
        var margins = new MARGINS { Left = 1, Right = 1, Top = 1, Bottom = 1 };
        DwmExtendFrameIntoClientArea(Handle, &margins);
    }

    private void Resize()
    {
        if (_controller is null) return;
        GetClientRect(Handle, out var rect);
        _controller.Bounds = new System.Drawing.Rectangle(0, 0, rect.Width, rect.Height);
    }

    private void Serve(CoreWebView2Environment environment, CoreWebView2WebResourceRequestedEventArgs e)
    {
        var path = new Uri(e.Request.Uri).AbsolutePath.TrimStart('/');
        if (path.Length == 0) path = "index.html";
        var stream = _resources.TryGetValue(path, out var resource) ? typeof(HostWindow).Assembly.GetManifestResourceStream(resource) : null;
        if (stream is null)
        {
            e.Response = environment.CreateWebResourceResponse(null, 404, "Not Found", "");
            return;
        }
        var type = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".html" => "text/html; charset=utf-8",
            ".js" => "text/javascript; charset=utf-8",
            ".css" => "text/css; charset=utf-8",
            ".svg" => "image/svg+xml",
            ".png" => "image/png",
            ".woff2" => "font/woff2",
            _ => "application/octet-stream"
        };
        e.Response = environment.CreateWebResourceResponse(stream, 200, "OK",
            $"Content-Type: {type}\r\nCache-Control: no-cache\r\nContent-Security-Policy: default-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:");
    }

    [UnmanagedCallersOnly]
    private static nint WndProc(nint hwnd, uint msg, nint wParam, nint lParam)
    {
        try
        {
            if (_instance is { } window && (window.Handle == hwnd || window.Handle == 0))
                return window.OnMessage(msg, wParam, lParam) ?? DefWindowProc(hwnd, msg, wParam, lParam);
        }
        catch (Exception ex)
        {
            Program.Report(ex);
        }
        return DefWindowProc(hwnd, msg, wParam, lParam);
    }

    private unsafe nint? OnMessage(uint msg, nint wParam, nint lParam)
    {
        switch (msg)
        {
            case UiThread.WM_RUN_QUEUED:
                UiThread.Current.Drain();
                return 0;
            case WM_NCCALCSIZE when wParam != 0:
                // Fold the frame into the client area. A maximized window hangs over the screen edge by
                // the frame width, so pull the client area back in by that much.
                if (IsZoomed(Handle))
                {
                    var p = (NCCALCSIZE_PARAMS*)lParam;
                    var dpi = GetDpiForWindow(Handle);
                    var frameX = GetSystemMetricsForDpi(SM_CXFRAME, dpi) + GetSystemMetricsForDpi(SM_CXPADDEDBORDER, dpi);
                    var frameY = GetSystemMetricsForDpi(SM_CYFRAME, dpi) + GetSystemMetricsForDpi(SM_CXPADDEDBORDER, dpi);
                    p->rgrc0.Left += frameX; p->rgrc0.Right -= frameX;
                    p->rgrc0.Top += frameY; p->rgrc0.Bottom -= frameY;
                }
                return 0;
            case WM_NCHITTEST:
                return HitTest(lParam);
            case WM_GETMINMAXINFO:
            {
                var info = (MINMAXINFO*)lParam;
                var dpi = GetDpiForWindow(Handle);
                if (dpi == 0) dpi = 96;
                info->ptMinTrackSize.X = Scale(LogicalMinWidth, dpi);
                info->ptMinTrackSize.Y = Scale(LogicalMinHeight, dpi);
                return 0;
            }
            case WM_SIZE:
                Resize();
                SetPageActive(wParam != SIZE_MINIMIZED && IsVisible);
                var maximized = wParam == SIZE_MAXIMIZED;
                if (wParam != SIZE_MINIMIZED && maximized != _maximized)
                {
                    _maximized = maximized;
                    MaximizedChanged?.Invoke(maximized);
                }
                return 0;
            case WM_MOVE:
            case WM_MOVING:
                _controller?.NotifyParentWindowPositionChanged();
                return null;
            case WM_DPICHANGED:
            {
                var suggested = (RECT*)lParam;
                SetWindowPos(Handle, 0, suggested->Left, suggested->Top, suggested->Width, suggested->Height, SWP_NOZORDER | SWP_NOACTIVATE);
                return 0;
            }
            case WM_SETFOCUS:
                _controller?.MoveFocus(CoreWebView2MoveFocusReason.Programmatic);
                return 0;
            case WM_CLOSE:
                CloseRequested?.Invoke();
                return 0;
            case WM_QUERYENDSESSION:
                return 1;
            case WM_ENDSESSION:
                if (wParam != 0) SessionEnding?.Invoke();
                return 0;
            case WM_DESTROY:
                PostQuitMessage(0);
                return 0;
        }
        return ExtraMessageHandler?.Invoke(msg, wParam, lParam);
    }

    /// <summary>Lets the native border resize the window wherever the page does not cover it.</summary>
    private nint HitTest(nint lParam)
    {
        if (IsZoomed(Handle)) return 1; // HTCLIENT
        GetWindowRect(Handle, out var rect);
        int x = (int)LoWord(lParam), y = (int)HiWord(lParam);
        var border = Scale(6, GetDpiForWindow(Handle));
        bool left = x < rect.Left + border, right = x >= rect.Right - border, top = y < rect.Top + border, bottom = y >= rect.Bottom - border;
        return (top, bottom, left, right) switch
        {
            (true, _, true, _) => 13,
            (true, _, _, true) => 14,
            (_, true, true, _) => 16,
            (_, true, _, true) => 17,
            (true, _, _, _) => 12,
            (_, true, _, _) => 15,
            (_, _, true, _) => 10,
            (_, _, _, true) => 11,
            _ => 1
        };
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO { public uint cbSize; public RECT rcMonitor, rcWork; public uint dwFlags; }

    [DllImport("user32.dll")]
    private static extern nint MonitorFromWindow(nint hwnd, uint flags);

    [DllImport("user32.dll")]
    private static extern unsafe int GetMonitorInfo(nint monitor, MONITORINFO* info);
}

using static Rafferty2.App.Native;

namespace Rafferty2.App;

public enum TrayState { Off, On, Busy, Trouble }

public sealed record TrayMenuItem(string Text, Action? Action, bool Enabled = true, bool Default = false)
{
    public static readonly TrayMenuItem Separator = new("", null);
}

/// <summary>A notification-area icon with a drawn lamp that mirrors the bypass state.</summary>
internal sealed unsafe class TrayIcon : IDisposable
{
    private const uint CallbackMessage = WM_APP + 1;
    private readonly nint _hwnd;
    private readonly uint _taskbarCreated = RegisterWindowMessage("TaskbarCreated");
    private readonly Dictionary<TrayState, nint> _icons = [];
    private TrayState _state = TrayState.Off;
    private string _tip = "Rafferty";
    private bool _added;

    public TrayIcon(nint hwnd)
    {
        _hwnd = hwnd;
        Add();
    }

    public event Action? Clicked;
    public event Action? BalloonClicked;
    public Func<IReadOnlyList<TrayMenuItem>>? MenuFactory { get; set; }

    public void Update(TrayState state, string tip)
    {
        _state = state;
        _tip = tip;
        var data = Data(NIF_ICON | NIF_TIP | NIF_SHOWTIP);
        Shell_NotifyIcon(NIM_MODIFY, &data);
    }

    public void Balloon(string kind, string text)
    {
        var data = Data(NIF_INFO);
        CopyTo(text, data.szInfo, 256);
        CopyTo("Rafferty", data.szInfoTitle, 64);
        data.dwInfoFlags = kind switch { "error" => NIIF_ERROR, "warning" => NIIF_WARNING, _ => NIIF_INFO };
        Shell_NotifyIcon(NIM_MODIFY, &data);
    }

    /// <summary>Handles the icon's callback messages, delivered to the main window.</summary>
    public nint? HandleMessage(uint msg, nint wParam, nint lParam)
    {
        if (msg == _taskbarCreated)
        {
            // Explorer restarted and forgot every icon.
            _added = false;
            Add();
            return 0;
        }
        if (msg != CallbackMessage) return null;
        switch ((uint)(lParam & 0xFFFF))
        {
            case NIN_SELECT:
            case NIN_KEYSELECT:
                Clicked?.Invoke();
                break;
            case WM_CONTEXTMENU:
                ShowMenu((int)LoWord(wParam), (int)HiWord(wParam));
                break;
            case NIN_BALLOONUSERCLICK:
                BalloonClicked?.Invoke();
                break;
        }
        return 0;
    }

    private void Add()
    {
        var data = Data(NIF_MESSAGE | NIF_ICON | NIF_TIP | NIF_SHOWTIP);
        _added = Shell_NotifyIcon(NIM_ADD, &data);
        data.uVersion = 4; // NOTIFYICON_VERSION_4
        Shell_NotifyIcon(NIM_SETVERSION, &data);
    }

    private NOTIFYICONDATAW Data(uint flags)
    {
        var data = new NOTIFYICONDATAW
        {
            cbSize = (uint)sizeof(NOTIFYICONDATAW),
            hWnd = _hwnd,
            uID = 1,
            uFlags = flags,
            uCallbackMessage = CallbackMessage,
            hIcon = IconFor(_state),
        };
        CopyTo(_tip, data.szTip, 128);
        return data;
    }

    private void ShowMenu(int x, int y)
    {
        var items = MenuFactory?.Invoke() ?? [];
        var menu = CreatePopupMenu();
        try
        {
            for (var i = 0; i < items.Count; i++)
            {
                var item = items[i];
                if (ReferenceEquals(item, TrayMenuItem.Separator)) AppendMenu(menu, MF_SEPARATOR, 0, null);
                else AppendMenu(menu, MF_STRING | (item.Enabled ? 0 : MF_GRAYED) | (item.Default ? MF_DEFAULT : 0), (nuint)(i + 1), item.Text);
            }
            // Without this the menu does not close when the user clicks elsewhere.
            SetForegroundWindow(_hwnd);
            var chosen = TrackPopupMenuEx(menu, TPM_RETURNCMD | TPM_RIGHTBUTTON | TPM_BOTTOMALIGN, x, y, _hwnd, 0);
            PostMessage(_hwnd, WM_NULL, 0, 0);
            if (chosen > 0 && chosen <= items.Count) items[chosen - 1].Action?.Invoke();
        }
        finally
        {
            DestroyMenu(menu);
        }
    }

    private nint IconFor(TrayState state)
    {
        if (_icons.TryGetValue(state, out var cached)) return cached;
        var size = GetSystemMetricsForDpi(SM_CXSMICON, GetDpiForSystem());
        return _icons[state] = DrawLamp(size, state);
    }

    /// <summary>
    /// Draws the lamp: a warm glowing disc when the bypass works, a dim ring when it is off,
    /// a half-lit disc while it is busy and a coral ring when something is wrong.
    /// </summary>
    internal static nint DrawLamp(int size, TrayState state)
    {
        var pixels = RenderLamp(size, state);
        var header = new BITMAPINFOHEADER { biSize = (uint)sizeof(BITMAPINFOHEADER), biWidth = size, biHeight = -size, biPlanes = 1, biBitCount = 32 };
        var color = CreateDIBSection(0, &header, 0, out var bits, 0, 0);
        fixed (uint* source = pixels) Buffer.MemoryCopy(source, bits, pixels.Length * 4L, pixels.Length * 4L);
        var maskBits = new byte[(size + 15) / 16 * 2 * size];
        nint mask;
        fixed (byte* m = maskBits) mask = CreateBitmap(size, size, 1, 1, m);
        var info = new ICONINFO { fIcon = 1, hbmColor = color, hbmMask = mask };
        var icon = CreateIconIndirect(&info);
        DeleteObject(color);
        DeleteObject(mask);
        return icon;
    }

    /// <summary>Renders the lamp into straight-alpha BGRA pixels.</summary>
    internal static uint[] RenderLamp(int size, TrayState state)
    {
        var pixels = new uint[size * size];
        var c = size / 2.0;
        var outer = size / 2.0 - 0.5;
        var ringWidth = Math.Max(1.5, size / 9.0);
        var (r, g, b) = state switch
        {
            TrayState.On => (0xFF, 0xC8, 0x61),
            TrayState.Busy => (0xFF, 0xC8, 0x61),
            TrayState.Trouble => (0xFF, 0x8A, 0x7A),
            _ => (0xB9, 0xB0, 0xC6),
        };
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                var dx = x + 0.5 - c;
                var dy = y + 0.5 - c;
                var d = Math.Sqrt(dx * dx + dy * dy);
                var disc = Math.Clamp(outer - d + 0.5, 0, 1);
                var ring = disc * Math.Clamp(d - (outer - ringWidth) + 0.5, 0, 1);
                double alpha = state switch
                {
                    TrayState.On => disc,
                    // Lower half lit: the lamp is warming up.
                    TrayState.Busy => Math.Max(ring, disc * Math.Clamp(dy + 0.5, 0, 1)),
                    _ => ring,
                };
                var a = (uint)Math.Round(alpha * 255);
                pixels[y * size + x] = a << 24 | (uint)r << 16 | (uint)g << 8 | (uint)b;
            }
        }
        // A darker centre makes the lit lamp read as a lamp, not a dot.
        if (state == TrayState.On)
        {
            var core = size / 6.0;
            for (var y = 0; y < size; y++)
            for (var x = 0; x < size; x++)
            {
                var dx = x + 0.5 - c;
                var dy = y + 0.5 - c;
                var k = Math.Clamp(core - Math.Sqrt(dx * dx + dy * dy) + 0.5, 0, 1);
                if (k <= 0) continue;
                var p = pixels[y * size + x];
                uint Mix(int shift, int to) => (uint)Math.Round(((p >> shift) & 0xFF) * (1 - k) + to * k);
                pixels[y * size + x] = (p & 0xFF000000) | Mix(16, 0x8A) << 16 | Mix(8, 0x5A) << 8 | Mix(0, 0x12);
            }
        }
        return pixels;
    }

    public void Dispose()
    {
        if (_added)
        {
            var data = Data(0);
            Shell_NotifyIcon(NIM_DELETE, &data);
            _added = false;
        }
        foreach (var icon in _icons.Values) DestroyIcon(icon);
        _icons.Clear();
    }
}

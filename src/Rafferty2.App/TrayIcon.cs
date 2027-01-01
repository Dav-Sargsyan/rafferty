using System.Buffers.Binary;
using static Rafferty2.App.Native;

namespace Rafferty2.App;

public enum TrayState { Off, On, Busy, Trouble }

public sealed record TrayMenuItem(string Text, Action? Action, bool Enabled = true, bool Default = false)
{
    public static readonly TrayMenuItem Separator = new("", null);
}

/// <summary>A notification-area icon with the logo, which mirrors the bypass state.</summary>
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
        return _icons[state] = Load(size, state);
    }

    /// <summary>
    /// The logo mirrors the bypass state: yellow when it works, grey when it is off, yellow from below
    /// while it is busy and coral when something is wrong.
    /// </summary>
    private static nint Load(int size, TrayState state)
    {
        using var stream = typeof(TrayIcon).Assembly.GetManifestResourceStream($"tray-{state.ToString().ToLowerInvariant()}.ico")!;
        var file = new byte[stream.Length];
        stream.ReadExactly(file);
        var (offset, length) = Pick(file, size);
        fixed (byte* image = &file[offset]) return CreateIconFromResourceEx(image, (uint)length, 1, 0x00030000, size, size, 0);
    }

    /// <summary>Finds the picture of this size in an .ico file, or the next larger one. Pictures are stored from small to large.</summary>
    private static (int Offset, int Length) Pick(ReadOnlySpan<byte> file, int size)
    {
        var count = BinaryPrimitives.ReadUInt16LittleEndian(file[4..]);
        var best = 0;
        while (best < count - 1 && file[6 + best * 16] < size) best++;
        var entry = file.Slice(6 + best * 16, 16);
        return (BinaryPrimitives.ReadInt32LittleEndian(entry[12..]), BinaryPrimitives.ReadInt32LittleEndian(entry[8..]));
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

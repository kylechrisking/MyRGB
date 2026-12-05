using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MyRGB.Core.Input;

namespace MyRGB.App.Services;

/// <summary>
/// Tells typing effects which keys go down, while one of them is playing and at no other time.
/// Uses Windows Raw Input on a hidden message-only window: Windows sends us a copy of each key
/// press, so we never sit between the keyboard and the app being typed into, can't slow typing
/// down, and need no admin rights. Only the key's position on the board is passed on (as a
/// <see cref="KeyNames"/> name); nothing is logged, saved or sent.
/// </summary>
/// <remarks>
/// Windows doesn't send copies of keys typed into a program running as administrator while
/// MyRGB isn't, so those presses don't light up. That's Windows keeping admin apps private.
/// </remarks>
internal sealed class KeyListener : IDisposable
{
    /// <summary>Stop listening this long after the last typing effect asked.</summary>
    private static readonly TimeSpan IdleAfter = TimeSpan.FromSeconds(3);

    private const uint WM_INPUT = 0x00FF, WM_DESTROY = 0x0002, WM_TIMER = 0x0113;
    private const uint RIDEV_INPUTSINK = 0x00000100, RIDEV_REMOVE = 0x00000001;
    private const uint RID_INPUT = 0x10000003, RIM_TYPEKEYBOARD = 1;
    private const ushort RI_KEY_BREAK = 1, RI_KEY_E0 = 2, RI_KEY_E1 = 4;
    private const ushort VK_PAUSE = 0x13, VK_FAKE = 0xFF;
    private const int HWND_MESSAGE = -3;

    private static readonly IntPtr TimerId = 1;

    private readonly ILogger _log;
    private readonly WndProcDelegate _wndProc;
    private readonly HashSet<string> _down = new(StringComparer.Ordinal);
    private IntPtr _hwnd;
    private bool _listening;

    public KeyListener(ILogger? log = null)
    {
        _log = log ?? NullLogger.Instance;
        _wndProc = WndProc;
        if (!OperatingSystem.IsWindows()) return;
        new Thread(Run) { IsBackground = true, Name = "MyRGB keys" }.Start();
    }

    public void Dispose()
    {
        if (_hwnd != IntPtr.Zero) PostMessage(_hwnd, WM_DESTROY, 0, IntPtr.Zero);
    }

    private void Run()
    {
        try
        {
            var className = $"MyRGBKeys-{Environment.ProcessId}";
            var wc = new WNDCLASSEX
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
                lpfnWndProc = _wndProc,
                hInstance = GetModuleHandle(null),
                lpszClassName = className,
            };
            RegisterClassEx(ref wc);
            _hwnd = CreateWindowEx(0, className, "", 0, 0, 0, 0, 0, new IntPtr(HWND_MESSAGE), IntPtr.Zero, wc.hInstance, IntPtr.Zero);
            if (_hwnd == IntPtr.Zero) return;
            // Check twice a second whether a typing effect wants us; cheap, and nothing runs in between.
            SetTimer(_hwnd, TimerId, 500, IntPtr.Zero);

            while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
            {
                TranslateMessage(ref msg);
                DispatchMessage(ref msg);
            }
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "The keyboard listener for typing effects stopped");
        }
    }

    private IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case WM_TIMER:
                bool wanted = KeyboardFeed.Wanted(IdleAfter);
                if (wanted != _listening) Listen(hWnd, wanted);
                return IntPtr.Zero;
            case WM_INPUT:
                if (_listening) Read(lParam);
                return DefWindowProc(hWnd, msg, wParam, lParam);
            case WM_DESTROY:
                if (_listening) Listen(hWnd, false);
                KillTimer(hWnd, TimerId);
                DestroyWindow(hWnd);
                PostQuitMessage(0);
                return IntPtr.Zero;
            default:
                return DefWindowProc(hWnd, msg, wParam, lParam);
        }
    }

    private void Listen(IntPtr hWnd, bool on)
    {
        // Usage page 1, usage 6: keyboards. INPUTSINK: also while another app has focus.
        var device = new RAWINPUTDEVICE
        {
            usUsagePage = 0x01,
            usUsage = 0x06,
            dwFlags = on ? RIDEV_INPUTSINK : RIDEV_REMOVE,
            hwndTarget = on ? hWnd : IntPtr.Zero,
        };
        if (RegisterRawInputDevices([device], 1, (uint)Marshal.SizeOf<RAWINPUTDEVICE>()))
        {
            _listening = on;
            _down.Clear();
            _log.LogInformation(on ? "Listening to key presses for a typing effect" : "Stopped listening to key presses");
        }
        else _log.LogWarning("Couldn't {Change} key presses for typing effects (error {Code})",
            on ? "listen to" : "stop listening to", Marshal.GetLastWin32Error());
    }

    private void Read(IntPtr handle)
    {
        uint size = 0, header = (uint)Marshal.SizeOf<RAWINPUTHEADER>();
        if (GetRawInputData(handle, RID_INPUT, IntPtr.Zero, ref size, header) != 0 || size == 0 || size > 1024) return;
        IntPtr buffer = Marshal.AllocHGlobal((int)size);
        try
        {
            if (GetRawInputData(handle, RID_INPUT, buffer, ref size, header) != size) return;
            var head = Marshal.PtrToStructure<RAWINPUTHEADER>(buffer);
            if (head.dwType != RIM_TYPEKEYBOARD) return;
            var kb = Marshal.PtrToStructure<RAWKEYBOARD>(buffer + (int)header);
            if ((kb.Flags & RI_KEY_E1) != 0 || kb.VKey == VK_FAKE) return; // halves of the Pause key's odd sequence
            bool down = (kb.Flags & RI_KEY_BREAK) == 0;
            // Pause and Num Lock share a scan code; Windows tells them apart by the key it reports.
            if (kb.MakeCode == 0x45 && kb.VKey == VK_PAUSE) { Pressed("pause", down); return; }
            if (KeyNames.FromScanCode(kb.MakeCode, (kb.Flags & RI_KEY_E0) != 0) is { } key)
                Pressed(key, down);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    /// <summary>Holding a key repeats it; only the first time it goes down counts as a press.</summary>
    private void Pressed(string key, bool down)
    {
        if (!down) { _down.Remove(key); return; }
        if (_down.Add(key)) KeyboardFeed.Publish(key);
    }

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam; public IntPtr lParam; public uint time; public int x, y; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX
    {
        public uint cbSize;
        public uint style;
        public WndProcDelegate lpfnWndProc;
        public int cbClsExtra, cbWndExtra;
        public IntPtr hInstance, hIcon, hCursor, hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RAWINPUTDEVICE
    {
        public ushort usUsagePage, usUsage;
        public uint dwFlags;
        public IntPtr hwndTarget;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RAWINPUTHEADER
    {
        public uint dwType, dwSize;
        public IntPtr hDevice, wParam;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RAWKEYBOARD
    {
        public ushort MakeCode, Flags, Reserved, VKey;
        public uint Message, ExtraInformation;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowEx(int exStyle, string className, string windowName, int style,
        int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr hWnd);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterRawInputDevices(RAWINPUTDEVICE[] devices, uint count, uint size);
    [DllImport("user32.dll")]
    private static extern uint GetRawInputData(IntPtr hRawInput, uint command, IntPtr data, ref uint size, uint headerSize);
    [DllImport("user32.dll")] private static extern IntPtr SetTimer(IntPtr hWnd, IntPtr id, uint ms, IntPtr callback);
    [DllImport("user32.dll")] private static extern bool KillTimer(IntPtr hWnd, IntPtr id);
    [DllImport("user32.dll")] private static extern int GetMessage(out MSG msg, IntPtr hWnd, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref MSG msg);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessage(ref MSG msg);
    [DllImport("user32.dll")] private static extern IntPtr DefWindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr hWnd, uint msg, int wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern void PostQuitMessage(int code);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern ushort RegisterClassEx(ref WNDCLASSEX wc);
    [DllImport("kernel32.dll")] private static extern IntPtr GetModuleHandle(string? name);
}

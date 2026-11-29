using System.Runtime.InteropServices;
using System.Text;

namespace Tvivo.App;

/// <summary>
/// Diagnostics only: logs mouse-wheel events as Windows sees them (target window, injected or hardware),
/// throttled, so a wheel that never reaches XAML can be told apart from one lost inside the app.
/// </summary>
internal sealed class WheelProbe : IDisposable
{
    private const int WhMouseLl = 14;
    private const int WhKeyboardLl = 13;
    private const int WmMouseWheel = 0x020A;
    private const int WmKeyDown = 0x0100;
    private const int WmKeyUp = 0x0101;
    private const int WmSysKeyDown = 0x0104;
    private const int WmSysKeyUp = 0x0105;
    private delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);

    private readonly HookProc _proc;
    private readonly HookProc _keyboardProc;
    private IntPtr _hook;
    private IntPtr _keyboardHook;
    private long _lastLogAt;
    private readonly uint _ownPid = (uint)Environment.ProcessId;
    private readonly HashSet<uint> _keysDown = new();
    private readonly Dictionary<uint, long> _repeatLogAt = new();
    private readonly Dictionary<uint, int> _repeatCounts = new();

    private readonly Action<int>? _rescue;

    public WheelProbe(Action<int>? rescue = null)
    {
        _rescue = rescue;
        _proc = Callback;
        _keyboardProc = KeyboardCallback;
        _hook = SetWindowsHookEx(WhMouseLl, _proc, GetModuleHandle(null), 0);
        _keyboardHook = SetWindowsHookEx(WhKeyboardLl, _keyboardProc, GetModuleHandle(null), 0);
        LaunchDiagnostics.Write($"event=wheelprobe.start installed={_hook != IntPtr.Zero} keyboardInstalled={_keyboardHook != IntPtr.Zero}");
    }

    private IntPtr KeyboardCallback(int code, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (code >= 0)
            {
                var data = Marshal.PtrToStructure<KbLlHookStruct>(lParam);
                if (data.VkCode is 0x20 or 0x0D or 0xB3)
                {
                    var foreground = GetForegroundWindow();
                    GetWindowThreadProcessId(foreground, out var foregroundPid);
                    if (foregroundPid == _ownPid)
                    {
                        var message = wParam.ToInt32();
                        var down = message is WmKeyDown or WmSysKeyDown;
                        var up = message is WmKeyUp or WmSysKeyUp;
                        if (down || up)
                        {
                            var injected = (data.Flags & 0x10) != 0;
                            var now = Environment.TickCount64;
                            if (up)
                            {
                                LaunchDiagnostics.Write($"event=keyprobe vk=0x{data.VkCode:X2} down=false injected={injected}");
                                _keysDown.Remove(data.VkCode);
                                _repeatCounts.Remove(data.VkCode);
                            }
                            else if (_keysDown.Add(data.VkCode))
                            {
                                _repeatCounts[data.VkCode] = 0;
                                _repeatLogAt[data.VkCode] = now;
                                LaunchDiagnostics.Write($"event=keyprobe vk=0x{data.VkCode:X2} down=true injected={injected}");
                            }
                            else
                            {
                                var count = _repeatCounts.GetValueOrDefault(data.VkCode) + 1;
                                _repeatCounts[data.VkCode] = count;
                                if (now - _repeatLogAt.GetValueOrDefault(data.VkCode) >= 1000)
                                {
                                    LaunchDiagnostics.Write($"event=keyprobe vk=0x{data.VkCode:X2} down=true injected={injected} repeats={count}");
                                    _repeatLogAt[data.VkCode] = now;
                                    _repeatCounts[data.VkCode] = 0;
                                }
                            }
                        }
                    }
                }
            }
        }
        catch { /* Diagnostics must never affect input. */ }
        return CallNextHookEx(_keyboardHook, code, wParam, lParam);
    }

    private IntPtr Callback(int code, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (code >= 0 && wParam.ToInt32() == WmMouseWheel)
            {
                var data = Marshal.PtrToStructure<MsLlHookStruct>(lParam);
                var delta = (short)((data.MouseData >> 16) & 0xFFFF);
                var under = WindowFromPoint(data.Pt);
                GetWindowThreadProcessId(under, out var pid);
                var fg = GetForegroundWindow();
                GetWindowThreadProcessId(fg, out var fgPid);
                var injected = (data.Flags & 1) != 0;
                var unrouted = under == IntPtr.Zero && fgPid == _ownPid;
                var now = Environment.TickCount64;
                if (now - _lastLogAt >= 250)
                {
                    _lastLogAt = now;
                    LaunchDiagnostics.Write(
                        $"event=wheelprobe delta={delta} injected={injected} x={data.Pt.X} y={data.Pt.Y} underClass={ClassOf(under)} underOwn={pid == _ownPid} fgOwn={fgPid == _ownPid} rescued={unrouted && _rescue is not null}");
                }
                // Windows delivers wheel input to the window under the position; when that is nothing, nobody gets it.
                if (unrouted) _rescue?.Invoke(delta);
            }
        }
        catch
        {
            // Diagnostics must never affect input.
        }
        return CallNextHookEx(_hook, code, wParam, lParam);
    }

    private static string ClassOf(IntPtr hwnd)
    {
        var builder = new StringBuilder(64);
        return hwnd == IntPtr.Zero || GetClassName(hwnd, builder, builder.Capacity) == 0 ? "none" : builder.ToString();
    }

    public void Dispose()
    {
        if (_hook != IntPtr.Zero) { UnhookWindowsHookEx(_hook); _hook = IntPtr.Zero; }
        if (_keyboardHook != IntPtr.Zero) { UnhookWindowsHookEx(_keyboardHook); _keyboardHook = IntPtr.Zero; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePointStruct { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MsLlHookStruct
    {
        public NativePointStruct Pt;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KbLlHookStruct
    {
        public uint VkCode;
        public uint ScanCode;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, HookProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll")]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(NativePointStruct point);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hwnd, StringBuilder text, int count);
}

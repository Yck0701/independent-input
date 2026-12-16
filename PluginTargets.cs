using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace IndependentInput
{
    internal static class PluginTargets
    {
        private const int MaxWindows = 80;
        private const int DwmCloaked = 14;
        private const uint QueryLimitedInformation = 0x1000;
        private const int ExtendedStyle = -20;
        private const long LayeredAndTransparent = 0x80000 | 0x20;
        private const uint RootAncestor = 2;
        private const int ShowNoActivate = 4;
        private const int RestoreTimeoutMs = 1500;
        private static readonly HashSet<string> ShellClasses = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd",
            "MultitaskingViewFrame", "tooltips_class32", "#32768", "SysShadow"
        };

        public static object List(string processName)
        {
            string filter = (processName ?? "").Trim();
            if (filter.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                filter = filter.Substring(0, filter.Length - 4);

            uint self = GetCurrentProcessId();
            IntPtr shell = GetShellWindow();
            IntPtr foreground = GetForegroundWindow();
            var names = new Dictionary<uint, string>();
            var windows = new List<object>();
            var title = new StringBuilder(256);
            var className = new StringBuilder(256);
            var imagePath = new StringBuilder(32768);
            bool truncated = false;

            bool completed = EnumWindows(delegate(IntPtr hwnd, IntPtr data) {
                uint pid;
                if (hwnd == shell || !IsWindowVisible(hwnd) || !IsWindowEnabled(hwnd) ||
                    GetWindowThreadProcessId(hwnd, out pid) == 0 || pid == self)
                    return true;
                if (IsExcludedWindow(hwnd, className))
                    return true;

                string name;
                if (!names.TryGetValue(pid, out name))
                {
                    name = ProcessName(pid, imagePath);
                    names.Add(pid, name);
                }
                if (name == null || (filter.Length != 0 && !String.Equals(filter, name, StringComparison.OrdinalIgnoreCase)))
                    return true;

                bool minimized = IsIconic(hwnd);
                Rect client = new Rect();
                if (!minimized && !ReadClientBounds(hwnd, out client))
                    return true;
                // For another process GetWindowTextW reads the OS-maintained top-level caption.
                // Do not send WM_GETTEXT or enumerate document controls here.
                if (GetWindowText(hwnd, title, title.Capacity) == 0)
                    return true;
                uint currentOwner;
                if (GetWindowThreadProcessId(hwnd, out currentOwner) == 0 || currentOwner != pid)
                    return true;
                if (windows.Count == MaxWindows)
                {
                    truncated = true;
                    return false;
                }
                windows.Add(new {
                    pid, hwnd = hwnd.ToInt64(), processName = name, title = title.ToString(),
                    clientWidth = client.Right - client.Left, clientHeight = client.Bottom - client.Top,
                    foreground = hwnd == foreground, minimized
                });
                return true;
            }, IntPtr.Zero);
            if (!completed && !truncated)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "无法枚举当前桌面的窗口。");
            return new {
                windows, truncated,
                note = "最小化窗口标记为 minimized，客户区尺寸记为 0。操作这类窗口前先用 restore 还原并核对尺寸。选择 foreground 为 false 的目标，使用 pid 和 hwnd；坐标以客户区左上角为原点。"
            };
        }

        public static object Restore(int pid, IntPtr hwnd)
        {
            ValidateOwner(pid, hwnd);
            if (hwnd == GetShellWindow() || !IsWindowVisible(hwnd) || !IsWindowEnabled(hwnd) ||
                IsExcludedWindow(hwnd, new StringBuilder(256)))
                throw new InvalidOperationException("指定窗口当前不可用于后台操作。");

            IntPtr initialForeground = GetForegroundWindow();
            bool changedForeground = false;
            bool wasMinimized = IsIconic(hwnd);
            if (wasMinimized)
            {
                ValidateOwner(pid, hwnd);
                // Windows restores its remembered placement, including a previously maximized state.
                // The async request leaves a nonresponsive target's message queue on its own thread.
                if (!ShowWindowAsync(hwnd, ShowNoActivate))
                    throw new InvalidOperationException("Windows 未接受还原请求。");
            }

            var watch = Stopwatch.StartNew();
            bool minimized, ready;
            Rect client;
            IntPtr foreground;
            do
            {
                ValidateOwner(pid, hwnd);
                foreground = GetForegroundWindow();
                changedForeground |= foreground != initialForeground;
                minimized = IsIconic(hwnd);
                client = new Rect();
                ready = !minimized && IsWindowVisible(hwnd) && ReadClientBounds(hwnd, out client);
                if (ready || !wasMinimized || watch.ElapsedMilliseconds >= RestoreTimeoutMs)
                    break;
                Thread.Sleep(20);
            } while (true);

            var origin = new Point();
            bool hasOrigin = ready && ClientToScreen(hwnd, ref origin);
            ValidateOwner(pid, hwnd);
            return new {
                pid, hwnd = hwnd.ToInt64(), requested = wasMinimized, restored = wasMinimized && ready,
                ready, minimized, maximized = IsZoomed(hwnd), foreground = hwnd == foreground,
                foregroundChanged = changedForeground,
                clientWidth = ready ? client.Right - client.Left : 0, clientHeight = ready ? client.Bottom - client.Top : 0,
                clientScreenX = hasOrigin ? (int?)origin.X : null, clientScreenY = hasOrigin ? (int?)origin.Y : null,
                status = ready ? (wasMinimized ? "restored" : "already_visible") : (wasMinimized ? "unconfirmed" : "unavailable")
            };
        }

        private static bool IsExcludedWindow(IntPtr hwnd, StringBuilder className)
        {
            int cloaked;
            return (DwmGetWindowAttribute(hwnd, DwmCloaked, out cloaked, sizeof(int)) == 0 && cloaked != 0) ||
                GetClassName(hwnd, className, className.Capacity) == 0 || ShellClasses.Contains(className.ToString()) ||
                (GetWindowLongPtr(hwnd, ExtendedStyle).ToInt64() & LayeredAndTransparent) == LayeredAndTransparent;
        }

        private static void ValidateOwner(int pid, IntPtr hwnd)
        {
            uint owner;
            if (pid <= 0 || pid == GetCurrentProcessId() || hwnd == IntPtr.Zero ||
                GetWindowThreadProcessId(hwnd, out owner) == 0 || owner != (uint)pid || GetAncestor(hwnd, RootAncestor) != hwnd)
                throw new InvalidOperationException("目标顶层窗口句柄与指定进程不匹配。");
        }

        private static bool ReadClientBounds(IntPtr hwnd, out Rect client)
        {
            return GetClientRect(hwnd, out client) && client.Right > client.Left && client.Bottom > client.Top;
        }

        private static string ProcessName(uint pid, StringBuilder path)
        {
            IntPtr handle = OpenProcess(QueryLimitedInformation, false, pid);
            if (handle == IntPtr.Zero) return null;
            try
            {
                int size = path.Capacity;
                return QueryFullProcessImageName(handle, 0, path, ref size)
                    ? Path.GetFileNameWithoutExtension(path.ToString()) : null;
            }
            finally { CloseHandle(handle); }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Rect { public int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential)]
        private struct Point { public int X, Y; }
        private delegate bool EnumCallback(IntPtr window, IntPtr data);
        [DllImport("user32.dll", SetLastError = true)] private static extern bool EnumWindows(EnumCallback callback, IntPtr data);
        [DllImport("user32.dll")] private static extern IntPtr GetShellWindow();
        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
        [DllImport("user32.dll")] private static extern bool IsWindowEnabled(IntPtr window);
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
        [DllImport("user32.dll")] private static extern bool IsZoomed(IntPtr window);
        [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr window, uint flags);
        [DllImport("user32.dll")] private static extern bool ClientToScreen(IntPtr window, ref Point origin);
        [DllImport("user32.dll")] private static extern bool ShowWindowAsync(IntPtr window, int command);
        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr(IntPtr window, int index);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint pid);
        [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr window, out Rect bounds);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr window, StringBuilder name, int size);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr window, StringBuilder title, int size);
        [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out int value, int size);
        [DllImport("kernel32.dll")] private static extern uint GetCurrentProcessId();
        [DllImport("kernel32.dll")] private static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool QueryFullProcessImageName(
            IntPtr process, uint flags, StringBuilder path, ref int size);
        [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
    }
}

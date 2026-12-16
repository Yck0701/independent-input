using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;
using PhysicalPoint = System.Windows.Point;

namespace IndependentInput
{
    internal static class AccessibleTextTarget
    {
        private const uint RootAncestor = 2;
        private const int HitTestTimeoutMs = 850;
        private const int MaxAncestorDepth = 32;
        private static int inspectionInProgress;

        private enum HitKind { Unknown, Editor, OtherControl }

        internal static void GuardClick(int pid, IntPtr root, IntPtr control, Point screen)
        {
            // These hosts can implement an entire editor as one HWND. The native hit test
            // alone cannot distinguish its text box from a button.
            if (!IsManagedSurface(control) && (root == control || !IsManagedSurface(root))) return;

            HitKind hit = ClassifyPoint(pid, root, screen);
            if (hit == HitKind.Editor)
                throw new InvalidOperationException("此位置是应用内输入框。独立点击已拦截，避免更改你的键盘焦点。请使用应用支持的定向编辑功能。");
            if (hit == HitKind.Unknown)
                throw new InvalidOperationException("无法安全区分这里是输入框还是普通控件。请确认目标窗口未被遮挡，并重新观察。没有发送点击。");
        }

        private static HitKind ClassifyPoint(int pid, IntPtr root, Point screen)
        {
            if (GetAncestor(WindowFromPhysicalPoint(screen), RootAncestor) != root)
                return HitKind.Unknown;
            // Query on a process thread-pool MTA, never on the overlay's UI thread.
            // A timed-out provider cannot accumulate a backlog of read-only inspections.
            if (Interlocked.CompareExchange(ref inspectionInProgress, 1, 0) != 0)
                return HitKind.Unknown;
            Task<HitKind> probe = Task.Factory.StartNew(() =>
            {
                try { return InspectAutomationHit(pid, root, screen); }
                catch (Exception) { return HitKind.Unknown; }
                finally { Interlocked.Exchange(ref inspectionInProgress, 0); }
            }, CancellationToken.None, TaskCreationOptions.None, TaskScheduler.Default);
            if (!probe.Wait(HitTestTimeoutMs)) return HitKind.Unknown;
            return GetAncestor(WindowFromPhysicalPoint(screen), RootAncestor) == root
                ? probe.Result : HitKind.Unknown;
        }

        private static HitKind InspectAutomationHit(int pid, IntPtr root, Point screen)
        {
            var at = new PhysicalPoint(screen.X, screen.Y);
            var cache = new CacheRequest { TreeFilter = Automation.RawViewCondition, TreeScope = TreeScope.Element };
            cache.Add(AutomationElement.ProcessIdProperty);
            cache.Add(AutomationElement.NativeWindowHandleProperty);
            cache.Add(AutomationElement.ControlTypeProperty);
            cache.Add(AutomationElement.BoundingRectangleProperty);
            cache.Add(AutomationElement.IsPasswordProperty);
            using (cache.Activate())
            {
                AutomationElement element = AutomationElement.FromPoint(at);
                HitKind match = HitKind.Unknown;
                for (int depth = 0; element != null && depth < MaxAncestorDepth; depth++)
                {
                    AutomationElement.AutomationElementInformation hit = element.Cached;
                    if (hit.ProcessId != pid) break;
                    if (IsTextControl(hit.ControlType) || hit.IsPassword)
                        match = HitKind.Editor;
                    else if (hit.ControlType == ControlType.ComboBox && match != HitKind.Editor)
                        return HitKind.Unknown; // UIA ComboBox can be editable without a separate hit node.
                    else if (match == HitKind.Unknown && hit.BoundingRectangle.Contains(at) && IsActionControl(hit.ControlType))
                        match = HitKind.OtherControl;

                    // FromPoint may name a different window of the same process. Only act
                    // after walking back to the exact HWND originally bound by the caller.
                    if (hit.NativeWindowHandle != 0)
                    {
                        var handle = new IntPtr(hit.NativeWindowHandle);
                        if (handle == root) return match;
                        if (GetAncestor(handle, RootAncestor) != root) break;
                    }
                    element = TreeWalker.RawViewWalker.GetParent(element, cache);
                }
                return HitKind.Unknown;
            }
        }

        private static bool IsTextControl(ControlType type)
        {
            return type == ControlType.Edit;
        }

        private static bool IsActionControl(ControlType type)
        {
            return type == ControlType.Button || type == ControlType.CheckBox || type == ControlType.RadioButton ||
                type == ControlType.Hyperlink || type == ControlType.TabItem || type == ControlType.MenuItem ||
                type == ControlType.ListItem || type == ControlType.TreeItem ||
                type == ControlType.Slider || type == ControlType.ScrollBar || type == ControlType.Thumb;
        }

        private static bool IsManagedSurface(IntPtr hwnd)
        {
            var name = new StringBuilder(128);
            if (GetClassName(hwnd, name, name.Capacity) == 0)
                throw new InvalidOperationException("无法核对点击所属窗口。没有发送点击。");
            string kind = name.ToString();
            return kind.StartsWith("Chrome_", StringComparison.OrdinalIgnoreCase) ||
                kind.StartsWith("HwndWrapper[", StringComparison.OrdinalIgnoreCase) ||
                kind.Equals("ApplicationFrameWindow", StringComparison.OrdinalIgnoreCase) ||
                kind.Equals("Windows.UI.Core.CoreWindow", StringComparison.OrdinalIgnoreCase) ||
                kind.Equals("WinUIDesktopWin32WindowClass", StringComparison.OrdinalIgnoreCase) ||
                kind.Equals("Microsoft.UI.Content.DesktopChildSiteBridge", StringComparison.OrdinalIgnoreCase) ||
                kind.Equals("Windows.UI.Composition.DesktopWindowContentBridge", StringComparison.OrdinalIgnoreCase) ||
                kind.Equals("Internet Explorer_Server", StringComparison.OrdinalIgnoreCase);
        }

        [DllImport("user32.dll")] private static extern IntPtr WindowFromPhysicalPoint(Point screen);
        [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr hwnd, StringBuilder name, int length);
    }
}

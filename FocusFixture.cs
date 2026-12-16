// Test-only executable. Test-FocusIsolation.py creates instances on an undisplayed desktop.
using System;
using System.Drawing;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Web.Script.Serialization;
using System.Windows.Forms;

internal sealed class FocusFixture : Form
{
    private const int Snapshot = 0x8041, Reset = 0x8042, TypeIntoFocus = 0x8043;
    private static readonly HashSet<IntPtr> testEditors = new HashSet<IntPtr>();
    private readonly string report;
    private readonly ObservedEdit user = new ObservedEdit();
    private readonly ObservedEdit target = new ObservedEdit();
    private readonly List<object> routed = new List<object>();

    private sealed class ObservedEdit : TextBox
    {
        public int FocusGained, FocusLost, ButtonDown, CaptureChanged;
        protected override void WndProc(ref Message m)
        {
            switch (m.Msg)
            {
                case 7: FocusGained++; break;
                case 8: FocusLost++; break;
                case 0x201: ButtonDown++; break;
                case 0x215: CaptureChanged++; break;
            }
            base.WndProc(ref m);
        }
        public void ResetCounts() { FocusGained = FocusLost = ButtonDown = CaptureChanged = 0; }
        public object State()
        {
            return new { hwnd = Handle.ToInt64(), text = Text, start = SelectionStart, length = SelectionLength,
                gained = FocusGained, lost = FocusLost, downs = ButtonDown, captureChanges = CaptureChanged };
        }
    }

    private FocusFixture(string path)
    {
        report = path;
        StartPosition = FormStartPosition.Manual;
        Location = new Point(100, 100);
        ClientSize = new Size(320, 110);
        user.Bounds = new Rectangle(10, 10, 290, 26);
        target.Bounds = new Rectangle(10, 56, 290, 26);
        Controls.AddRange(new Control[] {user, target});
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        testEditors.Add(user.Handle);
        testEditors.Add(target.Handle);
        Save();
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == Reset)
        {
            if (m.WParam != IntPtr.Zero) SetForegroundWindow(Handle);
            user.Text = "user-field";
            target.Text = "target-field";
            user.Focus();
            user.Select(2, 3);
            target.Select(1, 2);
            user.ResetCounts();
            target.ResetCounts();
            routed.Clear();
        }
        else if (m.Msg == TypeIntoFocus)
        {
            // Model the next user character going to the thread's *current* keyboard focus.
            // Never inject into the system, another app or another desktop.
            var gui = new GuiThreadInfo { Size = (uint)Marshal.SizeOf(typeof(GuiThreadInfo)) };
            IntPtr focus = GetGUIThreadInfo(GetCurrentThreadId(), ref gui) ? gui.Focus : IntPtr.Zero;
            if (testEditors.Contains(focus))
                SendMessage(focus, 0x102, m.WParam, new IntPtr(1));
            routed.Add(new { character = (int)m.WParam, focus = focus.ToInt64() });
        }
        else if (m.Msg != Snapshot)
        {
            base.WndProc(ref m);
            return;
        }
        Save();
        m.Result = new IntPtr(1);
    }

    private void Save()
    {
        object state = new { hwnd = Handle.ToInt64(), focus = GetFocus().ToInt64(),
            foreground = GetForegroundWindow().ToInt64(), capture = GetCapture().ToInt64(),
            user = user.State(), target = target.State(), routed = routed };
        File.WriteAllText(report, new JavaScriptSerializer().Serialize(state));
    }

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length < 1 || args.Length > 2) return 2;
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        using (var form = new FocusFixture(args[0]))
        using (var second = args.Length == 2 ? new FocusFixture(args[1]) : null)
        {
            if (second != null)
            {
                second.Location = new Point(480, 100);
                second.Show();
            }
            Application.Run(form);
        }
        return 0;
    }

    [DllImport("user32.dll")] private static extern IntPtr GetFocus();
    [DllImport("user32.dll")] private static extern IntPtr GetCapture();
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint thread, ref GuiThreadInfo info);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr SendMessage(
        IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct GuiThreadInfo
    {
        public uint Size, Flags;
        public IntPtr Active, Focus, Capture, MenuOwner, MoveSize, Caret;
        public int Left, Top, Right, Bottom;
    }
}

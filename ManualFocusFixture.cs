// Two disposable windows for observing focus while someone types the displayed test string.
using System;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Web.Script.Serialization;
using System.Windows.Forms;

internal static class ManualFocusFixture
{
    private const int Snapshot = 0x8051, StartPrivate = 0x8052, PrivateDigit = 0x8053;
    private const int ShowResult = 0x8054, Stop = 0x8055;
    private const string UserDigits = "1234567890";
    private const string AiText = "AI-01 AI-02 AI-03 AI-04 AI-05 AI-06 AI-07 AI-08 ";

    private sealed class TestWindow : Form
    {
        public readonly Label Instruction = new Label();
        public readonly ProbeEdit Editor = new ProbeEdit();
        public Func<int, IntPtr, bool> TestCommand;

        public TestWindow(string title, Point location, string instruction, int maxLength)
        {
            Text = title;
            StartPosition = FormStartPosition.Manual;
            Location = location;
            ClientSize = new Size(406, 118);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            Font = new Font("Microsoft YaHei UI", 10);
            Instruction.Text = instruction;
            Instruction.Bounds = new Rectangle(12, 10, 382, 55);
            Editor.Bounds = new Rectangle(12, 74, 382, 27);
            Editor.MaxLength = maxLength;
            Controls.AddRange(new Control[] { Instruction, Editor });
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override void WndProc(ref Message message)
        {
            if (TestCommand != null && TestCommand(message.Msg, message.WParam))
                message.Result = new IntPtr(1);
            else
                base.WndProc(ref message);
        }
    }

    private sealed class ProbeEdit : TextBox
    {
        public int Clicks, Captures, FocusGained, FocusLost;

        protected override void WndProc(ref Message message)
        {
            switch (message.Msg)
            {
                case 0x0007: FocusGained++; break;
                case 0x0008: FocusLost++; break;
                case 0x0201: Clicks++; break;
                case 0x0215: Captures++; break;
            }
            base.WndProc(ref message);
        }
    }

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length != 1 && (args.Length != 2 || args[1] != "--private")) return 2;
        bool privateTest = args.Length == 2;
        if (privateTest && !IsPrivateTestDesktop()) return 3;

        SetProcessDpiAwarenessContext(new IntPtr(-4));
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Rectangle work = Screen.PrimaryScreen.WorkingArea;
        Point origin = new Point(work.Left + Math.Max(20, (work.Width - 850) / 2), work.Top + 100);
        Point other = work.Width < 890 ? new Point(origin.X, origin.Y + 165) : new Point(origin.X + 432, origin.Y);
        const string instructions = "点击下方框，每秒输入 1–2 个数字。\r\n请按顺序输入 1234567890，AI 会跟随你的输入进度。";

        using (var a = new TestWindow("A · 用户键盘测试", origin, instructions, UserDigits.Length))
        using (var b = new TestWindow("B · AI 虚拟键鼠测试", other,
            "请保持在 A 输入。AI 会在这个框中输入 AI-01 到 AI-08。", AiText.Length))
        using (var context = new ApplicationContext(a))
        using (var lifetime = new Timer { Interval = privateTest ? 48000 : 230000 })
        {
            var serializer = new JavaScriptSerializer();
            bool started = false;
            int userFocusLostAtStart = 0;
            int acceptedPrivateDigits = 0;
            a.Editor.TextChanged += (sender, e) =>
            {
                if (!started && a.Editor.Text == "1")
                {
                    started = true;
                    userFocusLostAtStart = a.Editor.FocusLost;
                }
            };

            Action save = () =>
            {
                Point click = b.PointToClient(b.Editor.PointToScreen(new Point(b.Editor.Width - 18, 10)));
                var payload = new
                {
                    windowA = a.Handle.ToInt64(), windowB = b.Handle.ToInt64(),
                    controlA = a.Editor.Handle.ToInt64(), controlB = b.Editor.Handle.ToInt64(),
                    clickX = click.X, clickY = click.Y,
                    active = GetForegroundWindow().ToInt64(), focus = GetFocus().ToInt64(),
                    userDigits = PrefixLength(a.Editor.Text, UserDigits),
                    aiChars = PrefixLength(b.Editor.Text, AiText), aiCorrect = b.Editor.Text == AiText,
                    aiMouseDowns = b.Editor.Clicks, aiCaptures = b.Editor.Captures,
                    aiFocusGains = b.Editor.FocusGained, userFocusLosses = started ? a.Editor.FocusLost - userFocusLostAtStart : 0
                };
                File.WriteAllText(args[0], serializer.Serialize(payload));
            };

            a.TestCommand = (message, value) =>
            {
                if (message == Snapshot) save();
                else if (message == ShowResult)
                {
                    a.Instruction.Text = value == new IntPtr(1) ? "通过。两个输入框的测试字符分别写入，A 的输入焦点保持。"
                        : "测试结束。本次结果需要查看测试报告。";
                }
                else if (message == Stop) a.Close();
                else if (privateTest && message == StartPrivate) a.Editor.Focus();
                else if (privateTest && message == PrivateDigit)
                {
                    IntPtr focus = GetFocus();
                    if (acceptedPrivateDigits < UserDigits.Length && value.ToInt64() == UserDigits[acceptedPrivateDigits] &&
                        (focus == a.Editor.Handle || focus == b.Editor.Handle))
                    {
                        acceptedPrivateDigits++;
                        SendMessage(focus, 0x0102, value, new IntPtr(1));
                    }
                }
                else return false;
                return true;
            };
            b.FormClosed += (sender, e) => { if (a.Visible && !a.IsDisposed) a.Close(); };
            b.Show();
            a.Show();
            if (!privateTest)
            {
                // Show both test windows above the existing app without activating either one.
                const uint keepPositionSizeAndFocus = 0x0001 | 0x0002 | 0x0010;
                SetWindowPos(b.Handle, new IntPtr(-1), 0, 0, 0, 0, keepPositionSizeAndFocus);
                SetWindowPos(a.Handle, new IntPtr(-1), 0, 0, 0, 0, keepPositionSizeAndFocus);
            }
            save();
            lifetime.Tick += (sender, e) => a.Close();
            lifetime.Start();
            Application.Run(context);
        }
        return 0;
    }

    private static int PrefixLength(string actual, string expected)
    {
        return actual.Length <= expected.Length && expected.StartsWith(actual, StringComparison.Ordinal) ? actual.Length : -1;
    }

    private static bool IsPrivateTestDesktop()
    {
        IntPtr current = GetThreadDesktop(GetCurrentThreadId());
        IntPtr displayed = OpenInputDesktop(0, false, 0x0001);
        if (displayed == IntPtr.Zero) return false;
        try
        {
            string here = DesktopName(current);
            return here.StartsWith("ManualFocusTest", StringComparison.Ordinal) && here != DesktopName(displayed);
        }
        finally { CloseDesktop(displayed); }
    }

    private static string DesktopName(IntPtr desktop)
    {
        var name = new System.Text.StringBuilder(256);
        int needed;
        if (!GetUserObjectInformation(desktop, 2, name, name.Capacity * 2, out needed))
            throw new InvalidOperationException("Cannot confirm the test desktop.");
        return name.ToString();
    }

    [DllImport("user32.dll")] private static extern bool SetProcessDpiAwarenessContext(IntPtr context);
    [DllImport("user32.dll")] private static extern IntPtr GetFocus();
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y,
        int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetThreadDesktop(uint thread);
    [DllImport("user32.dll")] private static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32.dll")] private static extern bool CloseDesktop(IntPtr desktop);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetUserObjectInformation(IntPtr handle, int index, System.Text.StringBuilder value, int size, out int needed);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessage(IntPtr window, int message, IntPtr wparam, IntPtr lparam);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
}

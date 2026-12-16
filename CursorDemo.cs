using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace IndependentInput
{
    internal sealed class CursorDemo : Form
    {
        private readonly TextBox editor = new TextBox();
        private readonly ClickTarget marker = new ClickTarget();
        private readonly Label status = new Label();
        private readonly Timer clock = new Timer { Interval = 42 };
        private readonly JavaScriptSerializer json = new JavaScriptSerializer();
        private readonly Stopwatch motion = new Stopwatch();
        private readonly string routerExecutable;
        private readonly string routerArguments;
        private Process router;
        private bool pending;
        private bool closing;
        private int phase;
        private int textIndex;
        private const string DemoText = "后台输入中文";

        [STAThread]
        private static void Main()
        {
            try { SetProcessDpiAwarenessContext(new IntPtr(-4)); }
            catch (EntryPointNotFoundException) { SetProcessDPIAware(); }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new CursorDemo());
        }

        internal CursorDemo(string routerExecutable = null, string routerArguments = "")
        {
            this.routerExecutable = routerExecutable ?? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "IndependentInput.exe");
            this.routerArguments = routerArguments;
            Text = "AI 虚拟光标演示";
            Font = new Font("Microsoft YaHei UI", 10);
            BackColor = Color.FromArgb(245, 249, 251);
            ForeColor = Color.FromArgb(25, 47, 56);
            StartPosition = FormStartPosition.Manual;
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            MinimizeBox = false;
            TopMost = true;
            AutoScaleMode = AutoScaleMode.None;
            float scale;
            using (Graphics g = CreateGraphics()) { scale = g.DpiX / 96f; }
            ClientSize = new Size((int)(358 * scale), (int)(182 * scale));
            var description = new Label {
                Text = "青蓝网格箭头会点击标记，并在下方输入。",
                AutoEllipsis = true
            };
            Controls.Add(description);
            Controls.Add(editor);
            Controls.Add(marker);
            Controls.Add(status);
            Place(description, 16, 12, 330, 27, scale);
            Place(marker, 16, 44, 300, 34, scale);
            Place(editor, 16, 94, 300, 32, scale);
            Place(status, 16, 140, 330, 36, scale);
            editor.TabStop = false;
            status.Text = "正在连接后台输入程序…";
            status.ForeColor = Color.FromArgb(53, 78, 88);
            Rectangle area = Screen.PrimaryScreen.WorkingArea;
            Location = new Point(area.Left + Math.Max(0, (area.Width - Width) * 83 / 100),
                area.Top + Math.Max(0, (area.Height - Height) / 5));
            clock.Tick += delegate { Advance(); };
        }

        private static void Place(Control control, int x, int y, int width, int height, float scale)
        {
            control.SetBounds((int)(x * scale), (int)(y * scale), (int)(width * scale), (int)(height * scale));
        }

        protected override bool ShowWithoutActivation { get { return true; } }
        protected override CreateParams CreateParams
        {
            get
            {
                var data = base.CreateParams;
                data.ExStyle |= 0x08000000; // WS_EX_NOACTIVATE
                return data;
            }
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            try
            {
                var start = new ProcessStartInfo(routerExecutable, routerArguments) {
                    UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardInput = true, RedirectStandardOutput = true,
                    StandardOutputEncoding = new UTF8Encoding(false)
                };
                router = Process.Start(start);
                router.OutputDataReceived += Receive;
                router.BeginOutputReadLine();
                int processId;
                using (Process self = Process.GetCurrentProcess()) { processId = self.Id; }
                Send(new { action = "bind", pid = processId, hwnd = Handle.ToInt64() });
                status.Text = "演示中 · 可继续使用自己的键鼠";
                motion.Start();
                clock.Start();
            }
            catch (Exception error) { Fail(error.Message); }
        }

        private void Send(object request)
        {
            pending = true;
            // The input stream uses the OS console encoding on older .NET versions.
            string line = System.Text.RegularExpressions.Regex.Replace(json.Serialize(request),
                @"[^\u0000-\u007f]", m => "\\u" + ((int)m.Value[0]).ToString("x4"));
            router.StandardInput.WriteLine(line);
            router.StandardInput.Flush();
        }

        private void Receive(object sender, DataReceivedEventArgs e)
        {
            try
            {
                BeginInvoke(new Action(delegate {
                    if (closing) return;
                    pending = false;
                    if (e.Data == null) { Fail("输入程序已退出"); return; }
                    var reply = json.Deserialize<System.Collections.Generic.Dictionary<string, object>>(e.Data);
                    if (!(bool)reply["ok"]) { Fail(Convert.ToString(reply["error"])); }
                }));
            }
            catch (InvalidOperationException) { } // Window closed while the final response was in flight.
        }

        private void Advance()
        {
            if (pending || closing) return;
            Point textPoint = new Point(editor.Left + editor.Width / 3, editor.Top + editor.Height / 2);
            Point markerPoint = new Point(marker.Left + marker.Width * 2 / 3, marker.Top + marker.Height / 2);
            try
            {
                if (phase == 0 || phase == 2)
                {
                    double t = Math.Min(1, motion.ElapsedMilliseconds / 1150.0);
                    double blend = t * t * (3 - 2 * t);
                    Point a = phase == 0 ? textPoint : markerPoint;
                    Point b = phase == 0 ? markerPoint : textPoint;
                    Send(new { action = "move", x = a.X + (int)((b.X-a.X) * blend), y = a.Y + (int)((b.Y-a.Y) * blend) });
                    if (t >= 1) NextPhase();
                }
                else if (phase == 1 && motion.ElapsedMilliseconds >= 230)
                {
                    Send(new { action = "click", x = markerPoint.X, y = markerPoint.Y });
                    NextPhase();
                }
                else if (phase == 3 && motion.ElapsedMilliseconds >= 240)
                {
                    if (textIndex < DemoText.Length)
                    {
                        Send(new { action = "type", control = editor.Handle.ToInt64(), text = DemoText[textIndex++].ToString() });
                        motion.Restart();
                    }
                    else if (motion.ElapsedMilliseconds >= 1000) NextPhase();
                }
                else if (phase == 4 && motion.ElapsedMilliseconds >= 120)
                {
                    if (textIndex > 0)
                    {
                        Send(new { action = "key", control = editor.Handle.ToInt64(), key = "BACKSPACE" });
                        textIndex--;
                        motion.Restart();
                    }
                    else NextPhase();
                }
            }
            catch (Exception error) { Fail(error.Message); }
        }

        private void NextPhase() { phase = (phase + 1) % 5; motion.Restart(); }
        private void Fail(string reason) { clock.Stop(); status.Text = "演示已暂停 · " + reason; }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            closing = true;
            clock.Dispose();
            if (router != null)
            {
                router.OutputDataReceived -= Receive;
                try
                {
                    router.StandardInput.Close(); // Router exits on EOF, including if the demo is terminated.
                    if (!router.WaitForExit(900) && !router.HasExited) router.Kill();
                }
                catch (InvalidOperationException) { }
                finally { router.Dispose(); }
            }
            base.OnFormClosed(e);
        }

        // A mouse target without focus or capture behaviour. The displayed count is updated by the
        // actual window-directed button pair delivered by IndependentInput.exe.
        private sealed class ClickTarget : Control
        {
            private int clicks;
            private bool pressed;

            public ClickTarget()
            {
                SetStyle(ControlStyles.Selectable, false);
                TabStop = false;
                BackColor = Color.FromArgb(17, 55, 75);
                ForeColor = Color.White;
            }
            protected override void WndProc(ref Message m)
            {
                if (m.Msg == 0x0201) { pressed = true; return; }
                if (m.Msg == 0x0202 && pressed) { pressed = false; clicks++; Invalidate(); return; }
                base.WndProc(ref m);
            }
            protected override void OnPaint(PaintEventArgs e)
            {
                base.OnPaint(e);
                TextRenderer.DrawText(e.Graphics, "点击标记  ·  已收到 " + clicks + " 次", Font, ClientRectangle,
                    ForeColor, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            }
        }

        [DllImport("user32.dll")]
        private static extern bool SetProcessDpiAwarenessContext(IntPtr value);
        [DllImport("user32.dll")]
        private static extern bool SetProcessDPIAware();
    }
}

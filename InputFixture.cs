using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace IndependentInput
{
    internal static class InputFixture
    {
        [STAThread]
        private static int Main(string[] args)
        {
            bool slowPointer = args.Length == 2 && args[1] == "--slow-pointer";
            if (args.Length != 1 && !slowPointer)
                return 2;
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            using (var window = new FixtureWindow(Path.GetFullPath(args[0]), slowPointer))
                Application.Run(window);
            return 0;
        }
    }

    internal sealed class FixtureWindow : Form
    {
        private readonly string report;
        private readonly TextBox editor;
        private readonly MouseSurface surface;
        private readonly bool slowPointer;
        private readonly Rectangle searchBox = new Rectangle(12, 164, 240, 29);
        private Point? firstSearchHover;
        private Point? searchHover;
        private Point? searchDown;
        private bool searchActive;
        private string searchText = String.Empty;
        private int backDowns, backChars, backUps;
        private int searchMoves, searchDowns, searchUps;
        private long firstMoveMs, firstDownMs;
        private readonly List<object> spaceEvents = new List<object>();
        private readonly Stopwatch messageClock = Stopwatch.StartNew();

        internal FixtureWindow(string reportPath, bool slowPointer)
        {
            report = reportPath;
            this.slowPointer = slowPointer;
            Text = "Independent input test fixture";
            StartPosition = FormStartPosition.Manual;
            Location = new Point(-30000, -30000);
            ClientSize = new Size(280, 204);
            ShowInTaskbar = false;

            editor = new TextBox
            {
                Location = new Point(12, 12), Size = new Size(240, 46), Multiline = true, TabIndex = 1
            };
            surface = new MouseSurface(WriteReport)
            {
                Location = new Point(12, 65), Size = new Size(240, 90), TabIndex = 0, TabStop = true
            };
            Controls.Add(editor);
            Controls.Add(surface);
            ActiveControl = surface;
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                var parameters = base.CreateParams;
                parameters.ExStyle |= 0x08000000; // WS_EX_NOACTIVATE
                return parameters;
            }
        }

        protected override void OnShown(EventArgs args)
        {
            base.OnShown(args);
            WriteReport();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            e.Graphics.DrawRectangle(searchActive ? Pens.CadetBlue : Pens.Gray, searchBox);
            TextRenderer.DrawText(e.Graphics, searchText.Length == 0 ? "Search" : searchText, Font,
                searchBox, ForeColor, TextFormatFlags.Left | TextFormatFlags.VerticalCenter);
        }

        protected override void WndProc(ref Message message)
        {
            if (message.Msg >= 0x0200 && message.Msg <= 0x0202)
            {
                long packed = message.LParam.ToInt64();
                Point point = new Point(unchecked((short)packed), unchecked((short)(packed >> 16)));
                if (searchBox.Contains(point))
                {
                    switch (message.Msg)
                    {
                        case 0x0200: // WM_MOUSEMOVE updates hover before the hit test.
                            if (++searchMoves == 1 && slowPointer)
                                firstMoveMs = DelayPointerMessage(750);
                            if (!firstSearchHover.HasValue) firstSearchHover = point;
                            searchHover = point;
                            if (slowPointer) WriteReport();
                            break;
                        case 0x0201: // WM_LBUTTONDOWN
                            if (++searchDowns == 1 && slowPointer)
                                firstDownMs = DelayPointerMessage(4250);
                            searchDown = searchHover == point ? (Point?)point : null;
                            if (slowPointer) WriteReport();
                            break;
                        case 0x0202: // WM_LBUTTONUP
                            searchUps++;
                            searchActive = searchDown == point;
                            Invalidate(searchBox);
                            WriteReport();
                            break;
                    }
                    return;
                }
                if (message.Msg == 0x0200) searchHover = null;
            }
            if (searchActive && (message.Msg == 0x0100 || message.Msg == 0x0101 || message.Msg == 0x0102))
            {
                char code = unchecked((char)message.WParam.ToInt64());
                if (code == ' ')
                {
                    spaceEvents.Add(new {
                        hwnd = message.HWnd.ToInt64(), msg = message.Msg, vk = message.WParam.ToInt64(),
                        flags = unchecked((uint)message.LParam.ToInt64()), atMs = messageClock.Elapsed.TotalMilliseconds
                    });
                }
                if (message.Msg == 0x0102) // WM_CHAR supplies UTF-16 code units.
                {
                    if (code == '\b')
                    {
                        backChars++;
                        if (searchText.Length > 0) searchText = searchText.Remove(searchText.Length - 1);
                    }
                    else
                    {
                        searchText += code;
                        // Wait for the other UTF-16 unit before serializing this scalar to disk.
                        if (Char.IsHighSurrogate(code)) return;
                    }
                    Invalidate(searchBox);
                }
                else if (code == '\b')
                {
                    if (message.Msg == 0x0100) backDowns++;
                    else backUps++;
                }
                WriteReport();
                return;
            }
            base.WndProc(ref message);
        }

        private static long DelayPointerMessage(int milliseconds)
        {
            var elapsed = Stopwatch.StartNew();
            Thread.Sleep(milliseconds);
            return elapsed.ElapsedMilliseconds;
        }

        private void WriteReport()
        {
            var reportData = new
            {
                hwnd = Handle.ToInt64(), editor = editor.Handle.ToInt64(),
                downs = surface.Downs, ups = surface.Ups, moves = surface.Moves,
                searchX = searchBox.Left, searchY = searchBox.Top, searchActive, searchText,
                firstSearchHoverX = firstSearchHover.HasValue ? firstSearchHover.Value.X : -1,
                firstSearchHoverY = firstSearchHover.HasValue ? firstSearchHover.Value.Y : -1,
                searchDownX = searchDown.HasValue ? searchDown.Value.X : -1,
                searchDownY = searchDown.HasValue ? searchDown.Value.Y : -1,
                backDowns, backChars, backUps, searchMoves, searchDowns, searchUps, firstMoveMs, firstDownMs, spaceEvents
            };
            File.WriteAllText(report, new JavaScriptSerializer().Serialize(reportData));
        }

        private sealed class MouseSurface : Panel
        {
            private readonly Action writeReport;
            public int Downs { get; private set; }
            public int Ups { get; private set; }
            public int Moves { get; private set; }

            internal MouseSurface(Action writeReport)
            {
                this.writeReport = writeReport;
                SetStyle(ControlStyles.Selectable, true);
            }

            protected override void WndProc(ref Message message)
            {
                switch (message.Msg)
                {
                    case 0x0201:  // WM_LBUTTONDOWN
                    case 0x0207:  // WM_MBUTTONDOWN
                        Downs++;
                        return;
                    case 0x0202:  // WM_LBUTTONUP
                    case 0x0208:  // WM_MBUTTONUP
                        Ups++;
                        writeReport();
                        return;
                    case 0x0200:  // WM_MOUSEMOVE
                        Moves++;
                        return;
                    default:
                        base.WndProc(ref message);
                        return;
                }
            }
        }
    }
}

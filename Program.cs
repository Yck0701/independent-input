using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace IndependentInput
{
    internal static class Program
    {
        [STAThread]
        internal static int Main(string[] args)
        {
            if (args.Length > 1 || (args.Length == 1 && args[0] != "--no-overlay"))
            {
                Console.Error.WriteLine("Usage: IndependentInput.exe [--no-overlay]");
                return 2;
            }

            try
            {
                if (!SetProcessDpiAwarenessContext(new IntPtr(-4)))
                    SetProcessDPIAware();
            }
            catch (EntryPointNotFoundException)
            {
                SetProcessDPIAware();
            }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            using (var router = new InputRouter(args.Length == 0))
            {
                Application.Run(router);
            }
            return 0;
        }

        [DllImport("user32.dll")]
        private static extern bool SetProcessDPIAware();

        [DllImport("user32.dll")]
        private static extern bool SetProcessDpiAwarenessContext(IntPtr dpiContext);
    }

    internal sealed class InputRouter : ApplicationContext
    {
        private readonly ConcurrentQueue<string> requests = new ConcurrentQueue<string>();
        private readonly JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = 65536, RecursionLimit = 15 };
        private readonly System.Windows.Forms.Timer timer;
        private readonly CursorOverlay overlay;
        private WindowInput target;
        private volatile bool inputClosed;

        internal InputRouter(bool showOverlay)
        {
            Console.InputEncoding = new System.Text.UTF8Encoding(false);
            Console.OutputEncoding = new System.Text.UTF8Encoding(false);
            if (showOverlay)
                overlay = new CursorOverlay();

            var reader = new Thread(ReadRequests) { IsBackground = true };
            reader.Start();
            timer = new System.Windows.Forms.Timer { Interval = 20 };
            timer.Tick += Drain;
            timer.Start();
        }

        private void ReadRequests()
        {
            try
            {
                string line;
                while ((line = Console.ReadLine()) != null)
                    requests.Enqueue(line);
            }
            catch (IOException)
            {
                // The controlling process closed the input pipe.
            }
            finally
            {
                inputClosed = true;
            }
        }

        private void Drain(object sender, EventArgs args)
        {
            string line;
            if (!requests.TryDequeue(out line))
            {
                if (inputClosed)
                    ExitThread();
                return;
            }

            object id = null;
            bool stop = false;
            try
            {
                var request = json.Deserialize<Dictionary<string, object>>(line);
                if (request == null)
                    throw new ArgumentException("Expected a JSON request object.");
                request.TryGetValue("id", out id);
                string action = Text(request, "action");
                object result = Dispatch(action, request);
                Reply(new { id, ok = true, result });
                stop = action == "stop";
            }
            catch (Exception error)
            {
                Reply(new { id, ok = false, error = error.Message });
            }
            if (stop)
                ExitThread();
        }

        private object Dispatch(string action, Dictionary<string, object> request)
        {
            if (action == "stop")
                return new { stopped = true };
            if (action == "state")
            {
                SystemPointer point;
                if (!GetCursorPos(out point))
                    throw new InvalidOperationException("Could not read the Windows pointer.");
                return new
                {
                    cursor = new { x = point.X, y = point.Y }, foreground = GetForegroundWindow().ToInt64(),
                    overlayVisible = overlay != null && overlay.Visible
                };
            }
            if (action == "bind")
            {
                target = new WindowInput((int)Number(request, "pid", 1, Int32.MaxValue), Handle(request, "hwnd"));
                if (overlay != null)
                    overlay.Hide();
                return new { pid = target.ProcessId, hwnd = target.Window.ToInt64() };
            }
            if (target == null)
                throw new InvalidOperationException("Bind an exact PID and window handle before sending input.");

            bool activityRequested = false;
            Action<Point> showActivity = overlay == null ? null : new Action<Point>(point => {
                activityRequested = true;
                UpdateDisplay(() => {
                    overlay.MoveTo(point);
                    overlay.StartActivity();
                });
            });
            try
            {
                switch (action)
                {
                    case "move":
                    case "click":
                        int x = Pixel(request, "x");
                        int y = Pixel(request, "y");
                        Point point = target.ScreenPoint(x, y);
                        if (showActivity != null) showActivity(point);
                        string delivery = action == "click" ? target.Click(x, y) : "window";
                        if (overlay != null && action == "click") UpdateDisplay(overlay.Pulse);
                        return new { x, y, delivery };
                    case "drag":
                        int fromX = Pixel(request, "fromX");
                        int fromY = Pixel(request, "fromY");
                        int toX = Pixel(request, "toX");
                        int toY = Pixel(request, "toY");
                        Point end = target.ScreenPoint(toX, toY);
                        if (showActivity != null) showActivity(end);
                        target.Drag(fromX, fromY, toX, toY, Text(request, "button"));
                        return new { x = toX, y = toY, delivery = "window" };
                    case "type":
                        string text = Text(request, "text");
                        target.TypeText(EditControl(request), text, showActivity);
                        return new { characters = text.Length, delivery = "window" };
                    case "key":
                        target.PressKey(EditControl(request), Text(request, "key"), showActivity);
                        return new { delivery = "window" };
                    case "read":
                        return new { text = target.ReadText(EditControl(request)) };
                    default:
                        throw new ArgumentException("Unknown input action: " + action);
                }
            }
            finally
            {
                if (activityRequested) UpdateDisplay(overlay.EndActivity);
            }
        }

        private static void UpdateDisplay(Action render)
        {
            try { render(); }
            catch (Exception error) { Trace.WriteLine(error); }
        }

        private static string Text(Dictionary<string, object> request, string field)
        {
            object value;
            if (!request.TryGetValue(field, out value) || !(value is string))
                throw new ArgumentException("Expected a string for " + field + ".");
            return (string)value;
        }

        private static long Number(Dictionary<string, object> request, string field, long min, long max)
        {
            object value;
            long number;
            if (!request.TryGetValue(field, out value) || !(value is int || value is long)
                || !Int64.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out number) || number < min || number > max)
                throw new ArgumentException("Expected an integer in range for " + field + ".");
            return number;
        }

        private static IntPtr Handle(Dictionary<string, object> request, string field)
        {
            return new IntPtr(Number(request, field, 1, Int64.MaxValue));
        }

        private static IntPtr EditControl(Dictionary<string, object> request)
        {
            return request.ContainsKey("control") ? Handle(request, "control") : IntPtr.Zero;
        }

        private static int Pixel(Dictionary<string, object> request, string field)
        {
            return (int)Number(request, field, 0, 32767);
        }

        private void Reply(object response)
        {
            Console.WriteLine(json.Serialize(response));
            Console.Out.Flush();
        }

        protected override void ExitThreadCore()
        {
            timer.Stop();
            timer.Dispose();
            if (overlay != null)
                overlay.Dispose();
            base.ExitThreadCore();
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SystemPointer
        {
            public int X;
            public int Y;
        }

        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out SystemPointer point);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();
    }
}

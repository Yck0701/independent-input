using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace IndependentInput
{
    internal sealed class McpServer
    {
        private const long MaxHandle = 9007199254740991L;
        private const string PreferredVersion = "2025-11-25";
        private readonly JavaScriptSerializer json = new JavaScriptSerializer {
            MaxJsonLength = 2 * 1024 * 1024, RecursionLimit = 32
        };
        private readonly Control dispatcher;
        private readonly Dictionary<string, Tool> tools = new Dictionary<string, Tool>();
        private PointerDisplay overlay;
        private Hover previousHover;
        private string version;
        private bool initialized;

        private sealed class Hover
        {
            public int Pid;
            public IntPtr Root, Control;
            public Point Client, Screen;
            public bool FromFrame;
            public string CaptureId;
            public readonly Stopwatch Age = Stopwatch.StartNew();
        }

        private static readonly string[] EditKeys = { "backspace", "delete", "home", "end", "left", "right", "up", "down" };
        private static readonly string[] WindowKeys = { "backspace", "space" };
        private static readonly string[] FrameFields = { "pid", "window_id", "window_bounds", "screenshot_width", "screenshot_height" };
        private static readonly string[] BoundsFields = { "x", "y", "width", "height" };
        private static readonly Dictionary<string, object> Fields = new Map {
            { "processName", new { type = "string", maxLength = 260, description = "按进程名筛选，可省略。" } },
            { "pid", new { type = "integer", minimum = 1, maximum = Int32.MaxValue, description = "list_windows 返回的进程 ID。" } },
            { "hwnd", new { type = "integer", minimum = 1, maximum = MaxHandle, description = "目标顶层窗口句柄。" } },
            { "control", new { type = "integer", minimum = 1, maximum = MaxHandle, description = "编辑控件句柄。目标窗口仅有一个合适的编辑控件时可省略。" } },
            { "x", new { type = "integer", minimum = 0, maximum = 32767, description = "客户区横向像素，从左边缘起算。" } },
            { "y", new { type = "integer", minimum = 0, maximum = 32767, description = "客户区纵向像素，从上边缘起算。" } },
            { "action", new { type = "string", @enum = new[] { "move", "click", "select_editor" } } },
            { "allowForeground", new { type = "boolean", @default = false, description = "用户允许前台操作时设为 true。输入仍定向投递到指定窗口。" } },
            { "holdMs", new { type = "integer", minimum = 50, maximum = 1500, @default = 250, description = "仅用于空格快捷键的按住时长，单位毫秒。" } },
            { "frame", CaptureSchema() },
            { "text", new { type = "string", maxLength = 65536, description = "插入当前选区的 Unicode 文字，最多 65536 个 UTF-16 码元。" } },
            { "key", new { type = "string", @enum = EditKeys, description = "一个基础编辑键。" } }
        };

        private static object CaptureSchema()
        {
            var size = new { type = "integer", minimum = 1, maximum = Int32.MaxValue };
            var position = new { type = "integer", minimum = Int32.MinValue, maximum = Int32.MaxValue };
            return new {
                type = "object", required = FrameFields, additionalProperties = false,
                anyOf = new[] { new { required = new[] { "screenshot_frame_valid" } }, new { required = new[] { "capture_id" } } },
                description = "从客户端获取目标窗口的原始截图和实际边界，按下列字段传入。当截图工具没有提供 screenshot_frame_valid 时，传入同次截图的 capture_id。",
                properties = new {
                    pid = size, window_id = new { type = "integer", minimum = 1, maximum = MaxHandle },
                    window_bounds = new { type = "object", required = BoundsFields, additionalProperties = false,
                        properties = new { x = position, y = position, width = size, height = size } },
                    screenshot_width = size, screenshot_height = size,
                    screenshot_frame_valid = new { type = "boolean", @enum = new[] { true } },
                    capture_id = new { type = "string", pattern = @"\S", description = "电脑控制返回的捕获标识。插件使用实时窗口几何核对坐标。" }
                }
            };
        }

        private sealed class Tool
        {
            public object Description;
            public Map Properties;
            public string[] Required;
            public Func<Map, object> Call;
        }

        [STAThread]
        internal static int Main(string[] args)
        {
            if (args.Length == 1 && args[0] == "--preview-router")
                return Program.Main(new string[0]);
            if (args.Length != 0)
            {
                Console.Error.WriteLine("Usage: IndependentInputMcp.exe [--preview-router]");
                return 2;
            }

            Console.InputEncoding = new UTF8Encoding(false);
            Console.OutputEncoding = new UTF8Encoding(false);
            try { SetProcessDpiAwarenessContext(new IntPtr(-4)); }
            catch (EntryPointNotFoundException) { SetProcessDPIAware(); }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            using (var control = new Control())
            {
                // The hidden handle marshals UI calls onto this STA. The blocking reader wakes on
                // incoming requests or EOF, so an idle server needs no polling timer.
                control.CreateControl();
                var server = new McpServer(control);
                var reader = new Thread(server.ReadTransport) { IsBackground = true };
                reader.Start();
                try { Application.Run(); }
                finally
                {
                    PluginPreview.Close();
                    if (server.overlay != null) server.overlay.Dispose();
                }
            }
            return 0;
        }

        private McpServer(Control control)
        {
            dispatcher = control;
            Add("list_windows", "列出窗口的 PID、HWND 和最小化状态（minimized）。优先按目标应用的进程名筛选。", "", "processName",
                a => PluginTargets.List(a.ContainsKey("processName") ? (string)a["processName"] : null));
            Add("restore_window", "用户明确要求还原目标窗口时，尝试在后台还原指定的最小化窗口，并返回读回的实际窗口状态。", "pid hwnd", "",
                a => PluginTargets.Restore(Convert.ToInt32(a["pid"]), new IntPtr(Convert.ToInt64(a["hwnd"]))));
            Add("list_editors", "列出指定窗口内原生编辑控件的句柄、位置和可写状态，不读取正文。", "pid hwnd", "",
                a => Target(a).ListEditors());
            Add("move", "将青蓝网格 AI 指针移到指定窗口，在该点发送定向悬停消息。", "pid hwnd x y", "allowForeground",
                a => Pointer(a, false));
            Add("click", "定向操作窗口内控件。输入文字时优先 list_editors 后直接 type；按截图指定输入框请用 frame_pointer(select_editor)。", "pid hwnd x y", "allowForeground",
                a => Pointer(a, true));
            var imagePixel = new { type = "integer", minimum = 0, maximum = Int32.MaxValue,
                description = "相对截图左上角的图像像素，用本次返回的截图分辨率定位。" };
            Add("frame_pointer", "按窗口原图定位。输入框用 select_editor 在支持的原生控件中定位插入点；无法隔离时停止。普通控件用 move，观察悬停后的新图，再同点 click。",
                "action x y frame", "allowForeground", FramePointer, new Map { { "x", imagePixel }, { "y", imagePixel } });
            Add("type", "向指定窗口中的原生编辑控件写入 Unicode 文本。", "pid hwnd text", "control allowForeground",
                a => {
                    string text = (string)a["text"];
                    var target = Target(a);
                    WithKeyboardActivity(target, false, show => target.TypeText(Editor(a), text, show));
                    return new { delivered = true, characters = text.Length };
                });
            Add("key", "向原生编辑控件发送一个基础编辑键。", "pid hwnd key", "control allowForeground",
                a => {
                    var target = Target(a);
                    WithKeyboardActivity(target, false, show => target.PressKey(Editor(a), (string)a["key"], show));
                    return new { delivered = true };
                });
            Add("read", "读回指定原生编辑控件中的文本，用于核对输入结果。", "pid hwnd", "control",
                a => new { text = Target(a).ReadText(Editor(a)) });
            Add("window_text", "向已处于编辑状态的后台自绘窗口发送单行文字，并用截图核对。双窗口同时打字请用原生控件的 type。",
                "pid hwnd text", "allowForeground", a => {
                    string text = (string)a["text"];
                    var target = Target(a);
                    WithKeyboardActivity(target, true, show => target.TypeWindowText(text, show));
                    return new { delivered = true, characters = text.Length };
                }, new Map { { "text", new { type = "string", minLength = 1, maxLength = WindowInput.MaxWindowTextLength } } });
            Add("window_key", "后台自绘窗口编辑文本时可退格。界面明确提示空格快捷键并且未编辑文本时可发送 space 并调整 holdMs。操作后观察实际结果。",
                "pid hwnd key", "allowForeground holdMs", a => {
                    var target = Target(a);
                    int? holdMs = a.ContainsKey("holdMs") ? (int?)Convert.ToInt32(a["holdMs"]) : null;
                    WithKeyboardActivity(target, true, show => target.PressWindowKey((string)a["key"], holdMs, show));
                    return new { delivered = true };
                }, new Map { { "key", new { type = "string", @enum = WindowKeys } } });
            Add("state", "读取当前系统鼠标位置、前台 HWND 和本插件的光标可见状态。", "", "", a => State());
            Add("hide", "隐藏当前 AI 光标、活动柔光和点击光晕。", "", "",
                a => { previousHover = null; if (overlay != null) overlay.Hide(); return new { visible = false }; });
            Add("demo", "显示独立演示窗口，循环演示真实的定向点击、输入中文与退格。关闭窗口即可结束演示。", "", "",
                a => dispatcher.Invoke(new Func<object>(PluginPreview.Show)));
        }

        private void Add(string name, string description, string requiredFields, string optionalFields, Func<Map, object> run,
            Map overrides = null)
        {
            string[] required = requiredFields.Split(new[] {' '}, StringSplitOptions.RemoveEmptyEntries);
            string[] all = (requiredFields + " " + optionalFields).Split(new[] {' '}, StringSplitOptions.RemoveEmptyEntries);
            var props = new Map();
            foreach (string field in all)
                props.Add(field, overrides != null && overrides.ContainsKey(field) ? overrides[field] : Fields[field]);
            tools.Add(name, new Tool {
                Properties = props, Required = required, Call = run,
                Description = new { name, description, inputSchema = new { type = "object", properties = props, required, additionalProperties = false } }
            });
        }

        private void ReadTransport()
        {
            try
            {
                string line;
                while ((line = Console.ReadLine()) != null)
                {
                    object envelope;
                    try { envelope = json.DeserializeObject(line); }
                    catch (ArgumentException) { Write(Error(null, -32700, "Invalid JSON.")); continue; }
                    catch (InvalidOperationException) { Write(Error(null, -32700, "Invalid JSON.")); continue; }

                    object response;
                    var batch = envelope as object[];
                    if (batch != null && version == "2025-03-26" && batch.Length > 0)
                    {
                        // Batching was supported only by this protocol revision.
                        var replies = new List<object>();
                        foreach (object item in batch)
                        {
                            object reply = Handle(item);
                            if (reply != null) replies.Add(reply);
                        }
                        response = replies.Count > 0 ? replies : null;
                    }
                    else response = Handle(envelope);
                    if (response != null) Write(response);
                }
            }
            catch (IOException) { /* The client closed its pipe. */ }
            finally { dispatcher.BeginInvoke(new Action(Application.ExitThread)); }
        }

        private object Handle(object payload)
        {
            var request = payload as Map;
            object id = null, field;
            if (request == null || !request.TryGetValue("jsonrpc", out field) || !Object.Equals(field, "2.0") ||
                !request.TryGetValue("method", out field) || !(field is string))
                return Error(null, -32600, "Invalid JSON-RPC request.");
            string method = (string)field;
            if (!request.TryGetValue("id", out id))
            {
                if (method == "notifications/initialized" && version != null) initialized = true;
                return null;
            }
            if (!(id is string || id is int || id is long))
                return Error(null, -32600, "Expected a string or integer request id.");
            Map args = new Map();
            if (request.TryGetValue("params", out field) && (args = field as Map) == null)
                return Error(id, -32602, "Expected an object for params.");

            if (method == "ping") return Result(id, new Map());
            if (method == "initialize")
            {
                if (version != null) return Error(id, -32600, "Already initialized.");
                if (!args.TryGetValue("protocolVersion", out field) || !(field is string))
                    return Error(id, -32602, "Expected protocolVersion.");
                string proposed = (string)field;
                switch (proposed)
                {
                    case "2024-11-05": case "2025-03-26": case "2025-06-18": case PreferredVersion: version = proposed; break;
                    default: version = PreferredVersion; break;
                }
                return Result(id, new { protocolVersion = version, capabilities = new { tools = new Map() },
                    serverInfo = new { name = "yuanchenkai.independent-input", title = "独立AI虚拟键鼠", version = "1.0.10" } });
            }
            if (!initialized) return Error(id, -32002, "Initialize the session and send notifications/initialized first.");
            if (method == "tools/list")
            {
                if (args.ContainsKey("cursor")) return Error(id, -32602, "The tool list has only one page.");
                var items = new List<object>();
                foreach (Tool tool in tools.Values) items.Add(tool.Description);
                return Result(id, new { tools = items });
            }
            if (method != "tools/call") return Error(id, -32601, "Unknown method.");
            Tool selected;
            if (!args.TryGetValue("name", out field) || !(field is string) || !tools.TryGetValue((string)field, out selected))
                return Error(id, -32602, "Unknown or missing tool name.");
            Map input = new Map();
            if (args.TryGetValue("arguments", out field) && (input = field as Map) == null)
                return Error(id, -32602, "Expected an object for arguments.");

            try
            {
                Validate(selected, input);
                // Keep native input ordered on this reader; a slow target must not stall display ticks.
                return Result(id, ToolContent(json.Serialize(selected.Call(input)), false));
            }
            catch (Exception ex)
            {
                var wrapped = ex as System.Reflection.TargetInvocationException;
                Exception cause = wrapped != null && wrapped.InnerException != null ? wrapped.InnerException : ex;
                return Result(id, ToolContent(cause.Message, true));
            }
        }

        private static void Validate(Tool tool, Map input)
        {
            foreach (string required in tool.Required)
                if (!input.ContainsKey(required)) throw new ArgumentException("Missing argument: " + required);
            foreach (var entry in input)
            {
                string key = entry.Key;
                if (!tool.Properties.ContainsKey(key)) throw new ArgumentException("Unknown argument: " + key);
                if (key == "frame") continue; // The nested metadata is validated before resolving the window.
                if (key == "allowForeground")
                {
                    if (!(entry.Value is bool)) throw new ArgumentException("Expected a boolean for allowForeground.");
                    continue;
                }
                if (key == "action")
                {
                    if (!Object.Equals(entry.Value, "move") && !Object.Equals(entry.Value, "click") &&
                        !Object.Equals(entry.Value, "select_editor"))
                        throw new ArgumentException("Expected move, click or select_editor for action.");
                    continue;
                }
                if (key == "text" || key == "processName" || key == "key")
                {
                    var value = entry.Value as string;
                    if (value == null) throw new ArgumentException("Expected a string for " + key);
                    if ((key == "text" && (value.Length > 65536 || value.IndexOf('\0') >= 0)) ||
                        (key == "processName" && value.Length > 260) ||
                        (key == "key" && Array.IndexOf(tool.Properties.ContainsKey("holdMs") ? WindowKeys : EditKeys, value) < 0))
                        throw new ArgumentException("Unsupported value for " + key);
                    continue;
                }
                if (!(entry.Value is int || entry.Value is long)) throw new ArgumentException("Expected an integer for " + key);
                long number = Convert.ToInt64(entry.Value);
                if (key == "holdMs")
                {
                    if (number < 50 || number > 1500 || !Object.Equals(input["key"], "space"))
                        throw new ArgumentException("holdMs is 50 to 1500 milliseconds and applies only to space.");
                    continue;
                }
                bool pixel = key == "x" || key == "y";
                long max = pixel ? (tool.Properties.ContainsKey("frame") ? Int32.MaxValue : 32767)
                    : key == "pid" ? Int32.MaxValue : MaxHandle;
                if (number < (pixel ? 0 : 1) || number > max) throw new ArgumentOutOfRangeException(key);
            }
        }

        private static WindowInput Target(Map args)
        {
            return new WindowInput(Convert.ToInt32(args["pid"]), new IntPtr(Convert.ToInt64(args["hwnd"])), AllowsForeground(args));
        }

        private static bool AllowsForeground(Map args)
        {
            return args.ContainsKey("allowForeground") && (bool)args["allowForeground"];
        }

        private static IntPtr Editor(Map args)
        {
            return args.ContainsKey("control") ? new IntPtr(Convert.ToInt64(args["control"])) : IntPtr.Zero;
        }

        private object Pointer(Map args, bool click)
        {
            return Pointer(Target(args), Convert.ToInt32(args["x"]), Convert.ToInt32(args["y"]), click);
        }

        private static Map RequireFields(object input, string name, string[] fields, params string[] optional)
        {
            var map = input as Map;
            if (map == null) throw new ArgumentException("Expected an object for " + name);
            foreach (string key in fields)
                if (!map.ContainsKey(key)) throw new ArgumentException("Missing " + name + "." + key);
            foreach (string key in map.Keys)
                if (Array.IndexOf(fields, key) < 0 && Array.IndexOf(optional, key) < 0)
                    throw new ArgumentException("Unexpected field: " + name + "." + key);
            return map;
        }

        private static long FrameInteger(Map map, string key, long min, long max)
        {
            object value = map[key];
            if (!(value is int || value is long)) throw new ArgumentException("Expected an integer for " + key);
            long n = Convert.ToInt64(value);
            if (n < min || n > max) throw new ArgumentOutOfRangeException(key);
            return n;
        }

        private object FramePointer(Map args)
        {
            Map frame = RequireFields(args["frame"], "frame", FrameFields, "screenshot_frame_valid", "capture_id");
            object valid, captureId;
            bool hasValid = frame.TryGetValue("screenshot_frame_valid", out valid);
            bool hasCaptureId = frame.TryGetValue("capture_id", out captureId);
            if (hasValid && !Object.Equals(valid, true))
                throw new ArgumentException("screenshot_frame_valid must be true when supplied.");
            if (hasCaptureId && String.IsNullOrWhiteSpace(captureId as string))
                throw new ArgumentException("capture_id must be a nonblank string.");
            if (!hasValid && !hasCaptureId)
                throw new ArgumentException("Copy capture_id when the host omits screenshot_frame_valid.");
            Map bounds = RequireFields(frame["window_bounds"], "window_bounds", BoundsFields);
            int pid = (int)FrameInteger(frame, "pid", 1, Int32.MaxValue);
            var window = new IntPtr(FrameInteger(frame, "window_id", 1, MaxHandle));
            var rect = new Rectangle((int)FrameInteger(bounds, "x", Int32.MinValue, Int32.MaxValue),
                (int)FrameInteger(bounds, "y", Int32.MinValue, Int32.MaxValue),
                (int)FrameInteger(bounds, "width", 1, Int32.MaxValue), (int)FrameInteger(bounds, "height", 1, Int32.MaxValue));
            if ((long)rect.X + rect.Width > Int32.MaxValue || (long)rect.Y + rect.Height > Int32.MaxValue)
                throw new ArgumentException("Captured bounds exceed Windows coordinate limits.");
            int width = (int)FrameInteger(frame, "screenshot_width", 1, Int32.MaxValue);
            int height = (int)FrameInteger(frame, "screenshot_height", 1, Int32.MaxValue);
            int x = Convert.ToInt32(args["x"]), y = Convert.ToInt32(args["y"]);
            if (x >= width || y >= height) throw new ArgumentException("Pixel lies outside the screenshot.");
            var target = new WindowInput(pid, window, AllowsForeground(args));
            Point client = target.FromCapturePoint(x, y, rect, width, height);
            if ((string)args["action"] == "select_editor")
            {
                previousHover = null;
                Point screen = target.ScreenPoint(client.X, client.Y);
                Exception visualError = TryDisplay(() => Display.Snap(screen, target.ProcessId, target.Window));
                try
                {
                    IntPtr control = target.ClickEditor(client.X, client.Y);
                    return FinishClick(client.X, client.Y, "editor-selection", visualError, control.ToInt64());
                }
                finally { EndVisualActivity(); }
            }
            return Pointer(target, client.X, client.Y, (string)args["action"] == "click", true, captureId as string);
        }

        private object Pointer(WindowInput target, int x, int y, bool click, bool fromFrame = false, string captureId = null)
        {
            var client = new Point(x, y);
            if (!click)
            {
                previousHover = null;
                var elapsed = Stopwatch.StartNew();
                bool attemptedDisplay = false;
                try
                {
                    var hit = target.Move(x, y, screen => {
                        attemptedDisplay = true;
                        TryDisplay(() => Display.Move(screen, target.ProcessId, target.Window));
                    });
                    previousHover = new Hover { Pid = target.ProcessId, Root = target.Window, Control = hit.Control,
                        Screen = hit.Screen, Client = client, FromFrame = fromFrame, CaptureId = captureId };
                    return new { x, y, delivery = "window", moveMs = Math.Round(elapsed.Elapsed.TotalMilliseconds, 2) };
                }
                finally { if (attemptedDisplay) EndVisualActivity(); }
            }

            Point point = target.ScreenPoint(x, y);
            var hover = previousHover;
            if (target.RequiresStagedClick(x, y))
            {
                if (hover == null || hover.Pid != target.ProcessId || hover.Root != target.Window ||
                    hover.Client != client || hover.Screen != point || hover.FromFrame != fromFrame)
                    throw new InvalidOperationException("自绘窗口需要先用同一工具移动到该点，观察悬停后的界面，再单击同一点。");
                if (hover.Age.ElapsedMilliseconds < 150)
                    throw new InvalidOperationException("窗口正在更新悬停状态，请先观察下一帧再单击。");
                if (fromFrame && hover.CaptureId != null && (captureId == null || captureId == hover.CaptureId))
                    throw new InvalidOperationException("单击需要悬停之后的新截图，请传入新回执的 capture_id。");
            }
            else hover = null;
            previousHover = null;
            Exception clickVisualError = TryDisplay(() => Display.Snap(point, target.ProcessId, target.Window));
            try
            {
                string delivery = hover != null ? target.Click(x, y, hover.Control) : target.Click(x, y);
                return FinishClick(x, y, delivery, clickVisualError);
            }
            finally { EndVisualActivity(); }
        }

        private PointerDisplay Display
        {
            get { return overlay ?? (overlay = new PointerDisplay(dispatcher)); }
        }

        private void WithKeyboardActivity(WindowInput target, bool keepPointer, Action<Action<Point>> send)
        {
            previousHover = null;
            bool attemptedDisplay = false;
            try
            {
                send(screen => {
                    attemptedDisplay = true;
                    TryDisplay(() => Display.KeyboardActivity(screen, target.ProcessId, target.Window, keepPointer));
                });
            }
            finally { if (attemptedDisplay) EndVisualActivity(); }
        }

        private void EndVisualActivity()
        {
            if (overlay != null) TryDisplay(overlay.EndActivity);
        }

        private static Exception TryDisplay(Action render)
        {
            try { render(); return null; }
            catch (Exception ex) { Trace.WriteLine(ex); return ex; }
        }

        private object FinishClick(int x, int y, string delivery, Exception visualError, long? control = null)
        {
            var result = new Map { { "x", x }, { "y", y }, { "delivery", delivery } };
            if (control.HasValue) result["control"] = control.Value;
            // A visual failure after a delivered click must not cause that click to be retried.
            Exception error = visualError ?? TryDisplay(overlay.Pulse);
            if (error != null)
            {
                result["delivered"] = true;
                result["visualWarning"] = error.Message;
            }
            return result;
        }

        private object State()
        {
            Point p;
            if (!GetCursorPos(out p)) throw new InvalidOperationException("Could not read the system cursor.");
            return new { cursor = new { x = p.X, y = p.Y }, foreground = GetForegroundWindow().ToInt64(),
                overlayVisible = overlay != null && overlay.Visible };
        }

        private static object ToolContent(string text, bool isError)
        {
            return new { content = new[] { new { type = "text", text } }, isError };
        }

        private static object Error(object id, int code, string message)
        {
            return new { jsonrpc = "2.0", id, error = new { code, message } };
        }

        private static object Result(object id, object result) { return new { jsonrpc = "2.0", id, result }; }

        private void Write(object message)
        {
            Console.WriteLine(json.Serialize(message));
            Console.Out.Flush();
        }

        [DllImport("user32.dll")] private static extern bool SetProcessDpiAwarenessContext(IntPtr context);
        [DllImport("user32.dll")] private static extern bool SetProcessDPIAware();
        [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point point);
        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    }
}

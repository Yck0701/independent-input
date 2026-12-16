using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;

namespace IndependentInput
{
    internal sealed class WindowInput
    {
        private const uint RootAncestor = 2;
        private const uint IgnoreChildren = 0x0001 | 0x0002 | 0x0004;
        private const uint MessageTimeoutFlags = 0x0001 | 0x0002 | 0x0020;
        private const uint MessageTimeoutMilliseconds = 350;
        private const uint InputActionTimeoutMilliseconds = 4000;
        private const int WindowStyleIndex = -16;
        private const long PasswordEdit = 0x0020;
        private const long ReadOnlyEdit = 0x0800;
        private const long MultilineEdit = 0x0004;
        private const uint MouseMove = 0x0200;
        private const uint KeyDown = 0x0100;
        private const uint KeyUp = 0x0101;
        private const uint Character = 0x0102;
        private const uint SetSelection = 0x00b1;
        private const uint CharacterFromPoint = 0x00d7;
        private const uint ReplaceSelection = 0x00c2;
        private const uint GetText = 0x000d;
        private const uint GetTextLength = 0x000e;
        private const int MaxTextLength = 65536;
        internal const int MaxWindowTextLength = 256;

        private static readonly Dictionary<string, uint> Keys = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase)
        {
            { "backspace", 0x08 }, { "home", 0x24 }, { "end", 0x23 },
            { "left", 0x25 }, { "up", 0x26 }, { "right", 0x27 }, { "down", 0x28 }, { "delete", 0x2e }
        };

        private readonly bool allowForeground;

        public WindowInput(int processId, IntPtr window, bool allowForeground = false)
        {
            ProcessId = processId;
            Window = window;
            this.allowForeground = allowForeground;
            ValidateWindow();
        }

        public int ProcessId { get; private set; }
        public IntPtr Window { get; private set; }

        public Point ScreenPoint(int x, int y)
        {
            ValidateWindow();
            EnsureRestored();
            return RootPointToScreen(new Point(x, y));
        }

        private Point RootPointToScreen(Point point)
        {
            ValidateClientPoint(Window, point);
            RequireNative(ClientToScreen(Window, ref point), "Could not map the client coordinates to the screen.");
            return point;
        }

        public Point FromCapturePoint(int x, int y, System.Drawing.Rectangle capturedBounds, int imageWidth, int imageHeight)
        {
            ValidateWindow();
            EnsureRestored();
            if (imageWidth <= 0 || imageHeight <= 0 || x < 0 || y < 0 || x >= imageWidth || y >= imageHeight ||
                capturedBounds.Width <= 0 || capturedBounds.Height <= 0)
                throw new ArgumentException("截图尺寸或图内坐标无效。");

            Rectangle frame;
            Rectangle client;
            Point clientOrigin = Point.Empty;
            RequireNative(GetClientRect(Window, out client) && ClientToScreen(Window, ref clientOrigin),
                "无法取得客户区，请重新观察目标窗口。");
            var clientFrame = new System.Drawing.Rectangle(clientOrigin.X, clientOrigin.Y, client.Right, client.Bottom);
            var frames = new List<System.Drawing.Rectangle> { clientFrame };
            RequireNative(GetWindowRect(Window, out frame), "无法取得窗口边界。");
            var raw = System.Drawing.Rectangle.FromLTRB(frame.Left, frame.Top, frame.Right, frame.Bottom);
            frames.Add(raw);
            if (DwmGetWindowAttribute(Window, 9, out frame, Marshal.SizeOf(typeof(Rectangle))) == 0)
            {
                var dwm = System.Drawing.Rectangle.FromLTRB(frame.Left, frame.Top, frame.Right, frame.Bottom);
                frames.Add(dwm);
                var cropped = System.Drawing.Rectangle.Inflate(dwm, -1, -1);
                if (cropped.Width > 0 && cropped.Height > 0 && raw.Contains(cropped)) frames.Add(cropped);
            }
            if (!frames.Contains(capturedBounds))
                throw new InvalidOperationException("截图边界与当前窗口不一致。请重新获取目标窗口截图和边界。");

            // The driver can report the whole-window bounds while its PNG excludes DWM shadows
            // and a 1px border. Only map native images whose actual origin can be determined.
            Point? imageOrigin = null;
            foreach (var candidate in frames)
            {
                if (candidate.Width != imageWidth || candidate.Height != imageHeight) continue;
                if (imageOrigin.HasValue && imageOrigin.Value != candidate.Location)
                    throw new InvalidOperationException("无法唯一定位截图原点，请重新观察窗口。");
                imageOrigin = candidate.Location;
            }
            if (!imageOrigin.HasValue)
                throw new InvalidOperationException("请按窗口原始像素获取截图，使用未缩放的宽度和高度。");
            var point = new Point(checked(imageOrigin.Value.X + x), checked(imageOrigin.Value.Y + y));
            RequireNative(ScreenToClient(Window, ref point), "无法将截图坐标映射到客户区。");
            ValidateClientPoint(Window, point);
            return point;
        }

        public bool RequiresStagedClick(int x, int y)
        {
            Point point;
            IntPtr control = ResolvePointerTarget(x, y, out point);
            return IsFrameDrivenWindow(control);
        }

        private bool IsFrameDrivenWindow(IntPtr control)
        {
            ValidateMember(control);
            string name = ClassName(control);
            if (name.Length == 0)
                throw new InvalidOperationException("Could not identify the window under the input point.");
            // A canvas can occupy a top-level window without exposing its widgets as HWNDs.
            return name.Equals("SDL_app", StringComparison.OrdinalIgnoreCase) ||
                (control == Window && !IsNativeEditClass(name));
        }

        internal struct PointerLocation
        {
            public readonly Point Screen;
            public readonly IntPtr Control;
            public readonly Point Local;

            public PointerLocation(Point screen, IntPtr control, Point local)
            {
                Screen = screen;
                Control = control;
                Local = local;
            }
        }

        public IntPtr Move(int x, int y)
        {
            return Move(x, y, null).Control;
        }

        public PointerLocation Move(int x, int y, Action<Point> showPointer)
        {
            var client = new Point(x, y);
            EnsureMovableTarget();
            Point screen = RootPointToScreen(client);
            if (showPointer != null)
            {
                showPointer(screen);
                // The display may have created its first window. Re-check the root geometry and focus
                // before resolving the current child, so only one hit-test traversal is necessary.
                EnsureMovableTarget();
                if (RootPointToScreen(client) != screen)
                    throw new InvalidOperationException("窗口在光标定位期间已经移动。请重新观察目标。");
            }

            Point local;
            IntPtr control = ResolvePointerTarget(client, screen, out local);
            if (control != Window)
            {
                Point current = local;
                if (!IsWindowVisible(control) || !IsWindowEnabled(control) ||
                    !ClientToScreen(control, ref current) || current != screen)
                    throw new InvalidOperationException("目标控件的位置或状态已改变。请重新观察窗口。");
            }
            Send(control, MouseMove, UIntPtr.Zero, PackedPoint(local), InputActionTimeoutMilliseconds);
            return new PointerLocation(screen, control, local);
        }

        private void EnsureMovableTarget()
        {
            EnsureBackgroundTarget();
            if (!IsWindowVisible(Window) || !IsWindowEnabled(Window))
                throw new InvalidOperationException("The pointer requires a visible, enabled target window.");
        }

        public string Click(int x, int y)
        {
            return ClickCore(x, y, IntPtr.Zero);
        }

        public string Click(int x, int y, IntPtr hoveredControl)
        {
            if (hoveredControl == IntPtr.Zero)
                throw new ArgumentException("A staged click requires the HWND returned by Move.", "hoveredControl");
            return ClickCore(x, y, hoveredControl);
        }

        public IntPtr ClickEditor(int x, int y)
        {
            EnsureBackgroundTarget();
            Point point;
            IntPtr control = ResolvePointerTarget(x, y, out point);
            string className = ClassName(control);
            if (!IsNativeEditClass(className))
                throw new NotSupportedException("此位置没有可独立定位插入点的原生输入框，未发送鼠标按键。");
            SelectEditorPoint(control, className, point);
            ValidateMember(control);
            return control;
        }

        private string ClickCore(int x, int y, IntPtr hoveredControl)
        {
            EnsureBackgroundTarget();
            Point point;
            IntPtr control = ResolvePointerTarget(x, y, out point);
            if (hoveredControl != IntPtr.Zero && control != hoveredControl)
                throw new InvalidOperationException("The window under the staged pointer changed. Observe and move again.");
            string className = ClassName(control);
            if (IsNativeEditClass(className))
            {
                SelectEditorPoint(control, className, point);
                return "editor-selection";
            }
            Point screen = RootPointToScreen(new Point(x, y));
            AccessibleTextTarget.GuardClick(ProcessId, Window, control, screen);
            var elapsed = Stopwatch.StartNew();
            ValidateClickLocation(x, y, control, point, screen);
            if (hoveredControl == IntPtr.Zero)
            {
                SendPointer(control, MouseMove, 0, point, InputActionTimeoutMilliseconds);
                ValidateClickLocation(x, y, control, point, screen);
            }
            IntPtr location = PackedPoint(point);
            SendPressAndRelease(
                timeout => Send(control, 0x0201, new UIntPtr(1), location, timeout),
                timeout => Send(control, 0x0202, UIntPtr.Zero, location, timeout),
                elapsed, 0, "单击");
            return "window";
        }

        private void ValidateClickLocation(int x, int y, IntPtr control, Point point, Point screen)
        {
            EnsureBackgroundTarget();
            Point client = new Point(x, y), current;
            if (RootPointToScreen(client) != screen || ResolvePointerTarget(client, screen, out current) != control || current != point)
                throw new InvalidOperationException("点击目标在检查期间已改变，请重新观察并移动光标。");
            if (control == Window && HasUnresolvedEditorAtPoint(screen))
                throw new InvalidOperationException("该位置靠近输入框，但 Windows 未命中编辑控件。请在文本区域内重新定位。没有发送点击。");
        }

        private bool HasUnresolvedEditorAtPoint(Point screen)
        {
            bool found = false;
            // A shaped RichEdit can omit its margins from the Win32 hit test while
            // its root window still treats a click there as an instruction to focus it.
            EnumChildWindows(Window, delegate(IntPtr child, IntPtr data)
            {
                uint owner;
                Rectangle bounds;
                found = GetWindowThreadProcessId(child, out owner) != 0 && owner == (uint)ProcessId &&
                    IsWindowVisible(child) && GetWindowRect(child, out bounds) && screen.X >= bounds.Left &&
                    screen.X < bounds.Right && screen.Y >= bounds.Top && screen.Y < bounds.Bottom &&
                    IsNativeEditClass(ClassName(child));
                return !found;
            }, IntPtr.Zero);
            return found;
        }

        private void SelectEditorPoint(IntPtr control, string className, Point point)
        {
            if (!IsTextControl(control, false))
                throw new NotSupportedException("不支持在密码输入框中定位。");
            ValidatePointer(control, point);
            EnsureEditorNotInUse(control);
            Point screen = point;
            RequireNative(ClientToScreen(control, ref screen), "Could not locate the editor.");
            Point client = screen;
            RequireNative(ScreenToClient(Window, ref client), "Could not locate the editor within the window.");
            uint index;
            if (IsRichEditClass(className))
            {
                index = RichEditorIndex(control, screen);
            }
            else
            {
                // Standard Edit returns only the low 16 bits of the character index.
                ulong length = Send(control, GetTextLength, UIntPtr.Zero, IntPtr.Zero).ToUInt64();
                if (length >= UInt16.MaxValue)
                    throw new NotSupportedException("输入框内容过长，无法按坐标可靠定位插入点。");
                index = unchecked((uint)Send(control, CharacterFromPoint, UIntPtr.Zero, PackedPoint(point)).ToUInt64()) & UInt16.MaxValue;
                if (index > length)
                    throw new InvalidOperationException("输入框未返回有效的插入点。请重新观察。");
            }
            ValidatePointer(control, point);
            ValidateClickLocation(client.X, client.Y, control, point, screen);
            EnsureEditorNotInUse(control);
            Send(control, SetSelection, new UIntPtr(index), new IntPtr(index));
        }

        private static uint RichEditorIndex(IntPtr control, Point screen)
        {
            // RichEdit's private EM_CHARFROMPOS takes a process-local pointer. Read
            // the index through its marshalled text model, then use the same scalar
            // EM_SETSEL path as a standard edit control.
            const uint NativeObjectModel = 0xfffffff0;
            var dispatchId = new Guid("00020400-0000-0000-C000-000000000046");
            object model = null;
            IRichTextRange range = null;
            try
            {
                if (AccessibleObjectFromWindow(control, NativeObjectModel, ref dispatchId, out model) == 0)
                {
                    var document = model as IRichTextDocument;
                    if (document != null)
                    {
                        range = document.RangeFromPoint(screen.X, screen.Y);
                        if (range != null)
                        {
                            int start = range.GetStart();
                            if (start >= 0) return (uint)start;
                        }
                    }
                }
            }
            catch (COMException) { }
            finally
            {
                if (range != null) Marshal.ReleaseComObject(range);
                if (model != null && Marshal.IsComObject(model)) Marshal.ReleaseComObject(model);
            }
            throw new NotSupportedException("此富文本输入框无法安全按坐标定位插入点。可用明确指定编辑框的独立输入，在现有选区输入。");
        }

        // Both callbacks send to the original, revalidated HWND even if the target changes focus.
        private static void SendPressAndRelease(Action<uint> down, Action<uint> up, Stopwatch elapsed, int holdMs, string action)
        {
            long remaining = InputActionTimeoutMilliseconds - elapsed.ElapsedMilliseconds;
            if (remaining <= 0)
                throw new InvalidOperationException("等待时间已用完。未发送按下，请重新观察目标。");
            try
            {
                down((uint)remaining);
            }
            catch (Win32Exception downError)
            {
                // Windows can return zero without a specific error for a timed-out send.
                if (downError.NativeErrorCode != 0 && downError.NativeErrorCode != 1460) throw;
                try { up(MessageTimeoutMilliseconds); }
                catch (Exception releaseError)
                {
                    throw new InvalidOperationException("按下结果未知，原窗口也没有确认松开。请重新观察，勿重发" + action + "。" +
                        " " + releaseError.Message, downError);
                }
                throw new InvalidOperationException("按下结果未知，原窗口已应答松开消息。请重新观察，勿重发" + action + "。", downError);
            }
            try
            {
                if (holdMs > 0) System.Threading.Thread.Sleep(holdMs);
            }
            finally
            {
                // Give cleanup a short allowance when the render loop used the shared budget.
                uint releaseTimeout = (uint)Math.Max(MessageTimeoutMilliseconds, InputActionTimeoutMilliseconds - elapsed.ElapsedMilliseconds);
                try { up(releaseTimeout); }
                catch (Exception releaseError)
                {
                    throw new InvalidOperationException("原窗口已应答按下，但松开结果未知。请重新观察，勿重发" + action + "。 " +
                        releaseError.Message, releaseError);
                }
            }
        }

        public void Drag(int fromX, int fromY, int toX, int toY, string button)
        {
            EnsureBackgroundTarget();
            // Complex applications can ask Windows to capture the hardware pointer while handling a drag.
            // This prototype sends drag gestures only to the cooperating verification fixture.
            using (Process process = Process.GetProcessById(ProcessId))
            {
                if (!String.Equals(process.ProcessName, "InputFixture", StringComparison.OrdinalIgnoreCase) ||
                    !ClassName(Window).StartsWith("WindowsForms10.", StringComparison.OrdinalIgnoreCase))
                {
                    throw new NotSupportedException("Background drag is enabled only for the InputFixture test window.");
                }
            }

            uint down;
            uint up;
            int held;
            switch ((button ?? String.Empty).ToLowerInvariant())
            {
                case "left": down = 0x0201; up = 0x0202; held = 0x0001; break;
                case "right": down = 0x0204; up = 0x0205; held = 0x0002; break;
                case "middle": down = 0x0207; up = 0x0208; held = 0x0010; break;
                default: throw new ArgumentException("Drag button must be left, right, or middle.", "button");
            }

            Point start;
            Point end;
            IntPtr control = ResolvePointerTarget(fromX, fromY, out start);
            if (ResolvePointerTarget(toX, toY, out end) != control)
            {
                throw new ArgumentException("Both endpoints must belong to the same fixture control.");
            }

            Point last = start;
            SendPointer(control, down, held, start);
            try
            {
                const int steps = 8;
                for (int i = 1; i <= steps; i++)
                {
                    last = new Point(start.X + (end.X - start.X) * i / steps, start.Y + (end.Y - start.Y) * i / steps);
                    SendPointer(control, MouseMove, held, last);
                }
            }
            finally
            {
                SendPointer(control, up, 0, last);
            }
        }

        public void TypeText(IntPtr control, string text, Action<Point> showActivity = null)
        {
            EnsureBackgroundTarget();
            control = ResolveTextControl(control, true);
            if (text == null || text.IndexOf('\0') >= 0 || text.Length > MaxTextLength)
            {
                throw new ArgumentException("Text must be at most 65,536 characters and contain no NUL.", "text");
            }
            if (text.IndexOfAny(new[] { '\r', '\n' }) >= 0)
            {
                if ((Style(control) & MultilineEdit) == 0)
                {
                    throw new ArgumentException("The selected text control accepts a single line.", "text");
                }
                text = text.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\n", "\r\n");
                if (text.Length > MaxTextLength)
                {
                    throw new ArgumentException("Normalized text exceeds 65,536 characters.", "text");
                }
            }
            if (text.Length == 0)
            {
                return;
            }

            // The standard edit-control message inserts Unicode at this control's selection.
            // It has no dependency on the system's focused control or keyboard modifier state.
            UIntPtr ignored;
            ValidateMember(control);
            EnsureEditorNotInUse(control);
            if (ShowKeyboardActivity(control, false, showActivity))
            {
                EnsureBackgroundTarget();
                ValidateMember(control);
                EnsureEditorNotInUse(control);
            }
            RequireNative(SendEditText(control, ReplaceSelection, new UIntPtr(1), text,
                MessageTimeoutFlags, MessageTimeoutMilliseconds, out ignored) != IntPtr.Zero,
                "The target edit control did not accept the text message.");
        }

        // For a caller that has visually identified an active, application-drawn editor.
        // Each WM_CHAR carries one UTF-16 code unit. Validate the entire string before typing.
        public void TypeWindowText(string text, Action<Point> showActivity = null)
        {
            if (String.IsNullOrEmpty(text) || text.Length > MaxWindowTextLength)
                throw new ArgumentException("Use between 1 and 256 UTF-16 code units.", "text");
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (Char.IsControl(c) || c == '\u2028' || c == '\u2029')
                    throw new ArgumentException("Window text must be a single line without control characters.", "text");
                if (Char.IsSurrogate(c))
                {
                    if (!Char.IsSurrogatePair(text, i))
                        throw new ArgumentException("Window text contains an unpaired UTF-16 surrogate.", "text");
                    i++;
                }
            }

            int acknowledged = 0;
            try
            {
                if (showActivity != null)
                {
                    EnsureWindowTextTarget();
                    ShowKeyboardActivity(Window, true, showActivity);
                }
                foreach (char codeUnit in text)
                {
                    EnsureWindowTextTarget();
                    Send(Window, Character, new UIntPtr((uint)codeUnit), new IntPtr(1));
                    acknowledged++;
                }
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException("Window text stopped after " + acknowledged +
                    " acknowledged UTF-16 code units. Observe the field before sending more text. " + ex.Message, ex);
            }
        }

        public void PressWindowKey(string key, int? holdMs = null, Action<Point> showActivity = null)
        {
            if (key == "backspace")
            {
                if (holdMs.HasValue)
                    throw new ArgumentException("holdMs applies only to the space shortcut.", "holdMs");
                EnsureWindowTextTarget();
                if (ShowKeyboardActivity(Window, true, showActivity)) EnsureWindowTextTarget();
                SendEditKey(Window, Keys["backspace"], true);
                return;
            }
            if (key != "space")
                throw new ArgumentException("Use backspace for text editing or space as an application shortcut.", "key");
            int duration = holdMs ?? 250;
            if (duration < 50 || duration > 1500)
                throw new ArgumentOutOfRangeException("holdMs", "Hold space for 50 to 1500 milliseconds.");
            EnsureShortcutTarget();
            if (ShowKeyboardActivity(Window, true, showActivity)) EnsureShortcutTarget();

            var space = new UIntPtr(0x20);
            const int pressFlags = (0x39 << 16) | 1; // Space scan code, repeat count one.
            var releaseFlags = new IntPtr(unchecked((int)(0xc0000000u | pressFlags)));
            SendPressAndRelease(
                timeout => Send(Window, KeyDown, space, new IntPtr(pressFlags), timeout),
                timeout => Send(Window, KeyUp, space, releaseFlags, timeout),
                Stopwatch.StartNew(), duration, "空格快捷键");
        }

        private void EnsureShortcutTarget()
        {
            EnsureBackgroundTarget(true);
            if (!IsWindowVisible(Window) || !IsWindowEnabled(Window))
                throw new InvalidOperationException("The shortcut requires a visible, enabled target window.");
        }

        private void EnsureWindowTextTarget()
        {
            EnsureBackgroundTarget(true);
            IntPtr foreground = GetForegroundWindow();
            if (foreground != IntPtr.Zero)
            {
                var state = GetInputState(foreground, foreground);
                if (GetAncestor(foreground, RootAncestor) == Window || GetAncestor(state.Focus, RootAncestor) == Window ||
                    GetAncestor(state.Capture, RootAncestor) == Window)
                    throw new InvalidOperationException("前台自绘窗口的编辑框与用户共用输入状态。请使用其他窗口，或将目标切到后台后核对输入位置。");
            }
            if (!IsWindowVisible(Window) || !IsWindowEnabled(Window) || !IsWindowUnicode(Window))
                throw new InvalidOperationException("Window text requires a visible, enabled Unicode window.");
        }

        public void PressKey(IntPtr control, string key, Action<Point> showActivity = null)
        {
            EnsureBackgroundTarget();
            control = ResolveTextControl(control, true);
            uint virtualKey;
            if (key == null || !Keys.TryGetValue(key, out virtualKey))
            {
                throw new ArgumentException("Use an unmodified edit key: backspace, delete, home, end, or an arrow.", "key");
            }

            EnsureEditorNotInUse(control);
            if (ShowKeyboardActivity(control, false, showActivity))
            {
                EnsureBackgroundTarget();
                EnsureEditorNotInUse(control);
            }
            SendEditKey(control, virtualKey, false);
        }

        private bool ShowKeyboardActivity(IntPtr control, bool applicationDrawn, Action<Point> showActivity)
        {
            Rectangle area;
            if (showActivity == null || !IsWindowVisible(control) ||
                !GetClientRect(control, out area) || area.Right <= 0 || area.Bottom <= 0)
                return false;

            int inset = applicationDrawn ? 28 : 12;
            int x = Math.Max(area.Right / 2, area.Right - inset);
            int y = applicationDrawn ? Math.Min(area.Bottom / 2, inset) : area.Bottom / 2;
            var screen = new Point(x, y);
            if (!ClientToScreen(control, ref screen)) return false;
            if (control != Window)
            {
                Point root = screen;
                Rectangle rootArea;
                if (!ScreenToClient(Window, ref root) || !GetClientRect(Window, out rootArea) ||
                    root.X < 0 || root.X >= rootArea.Right || root.Y < 0 || root.Y >= rootArea.Bottom)
                    return false;
            }

            showActivity(screen);
            return true;
        }

        private void SendEditKey(IntPtr control, uint virtualKey, bool applicationDrawn)
        {
            uint flags = 1u | ((MapVirtualKey(virtualKey, 0) & 0xffu) << 16);
            if (virtualKey != 0x08)
            {
                flags |= 0x01000000u; // Dedicated navigation keys are extended scan codes.
            }
            Send(control, KeyDown, new UIntPtr(virtualKey), new IntPtr(unchecked((int)flags)));
            try
            {
                if (virtualKey == 0x08)
                {
                    if (applicationDrawn) EnsureWindowTextTarget();
                    else EnsureEditorNotInUse(control);
                    Send(control, Character, new UIntPtr(0x08), new IntPtr(unchecked((int)flags)));
                }
            }
            finally
            {
                Send(control, KeyUp, new UIntPtr(virtualKey), new IntPtr(unchecked((int)(flags | 0xc0000000u))));
            }
        }

        public string ReadText(IntPtr control)
        {
            control = ResolveTextControl(control, false);
            ulong length = Send(control, GetTextLength, UIntPtr.Zero, IntPtr.Zero).ToUInt64();
            if (length > MaxTextLength)
            {
                throw new InvalidOperationException("The target text is longer than the prototype read limit.");
            }
            var buffer = new StringBuilder((int)length + 1);
            UIntPtr result;
            ValidateMember(control);
            RequireNative(SendTextBuffer(control, GetText, new UIntPtr((uint)buffer.Capacity), buffer,
                MessageTimeoutFlags, MessageTimeoutMilliseconds, out result) != IntPtr.Zero,
                "The target edit control did not return its text.");
            return buffer.ToString();
        }

        public object ListEditors()
        {
            ValidateWindow();
            EnsureRestored();
            var editors = new List<object>();
            Action<IntPtr> inspect = delegate(IntPtr member)
            {
                uint owner;
                if (GetWindowThreadProcessId(member, out owner) == 0 || owner != (uint)ProcessId ||
                    !IsWindowVisible(member) || !IsTextControl(member, false)) return;
                Rectangle rect;
                Point topLeft = Point.Empty;
                if (!GetClientRect(member, out rect) || !ClientToScreen(member, ref topLeft) ||
                    !ScreenToClient(Window, ref topLeft) || rect.Right <= 0 || rect.Bottom <= 0) return;
                editors.Add(new { control = member.ToInt64(), className = ClassName(member),
                    x = topLeft.X, y = topLeft.Y, width = rect.Right, height = rect.Bottom,
                    multiline = (Style(member) & MultilineEdit) != 0, writable = IsTextControl(member, true) });
            };
            inspect(Window);
            EnumChildWindows(Window, delegate(IntPtr member, IntPtr data)
            {
                inspect(member);
                return true;
            }, IntPtr.Zero);
            return new { editors };
        }

        private void ValidateWindow()
        {
            uint owner;
            if (ProcessId <= 0 || Window == IntPtr.Zero || !IsWindow(Window) ||
                GetWindowThreadProcessId(Window, out owner) == 0 || owner != (uint)ProcessId ||
                GetAncestor(Window, RootAncestor) != Window)
            {
                throw new InvalidOperationException("The bound top-level window does not belong to the expected process.");
            }
        }

        private void ValidateMember(IntPtr member)
        {
            ValidateWindow();
            if (member != Window) ValidateDescendant(member);
        }

        private void ValidateDescendant(IntPtr member)
        {
            uint owner;
            if (member == IntPtr.Zero || !IsWindow(member) || GetWindowThreadProcessId(member, out owner) == 0 ||
                owner != (uint)ProcessId || !IsChild(Window, member))
            {
                throw new InvalidOperationException("The destination is outside the bound window or its process.");
            }
        }

        private void EnsureBackgroundTarget(bool checkSiblingWindows = false)
        {
            ValidateWindow();
            EnsureRestored();
            IntPtr foreground = GetForegroundWindow();
            if (foreground == IntPtr.Zero) return;
            if (foreground == Window || GetAncestor(foreground, RootAncestor) == Window)
            {
                if (!allowForeground)
                    throw new InvalidOperationException("The bound window currently has your foreground focus.");
                if (foreground != Window) ValidateDescendant(foreground);
                return;
            }
            uint owner;
            if ((allowForeground || checkSiblingWindows) &&
                GetWindowThreadProcessId(foreground, out owner) != 0 && owner == (uint)ProcessId)
                throw new InvalidOperationException("Another window of the target application has foreground focus.");
        }

        private void EnsureRestored()
        {
            if (IsIconic(Window))
                throw new InvalidOperationException("目标窗口已最小化。请先还原窗口，再重新获取客户区尺寸和编辑控件。");
        }

        private void EnsureEditorNotInUse(IntPtr control)
        {
            IntPtr foreground = GetForegroundWindow();
            var state = GetInputState(foreground, foreground == IntPtr.Zero ? control : foreground);
            if (state.Focus == control || state.Capture == control)
                throw new InvalidOperationException("用户当前正在使用此输入框。请选择另一个输入框，或等用户移开焦点后再操作。");
        }

        private static GuiThreadInfo GetInputState(IntPtr foreground, IntPtr queueWindow)
        {
            uint owner;
            // During foreground transitions Windows can return no foreground HWND.
            // The caller probing a native editor then inspects the editor's queue.
            uint thread = GetWindowThreadProcessId(queueWindow, out owner);
            var state = new GuiThreadInfo { Size = (uint)Marshal.SizeOf(typeof(GuiThreadInfo)) };
            if (thread == 0 || !GetGUIThreadInfo(thread, ref state) ||
                GetForegroundWindow() != foreground)
                throw new InvalidOperationException("无法确认用户当前输入焦点，请重新观察。");
            return state;
        }

        private IntPtr ResolvePointerTarget(int x, int y, out Point point)
        {
            return ResolvePointerTarget(new Point(x, y), ScreenPoint(x, y), out point);
        }

        // The caller has validated the root, its client point and its screen coordinates.
        private IntPtr ResolvePointerTarget(Point client, Point screen, out Point point)
        {
            Point local = client;
            IntPtr member = Window;
            for (int i = 0; i < 32; i++)
            {
                IntPtr child = ChildWindowFromPointEx(member, local, IgnoreChildren);
                if (child == IntPtr.Zero)
                    throw new InvalidOperationException("窗口命中检测失败，请重新观察窗口。");
                if (child == member)
                {
                    if (member != Window) ValidateClientPoint(member, local);
                    point = local;
                    return member;
                }
                ValidateDescendant(child);
                local = screen;
                RequireNative(ScreenToClient(child, ref local), "Could not map the pointer to the child control.");
                member = child;
            }
            throw new InvalidOperationException("The destination window's child hierarchy is too deep.");
        }

        private IntPtr ResolveTextControl(IntPtr control, bool writable)
        {
            ValidateWindow();
            if (control == IntPtr.Zero)
            {
                var candidates = new List<IntPtr>();
                if (IsTextControl(Window, writable))
                {
                    candidates.Add(Window);
                }
                EnumChildWindows(Window, delegate(IntPtr child, IntPtr data)
                {
                    uint owner;
                    if (GetWindowThreadProcessId(child, out owner) != 0 && owner == (uint)ProcessId && IsWindowVisible(child) &&
                        IsTextControl(child, writable))
                    {
                        candidates.Add(child);
                    }
                    return candidates.Count < 2;
                }, IntPtr.Zero);
                if (candidates.Count != 1)
                {
                    throw new InvalidOperationException("Specify the exact HWND of a supported edit control.");
                }
                control = candidates[0];
            }

            ValidateMember(control);
            if (!IsTextControl(control, writable))
            {
                throw new NotSupportedException("The control is not an eligible native edit control.");
            }
            return control;
        }

        private static bool IsNativeEditClass(string name)
        {
            return name.Equals("Edit", StringComparison.OrdinalIgnoreCase) ||
                    IsRichEditClass(name) ||
                    name.StartsWith("WindowsForms10.EDIT.", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsRichEditClass(string name)
        {
            return name.StartsWith("RichEdit", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsTextControl(IntPtr control, bool writable)
        {
            long style = Style(control);
            return IsNativeEditClass(ClassName(control)) &&
                (style & PasswordEdit) == 0 && (!writable || ((style & ReadOnlyEdit) == 0 && IsWindowEnabled(control)));
        }

        private static long Style(IntPtr control)
        {
            return GetWindowLongPtr(control, WindowStyleIndex).ToInt64();
        }

        private static string ClassName(IntPtr window)
        {
            var buffer = new StringBuilder(256);
            return GetClassName(window, buffer, buffer.Capacity) == 0 ? String.Empty : buffer.ToString();
        }

        private static void ValidateClientPoint(IntPtr window, Point point)
        {
            Rectangle rectangle;
            RequireNative(GetClientRect(window, out rectangle), "Could not read the client area.");
            if (point.X < 0 || point.Y < 0 || point.X >= rectangle.Right || point.Y >= rectangle.Bottom ||
                point.X > Int16.MaxValue || point.Y > Int16.MaxValue)
            {
                throw new ArgumentOutOfRangeException("point", "The position is outside the supported client area.");
            }
        }

        private void ValidatePointer(IntPtr control, Point point)
        {
            EnsureBackgroundTarget();
            ValidateMember(control);
            ValidateClientPoint(control, point);
        }

        private void SendPointer(IntPtr control, uint message, int flags, Point point, uint timeout = MessageTimeoutMilliseconds)
        {
            ValidatePointer(control, point);
            Send(control, message, new UIntPtr((uint)flags), PackedPoint(point), timeout);
        }

        private static IntPtr PackedPoint(Point point)
        {
            return new IntPtr(point.X | (point.Y << 16));
        }

        private UIntPtr Send(IntPtr control, uint message, UIntPtr wParam, IntPtr lParam, uint timeout = MessageTimeoutMilliseconds)
        {
            ValidateMember(control);
            UIntPtr result;
            SetLastError(0);
            RequireNative(SendMessageTimeout(control, message, wParam, lParam,
                MessageTimeoutFlags, timeout, out result) != IntPtr.Zero,
                "The target window did not respond to the message.");
            return result;
        }

        private static void RequireNative(bool success, string error)
        {
            if (!success)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), error);
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Rectangle
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct GuiThreadInfo
        {
            public uint Size, Flags;
            public IntPtr Active, Focus, Capture, MenuOwner, MoveSize, Caret;
            public Rectangle CaretRectangle;
        }

        // Text Object Model methods preceding the two read-only calls reserve
        // their slots here as declared in the Windows SDK TOM.h.
        [ComImport, Guid("8CC497C0-A1DF-11CE-8098-00AA0047BE5D"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
        private interface IRichTextDocument
        {
            void _VtblGap1_17();
            [return: MarshalAs(UnmanagedType.Interface)]
            IRichTextRange RangeFromPoint(int x, int y);
        }

        [ComImport, Guid("8CC497C2-A1DF-11CE-8098-00AA0047BE5D"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
        private interface IRichTextRange
        {
            void _VtblGap1_7();
            int GetStart();
        }

        private delegate bool EnumWindowCallback(IntPtr window, IntPtr data);

        [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr window);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
        [DllImport("user32.dll")] private static extern bool IsWindowEnabled(IntPtr window);
        [DllImport("user32.dll")] private static extern bool IsWindowUnicode(IntPtr window);
        [DllImport("user32.dll")] private static extern bool IsChild(IntPtr parent, IntPtr child);
        [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr window, uint flags);
        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint threadId, ref GuiThreadInfo state);
        [DllImport("oleacc.dll")]
        private static extern int AccessibleObjectFromWindow(IntPtr window, uint objectId, ref Guid iid,
            [MarshalAs(UnmanagedType.Interface)] out object model);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint owner);
        [DllImport("user32.dll")] private static extern IntPtr ChildWindowFromPointEx(IntPtr parent, Point point, uint flags);
        [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr parent, EnumWindowCallback callback, IntPtr data);
        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr(IntPtr window, int index);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr window, StringBuilder name, int maximum);
        [DllImport("user32.dll")] private static extern uint MapVirtualKey(uint key, uint mapping);
        [DllImport("user32.dll", SetLastError = true)] private static extern bool GetClientRect(IntPtr window, out Rectangle rectangle);
        [DllImport("user32.dll", SetLastError = true)] private static extern bool GetWindowRect(IntPtr window, out Rectangle rectangle);
        [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out Rectangle rectangle, int size);
        [DllImport("user32.dll", SetLastError = true)] private static extern bool ClientToScreen(IntPtr window, ref Point point);
        [DllImport("user32.dll", SetLastError = true)] private static extern bool ScreenToClient(IntPtr window, ref Point point);

        [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", SetLastError = true)]
        private static extern IntPtr SendMessageTimeout(IntPtr window, uint message, UIntPtr wParam, IntPtr lParam,
            uint flags, uint timeout, out UIntPtr result);

        [DllImport("kernel32.dll", ExactSpelling = true)] private static extern void SetLastError(uint error);

        [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr SendEditText(IntPtr window, uint message, UIntPtr wParam, string text,
            uint flags, uint timeout, out UIntPtr result);

        [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr SendTextBuffer(IntPtr window, uint message, UIntPtr wParam, [Out] StringBuilder text,
            uint flags, uint timeout, out UIntPtr result);
    }
}

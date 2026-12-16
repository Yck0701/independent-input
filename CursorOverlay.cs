using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace IndependentInput
{
    public sealed class CursorOverlay : Form
    {
        private const int PulseDurationMs = 620;
        private const int BreathPeriodMs = 1800, ActivityHoldMs = 1600, ActivityFadeMs = 650;
        private const int WmMouseActivate = 0x0021, WmNcHitTest = 0x0084, WmDpiChanged = 0x02e0;
        private const int WsExTransparent = 0x20, WsExToolWindow = 0x80;
        private const int WsExLayered = 0x80000, WsExNoActivate = 0x08000000;
        private const uint SwpNoSize = 1, SwpNoZOrder = 4, SwpNoActivate = 0x10, SwpShowWindow = 0x40, SwpNoOwnerZOrder = 0x200;

        private readonly Timer pulseTimer = new Timer { Interval = 16 };
        private readonly Stopwatch pulseClock = new Stopwatch();
        private readonly HaloWindow halo = new HaloWindow("AI click halo");
        private readonly HaloWindow activity = new HaloWindow("AI activity glow");
        private readonly Timer activityTimer = new Timer { Interval = 32 };
        private readonly Stopwatch activityClock = new Stopwatch();
        private readonly Stopwatch idleClock = new Stopwatch();
        private Surface surface;
        private Surface haloSurface;
        private Surface activitySurface;
        private Point hotspot;
        private Point origin;
        private Point haloOrigin;
        private float scale;
        private float haloScale;
        private IntPtr dpiMonitor;
        private float dpiScale = 1f;
        private bool dpiRefreshPending;

        public CursorOverlay()
        {
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            Text = "AI cursor";
            pulseTimer.Tick += OnPulseTick;
            activityTimer.Tick += OnActivityTick;
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams p = base.CreateParams;
                p.ExStyle |= WsExTransparent | WsExToolWindow | WsExLayered | WsExNoActivate;
                return p;
            }
        }

        public void MoveTo(Point screenPoint)
        {
            float newScale = MonitorScale(screenPoint);
            bool resize = surface == null || newScale != scale;
            if (resize)
            {
                var replacement = new Surface(new Size((int)Math.Ceiling(CursorArt.Width * newScale),
                    (int)Math.Ceiling(CursorArt.Height * newScale)));
                if (surface != null) surface.Dispose();
                surface = replacement;
                scale = newScale;
            }

            hotspot = screenPoint;
            var next = new Point(screenPoint.X - (int)Math.Round(CursorArt.HotspotX * scale),
                screenPoint.Y - (int)Math.Round(CursorArt.HotspotY * scale));
            bool moved = next != origin;
            origin = next;
            if (!Visible)
            {
                Bounds = new Rectangle(origin, surface.Size);
                surface.Present(Handle, origin, scale, Layer.Arrow);
                Show();
                Position(true);
            }
            else if (resize)
            {
                surface.Present(Handle, origin, scale, Layer.Arrow);
            }
            else if (moved)
            {
                Position(false);
            }
            if (activityTimer.Enabled && (resize || moved))
            {
                try
                {
                    if (resize) PaintActivity();
                    else if (!SetWindowPos(activity.Handle, IntPtr.Zero, origin.X, origin.Y, 0, 0,
                        SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpNoOwnerZOrder))
                        throw new Win32Exception(Marshal.GetLastWin32Error());
                }
                catch (Win32Exception error) { Trace.WriteLine(error); StopActivity(); }
            }
        }

        public void StartActivity()
        {
            if (!Visible) return;
            idleClock.Reset();
            if (activityTimer.Enabled) return;
            try
            {
                activity.EnsureHandle();
                activityClock.Restart();
                PaintActivity();
                // Light the opaque face and the grid as well as the air around its rim.
                // The pointer and click halo sit underneath this click-through layer.
                if (!SetWindowPos(activity.Handle, new IntPtr(-1), origin.X, origin.Y, 0, 0,
                    SwpNoSize | SwpNoActivate | SwpNoOwnerZOrder | SwpShowWindow))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                activityTimer.Start();
            }
            catch (Exception error) { Trace.WriteLine(error); StopActivity(); }
        }

        public void EndActivity()
        {
            if (activityTimer.Enabled) idleClock.Restart();
        }

        private void PaintActivity()
        {
            if (activitySurface == null || activitySurface.Size != surface.Size)
            {
                var replacement = new Surface(surface.Size);
                if (activitySurface != null) activitySurface.Dispose();
                activitySurface = replacement;
            }
            float fade = Math.Max(0f, Math.Min(1f, (idleClock.ElapsedMilliseconds - ActivityHoldMs) / (float)ActivityFadeMs));
            float alpha = 1f - fade * fade * (3f - 2f * fade);
            float phase = ((activityClock.ElapsedMilliseconds + BreathPeriodMs / 4) % BreathPeriodMs) / (float)BreathPeriodMs;
            activitySurface.Present(activity.Handle, origin, scale, Layer.Activity, alpha: CursorArt.ActivityAlpha(phase, alpha));
        }

        private void OnActivityTick(object sender, EventArgs e)
        {
            if (!activityTimer.Enabled) return;
            if (idleClock.ElapsedMilliseconds >= ActivityHoldMs + ActivityFadeMs) { StopActivity(); return; }
            try { PaintActivity(); }
            catch (Exception error) { Trace.WriteLine(error); StopActivity(); }
        }

        private void StopActivity()
        {
            activityTimer.Stop();
            activityClock.Reset();
            idleClock.Reset();
            if (activity.Handle != IntPtr.Zero) ShowWindow(activity.Handle, 0);
        }

        private void Position(bool raise)
        {
            uint flags = SwpNoSize | SwpNoActivate | SwpNoOwnerZOrder;
            if (!raise) flags |= SwpNoZOrder;
            if (!SetWindowPos(Handle, new IntPtr(-1), origin.X, origin.Y, 0, 0, flags))
                throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        public void Pulse()
        {
            if (!Visible) return;
            try
            {
                halo.EnsureHandle();
                if (haloSurface == null || haloSurface.Size != surface.Size)
                {
                    var replacement = new Surface(surface.Size);
                    if (haloSurface != null) haloSurface.Dispose();
                    haloSurface = replacement;
                }
                // Snapshot the click in physical pixels; later pointer moves can enter another monitor.
                haloOrigin = origin;
                haloScale = scale;
                haloSurface.Present(halo.Handle, haloOrigin, haloScale, Layer.Click);
                if (!SetWindowPos(halo.Handle, Handle, haloOrigin.X, haloOrigin.Y, 0, 0,
                    SwpNoSize | SwpNoActivate | SwpNoOwnerZOrder | SwpShowWindow))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                pulseClock.Restart();
                pulseTimer.Start();
            }
            catch (Win32Exception error)
            {
                // The input has already been delivered. A drawing failure only cancels its feedback.
                Trace.WriteLine(error);
                StopPulse();
            }
        }

        private void StopPulse()
        {
            pulseTimer.Stop();
            pulseClock.Reset();
            if (halo.Handle != IntPtr.Zero) ShowWindow(halo.Handle, 0);
        }

        private void OnPulseTick(object sender, EventArgs e)
        {
            long elapsed = pulseClock.ElapsedMilliseconds;
            if (!pulseClock.IsRunning || elapsed >= PulseDurationMs)
            {
                StopPulse();
                return;
            }
            try { haloSurface.Present(halo.Handle, haloOrigin, haloScale, Layer.Click, elapsed / (float)PulseDurationMs); }
            catch (Win32Exception error)
            {
                Trace.WriteLine(error);
                StopPulse();
            }
        }

        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            if (!Visible && !Disposing && !IsDisposed) { StopPulse(); StopActivity(); }
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WmMouseActivate) { m.Result = new IntPtr(3); return; } // MA_NOACTIVATE
            if (m.Msg == WmNcHitTest) { m.Result = new IntPtr(-1); return; } // HTTRANSPARENT
            if (m.Msg == WmDpiChanged)
            {
                dpiMonitor = IntPtr.Zero;
                // The hotspot chooses the monitor even when the rest of the artwork straddles its edge.
                if (Visible && !Disposing && !dpiRefreshPending)
                {
                    dpiRefreshPending = true;
                    BeginInvoke(new Action(delegate {
                        dpiRefreshPending = false;
                        if (!Disposing && !IsDisposed && Visible) MoveTo(hotspot);
                    }));
                }
                return;
            }
            base.WndProc(ref m);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                pulseTimer.Dispose();
                activityTimer.Dispose();
                if (activity.Handle != IntPtr.Zero) activity.DestroyHandle();
                if (activitySurface != null) { activitySurface.Dispose(); activitySurface = null; }
                if (halo.Handle != IntPtr.Zero) halo.DestroyHandle();
                if (haloSurface != null) { haloSurface.Dispose(); haloSurface = null; }
                if (surface != null) { surface.Dispose(); surface = null; }
            }
            base.Dispose(disposing);
        }

        private float MonitorScale(Point point)
        {
            IntPtr monitor = MonitorFromPoint(point, 2); // MONITOR_DEFAULTTONEAREST
            if (monitor == IntPtr.Zero) return 1f;
            if (monitor == dpiMonitor) return dpiScale;
            dpiMonitor = monitor;
            dpiScale = 1f;
            uint x, y;
            try
            {
                if (GetDpiForMonitor(monitor, 0, out x, out y) == 0 && x > 0)
                    dpiScale = x / 96f;
            }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
            return dpiScale;
        }

        // A separate top-level layer avoids copying a desktop-sized bitmap when the arrow moves away.
        private sealed class HaloWindow : NativeWindow
        {
            private readonly string caption;
            public HaloWindow(string caption) { this.caption = caption; }
            public void EnsureHandle()
            {
                if (Handle != IntPtr.Zero) return;
                CreateHandle(new CreateParams {
                    Caption = caption, Style = unchecked((int)0x80000000), // WS_POPUP
                    ExStyle = 0x8 | WsExTransparent | WsExToolWindow | WsExLayered | WsExNoActivate
                });
            }

            protected override void WndProc(ref Message m)
            {
                if (m.Msg == WmMouseActivate) { m.Result = new IntPtr(3); return; }
                if (m.Msg == WmNcHitTest) { m.Result = new IntPtr(-1); return; }
                base.WndProc(ref m);
            }
        }

        // GDI+ and the layered window share one top-down, premultiplied BGRA DIB.
        // Moving the cursor repositions the window without uploading or repainting the bitmap.
        private enum Layer { Arrow, Click, Activity }

        private sealed class Surface : IDisposable
        {
            public readonly Size Size;
            private IntPtr dc, dib, oldBitmap;
            private Bitmap bitmap;
            private bool activityInkReady;

            public Surface(Size size)
            {
                Size = size;
                try
                {
                    dc = CreateCompatibleDC(IntPtr.Zero);
                    if (dc == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
                    var header = new BitmapInfoHeader { Size = (uint)Marshal.SizeOf(typeof(BitmapInfoHeader)),
                        Width = size.Width, Height = -size.Height, Planes = 1, BitCount = 32 };
                    IntPtr pixels;
                    dib = CreateDIBSection(dc, ref header, 0, out pixels, IntPtr.Zero, 0);
                    if (dib == IntPtr.Zero || pixels == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
                    oldBitmap = SelectObject(dc, dib);
                    if (oldBitmap == IntPtr.Zero || oldBitmap == new IntPtr(-1))
                        throw new Win32Exception(Marshal.GetLastWin32Error());
                    bitmap = new Bitmap(size.Width, size.Height, size.Width * 4, PixelFormat.Format32bppPArgb, pixels);
                }
                catch { Dispose(); throw; }
            }

            public void Present(IntPtr window, Point destination, float scale, Layer layer, float phase = 0f, byte alpha = 255)
            {
                if (layer != Layer.Activity || !activityInkReady)
                {
                    using (Graphics g = Graphics.FromImage(bitmap))
                    {
                        g.Clear(Color.Transparent);
                        if (layer == Layer.Arrow) CursorArt.Draw(g, scale, -1f);
                        else if (layer == Layer.Click) CursorArt.DrawHalo(g, scale, phase);
                        else CursorArt.DrawActivityInk(g, scale);
                        g.Flush(FlushIntention.Sync);
                    }
                    activityInkReady = layer == Layer.Activity;
                }

                Point source = Point.Empty;
                Size size = Size;
                var blend = new BlendFunction { SourceConstantAlpha = alpha, AlphaFormat = 1 };
                if (!UpdateLayeredWindow(window, IntPtr.Zero, ref destination, ref size, dc, ref source, 0, ref blend, 2))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            public void Dispose()
            {
                if (bitmap != null) { bitmap.Dispose(); bitmap = null; }
                if (oldBitmap != IntPtr.Zero && oldBitmap != new IntPtr(-1)) SelectObject(dc, oldBitmap);
                if (dc != IntPtr.Zero) { DeleteDC(dc); dc = IntPtr.Zero; }
                if (dib != IntPtr.Zero) { DeleteObject(dib); dib = IntPtr.Zero; }
                oldBitmap = IntPtr.Zero;
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BitmapInfoHeader
        {
            public uint Size;
            public int Width, Height;
            public ushort Planes, BitCount;
            public uint Compression, SizeImage;
            public int XPelsPerMeter, YPelsPerMeter;
            public uint ColorsUsed, ColorsImportant;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        private struct BlendFunction
        {
            public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat;
        }

        [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(Point point, uint flags);
        [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint x, out uint y);
        [DllImport("user32.dll", SetLastError = true)] private static extern bool SetWindowPos(IntPtr window, IntPtr after,
            int x, int y, int width, int height, uint flags);
        [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr window, int command);
        [DllImport("user32.dll", SetLastError = true)] private static extern bool UpdateLayeredWindow(IntPtr window, IntPtr screen,
            ref Point dest, ref Size size, IntPtr sourceDC, ref Point source, uint colorKey, ref BlendFunction blend, uint flags);
        [DllImport("gdi32.dll", SetLastError = true)] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll", SetLastError = true)] private static extern IntPtr CreateDIBSection(IntPtr dc,
            ref BitmapInfoHeader header, uint usage, out IntPtr bits, IntPtr section, uint offset);
        [DllImport("gdi32.dll", SetLastError = true)] private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
        [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    }
}

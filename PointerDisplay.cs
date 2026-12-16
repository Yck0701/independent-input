using System;
using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;

namespace IndependentInput
{
    internal sealed class PointerDisplay : IDisposable
    {
        private const int FrameIntervalMs = 15;
        private const int DirectDistanceSquared = 36;
        private readonly Control dispatcher;
        private CursorOverlay overlay;
        private System.Windows.Forms.Timer timer;
        private int processId;
        private IntPtr window;
        private Point position;
        private Point destination;
        private long lastFrame;
        private long arrival;
        private long lastMoveRequest;
        private Point lastRequestedPoint;
        private bool disposed;

        public PointerDisplay(Control ui)
        {
            if (ui == null || !ui.IsHandleCreated)
                throw new ArgumentException("A UI dispatcher with an existing handle is required.", "ui");
            dispatcher = ui;
            OnUi(delegate {
                overlay = new CursorOverlay();
                timer = new System.Windows.Forms.Timer { Interval = FrameIntervalMs };
                timer.Tick += Advance;
            });
        }

        public bool Visible
        {
            get
            {
                bool visible = false;
                OnUi(delegate { visible = !disposed && overlay.Visible; }, true);
                return visible;
            }
        }

        public void Move(Point screen, int pid, IntPtr hwnd)
        {
            OnUi(delegate { MoveCore(screen, pid, hwnd); overlay.StartActivity(); });
        }

        public void Snap(Point screen, int pid, IntPtr hwnd)
        {
            OnUi(delegate { SnapCore(screen, pid, hwnd); overlay.StartActivity(); });
        }

        public void KeyboardActivity(Point screen, int pid, IntPtr hwnd, bool keepPointer)
        {
            OnUi(delegate {
                if (!keepPointer || !overlay.Visible || processId != pid || window != hwnd)
                {
                    lastMoveRequest = 0;
                    SnapCore(screen, pid, hwnd);
                }
                overlay.StartActivity();
            });
        }

        public void EndActivity()
        {
            OnUi(delegate { overlay.EndActivity(); });
        }

        public void Pulse()
        {
            OnUi(delegate { overlay.Pulse(); });
        }

        public void Hide()
        {
            OnUi(delegate {
                timer.Stop();
                lastMoveRequest = 0;
                overlay.Hide();
            });
        }

        private void OnUi(Action action, bool allowDisposed = false)
        {
            if (dispatcher.InvokeRequired)
            {
                dispatcher.Invoke(new Action(() => OnUi(action, allowDisposed)));
                return;
            }
            if (disposed && !allowDisposed) throw new ObjectDisposedException("PointerDisplay");
            action();
        }

        private void MoveCore(Point screen, int pid, IntPtr hwnd)
        {
            long now = Stopwatch.GetTimestamp();
            double dx = (double)screen.X - position.X;
            double dy = (double)screen.Y - position.Y;
            double distanceSquared = dx * dx + dy * dy;
            bool sameTarget = overlay.Visible && processId == pid && window == hwnd;
            if (sameTarget && timer.Enabled && destination == screen) return;

            double stepX = (double)screen.X - lastRequestedPoint.X;
            double stepY = (double)screen.Y - lastRequestedPoint.Y;
            // A caller already supplying closely spaced points has defined its own trajectory.
            // Applying another full ease to every sample would leave the display behind the input.
            bool tracking = sameTarget && lastMoveRequest != 0 && now - lastMoveRequest <= Stopwatch.Frequency * 35 / 1000
                && stepX * stepX + stepY * stepY <= 48 * 48;
            lastMoveRequest = now;
            lastRequestedPoint = screen;
            if (!sameTarget || distanceSquared <= DirectDistanceSquared || (tracking && distanceSquared <= 64 * 64))
            {
                SnapCore(screen, pid, hwnd);
                return;
            }
            // Updating the destination does not reset the frame clock. A fast stream of moves
            // still advances on every tick instead of restarting an easing curve at zero.
            if (!timer.Enabled) lastFrame = now;
            destination = screen;
            double durationMs = tracking ? 24 : Math.Min(130, 82 + Math.Sqrt(distanceSquared) * 0.12);
            arrival = now + (long)(durationMs * Stopwatch.Frequency / 1000);
            timer.Start();
        }

        private void SnapCore(Point screen, int pid, IntPtr hwnd)
        {
            timer.Stop();
            overlay.MoveTo(screen);
            position = screen;
            processId = pid;
            window = hwnd;
        }

        private void Advance(object sender, EventArgs args)
        {
            if (!timer.Enabled) return;
            long now = Stopwatch.GetTimestamp();
            double fraction = now >= arrival ? 1 : (double)(now - lastFrame) / (arrival - lastFrame);
            lastFrame = now;
            double eased = fraction * (2 - fraction);
            var point = new Point(
                (int)Math.Round(position.X + ((double)destination.X - position.X) * eased),
                (int)Math.Round(position.Y + ((double)destination.Y - position.Y) * eased));
            try
            {
                if (position != point)
                {
                    overlay.MoveTo(point);
                    position = point;
                }
                if (point == destination) timer.Stop();
            }
            catch (System.ComponentModel.Win32Exception error)
            {
                timer.Stop();
                Trace.TraceError(error.ToString());
            }
        }

        public void Dispose()
        {
            OnUi(delegate {
                if (disposed) return;
                disposed = true;
                timer.Dispose();
                overlay.Dispose();
            }, true);
        }
    }
}

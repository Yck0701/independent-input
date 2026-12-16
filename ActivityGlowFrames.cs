// Test-only pixel probe. Loads the packaged renderer without launching its windows.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Reflection;
using System.Web.Script.Serialization;

internal static class ActivityGlowFrames
{
    private static readonly Dictionary<string, RectangleF> Regions = new Dictionary<string, RectangleF>
    {
        { "head", new RectangleF(5, 3, 8, 9) },
        { "body", new RectangleF(16, 10, 9, 11) },
        { "tail", new RectangleF(14, 34, 6, 8) },
        { "outerRim", new RectangleF(16, 4, 15, 4) },
        { "behindTip", new RectangleF(-27, -18, 16, 36) }
    };

    private static int Main(string[] args)
    {
        Type art = Assembly.LoadFrom(args[0]).GetType("IndependentInput.CursorArt", true);
        var drawArrow = Load<Action<Graphics, float, float>>(art, "Draw");
        var drawClick = Load<Action<Graphics, float, float>>(art, "DrawHalo");
        var drawInk = Load<Action<Graphics, float>>(art, "DrawActivityInk");
        var activityAlpha = Load<Func<float, float, byte>>(art, "ActivityAlpha");
        int width = (int)art.GetField("Width").GetRawConstantValue();
        int height = (int)art.GetField("Height").GetRawConstantValue();
        var tip = new Point((int)art.GetField("HotspotX").GetRawConstantValue(),
            (int)art.GetField("HotspotY").GetRawConstantValue());
        var frames = new List<object>();
        foreach (float scale in new[] { 1f, 1.5f, 2f })
        {
            int w = (int)Math.Ceiling(width * scale), h = (int)Math.Ceiling(height * scale);
            using (var ink = new Bitmap(w, h, PixelFormat.Format32bppPArgb))
            using (var frame = new Bitmap(w, h, PixelFormat.Format32bppPArgb))
            {
                using (Graphics g = Graphics.FromImage(ink)) drawInk(g, scale);
                var idle = Composite(frame, ink, drawArrow, tip, scale, 0);
                var activity = new List<object>();
                foreach (float phase in new[] { 0f, .25f, .5f, .75f, 1f })
                {
                    byte alpha = activityAlpha(phase, 1f);
                    activity.Add(new { phase, alpha, pixels = Composite(frame, ink, drawArrow, tip, scale, alpha) });
                }
                byte fade = activityAlpha(.5f, .2f), gone = activityAlpha(.5f, 0f);
                var faded = Composite(frame, ink, drawArrow, tip, scale, fade);
                var extinguished = Composite(frame, ink, drawArrow, tip, scale, gone);

                var clicks = new List<object>();
                foreach (float phase in new[] { 0f, .25f, .55f, 1f })
                {
                    using (Graphics g = Graphics.FromImage(frame))
                    {
                        g.Clear(Color.Transparent);
                        drawClick(g, scale, phase);
                    }
                    clicks.Add(new { phase, pixels = Measure(frame, tip, scale) });
                }
                frames.Add(new { scale, idle, activity, ink = Measure(ink, tip, scale), faded, extinguished, clicks });
            }
        }
        Console.WriteLine(new JavaScriptSerializer().Serialize(frames));
        return 0;
    }

    private static T Load<T>(Type art, string name) where T : class
    {
        return (T)(object)Delegate.CreateDelegate(typeof(T), art.GetMethod(name));
    }

    private static object Composite(Bitmap frame, Bitmap ink, Action<Graphics, float, float> drawArrow,
        Point tip, float scale, byte alpha)
    {
        using (Graphics g = Graphics.FromImage(frame))
        {
            g.Clear(Color.Transparent);
            drawArrow(g, scale, -1f);
            using (var attributes = new ImageAttributes())
            {
                // Same source-over operation as layering the ink over the arrow HWND,
                // with a constant multiplier for the ink's premultiplied color and alpha.
                attributes.SetColorMatrix(new ColorMatrix { Matrix33 = alpha / 255f });
                g.DrawImage(ink, new Rectangle(Point.Empty, frame.Size), 0, 0, ink.Width, ink.Height,
                    GraphicsUnit.Pixel, attributes);
            }
        }
        return Measure(frame, tip, scale);
    }

    private static object Measure(Bitmap bitmap, Point tip, float scale)
    {
        var brightness = new Dictionary<string, double>();
        foreach (string name in Regions.Keys) brightness.Add(name, 0.0);
        int edgeAlpha = 0, alphaMass = 0, colored = 0, cyan = 0;
        double radius = 0;
        for (int y = 0; y < bitmap.Height; y++)
        {
            for (int x = 0; x < bitmap.Width; x++)
            {
                Color p = bitmap.GetPixel(x, y);
                if (p.A == 0) continue;
                alphaMass += p.A;
                if (x == 0 || x == bitmap.Width - 1 || y == 0 || y == bitmap.Height - 1)
                    edgeAlpha = Math.Max(edgeAlpha, p.A);
                float dx = (x + .5f) / scale - tip.X, dy = (y + .5f) / scale - tip.Y;
                foreach (var region in Regions)
                {
                    if (region.Value.Contains(dx, dy))
                        brightness[region.Key] += (0.2126 * p.R + 0.7152 * p.G + 0.0722 * p.B) * p.A / 255;
                }
                if (p.A < 8) continue;
                colored++;
                if (p.G > p.R && p.B > p.R) cyan++;
                radius = Math.Max(radius, Math.Sqrt(dx * dx + dy * dy));
            }
        }
        foreach (string region in Regions.Keys)
        {
            RectangleF box = Regions[region];
            brightness[region] = Math.Round(brightness[region] / (box.Width * box.Height * scale * scale), 2);
        }
        return new { edgeAlpha, alphaMass, visibleRadius = Math.Round(radius, 2), colored, cyan, brightness };
    }
}

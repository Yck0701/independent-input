using System;
using System.Drawing;
using System.Drawing.Drawing2D;

namespace IndependentInput
{
    internal static class CursorArt
    {
        // The click halo is centred on the tip. The body glow also needs room beyond the tail.
        public const int HotspotX = 36, HotspotY = 36, Width = 92, Height = 93;
        private static readonly PointF[] Arrow = {
            new PointF(0, 0), new PointF(44.4f, 15.1f), new PointF(32.1f, 26.5f),
            new PointF(21.7f, 22.2f), new PointF(26.7f, 32.6f), new PointF(15.2f, 45.4f)
        };

        public static void Draw(Graphics g, float scale, float pulse)
        {
            if (pulse >= 0 && pulse < 1)
                DrawHalo(g, scale, pulse);

            GraphicsState saved = g.Save();
            try
            {
                SetCoordinates(g, scale);
                using (var shape = new GraphicsPath())
                {
                    shape.AddPolygon(Arrow);
                    using (var bloom = new Pen(Color.FromArgb(39, 57, 231, 255), 4.8f) { LineJoin = LineJoin.Round })
                    using (var outline = new Pen(Color.FromArgb(3, 43, 62), 1.7f) { LineJoin = LineJoin.Round })
                    using (var rim = new LinearGradientBrush(new PointF(1, 0), new PointF(26, 36),
                        Color.FromArgb(247, 255, 255), Color.FromArgb(98, 232, 255)))
                    {
                        rim.WrapMode = WrapMode.TileFlipXY;
                        g.DrawPath(bloom, shape);
                        g.DrawPath(outline, shape);
                        g.FillPath(rim, shape);
                    }
                    InsetFace(shape);

                    using (var face = new LinearGradientBrush(new PointF(1, 0), new PointF(26, 32),
                        Color.White, Color.Black))
                    {
                        face.WrapMode = WrapMode.TileFlipXY;
                        face.InterpolationColors = new ColorBlend {
                            Positions = new[] { 0f, 0.20f, 0.48f, 0.76f, 1f },
                            Colors = new[] { Color.FromArgb(67, 196, 201), Color.FromArgb(13, 141, 159),
                                Color.FromArgb(7, 87, 125), Color.FromArgb(8, 49, 94),
                                Color.FromArgb(10, 34, 74) }
                        };
                        g.FillPath(face, shape);
                    }

                    GraphicsState clipped = g.Save();
                    g.SetClip(shape, CombineMode.Intersect);
                    using (var bevel = new SolidBrush(Color.FromArgb(83, 3, 40, 86)))
                        g.FillPolygon(bevel, new[] { Arrow[0], Arrow[3], Arrow[4], Arrow[5] });
                    DrawGrid(g);
                    g.Restore(clipped);
                    using (var keyline = new Pen(Color.FromArgb(198, 145, 247, 255), 0.65f) { LineJoin = LineJoin.Round })
                        g.DrawPath(keyline, shape);
                }
            }
            finally { g.Restore(saved); }
        }

        private static void SetCoordinates(Graphics g, float scale)
        {
            g.PageUnit = GraphicsUnit.Pixel;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.ScaleTransform(scale, scale);
            g.TranslateTransform(HotspotX, HotspotY);
        }

        private static void InsetFace(GraphicsPath shape)
        {
            using (var inset = new Matrix(0.879f, 0, 0, 0.879f, 2.19f, 2.24f))
                shape.Transform(inset);
        }

        // A wireframe surface: rows recede toward the tip and bend over a low ridge.
        // Drawing both axes through the same vertices keeps each intersection closed.
        private const int Rows = 13, Columns = 15;
        private static readonly PointF[][] Grid = MakeGrid();

        private static PointF[][] MakeGrid()
        {
            var grid = new PointF[Rows][];
            for (int row = 0; row < Rows; row++)
            {
                grid[row] = new PointF[Columns];
                for (int col = 0; col < Columns; col++)
                {
                    float u = col - 7;
                    float x = 11 + row * 0.95f + u * (2.5f + row * 0.58f);
                    float crest = u + 0.24f * row - 0.9f;
                    double falloff = 0.34 * crest * crest + 0.035 * (row - 6) * (row - 6);
                    float y = -8 + 2.64f * row + 0.22f * row * row
                        + (x - 12) * 0.15f - 7.2f * (float)Math.Exp(-falloff);
                    grid[row][col] = new PointF(x, y);
                }
            }
            return grid;
        }

        private static void DrawGrid(Graphics g)
        {
            using (var rowPen = new Pen(Color.FromArgb(145, 132, 226, 239), 0.74f))
            using (var colPen = new Pen(Color.FromArgb(114, 87, 211, 239), 0.67f))
            using (var ridgePen = new Pen(Color.FromArgb(185, 166, 243, 246), 1.05f))
            {
                rowPen.LineJoin = colPen.LineJoin = ridgePen.LineJoin = LineJoin.Round;
                for (int row = 0; row < Rows; row++)
                    g.DrawLines(row == 7 ? ridgePen : rowPen, Grid[row]);
                var meridian = new PointF[Rows];
                for (int col = 0; col < Columns; col++)
                {
                    for (int row = 0; row < Rows; row++)
                        meridian[row] = Grid[row][col];
                    g.DrawLines(colPen, meridian);
                }
            }
            using (var nodes = new SolidBrush(Color.FromArgb(199, 185, 248, 248)))
            {
                DrawNode(g, nodes, Grid[5][6]);
                DrawNode(g, nodes, Grid[6][9]);
                DrawNode(g, nodes, Grid[8][7]);
            }
        }

        private static void DrawNode(Graphics g, Brush brush, PointF center)
        {
            g.FillEllipse(brush, center.X - 0.85f, center.Y - 0.85f, 1.7f, 1.7f);
        }

        public static byte ActivityAlpha(float phase, float opacity)
        {
            double breath = 0.5 - 0.5 * Math.Cos(phase * 2.0 * Math.PI);
            return (byte)Math.Round((32 + 215 * breath) * Math.Min(1f, Math.Max(0f, opacity)));
        }

        // The whole layer breathes by changing a single compositing alpha. Its contours
        // and grid stay fixed relative to the base artwork throughout the cycle.
        public static void DrawActivityInk(Graphics g, float scale)
        {
            GraphicsState saved = g.Save();
            try
            {
                SetCoordinates(g, scale);
                using (var shape = new GraphicsPath())
                {
                    shape.AddPolygon(Arrow);
                    GraphicsState outside = g.Save();
                    g.SetClip(shape, CombineMode.Exclude);
                    // Broad low-alpha strokes build a feathered edge along the silhouette.
                    for (int width = 18; width >= 2; width -= 2)
                    {
                        using (var bloom = new Pen(Color.FromArgb(3 + (18 - width) * 2, 14, 196, 251), width))
                        {
                            bloom.LineJoin = LineJoin.Round;
                            g.DrawPath(bloom, shape);
                        }
                    }
                    g.Restore(outside);
                    using (var rim = new Pen(Color.FromArgb(235, 177, 252, 255), 1.35f) { LineJoin = LineJoin.Round })
                        g.DrawPath(rim, shape);
                    InsetFace(shape);
                    g.SetClip(shape, CombineMode.Intersect);
                    using (var light = new LinearGradientBrush(new PointF(0, 0), new PointF(24, 39),
                        Color.FromArgb(94, 52, 219, 246), Color.FromArgb(72, 21, 156, 215)))
                        g.FillPath(light, shape);
                    DrawGrid(g);
                }
            }
            finally { g.Restore(saved); }
        }

        public static void DrawHalo(Graphics g, float scale, float progress)
        {
            if (progress < 0 || progress >= 1) return;
            GraphicsState saved = g.Save();
            try
            {
                SetCoordinates(g, scale);
                float remaining = 1f - progress;
                float radius = 7f + 27f * (1f - remaining * remaining);
                float opacity = remaining * (1f + 0.42f * progress);
                using (var circle = new GraphicsPath())
                {
                    circle.AddEllipse(-radius, -radius, radius * 2, radius * 2);
                    using (var glow = new PathGradientBrush(circle))
                    {
                        glow.CenterPoint = PointF.Empty;
                        // GDI+ path gradients run from the perimeter (0) to the centre (1).
                        // Broad, feathered bands make the wave visible on light and dark windows.
                        glow.InterpolationColors = new ColorBlend {
                            Positions = new[] { 0f, 0.08f, 0.20f, 0.33f, 0.49f, 0.70f, 1f },
                            Colors = new[] { Color.FromArgb(0, 16, 145, 247),
                                Color.FromArgb((int)(19 * opacity), 17, 147, 250),
                                Color.FromArgb((int)(101 * opacity), 30, 180, 255),
                                Color.FromArgb((int)(160 * opacity), 53, 223, 255),
                                Color.FromArgb((int)(88 * opacity), 55, 216, 252),
                                Color.FromArgb((int)(46 * opacity), 53, 192, 249),
                                Color.FromArgb((int)(130 * opacity), 152, 250, 255) }
                        };
                        g.FillPath(glow, circle);
                    }
                }
            }
            finally { g.Restore(saved); }
        }
    }
}

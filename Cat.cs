// The galloping kitten: a small skeleton posed from eight key poses, skinned with tapered tubes.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using GDI = System.Drawing;

namespace CatPulse
{
    static class Cat
    {
        public const double Width = 120, Height = 70, GroundY = 66;
        const int Frames = 32;

        class Pose
        {
            public List<Point[]> Far = new List<Point[]>(), Near = new List<Point[]>(), Face = new List<Point[]>();
            public List<Point> FarPaws = new List<Point>(), NearPaws = new List<Point>();
            public Point TailTip;
            public Point Shoulder, Hip, Head;
            public double Lowest;
        }

        // Bone angles in degrees from straight down, positive towards the head.
        // Phase 0 is the stretched flight, 0.5 the gathered flight.
        static readonly double[][] Fore =
        {
            new double[] { 42, 28, -6, -34, -44, -14, 20, 44 },         // upper arm
            new double[] { 70, 40, 6, -28, -58, -76, -34, 34 },         // forearm
            new double[] { 80, 52, 18, -14, -84, -112, -80, 14 },       // wrist
            new double[] { 95, 92, 88, 50, -50, -84, -46, 50 }          // toes
        };
        static readonly double[][] Hind =
        {
            new double[] { -30, -24, 12, 44, 60, 50, 24, -6 },          // thigh
            new double[] { -70, -92, -82, -42, 8, -4, -32, -50 },       // shin
            new double[] { -60, -58, -12, 30, 58, 42, 14, -20 },        // hock to foot
            new double[] { -66, -46, 20, 62, 90, 90, 88, 58 }           // toes
        };

        static double Key(double[] k, double phase)
        {
            phase -= Math.Floor(phase);
            double x = phase * k.Length; int i = (int)x; double t = x - i; int n = k.Length;
            return Spline(k[(i + n - 1) % n], k[i % n], k[(i + 1) % n], k[(i + 2) % n], t);
        }

        static double Spline(double a, double b, double c, double d, double t)
        {
            return b + 0.5 * t * (c - a + t * (2 * a - 5 * b + 4 * c - d + t * (3 * (b - c) + d - a)));
        }

        // smooth tube through x, y, radius triples
        static Point[] Tube(params double[] v)
        {
            int n = v.Length / 3; const int sub = 8;
            var c = new List<double[]>();
            Func<int, int, double> at = (i, k) => v[Math.Max(0, Math.Min(n - 1, i)) * 3 + k];
            for (int i = 0; i < n - 1; i++)
                for (int j = 0; j < sub; j++)
                    c.Add(Enumerable.Range(0, 3).Select(k => Spline(at(i - 1, k), at(i, k), at(i + 1, k), at(i + 2, k), j / (double)sub)).ToArray());
            c.Add(new[] { at(n - 1, 0), at(n - 1, 1), at(n - 1, 2) });

            var left = new List<Point>(); var right = new List<Point>();
            double first = 0, last = 0;
            for (int i = 0; i < c.Count; i++)
            {
                var a = c[Math.Max(0, i - 1)]; var b = c[Math.Min(c.Count - 1, i + 1)];
                double dir = Math.Atan2(b[1] - a[1], b[0] - a[0]);
                if (i == 0) first = dir; last = dir;
                double nx = -Math.Sin(dir) * c[i][2], ny = Math.Cos(dir) * c[i][2];
                left.Add(new Point(c[i][0] + nx, c[i][1] + ny)); right.Add(new Point(c[i][0] - nx, c[i][1] - ny));
            }
            var e = c[c.Count - 1];
            for (int i = 1; i < 8; i++) { double q = last + Math.PI / 2 - Math.PI * i / 8; left.Add(new Point(e[0] + Math.Cos(q) * e[2], e[1] + Math.Sin(q) * e[2])); }
            right.Reverse(); left.AddRange(right);
            e = c[0];
            for (int i = 1; i < 8; i++) { double q = first - Math.PI / 2 - Math.PI * i / 8; left.Add(new Point(e[0] + Math.Cos(q) * e[2], e[1] + Math.Sin(q) * e[2])); }
            return left.ToArray();
        }

        static Point Step(Point p, double angle, double len)
        {
            double r = angle * Math.PI / 180; return new Point(p.X + len * Math.Sin(r), p.Y + len * Math.Cos(r));
        }

        static double Leg(List<Point[]> to, List<Point> paws, Point root, double[][] keys, double phase, bool hind)
        {
            double[] len = hind ? new double[] { 8.5, 8.5, 5.5, 2.6 } : new double[] { 7, 8.5, 3.5, 2.6 };
            var a = Step(root, Key(keys[0], phase), len[0]);
            var b = Step(a, Key(keys[1], phase), len[1]);
            var c = Step(b, Key(keys[2], phase), len[2]);
            var d = Step(c, Key(keys[3], phase), len[3]);
            // short, soft legs that end in oversized paws
            if (hind)
            {
                to.Add(Tube(root.X, root.Y, 8.2, (root.X + a.X) / 2, (root.Y + a.Y) / 2, 7.2, a.X, a.Y, 5.0));
                to.Add(Tube(a.X, a.Y, 5.0, b.X, b.Y, 3.0));
            }
            else
            {
                to.Add(Tube(root.X, root.Y, 6.6, a.X, a.Y, 4.5));
                to.Add(Tube(a.X, a.Y, 4.5, b.X, b.Y, 3.1));
            }
            to.Add(Tube(b.X, b.Y, 3.0, c.X, c.Y, 2.9));
            to.Add(Tube(c.X, c.Y, 3.0, d.X, d.Y, 3.2));
            paws.Add(new Point((c.X + d.X) / 2, (c.Y + d.Y) / 2));
            return Math.Max(c.Y, d.Y) + 3.1;
        }

        static Pose Build(double p, double lift)
        {
            double a = 2 * Math.PI * p, stretch = Math.Cos(a), gather = (1 - stretch) / 2;
            var o = new Pose();
            double tilt = 1.5 * Math.Sin(a);
            var hip = new Point(38 - 2.5 * stretch, 34 + tilt + lift);
            var sh = new Point(66 + 1.5 * stretch, 35 - tilt + lift);
            o.Hip = hip; o.Shoulder = sh;
            var hipJoint = new Point(hip.X, hip.Y + 3); var shJoint = new Point(sh.X + 1, sh.Y + 4);

            double low = Leg(o.Far, o.FarPaws, new Point(hipJoint.X + 2, hipJoint.Y - 0.5), Hind, p - 0.075, true);
            low = Math.Max(low, Leg(o.Far, o.FarPaws, new Point(shJoint.X + 2, shJoint.Y - 0.5), Fore, p - 0.11, false));

            // short fluffy tail, held up
            double w = Math.Sin(a - 0.9), w2 = Math.Sin(a - 2.0);
            o.TailTip = new Point(hip.X - 21 - 2 * w2, hip.Y - 20 + 2 * w2);
            o.Near.Add(Tube(hip.X - 6, hip.Y - 3, 3.6, hip.X - 14, hip.Y - 5 + 1.5 * w, 3.9, hip.X - 19, hip.Y - 12 + 2 * w2, 4.0, o.TailTip.X, o.TailTip.Y, 2.4));

            // round little body; the back arches as the legs gather
            double midX = (hip.X + sh.X) / 2;
            o.Near.Add(Tube(hip.X - 2, hip.Y + 0.5, 8.8, hip.X + 5, hip.Y - 0.4 - 1.5 * gather, 10.2,
                midX, hip.Y + 0.4 - 4 * gather, 10.0, sh.X - 4, sh.Y - 0.2 - 1.5 * gather, 10.0, sh.X + 2, sh.Y, 8.8));

            // a big head, kept steadier than the body, turned a little towards the viewer
            var head = new Point(sh.X + 14, sh.Y + tilt * 0.6 - 9.5 + 1.2 * gather);
            o.Head = head;
            o.Near.Add(Tube(sh.X - 1, sh.Y - 2, 8.6, head.X - 4, head.Y + 4, 8.0));
            o.Face.Add(Around(head, 13.6, 12.0));
            o.Face.Add(Ear(head, -12.2, -4, -11.4, -18, -1.5, -10.8));
            o.Face.Add(Ear(head, 3.2, -11, 11.2, -17.6, 12.6, -3.6));

            low = Math.Max(low, Leg(o.Near, o.NearPaws, hipJoint, Hind, p, true));
            low = Math.Max(low, Leg(o.Near, o.NearPaws, shJoint, Fore, p, false));
            o.Lowest = low;
            return o;
        }

        static Point[] Around(Point c, double rx, double ry)
        {
            return Enumerable.Range(0, 48).Select(i => i * Math.PI / 24).Select(q =>
                new Point(c.X + rx * Math.Cos(q), c.Y + ry * Math.Sin(q) * (Math.Sin(q) > 0 ? 0.94 : 1))).ToArray();
        }

        // slightly bowed sides and a rounded tip, from base, tip and base
        static Point[] Ear(Point h, double ax, double ay, double tx, double ty, double bx, double by)
        {
            var r = new List<Point>();
            Action<double, double, double, double, double, double> side = (x0, y0, cx, cy, x1, y1) =>
            {
                for (int i = 0; i <= 8; i++) { double t = i / 8.0, u = 1 - t; r.Add(new Point(h.X + u * u * x0 + 2 * u * t * cx + t * t * x1, h.Y + u * u * y0 + 2 * u * t * cy + t * t * y1)); }
            };
            double ex = tx + (ax - tx) * 0.1, ey = ty + (ay - ty) * 0.1, fx = tx + (bx - tx) * 0.1, fy = ty + (by - ty) * 0.1;
            side(ax, ay, (ax + tx) / 2 - (ax < 0 ? 1.4 : -0.4), (ay + ty) / 2, ex, ey);
            side(ex, ey, tx, ty, fx, fy);
            side(fx, fy, (bx + tx) / 2 + (ax < 0 ? 0.6 : 1.4), (by + ty) / 2, bx, by);
            return r.ToArray();
        }

        static double[] lifts;

        // Height of the body over the ground for each frame: the lowest paw rides the
        // ground, with a short airborne moment at each flight. Smoothed so it never jolts.
        static double Lift(double phase)
        {
            if (lifts == null)
            {
                var raw = Enumerable.Range(0, Frames).Select(i =>
                {
                    double p = i / (double)Frames;
                    return GroundY - Build(p, 0).Lowest - 3 * Math.Max(0, Math.Cos(4 * Math.PI * p));
                }).ToArray();
                for (int pass = 0; pass < 4; pass++)
                    raw = raw.Select((v, i) => v * 0.4 + (raw[(i + 1) % Frames] + raw[(i + Frames - 1) % Frames]) * 0.3).ToArray();
                lifts = raw;
            }
            double x = (phase - Math.Floor(phase)) * Frames; int k = (int)x % Frames; double t = x - Math.Floor(x);
            return lifts[k] * (1 - t) + lifts[(k + 1) % Frames] * t;
        }

        static Pose At(double phase) { return Build(phase, Lift(phase)); }

        static Geometry Shape(IEnumerable<Point[]> parts)
        {
            Geometry all = null;
            foreach (var p in parts)
            {
                var g = new StreamGeometry { FillRule = FillRule.Nonzero };
                using (var c = g.Open()) { c.BeginFigure(p[0], true, true); c.PolyLineTo(p.Skip(1).ToArray(), true, true); }
                all = all == null ? (Geometry)g : Geometry.Combine(all, g, GeometryCombineMode.Union, null, 0.05, ToleranceType.Absolute);
            }
            return all;
        }

        static Color C(int argb) { return Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb); }
        static Brush Down(double y0, double y1, Color a, Color b)
        {
            return new LinearGradientBrush(a, b, new Point(0, y0), new Point(0, y1)) { MappingMode = BrushMappingMode.Absolute };
        }

        static readonly Drawing[] cache = new Drawing[Frames];

        // Each frame is composed once and then replayed, so drawing costs next to nothing.
        public static void Draw(DrawingContext dc, double phase)
        {
            int i = (int)((phase - Math.Floor(phase)) * Frames) % Frames;
            if (cache[i] == null) { cache[i] = Compose(At(i / (double)Frames)); cache[i].Freeze(); }
            dc.DrawDrawing(cache[i]);
        }

        static SolidColorBrush S(uint argb) { return new SolidColorBrush(C(unchecked((int)argb))); }
        static Pen Line(uint argb, double w) { return new Pen(S(argb), w) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round }; }
        static void Curve(DrawingContext dc, Pen pen, double x0, double y0, double cx, double cy, double x1, double y1)
        {
            var g = new StreamGeometry();
            using (var c = g.Open()) { c.BeginFigure(new Point(x0, y0), false, false); c.QuadraticBezierTo(new Point(cx, cy), new Point(x1, y1), true, true); }
            dc.DrawGeometry(null, pen, g);
        }

        static Drawing Compose(Pose p)
        {
            var group = new DrawingGroup();
            using (var dc = group.Open())
            {
                double back = p.Hip.Y - 11;
                var rnd = new Random(3);

                // far legs, in shade
                var far = Shape(p.Far);
                dc.DrawGeometry(Down(back, GroundY, C(unchecked((int)0xFF6A6686)), C(unchecked((int)0xFF5A5676))), null, far);
                dc.PushClip(far); foreach (var q in p.FarPaws) dc.DrawEllipse(S(0xFFB9B4CC), null, q, 5.2, 4.2); dc.Pop();

                // body: silver tabby fading to a white belly
                var body = Shape(p.Near);
                dc.DrawGeometry(Down(back, back + 27, C(unchecked((int)0xFF9A96B2)), C(unchecked((int)0xFFE4E0EC))), null, body);
                dc.PushClip(body);
                for (int i = 0; i < 6; i++)
                {
                    double t = i / 5.0, x = p.Hip.X - 5 + t * (p.Shoulder.X - p.Hip.X + 4), y = p.Hip.Y + (p.Shoulder.Y - p.Hip.Y) * t;
                    dc.DrawGeometry(S(0xB0585374), null, Shape(new[] { Tube(x + 1.5, y - 17, 1.7, x, y - 8, 1.5, x - 2.2, y - 0.5 + (i % 2) * 2, 0.35) }));
                }
                dc.DrawEllipse(S(0xC0585374), null, p.TailTip, 5, 5);
                Curve(dc, Line(0xA0585374, 1.8), p.Hip.X - 21, p.Hip.Y - 9, p.Hip.X - 17, p.Hip.Y - 10, p.Hip.X - 13, p.Hip.Y - 12);
                foreach (var q in p.NearPaws) dc.DrawEllipse(S(0xFFFBF9FF), null, q, 5.4, 4.4);
                Sheen(dc, new Point(p.Hip.X + 1, p.Hip.Y), 10, 9, 0.35);
                Sheen(dc, new Point(p.Shoulder.X - 2, p.Shoulder.Y), 8, 9, 0.35);
                var hair = Line(0x66FFFFFF, 0.5);
                for (int i = 0; i < 110; i++)
                {
                    double t = rnd.NextDouble(), x = p.Hip.X - 9 + t * (p.Shoulder.X - p.Hip.X + 18);
                    double y = p.Hip.Y + (p.Shoulder.Y - p.Hip.Y) * t - 14 + rnd.NextDouble() * 24;
                    dc.DrawLine(hair, new Point(x, y), new Point(x - 2.2, y + 0.9));
                }
                // soft shadow the head casts on the chest
                dc.DrawEllipse(new RadialGradientBrush(Color.FromArgb(120, 0x3A, 0x35, 0x58), Color.FromArgb(0, 0x3A, 0x35, 0x58)), null, new Point(p.Head.X - 2, p.Head.Y + 5), 17, 15);
                dc.Pop();
                dc.DrawGeometry(null, new Pen(Down(back - 14, back + 16, Colors.White, C(0x00FFFFFF)), 0.7) { LineJoin = PenLineJoin.Round }, body);

                var h = p.Head;
                var face = Shape(p.Face);
                dc.DrawGeometry(Down(h.Y - 16, h.Y + 12, C(unchecked((int)0xFF8F8AA9)), C(unchecked((int)0xFFDCD8E6))), Line(0xFF8F8AA9, 0.6), face);
                Fill(dc, C(unchecked((int)0xFFF2A9B5)), new Point(h.X - 10.4, h.Y - 7.4), new Point(h.X - 10.4, h.Y - 15), new Point(h.X - 4.4, h.Y - 10.8));
                Fill(dc, C(unchecked((int)0xFFF2A9B5)), new Point(h.X + 5.8, h.Y - 10.8), new Point(h.X + 10.4, h.Y - 14.8), new Point(h.X + 11.2, h.Y - 7));
                dc.PushClip(face);
                // forehead and cheek markings
                var mark = Line(0xC0585374, 1.5);
                Curve(dc, mark, h.X + 2.4, h.Y - 12, h.X + 2.6, h.Y - 9, h.X + 2.6, h.Y - 6.4);
                Curve(dc, mark, h.X - 2.2, h.Y - 11.5, h.X - 1.2, h.Y - 9, h.X - 0.6, h.Y - 6.8);
                Curve(dc, mark, h.X + 6.8, h.Y - 11.5, h.X + 6.2, h.Y - 9, h.X + 5.8, h.Y - 6.8);
                Curve(dc, Line(0xA0585374, 1.1), h.X - 14, h.Y + 0.5, h.X - 11, h.Y + 0.6, h.X - 8.8, h.Y + 1.8);
                Curve(dc, Line(0xA0585374, 1.1), h.X - 13.4, h.Y + 4.4, h.X - 11, h.Y + 4.2, h.X - 9, h.Y + 4.8);
                for (int i = 0; i < 46; i++)
                {
                    double q = rnd.NextDouble() * Math.PI * 2, r = 8.5 + rnd.NextDouble() * 4;
                    var a = new Point(h.X + Math.Cos(q) * r, h.Y + Math.Sin(q) * r * 0.88);
                    dc.DrawLine(hair, a, new Point(a.X + Math.Cos(q) * 1.7, a.Y + Math.Sin(q) * 1.7));
                }
                // white muzzle and blushing cheeks
                dc.DrawEllipse(new RadialGradientBrush { GradientStops = { new GradientStop(Colors.White, 0), new GradientStop(Colors.White, 0.6), new GradientStop(C(0x00FFFFFF), 1) } }, null, new Point(h.X + 3, h.Y + 6.6), 8, 5.8);
                dc.DrawEllipse(new RadialGradientBrush(Color.FromArgb(150, 0xFF, 0x9F, 0xB0), Color.FromArgb(0, 0xFF, 0x9F, 0xB0)), null, new Point(h.X - 6.6, h.Y + 5.6), 3.6, 2.6);
                dc.DrawEllipse(new RadialGradientBrush(Color.FromArgb(150, 0xFF, 0x9F, 0xB0), Color.FromArgb(0, 0xFF, 0x9F, 0xB0)), null, new Point(h.X + 11, h.Y + 5.6), 2.6, 2.6);
                dc.Pop();

                Eye(dc, new Point(h.X - 2.6, h.Y + 0.6), 3.5, 3.9);
                Eye(dc, new Point(h.X + 8.0, h.Y + 0.6), 3.0, 3.8);

                Fill(dc, C(unchecked((int)0xFFF08098)), new Point(h.X + 2.2, h.Y + 4.4), new Point(h.X + 4.8, h.Y + 4.4), new Point(h.X + 3.5, h.Y + 5.9));
                var mouth = Line(0xFF4A4364, 0.55);
                Curve(dc, mouth, h.X + 3.5, h.Y + 6.0, h.X + 3.1, h.Y + 8.4, h.X + 0.9, h.Y + 7.5);
                Curve(dc, mouth, h.X + 3.5, h.Y + 6.0, h.X + 3.9, h.Y + 8.4, h.X + 5.9, h.Y + 7.5);
                var whisker = Line(0xCCFFFFFF, 0.32);
                for (int i = 0; i < 3; i++)
                {
                    Curve(dc, whisker, h.X - 2.5, h.Y + 5.6 + i, h.X - 9, h.Y + 4.6 + i * 1.6, h.X - 16, h.Y + 4.4 + i * 2.6);
                    Curve(dc, whisker, h.X + 8.5, h.Y + 5.6 + i, h.X + 13, h.Y + 4.6 + i * 1.6, h.X + 18, h.Y + 4.4 + i * 2.6);
                }
            }
            return group;
        }

        // kitten-blue iris, wide pupil, two catchlights
        static void Eye(DrawingContext dc, Point c, double rx, double ry)
        {
            dc.DrawEllipse(S(0xFF2A2442), null, c, rx, ry);
            dc.DrawEllipse(new LinearGradientBrush(C(unchecked((int)0xFF2F7FC4)), C(unchecked((int)0xFF8FE3F5)), 90), null, new Point(c.X + 0.1, c.Y + 0.3), rx - 0.55, ry - 0.65);
            dc.DrawEllipse(S(0xFF120C26), null, new Point(c.X + 0.2, c.Y + 0.1), rx * 0.56, ry * 0.64);
            dc.DrawEllipse(Brushes.White, null, new Point(c.X - rx * 0.28, c.Y - ry * 0.36), rx * 0.3, ry * 0.28);
            dc.DrawEllipse(S(0xCCFFFFFF), null, new Point(c.X + rx * 0.36, c.Y + ry * 0.42), rx * 0.15, ry * 0.13);
        }

        static void Sheen(DrawingContext dc, Point c, double rx, double ry, double alpha)
        {
            dc.DrawEllipse(new RadialGradientBrush(Color.FromArgb((byte)(255 * alpha), 0xFF, 0xFF, 0xFF), Color.FromArgb(0, 0xFF, 0xFF, 0xFF)), null, c, rx, ry);
        }

        static void Fill(DrawingContext dc, Color color, params Point[] p)
        {
            var g = new StreamGeometry();
            using (var c = g.Open()) { c.BeginFigure(p[0], true, true); c.PolyLineTo(p.Skip(1).ToArray(), true, true); }
            dc.DrawGeometry(new SolidColorBrush(color), null, g);
        }

        // Tray icon: the same pose as a flat silhouette, slightly thickened so thin legs survive at 16 px.
        public static GDI.Bitmap Bitmap(double phase, int size, GDI.Color color)
        {
            const int ss = 8;
            var pose = At(phase);
            using (var big = new GDI.Bitmap(size * ss, size * ss))
            {
                using (var g = GDI.Graphics.FromImage(big))
                using (var br = new GDI.SolidBrush(color))
                using (var pen = new GDI.Pen(color, 2.6f) { LineJoin = GDI.Drawing2D.LineJoin.Round })
                {
                    g.SmoothingMode = GDI.Drawing2D.SmoothingMode.AntiAlias;
                    float k = (float)(size * ss / (Width - 4));
                    g.ScaleTransform(k, k);
                    g.TranslateTransform(-1, (float)((Width - Height) / 2));
                    foreach (var part in pose.Far.Concat(pose.Near).Concat(pose.Face))
                    {
                        var pts = part.Select(q => new GDI.PointF((float)q.X, (float)q.Y)).ToArray();
                        g.FillPolygon(br, pts, GDI.Drawing2D.FillMode.Winding);
                        g.DrawPolygon(pen, pts);
                    }
                }
                var small = new GDI.Bitmap(size, size);
                using (var g = GDI.Graphics.FromImage(small))
                {
                    g.InterpolationMode = GDI.Drawing2D.InterpolationMode.HighQualityBicubic;
                    g.PixelOffsetMode = GDI.Drawing2D.PixelOffsetMode.HighQuality;
                    g.DrawImage(big, 0, 0, size, size);
                }
                return small;
            }
        }
    }
}

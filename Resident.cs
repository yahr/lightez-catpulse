// The part that is always running: tray icon and taskbar strip.
// It must never touch a WPF type. WPF costs tens of megabytes, so the panel lives in a
// second process that exists only while the panel is open.
using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;

namespace CatPulse
{
    static class Native
    {
        [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L, T, R, B; }
        [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; }
        [StructLayout(LayoutKind.Sequential, Pack = 1)] public struct BLEND { public byte Op, Flags, Alpha, Format; }
        [StructLayout(LayoutKind.Sequential)]
        public class MemStatus { public uint Length = 64; public uint Load; public ulong Total, Avail, TotalPage, AvailPage, TotalVirt, AvailVirt, Ext; }

        [DllImport("kernel32.dll")] public static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
        [DllImport("kernel32.dll")] public static extern bool GlobalMemoryStatusEx([In, Out] MemStatus m);
        [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
        [DllImport("user32.dll")] public static extern bool DestroyIcon(IntPtr h);
        [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
        [DllImport("user32.dll")] public static extern bool AllowSetForegroundWindow(int pid);
        [DllImport("user32.dll")] public static extern short GetAsyncKeyState(int key);
        [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string title);
        [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int w, int hh, uint flags);
        [DllImport("shell32.dll")] public static extern int SHQueryUserNotificationState(out int state);
        [DllImport("user32.dll")] public static extern IntPtr GetDC(IntPtr h);
        [DllImport("user32.dll")] public static extern int ReleaseDC(IntPtr h, IntPtr dc);
        [DllImport("gdi32.dll")] public static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] public static extern bool DeleteDC(IntPtr dc);
        [DllImport("gdi32.dll")] public static extern IntPtr SelectObject(IntPtr dc, IntPtr o);
        [DllImport("gdi32.dll")] public static extern bool DeleteObject(IntPtr o);
        [DllImport("user32.dll")] public static extern bool UpdateLayeredWindow(IntPtr h, IntPtr dst, IntPtr pos, ref POINT size, IntPtr src, ref POINT at, int key, ref BLEND b, int flags);
        public delegate void WinEvent(IntPtr hook, uint ev, IntPtr h, int obj, int child, uint thread, uint time);
        [DllImport("user32.dll")] public static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr mod, WinEvent cb, uint pid, uint tid, uint flags);
        [DllImport("user32.dll")] public static extern bool UnhookWinEvent(IntPtr h);
    }

    // Hottest ACPI thermal zone, read straight from PDH (far lighter than PerformanceCounter).
    static class Thermal
    {
        [DllImport("pdh.dll", CharSet = CharSet.Unicode)] static extern uint PdhOpenQuery(string source, IntPtr user, out IntPtr query);
        [DllImport("pdh.dll", CharSet = CharSet.Unicode)] static extern uint PdhAddEnglishCounter(IntPtr query, string path, IntPtr user, out IntPtr counter);
        [DllImport("pdh.dll")] static extern uint PdhCollectQueryData(IntPtr query);
        [DllImport("pdh.dll", CharSet = CharSet.Unicode)] static extern uint PdhGetFormattedCounterArray(IntPtr counter, uint format, ref uint size, ref uint count, IntPtr items);
        static IntPtr query, counter;
        static bool failed;

        public static double? Read()
        {
            if (failed) return null;
            if (query == IntPtr.Zero && (PdhOpenQuery(null, IntPtr.Zero, out query) != 0 ||
                PdhAddEnglishCounter(query, @"\Thermal Zone Information(*)\Temperature", IntPtr.Zero, out counter) != 0)) { failed = true; return null; }
            if (PdhCollectQueryData(query) != 0) return null;
            uint size = 0, count = 0;
            PdhGetFormattedCounterArray(counter, 0x200, ref size, ref count, IntPtr.Zero);
            if (size == 0) return null;
            IntPtr mem = Marshal.AllocHGlobal((int)size);
            try
            {
                if (PdhGetFormattedCounterArray(counter, 0x200, ref size, ref count, mem) != 0) return null;
                double? max = null;
                for (int i = 0; i < count; i++)     // 24-byte items: name pointer, status, double in kelvin
                {
                    if (Marshal.ReadInt32(mem, i * 24 + 8) > 1) continue;
                    double c = BitConverter.Int64BitsToDouble(Marshal.ReadInt64(mem, i * 24 + 16)) - 273.15;
                    if (c > 5 && c < 125 && (!max.HasValue || c > max)) max = c;
                }
                return max;
            }
            finally { Marshal.FreeHGlobal(mem); }
        }
    }

    class Meter
    {
        public const int Samples = 48;
        public readonly double[] History = new double[Samples];
        public double Cpu, Memory;
        public double? Temp;
        public bool HasBattery, OnPower;
        public double Battery;
        public int BatterySeconds = -1;     // until empty; -1 while charging or not yet known
        long lastIdle, lastTotal;
        int tick;
        readonly Native.MemStatus mem = new Native.MemStatus();

        public void Sample()
        {
            long idle, kernel, user;
            if (Native.GetSystemTimes(out idle, out kernel, out user))
            {
                long total = kernel + user;                 // kernel time includes idle
                if (lastTotal != 0 && total > lastTotal) Cpu = Math.Max(0, Math.Min(1, 1 - (double)(idle - lastIdle) / (total - lastTotal)));
                lastIdle = idle; lastTotal = total;
            }
            Array.Copy(History, 1, History, 0, Samples - 1); History[Samples - 1] = Cpu;
            if (Native.GlobalMemoryStatusEx(mem)) Memory = 1 - (double)mem.Avail / mem.Total;
            if (tick++ % 5 == 0) Temp = Thermal.Read();
            var p = SystemInformation.PowerStatus;
            HasBattery = (p.BatteryChargeStatus & BatteryChargeStatus.NoSystemBattery) == 0 && p.BatteryLifePercent <= 1;
            Battery = p.BatteryLifePercent;
            OnPower = p.PowerLineStatus == PowerLineStatus.Online;
            BatterySeconds = OnPower ? -1 : p.BatteryLifeRemaining;
        }

        // Windows needs a minute or so after unplugging before it has an estimate
        public static string TimeLeft(int seconds)
        {
            if (seconds < 0) return "시간 계산 중";
            int min = Math.Max(1, seconds / 60), h = min / 60; min %= 60;
            return (h == 0 ? min + "분" : min == 0 ? h + "시간" : h + "시간 " + min + "분") + " 남음";
        }
    }

    static class Art
    {
        public static readonly Color Cream = Color.FromArgb(0xFF, 0xF3, 0xDC), Mint = Color.FromArgb(0x63, 0xF0, 0xC4),
            Apricot = Color.FromArgb(0xFF, 0xB3, 0x5C), Coral = Color.FromArgb(0xFF, 0x5F, 0x6D);
        public static Color Mix(Color a, Color b, double t)
        {
            t = Math.Max(0, Math.Min(1, t));
            return Color.FromArgb((int)(a.R + (b.R - a.R) * t), (int)(a.G + (b.G - a.G) * t), (int)(a.B + (b.B - a.B) * t));
        }
        public static Color Level(double v) { return v < 0.6 ? Mix(Mint, Apricot, v / 0.6 * 0.35) : Mix(Apricot, Coral, (v - 0.6) / 0.3); }
        public static Bitmap Resource(string name)
        {
            using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream(name)) return new Bitmap(s);
        }
    }

    // Windows 11 cannot embed an app in the taskbar, so this is a small topmost window that
    // follows it and steps aside when there is no room or a full-screen app is open.
    class Strip : Form
    {
        const float H = 38, CatX = 58, FloorY = 33, CatScale = 0.46f;
        public const int CatFrames = 32, CellW = 120, CellH = 70, GroundY = 66, Oversample = 2;
        readonly float W;           // one column wider when there is a battery
        readonly Meter m;
        readonly Timer frames = new Timer { Interval = 100 }, place = new Timer { Interval = 250 };
        readonly Native.WinEvent onForeground;
        IntPtr hook;
        float k;
        Bitmap cats, back, canvas;
        Size cell;
        double phase, heat, floor;
        DateTime last = DateTime.UtcNow;
        bool wanted;

        public Strip(Meter meter, Action toggle, Action menu)
        {
            m = meter; W = m.HasBattery ? 322 : 268;
            Text = "CatPulse 작업 표시줄"; AccessibleName = "컴퓨터 상태 막대";
            FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; StartPosition = FormStartPosition.Manual; Cursor = Cursors.Hand;
            using (var g = Graphics.FromHwnd(IntPtr.Zero)) k = g.DpiX / 96f;
            Size = new Size((int)Math.Round(W * k), (int)Math.Round(H * k));
            canvas = new Bitmap(Width, Height, PixelFormat.Format32bppPArgb);
            LoadCats();
            MouseUp += delegate(object o, MouseEventArgs e) { if (e.Button == MouseButtons.Left) toggle(); else if (e.Button == MouseButtons.Right) menu(); };
            frames.Tick += delegate { Animate(); };
            place.Tick += delegate { Place(); };
            onForeground = delegate { if (wanted) Place(); };
        }

        protected override bool ShowWithoutActivation { get { return true; } }
        protected override CreateParams CreateParams
        {
            get { var c = base.CreateParams; c.ExStyle |= 0x80000 | 0x80 | 0x08000000 | 0x8; return c; }   // layered, tool window, no activation, topmost
        }

        // scale the embedded sprites once to the exact size needed
        void LoadCats()
        {
            cell = new Size((int)Math.Ceiling(CellW * CatScale * k), (int)Math.Ceiling(CellH * CatScale * k));
            cats = new Bitmap(cell.Width * CatFrames, cell.Height, PixelFormat.Format32bppPArgb);
            using (var src = Art.Resource("cats.png"))
            using (var g = Graphics.FromImage(cats))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic; g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                int sw = src.Width / CatFrames;
                for (int i = 0; i < CatFrames; i++)
                    g.DrawImage(src, new RectangleF(i * cell.Width, 0, CellW * CatScale * k, CellH * CatScale * k), new RectangleF(i * sw, 0, sw, src.Height), GraphicsUnit.Pixel);
            }
        }

        public void SetVisible(bool on)
        {
            wanted = on;
            if (on)
            {
                if (hook == IntPtr.Zero) hook = Native.SetWinEventHook(3, 3, IntPtr.Zero, onForeground, 0, 0, 0);
                place.Start(); Place();
            }
            else { place.Stop(); Conceal(); }
        }

        void Conceal() { frames.Stop(); if (Visible) Hide(); }

        void Place()
        {
            Native.RECT bar, notify, apps; int state;
            IntPtr z = IntPtr.Zero, tb = Native.FindWindowEx(z, z, "Shell_TrayWnd", null);
            IntPtr tn = tb == z ? z : Native.FindWindowEx(tb, z, "TrayNotifyWnd", null);
            IntPtr rb = tb == z ? z : Native.FindWindowEx(tb, z, "ReBarWindow32", null);
            IntPtr tl = rb == z ? z : Native.FindWindowEx(rb, z, "MSTaskSwWClass", null);
            if (tn == z || !Native.GetWindowRect(tb, out bar) || !Native.GetWindowRect(tn, out notify)) { Conceal(); return; }
            // 2 full-screen app, 3 full-screen game, 4 presentation
            if (Native.SHQueryUserNotificationState(out state) == 0 && state >= 2 && state <= 4) { Conceal(); return; }
            int gap = (int)(8 * k), x = notify.L - gap - Width, y = bar.T + (bar.B - bar.T - Height) / 2;
            bool tucked = bar.T >= Screen.PrimaryScreen.Bounds.Bottom - 8;
            bool covers = tl != z && Native.GetWindowRect(tl, out apps) && x < apps.R + gap;
            if (tucked || covers || bar.B - bar.T < Height) { Conceal(); return; }
            if (!Visible) { Refresh1(); Show(); Animate(); frames.Start(); }
            Native.SetWindowPos(Handle, new IntPtr(-1), x, y, 0, 0, 0x0011);        // topmost, keep size, no activation
        }

        // Everything except the cat changes once a second, so it is drawn once and kept.
        public void Refresh1()
        {
            heat += (m.Cpu - heat) * 0.7;
            double hot = Math.Max(0, Math.Min(1, (heat - 0.1) / 0.7));
            if (back == null) back = new Bitmap(Width, Height, PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(back))
            using (var pill = new GraphicsPath())
            {
                g.Clear(Color.Transparent);
                g.SmoothingMode = SmoothingMode.AntiAlias; g.TextRenderingHint = TextRenderingHint.AntiAlias; g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.ScaleTransform(k, k);
                pill.AddArc(0, 0, H, H, 90, 180); pill.AddArc(W - H, 0, H, H, 270, 180); pill.CloseFigure();
                using (var sky = new LinearGradientBrush(new RectangleF(0, -1, W, H + 2), Art.Mix(Color.FromArgb(0x18, 0x14, 0x55), Color.FromArgb(0x3C, 0x0B, 0x4F), hot),
                    Art.Mix(Color.FromArgb(0x2F, 0x4B, 0xB4), Color.FromArgb(0xB8, 0x26, 0x5B), hot), 90f)) g.FillPath(sky, pill);

                var disc = Art.Mix(Art.Cream, Color.FromArgb(0xFF, 0xC4, 0x66), hot);
                using (var halo = new GraphicsPath())
                {
                    halo.AddEllipse(CatX - 40, -13, 80, 60);
                    using (var glow = new PathGradientBrush(halo) { CenterColor = Color.FromArgb(120, disc), SurroundColors = new[] { Color.FromArgb(0, disc) } })
                    using (var both = new Region(pill)) { both.Intersect(halo); g.FillRegion(glow, both); }
                }
                using (var b = new SolidBrush(disc)) g.FillEllipse(b, CatX - 16, 1, 32, 32);

                // the ground under the cat is the last 28 seconds of CPU load
                const int n = 28;
                var line = new PointF[n + 2];
                for (int i = 0; i < n; i++) line[i] = new PointF(i * 112f / (n - 1), FloorY - 7 * (float)m.History[Meter.Samples - n + i]);
                line[n] = new PointF(120, FloorY); line[n + 1] = new PointF(W, FloorY);
                floor = Enumerable.Range(8, 12).Min(i => line[i].Y);
                using (var soil = new GraphicsPath())
                using (var earth = new SolidBrush(Color.FromArgb(0x15, 0x0C, 0x38)))
                using (var edge = new Pen(Art.Level(heat), 1.5f) { LineJoin = LineJoin.Round })
                {
                    soil.AddLines(line); soil.AddLine(W, FloorY, W, H); soil.AddLine(W, H, 0, H); soil.CloseFigure();
                    using (var ground = new Region(pill)) { ground.Intersect(soil); g.FillRegion(earth, ground); }
                    g.SetClip(pill); g.DrawLines(edge, line); g.ResetClip();
                }
                Value(g, 143, Math.Round(m.Cpu * 100) + "%", "CPU", m.Cpu >= 0.9);
                Value(g, 188, Math.Round(m.Memory * 100) + "%", "메모리", m.Memory >= 0.88);
                Value(g, 233, m.Temp.HasValue ? Math.Round(m.Temp.Value) + "°" : "–", "온도", m.Temp >= 85);
                if (W > 268) Battery(g, 282);
            }
        }

        // time left as h:mm; the charge level whenever there is no time to show
        void Battery(Graphics g, float cx)
        {
            int min = Math.Max(1, m.BatterySeconds / 60);
            if (m.BatterySeconds >= 0) Value(g, cx, string.Format("{0}:{1:00}", min / 60, min % 60), "남은 시간", m.Battery < 0.15);
            else Value(g, cx, Math.Round(m.Battery * 100) + "%", m.OnPower ? "전원 연결" : "배터리", !m.OnPower && m.Battery < 0.15);
        }

        static void Value(Graphics g, float cx, string value, string label, bool alert)
        {
            using (var num = new Font("Bahnschrift", 15, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var txt = new Font("Malgun Gothic", 10, FontStyle.Regular, GraphicsUnit.Pixel))
            using (var c = new SolidBrush(Art.Cream))
            using (var f = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Center })
            {
                g.DrawString(value, num, c, cx, 2, f);
                g.DrawString(label, txt, c, cx, 17.5f, f);
                if (alert) using (var a = new SolidBrush(Art.Coral)) g.FillEllipse(a, cx + g.MeasureString(value, num, 100, f).Width / 2 + 2, 5, 4, 4);
            }
        }

        void Animate()
        {
            var now = DateTime.UtcNow;
            double dt = Math.Min(0.2, (now - last).TotalSeconds); last = now;
            phase = (phase + dt * (0.9 + 2.6 * heat)) % 1;
            frames.Interval = (int)(100 - 55 * Math.Sqrt(m.Cpu));       // redraw only as often as the pace needs
            using (var g = Graphics.FromImage(canvas))
            {
                g.CompositingMode = CompositingMode.SourceCopy; g.DrawImageUnscaled(back, 0, 0);
                g.CompositingMode = CompositingMode.SourceOver;
                int i = (int)(phase * CatFrames) % CatFrames;
                g.DrawImage(cats, new Rectangle((int)Math.Round((CatX - 58 * CatScale) * k), (int)Math.Round((floor - GroundY * CatScale) * k), cell.Width, cell.Height),
                    i * cell.Width, 0, cell.Width, cell.Height, GraphicsUnit.Pixel);
            }
            Push();
        }

        void Push()
        {
            IntPtr screen = Native.GetDC(IntPtr.Zero), dc = Native.CreateCompatibleDC(screen), bmp = canvas.GetHbitmap(Color.FromArgb(0)), old = Native.SelectObject(dc, bmp);
            var size = new Native.POINT { X = Width, Y = Height }; var at = new Native.POINT();
            var blend = new Native.BLEND { Alpha = 255, Format = 1 };
            Native.UpdateLayeredWindow(Handle, screen, IntPtr.Zero, ref size, dc, ref at, 0, ref blend, 2);
            Native.SelectObject(dc, old); Native.DeleteObject(bmp); Native.DeleteDC(dc); Native.ReleaseDC(IntPtr.Zero, screen);
        }

        protected override void Dispose(bool disposing)
        {
            if (hook != IntPtr.Zero) { Native.UnhookWinEvent(hook); hook = IntPtr.Zero; }
            if (disposing) { frames.Dispose(); place.Dispose(); }
            base.Dispose(disposing);
        }
    }

    class Resident : ApplicationContext
    {
        const int TrayFrames = 8;
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run", RunName = "CatPulse";
        readonly Meter m = new Meter();
        readonly NotifyIcon icon = new NotifyIcon();
        readonly Timer anim = new Timer { Interval = 200 }, clock = new Timer { Interval = 1000 };
        readonly Strip strip;
        Icon[] calm, busy;
        bool lightBar;
        int frame;
        Process panel;

        public Resident(bool show)
        {
            m.Sample();
            lightBar = LightTaskbar(); MakeIcons();
            var menu = new ContextMenuStrip();
            menu.Items.Add("상태 보기", null, delegate { OpenPanel(); });
            menu.Items.Add("작업 관리자 열기", null, delegate { Program.OpenTaskManager(); });
            var auto = new ToolStripMenuItem("Windows 시작 시 실행"); auto.Click += delegate { SetAutoStart(!AutoStart()); }; menu.Items.Add(auto);
            var bar = new ToolStripMenuItem("작업 표시줄에 표시"); bar.Click += delegate { StripOn = !StripOn; strip.SetVisible(StripOn); }; menu.Items.Add(bar);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("종료", null, delegate { ExitThread(); });
            menu.Opening += delegate { auto.Checked = AutoStart(); bar.Checked = StripOn; };
            icon.ContextMenuStrip = menu;
            icon.MouseClick += delegate(object o, MouseEventArgs e) { if (e.Button == MouseButtons.Left) Toggle(); };
            icon.Icon = calm[0]; icon.Text = "CatPulse"; icon.Visible = true;

            strip = new Strip(m, Toggle, delegate { Native.SetForegroundWindow(menu.Handle); menu.Show(Cursor.Position); });
            strip.SetVisible(StripOn);
            anim.Tick += delegate { frame = (frame + 1) % TrayFrames; icon.Icon = (m.Cpu >= 0.85 ? busy : calm)[frame]; };
            clock.Tick += delegate { Tick(); };
            anim.Start(); clock.Start();
            if (show) OpenPanel();
        }

        void Tick()
        {
            m.Sample();
            if (strip.Visible) strip.Refresh1();
            anim.Interval = (int)(220 - 170 * Math.Pow(m.Cpu, 0.6));       // 220 ms idle, 50 ms flat out
            string t = string.Format("CPU {0:0}%  메모리 {1:0}%", m.Cpu * 100, m.Memory * 100);
            if (m.Temp.HasValue) t += string.Format("  {0:0}°C", m.Temp.Value);
            if (m.HasBattery) t += string.Format("\n배터리 {0:0}%  {1}", m.Battery * 100, m.OnPower ? "전원 연결됨" : Meter.TimeLeft(m.BatterySeconds));
            if (icon.Text != t) icon.Text = t;
            bool l = LightTaskbar();
            if (l == lightBar) return;
            lightBar = l; var old = calm.Concat(busy).ToArray();
            MakeIcons(); icon.Icon = calm[frame];
            foreach (var i in old) Native.DestroyIcon(i.Handle);
        }

        bool PanelRunning { get { return panel != null && !panel.HasExited; } }

        void Toggle()
        {
            if (PanelRunning) { ClosePanel(); return; }
            // a click on the tray icon has just closed the panel by taking focus from it
            if (panel != null && (DateTime.Now - panel.ExitTime).TotalMilliseconds < 400) return;
            OpenPanel();
        }

        void OpenPanel()
        {
            if (PanelRunning) return;
            if (panel != null) panel.Dispose();
            string history = string.Join(",", m.History.Select(h => ((int)(h * 1000)).ToString(CultureInfo.InvariantCulture)).ToArray());
            panel = Process.Start(new ProcessStartInfo(Assembly.GetExecutingAssembly().Location, "--panel " + history) { UseShellExecute = false });
            Native.AllowSetForegroundWindow(panel.Id);
        }

        void ClosePanel()
        {
            try { panel.Kill(); } catch (InvalidOperationException) { } catch (System.ComponentModel.Win32Exception) { }     // already closing
        }

        void MakeIcons()
        {
            int size = SystemInformation.SmallIconSize.Width;
            calm = Set(size, lightBar ? Color.FromArgb(0x22, 0x18, 0x4A) : Color.White);
            busy = Set(size, lightBar ? Color.FromArgb(0xD9, 0x2B, 0x4B) : Color.FromArgb(0xFF, 0x7A, 0x85));
        }

        // the embedded silhouettes are white; recolour them for the current taskbar
        static Icon[] Set(int size, Color c)
        {
            var r = new Icon[TrayFrames];
            var tint = new ColorMatrix { Matrix00 = c.R / 255f, Matrix11 = c.G / 255f, Matrix22 = c.B / 255f };
            using (var src = Art.Resource("tray.png"))
            using (var a = new ImageAttributes())
            {
                a.SetColorMatrix(tint);
                for (int i = 0; i < TrayFrames; i++)
                    using (var b = new Bitmap(size, size))
                    {
                        using (var g = Graphics.FromImage(b))
                        {
                            g.InterpolationMode = InterpolationMode.HighQualityBicubic; g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                            g.DrawImage(src, new Rectangle(0, 0, size, size), i * src.Height, 0, src.Height, src.Height, GraphicsUnit.Pixel, a);
                        }
                        r[i] = Icon.FromHandle(b.GetHicon());
                    }
            }
            return r;
        }

        static bool LightTaskbar()
        {
            using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                return k != null && Convert.ToInt32(k.GetValue("SystemUsesLightTheme", 0)) == 1;
        }

        static bool StripOn
        {
            get { using (var k = Registry.CurrentUser.OpenSubKey(@"Software\CatPulse")) return k == null || Convert.ToInt32(k.GetValue("Strip", 1)) == 1; }
            set { using (var k = Registry.CurrentUser.CreateSubKey(@"Software\CatPulse")) k.SetValue("Strip", value ? 1 : 0, RegistryValueKind.DWord); }
        }

        static string Command { get { return "\"" + Assembly.GetExecutingAssembly().Location + "\""; } }
        static bool AutoStart()
        {
            using (var k = Registry.CurrentUser.OpenSubKey(RunKey)) return k != null && (k.GetValue(RunName) as string) == Command;
        }
        static void SetAutoStart(bool on)
        {
            using (var k = Registry.CurrentUser.CreateSubKey(RunKey)) { if (on) k.SetValue(RunName, Command); else k.DeleteValue(RunName, false); }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { if (PanelRunning) ClosePanel(); anim.Dispose(); clock.Dispose(); strip.Dispose(); icon.Visible = false; icon.Dispose(); }
            base.Dispose(disposing);
        }
    }
}

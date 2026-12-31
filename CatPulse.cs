// CatPulse - a running cat in the tray whose speed follows CPU load.
// This file holds the panel, which runs only while it is open. See Resident.cs for the rest.
// Builds with the C# 5 compiler that ships with Windows (see build.ps1).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Management;
using System.Net.NetworkInformation;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Xml;
using Microsoft.Win32;
using GDI = System.Drawing;
using WF = System.Windows.Forms;

[assembly: AssemblyTitle("CatPulse")]
[assembly: AssemblyProduct("CatPulse")]
[assembly: AssemblyVersion("1.0.0.0")]

namespace CatPulse
{
    // ------------------------------------------------------------ sensors
    class AppLoad { public string Name; public double Cpu; }

    class Sensors
    {
        public const int Samples = 48;
        public readonly double[] History = new double[Samples];   // oldest first, 0..1
        public DateTime LastSample = DateTime.UtcNow;
        public double Cpu, Memory, MemUsedGb, MemTotalGb, Down, Up;
        public double DiskUsed, DiskFreeGb;
        public bool HasBattery, OnPower;
        public double Battery;
        public int BatterySeconds = -1;   // until empty; -1 while charging or not yet known
        public volatile bool PanelOpen;

        // written by the background thread; references and flags are swapped whole
        volatile object tempC;            // boxed double or null
        volatile object batteryLife;      // boxed double or null
        volatile string ssd;              // "ok", "bad" or null when unreadable
        volatile bool restartPending;
        volatile AppLoad[] apps = new AppLoad[0];
        public double? Temp { get { return (double?)tempC; } set { tempC = value; } }
        public double? BatteryLife { get { return (double?)batteryLife; } set { batteryLife = value; } }
        public string Ssd { get { return ssd; } set { ssd = value; } }
        public bool RestartPending { get { return restartPending; } set { restartPending = value; } }
        public AppLoad[] Apps { get { return apps; } set { apps = value; } }

        [StructLayout(LayoutKind.Sequential)]
        class MemStatus
        {
            public uint Length = 64; public uint Load;
            public ulong Total, Avail, TotalPage, AvailPage, TotalVirt, AvailVirt, Ext;
        }
        [DllImport("kernel32.dll")] static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
        [DllImport("kernel32.dll")] static extern bool GlobalMemoryStatusEx([In, Out] MemStatus m);

        long lastIdle, lastBusy, lastRx = -1, lastTx;
        DateTime lastNet;

        public void Start()
        {
            Sample();
            var t = new Thread(SlowLoop) { IsBackground = true, Priority = ThreadPriority.BelowNormal };
            t.Start();
        }

        // called once a second on the UI thread; everything here is cheap
        public void Sample()
        {
            long idle, kernel, user;
            if (GetSystemTimes(out idle, out kernel, out user))
            {
                long total = kernel + user;                     // kernel time includes idle
                if (lastBusy != 0 && total > lastBusy)
                    Cpu = Math.Max(0, Math.Min(1, 1 - (double)(idle - lastIdle) / (total - lastBusy)));
                lastIdle = idle; lastBusy = total;
            }
            Array.Copy(History, 1, History, 0, Samples - 1);
            History[Samples - 1] = Cpu;
            LastSample = DateTime.UtcNow;

            var m = new MemStatus();
            if (GlobalMemoryStatusEx(m))
            {
                MemTotalGb = m.Total / 1073741824.0;
                MemUsedGb = (m.Total - m.Avail) / 1073741824.0;
                Memory = MemUsedGb / MemTotalGb;
            }
            var p = WF.SystemInformation.PowerStatus;
            HasBattery = (p.BatteryChargeStatus & WF.BatteryChargeStatus.NoSystemBattery) == 0 && p.BatteryLifePercent <= 1;
            Battery = p.BatteryLifePercent;
            OnPower = p.PowerLineStatus == WF.PowerLineStatus.Online;
            BatterySeconds = OnPower ? -1 : p.BatteryLifeRemaining;

            if (PanelOpen) SampleNetwork(); else lastRx = -1;
        }

        void SampleNetwork()
        {
            try
            {
                long rx = 0, tx = 0;
                foreach (var n in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (n.OperationalStatus != OperationalStatus.Up || n.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    if (n.GetIPProperties().GatewayAddresses.Count == 0) continue;
                    var s = n.GetIPStatistics();
                    rx += s.BytesReceived; tx += s.BytesSent;
                }
                var now = DateTime.UtcNow;
                double sec = (now - lastNet).TotalSeconds;
                if (lastRx >= 0 && sec > 0.2)
                {
                    Down = Math.Max(0, (rx - lastRx) / sec);
                    Up = Math.Max(0, (tx - lastTx) / sec);
                }
                lastRx = rx; lastTx = tx; lastNet = now;
            }
            catch (NetworkInformationException) { }
        }

        void SlowLoop()
        {
            ReadDrive(); ReadSsd(); ReadRestart(); Temp = Thermal.Read(); ReadBatteryLife();
            var cpuBefore = new Dictionary<int, TimeSpan>();
            var at = DateTime.UtcNow;
            for (int tick = 1; ; tick++)
            {
                Thread.Sleep(2000);
                if (PanelOpen || tick % 5 == 0) Temp = Thermal.Read();
                if (PanelOpen) ReadApps(ref cpuBefore, ref at); else cpuBefore.Clear();
                if (tick % 15 == 0) { ReadDrive(); ReadRestart(); }
                if (tick % 300 == 0) ReadSsd();
            }
        }

        void ReadDrive()
        {
            try
            {
                var d = new DriveInfo(Path.GetPathRoot(Environment.SystemDirectory));
                DiskFreeGb = d.AvailableFreeSpace / 1073741824.0;
                DiskUsed = 1 - (double)d.AvailableFreeSpace / d.TotalSize;
            }
            catch (IOException) { }
        }

        void ReadSsd()
        {
            try
            {
                bool any = false, bad = false;
                using (var q = new ManagementObjectSearcher(@"root\Microsoft\Windows\Storage", "SELECT HealthStatus FROM MSFT_PhysicalDisk"))
                    foreach (ManagementObject o in q.Get()) { any = true; if (Convert.ToInt32(o["HealthStatus"]) != 0) bad = true; }
                Ssd = any ? (bad ? "bad" : "ok") : null;
            }
            catch (Exception) { Ssd = null; }
        }

        void ReadRestart()
        {
            using (var a = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired"))
            using (var b = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending"))
                RestartPending = a != null || b != null;
        }

        void ReadBatteryLife()
        {
            if (!HasBattery) return;
            string file = Path.Combine(Path.GetTempPath(), "catpulse-battery-" + Process.GetCurrentProcess().Id + ".xml");
            try
            {
                var si = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "powercfg.exe"), "/batteryreport /xml /output \"" + file + "\"") { CreateNoWindow = true, UseShellExecute = false };
                using (var p = Process.Start(si)) if (!p.WaitForExit(20000)) return;
                var x = new XmlDocument { XmlResolver = null }; x.Load(file);
                double design = 0, full = 0;
                foreach (XmlNode n in x.GetElementsByTagName("Battery"))
                    foreach (XmlNode c in n.ChildNodes)
                    {
                        double v;
                        if (!double.TryParse(c.InnerText, NumberStyles.Any, CultureInfo.InvariantCulture, out v)) continue;
                        if (c.LocalName == "DesignCapacity") design += v;
                        if (c.LocalName == "FullChargeCapacity") full += v;
                    }
                if (design > 0 && full > 0) BatteryLife = Math.Min(1, full / design);
            }
            catch (Exception) { }                   // shown as unreadable in the panel
            finally { try { File.Delete(file); } catch (IOException) { } }
        }

        readonly Dictionary<string, string> names = new Dictionary<string, string>();

        void ReadApps(ref Dictionary<int, TimeSpan> before, ref DateTime at)
        {
            var now = DateTime.UtcNow;
            double sec = (now - at).TotalSeconds * Environment.ProcessorCount;
            var next = new Dictionary<int, TimeSpan>();
            var sums = new Dictionary<string, double>();
            foreach (var p in Process.GetProcesses())
            {
                using (p)
                {
                    try
                    {
                        if (p.Id == 0) continue;
                        var t = p.TotalProcessorTime;
                        next[p.Id] = t;
                        TimeSpan old;
                        if (!before.TryGetValue(p.Id, out old) || t < old) continue;
                        double v; sums.TryGetValue(p.ProcessName, out v);
                        sums[p.ProcessName] = v + (t - old).TotalSeconds / sec;
                        if (!names.ContainsKey(p.ProcessName)) names[p.ProcessName] = Friendly(p);
                    }
                    catch (Exception) { }           // protected process or already gone
                }
            }
            bool first = before.Count == 0;
            before = next; at = now;
            if (!first) Apps = sums.OrderByDescending(k => k.Value).Take(3).Select(k => new AppLoad { Name = names[k.Key], Cpu = k.Value }).ToArray();
        }

        static string Friendly(Process p)
        {
            try
            {
                string d = p.MainModule.FileVersionInfo.FileDescription;
                if (!string.IsNullOrWhiteSpace(d)) return d.Trim();
            }
            catch (Exception) { }
            return p.ProcessName;
        }

        // 0 fine, 1 attention, 2 problem. The sentence always names the cause.
        public int Verdict(out string text)
        {
            double recent = History.Skip(Samples - 10).Average();
            if (Ssd == "bad") { text = "SSD 점검이 필요해요"; return 2; }
            if (Temp.HasValue && Temp.Value >= 90) { text = "많이 뜨거워요"; return 2; }
            if (HasBattery && !OnPower && Battery < 0.15) { text = "배터리가 얼마 없어요"; return 2; }
            if (Memory >= 0.88) { text = "메모리가 거의 찼어요"; return 1; }
            if (DiskUsed >= 0.92) { text = "C 드라이브가 거의 찼어요"; return 1; }
            if (recent >= 0.85) { text = "CPU가 전력 질주 중이에요"; return 1; }
            if (RestartPending) { text = "업데이트 재시작이 필요해요"; return 1; }
            text = recent >= 0.35 ? "신나게 달리고 있어요" : "컴퓨터가 편안해요";
            return 0;
        }
    }

    // -------------------------------------------------------------- panel
    class PanelView : FrameworkElement
    {
        public const double W = 400, H = 684, SceneH = 290;
        internal static readonly Color Earth = C(0x15, 0x0C, 0x38), Ink = C(0x0E, 0x07, 0x29), Cream = C(0xFF, 0xF3, 0xDC),
            Mint = C(0x63, 0xF0, 0xC4), Apricot = C(0xFF, 0xB3, 0x5C), Coral = C(0xFF, 0x5F, 0x6D), Lilac = C(0xB9, 0xAA, 0xE8);
        internal static readonly Typeface Num = new Typeface(new FontFamily("Bahnschrift"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.SemiCondensed);
        internal static readonly Typeface Body = new Typeface(new FontFamily("Malgun Gothic"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        static readonly Typeface Bold = new Typeface(new FontFamily("Malgun Gothic"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);

        readonly Sensors s;
        readonly double[] stars;
        double phase, run, heat, shownMem, shownTemp, shownBat, shownDisk;
        DateTime last = DateTime.UtcNow;
        public bool Settled;       // skip easing (used for still captures)

        public PanelView(Sensors sensors)
        {
            s = sensors; Width = W; Height = H;
            var r = new Random(7);
            stars = Enumerable.Range(0, 120).Select(i => r.NextDouble()).ToArray();
        }

        static Color C(byte r, byte g, byte b) { return Color.FromRgb(r, g, b); }
        internal static Color Mix(Color a, Color b, double t)
        {
            t = Math.Max(0, Math.Min(1, t));
            return Color.FromRgb((byte)(a.R + (b.R - a.R) * t), (byte)(a.G + (b.G - a.G) * t), (byte)(a.B + (b.B - a.B) * t));
        }
        internal static Color Fade(Color c, double a) { return Color.FromArgb((byte)(255 * Math.Max(0, Math.Min(1, a))), c.R, c.G, c.B); }
        internal static Color Level(double v) { return v < 0.6 ? Mix(Mint, Apricot, v / 0.6 * 0.35) : Mix(Apricot, Coral, (v - 0.6) / 0.3); }
        internal static SolidColorBrush B(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }

        FormattedText T(string t, Typeface f, double size, Color c)
        {
            return Text(t, f, size, c, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        }

        internal static FormattedText Text(string t, Typeface f, double size, Color c, double dpi)
        {
            return new FormattedText(t, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, f, size, B(c), dpi);
        }

        public void ResetClock() { last = DateTime.UtcNow; }

        protected override void OnRender(DrawingContext dc)
        {
            var now = DateTime.UtcNow;
            double dt = Math.Min(0.1, (now - last).TotalSeconds); last = now;
            double ease = Settled ? 1 : 1 - Math.Exp(-dt * 3.5);
            heat += (s.Cpu - heat) * ease;
            shownMem += (s.Memory - shownMem) * ease;
            shownTemp += ((s.Temp ?? 0) - shownTemp) * ease;
            shownBat += (s.Battery - shownBat) * ease;
            shownDisk += (s.DiskUsed - shownDisk) * ease;
            if (SystemParameters.ClientAreaAnimation)
            {
                phase = (phase + dt * (0.9 + 2.6 * heat)) % 1;
                run += dt * (40 + 330 * heat);
            }
            dc.PushClip(new RectangleGeometry(new Rect(0, 0, W, H)));
            Scene(dc, now);
            Ground(dc);
            dc.Pop();
        }

        double Terrain(double sampleIndex)
        {
            int i = (int)Math.Floor(sampleIndex);
            double f = sampleIndex - i; f = f * f * (3 - 2 * f);
            double a = At(i), b = At(i + 1);
            return SceneH - 16 - 104 * (a + (b - a) * f);
        }

        double At(int i)
        {
            Func<int, double> h = k => s.History[Math.Max(0, Math.Min(Sensors.Samples - 1, k))];
            return h(i - 1) * 0.25 + h(i) * 0.5 + h(i + 1) * 0.25;
        }

        void Scene(DrawingContext dc, DateTime now)
        {
            double hot = Math.Max(0, Math.Min(1, (heat - 0.1) / 0.7));
            var sky = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
            sky.GradientStops.Add(new GradientStop(Mix(C(0x15, 0x12, 0x4C), C(0x3C, 0x0B, 0x4F), hot), 0));
            sky.GradientStops.Add(new GradientStop(Mix(C(0x2F, 0x4B, 0xB4), C(0xD8, 0x2F, 0x6B), hot), 0.55));
            sky.GradientStops.Add(new GradientStop(Mix(C(0x63, 0xD5, 0xCF), C(0xFF, 0xB4, 0x55), hot), 0.95));
            dc.DrawRectangle(sky, null, new Rect(0, 0, W, SceneH));

            double tw = now.TimeOfDay.TotalSeconds;
            for (int i = 0; i < 40; i++)
            {
                double o = (0.35 + 0.45 * Math.Abs(Math.Sin(tw * 0.6 + i))) * (1 - hot);
                dc.DrawEllipse(B(Fade(Cream, o)), null, new Point(stars[i * 3] * W, stars[i * 3 + 1] * 150), 0.6 + stars[i * 3 + 2], 0.6 + stars[i * 3 + 2]);
            }

            // moon when calm, low sun when busy
            var disc = new Point(300, 92 + 46 * hot);
            double r = 30 + 30 * hot;
            var glow = new RadialGradientBrush(Fade(Mix(Cream, Apricot, hot), 0.55), Fade(Mix(Cream, Coral, hot), 0));
            dc.DrawEllipse(glow, null, disc, r * 2.4, r * 2.4);
            dc.DrawEllipse(B(Mix(Cream, C(0xFF, 0xD9, 0x7A), hot)), null, disc, r, r);

            Hills(dc, 206, 26, 170, run * 0.12, Fade(Mix(C(0x2C, 0x3F, 0x9C), C(0x9C, 0x1F, 0x5E), hot), 0.75));
            Hills(dc, 236, 20, 110, run * 0.3, Mix(C(0x23, 0x24, 0x73), C(0x62, 0x14, 0x52), hot));

            // the ground the cat runs on is the CPU history itself
            double step = W / (Sensors.Samples - 4.0);
            double frac = Settled ? 0 : Math.Min(1, (now - s.LastSample).TotalSeconds);
            Func<double, double> yAt = x => Terrain(x / step + 1 + frac);
            var top = new Point[201];
            for (int i = 0; i <= 200; i++) top[i] = new Point(i * W / 200, yAt(i * W / 200));

            const double catX = 290, k = 1.05;
            double y0 = yAt(catX - 24), y1 = yAt(catX + 24);
            double angle = Math.Max(-24, Math.Min(24, Math.Atan2(y1 - y0, 48) * 180 / Math.PI));
            // rest on the highest ground underfoot so the cat never sinks into a dip
            double slope = Math.Tan(angle * Math.PI / 180), footY = double.MaxValue;
            for (int dx = -28; dx <= 28; dx += 4) footY = Math.Min(footY, yAt(catX + dx) - slope * dx);
            dc.PushTransform(new TranslateTransform(catX, footY + 1));
            dc.PushTransform(new RotateTransform(angle));
            dc.PushTransform(new ScaleTransform(k, k));
            dc.PushTransform(new TranslateTransform(-58, -Cat.GroundY));
            Cat.Draw(dc, phase);
            dc.Pop(); dc.Pop(); dc.Pop(); dc.Pop();

            var fill = new StreamGeometry();
            using (var c = fill.Open())
            {
                c.BeginFigure(new Point(0, SceneH + 1), true, true);
                c.PolyLineTo(top, false, false);
                c.LineTo(new Point(W, SceneH + 1), false, false);
            }
            var line = new StreamGeometry();
            using (var c = line.Open()) { c.BeginFigure(top[0], false, false); c.PolyLineTo(top.Skip(1).ToArray(), true, true); }
            dc.DrawGeometry(B(Earth), null, fill);
            var lc = Level(heat);
            dc.DrawGeometry(null, new Pen(B(Fade(lc, 0.16)), 12) { LineJoin = PenLineJoin.Round }, line);
            dc.DrawGeometry(null, new Pen(B(Fade(lc, 0.35)), 6) { LineJoin = PenLineJoin.Round }, line);
            dc.DrawGeometry(null, new Pen(B(lc), 2.4) { LineJoin = PenLineJoin.Round }, line);

            // streaks in the soil carry the running speed
            dc.PushClip(fill);
            for (int i = 0; i < 16; i++)
            {
                double x = W + 40 - (run * (0.8 + stars[i] * 0.5) + stars[i + 40] * 480) % 480;
                double y = yAt(Math.Max(0, Math.Min(W, x))) + 9 + stars[i + 60] * 26;
                dc.DrawLine(new Pen(B(Fade(lc, 0.35)), 1.6) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round }, new Point(x, y), new Point(x + 5 + 26 * heat, y));
            }
            dc.Pop();

            string text; int v = s.Verdict(out text);
            var big = T(((int)Math.Round(heat * 100)).ToString(), Num, 76, Cream);
            dc.DrawText(T(text, Bold, 17, v == 0 ? Cream : v == 1 ? C(0xFF, 0xD0, 0x8A) : C(0xFF, 0xB0, 0xB0)), new Point(24, 20));
            dc.DrawText(big, new Point(22, 42));
            dc.DrawText(T("%", Num, 30, Cream), new Point(26 + big.Width, 78));
            dc.DrawText(T("CPU 사용률", Body, 13, Fade(Cream, 0.85)), new Point(25, 126));
        }

        static void Hills(DrawingContext dc, double y, double amp, double len, double shift, Color c)
        {
            var g = new StreamGeometry();
            using (var o = g.Open())
            {
                o.BeginFigure(new Point(0, SceneH), true, true);
                for (double x = 0; x <= W; x += 8)
                {
                    double q = (x + shift) / len;
                    o.LineTo(new Point(x, y - amp * (0.6 * Math.Sin(q * 2.1) + 0.4 * Math.Sin(q * 4.7 + 1))), false, false);
                }
                o.LineTo(new Point(W, SceneH), false, false);
            }
            dc.DrawGeometry(B(c), null, g);
        }

        void Ground(DrawingContext dc)
        {
            dc.DrawRectangle(new LinearGradientBrush(Earth, Ink, 90), null, new Rect(0, SceneH, W, H - SceneH));

            double cx = 58, gap = (W - 116) / 3, cy = SceneH + 50;
            Ring(dc, cx, cy, shownMem, Level(shownMem), Pct(shownMem), "%", "메모리", string.Format("{0:0.0} / {1:0}GB", s.MemUsedGb, s.MemTotalGb));
            if (s.Temp.HasValue) Ring(dc, cx + gap, cy, (shownTemp - 20) / 80, Level((shownTemp - 30) / 65), Math.Round(shownTemp).ToString(), "°", "온도", shownTemp < 70 ? "시원해요" : shownTemp < 85 ? "따뜻해요" : "뜨거워요");
            else Ring(dc, cx + gap, cy, 0, Lilac, "–", "", "온도", "센서 없음");
            if (s.HasBattery) Ring(dc, cx + gap * 2, cy, shownBat, shownBat < 0.2 ? Coral : shownBat < 0.4 ? Apricot : Mint, Pct(shownBat), "%", "배터리", s.OnPower ? "전원 연결됨" : Meter.TimeLeft(s.BatterySeconds));
            else Ring(dc, cx + gap * 2, cy, 0, Lilac, "–", "", "배터리", "없음");
            Ring(dc, cx + gap * 3, cy, shownDisk, Level(shownDisk * 0.9), Pct(shownDisk), "%", "C 드라이브", string.Format("{0:0}GB 남음", s.DiskFreeGb));

            double y = SceneH + 146;
            dc.DrawText(T("지금 바쁜 앱", Bold, 13, Cream), new Point(24, y));
            var apps = s.Apps;
            if (apps.Length == 0) dc.DrawText(T("앱 사용량을 재는 중이에요", Body, 12.5, Lilac), new Point(24, y + 25));
            for (int i = 0; i < apps.Length; i++)
            {
                double ry = y + 25 + i * 22;
                var name = T(apps[i].Name, Body, 12.5, Cream); name.MaxTextWidth = 190; name.MaxLineCount = 1; name.Trimming = TextTrimming.CharacterEllipsis;
                dc.DrawText(name, new Point(24, ry));
                double bw = 100 * Math.Max(0.02, Math.Min(1, apps[i].Cpu));
                dc.DrawRoundedRectangle(B(Fade(Lilac, 0.18)), null, new Rect(226, ry + 6, 100, 6), 3, 3);
                dc.DrawRoundedRectangle(B(Level(apps[i].Cpu)), null, new Rect(226, ry + 6, Math.Max(6, bw), 6), 3, 3);
                var v = T(string.Format("{0:0.0}%", apps[i].Cpu * 100), Num, 13, Cream);
                dc.DrawText(v, new Point(W - 24 - v.Width, ry + 1));
            }

            y = SceneH + 250;
            dc.DrawText(T("건강 점검", Bold, 13, Cream), new Point(24, y));
            Check(dc, 24, y + 25, s.Ssd == null ? -1 : s.Ssd == "ok" ? 0 : 2, s.Ssd == null ? "SSD 상태 알 수 없음" : s.Ssd == "ok" ? "SSD 정상" : "SSD 점검 필요");
            var life = s.BatteryLife;
            Check(dc, 24, y + 47, !life.HasValue ? -1 : life.Value >= 0.7 ? 0 : life.Value >= 0.5 ? 1 : 2, !life.HasValue ? "배터리 수명 알 수 없음" : "배터리 수명 " + Pct(life.Value) + "%");
            Check(dc, 24, y + 69, s.RestartPending ? 1 : 0, s.RestartPending ? "업데이트 재시작 필요" : "재시작 필요 없음");

            var credit = T("Powered by LTEZ.", Num, 12.5, Fade(Lilac, 0.85));
            dc.DrawText(credit, new Point(24, H - 33 - credit.Height / 2));

            dc.DrawText(T("인터넷", Bold, 13, Cream), new Point(226, y));
            Net(dc, 226, y + 25, true, s.Down);
            Net(dc, 226, y + 47, false, s.Up);
        }

        static string Pct(double v) { return ((int)Math.Round(Math.Max(0, Math.Min(1, v)) * 100)).ToString(); }

        void Ring(DrawingContext dc, double cx, double cy, double v, Color c, string num, string unit, string label, string detail)
        {
            const double r = 32;
            v = Math.Max(0, Math.Min(1, v));
            dc.DrawEllipse(null, new Pen(B(Fade(Lilac, 0.18)), 7), new Point(cx, cy), r, r);
            if (v > 0.004)
            {
                double a = Math.Min(0.9999, v) * 2 * Math.PI;
                var g = new StreamGeometry();
                using (var o = g.Open())
                {
                    o.BeginFigure(new Point(cx, cy - r), false, false);
                    o.ArcTo(new Point(cx + r * Math.Sin(a), cy - r * Math.Cos(a)), new Size(r, r), 0, a > Math.PI, SweepDirection.Clockwise, true, false);
                }
                dc.DrawGeometry(null, new Pen(B(Fade(c, 0.22)), 14) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round }, g);
                dc.DrawGeometry(null, new Pen(B(c), 7) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round }, g);
            }
            var n = T(num, Num, 23, Cream); var u = T(unit, Num, 12, Fade(Cream, 0.8));
            double x = cx - (n.Width + u.Width) / 2;
            dc.DrawText(n, new Point(x, cy - n.Height / 2));
            dc.DrawText(u, new Point(x + n.Width + 1, cy - n.Height / 2 + 3));
            var l = T(label, Bold, 12.5, Cream); dc.DrawText(l, new Point(cx - l.Width / 2, cy + 44));
            var d = T(detail, Body, 11.5, Lilac); dc.DrawText(d, new Point(cx - d.Width / 2, cy + 62));
        }

        void Check(DrawingContext dc, double x, double y, int state, string text)
        {
            var c = state < 0 ? Lilac : state == 0 ? Mint : state == 1 ? Apricot : Coral;
            var p = new Pen(B(c), 2.2) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            if (state == 0) { dc.DrawLine(p, new Point(x + 1, y + 9), new Point(x + 5, y + 13)); dc.DrawLine(p, new Point(x + 5, y + 13), new Point(x + 12, y + 5)); }
            else if (state < 0) dc.DrawLine(p, new Point(x + 2, y + 9), new Point(x + 11, y + 9));
            else { dc.DrawLine(p, new Point(x + 6, y + 3), new Point(x + 6, y + 10)); dc.DrawEllipse(B(c), null, new Point(x + 6, y + 14.5), 1.4, 1.4); }
            dc.DrawText(T(text, Body, 12.5, Cream), new Point(x + 21, y));
        }

        void Net(DrawingContext dc, double x, double y, bool down, double bytes)
        {
            var p = new Pen(B(down ? Mint : Apricot), 2.2) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            double tip = down ? y + 14 : y + 4, back = down ? y + 9 : y + 9;
            dc.DrawLine(p, new Point(x + 6, y + 4), new Point(x + 6, y + 14));
            dc.DrawLine(p, new Point(x + 1.5, back), new Point(x + 6, tip));
            dc.DrawLine(p, new Point(x + 10.5, back), new Point(x + 6, tip));
            dc.DrawText(T(down ? "받기" : "보내기", Body, 12.5, Cream), new Point(x + 20, y));
            string t = bytes >= 1048576 ? string.Format("{0:0.0} MB/s", bytes / 1048576) : string.Format("{0:0} KB/s", bytes / 1024);
            var v = T(t, Num, 13, Cream); dc.DrawText(v, new Point(W - 24 - v.Width, y + 1));
        }
    }

    class PanelWindow : Window
    {
        readonly Sensors s;
        readonly PanelView view;
        readonly DispatcherTimer frames;
        bool done;

        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int v, int size);

        public PanelWindow(Sensors sensors)
        {
            s = sensors; view = new PanelView(s);
            Title = "CatPulse"; WindowStyle = WindowStyle.None; ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false; Topmost = true; Width = PanelView.W; Height = PanelView.H;
            Background = new SolidColorBrush(Color.FromRgb(0x0E, 0x07, 0x29));
            Content = Build(view);
            frames = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(33) };
            frames.Tick += delegate
            {
                view.InvalidateVisual();
                // Windows may refuse focus to a new window; a click elsewhere must still close it
                if (!IsActive && !IsMouseOver && Native.GetAsyncKeyState(1) < 0) Finish();
            };
            SourceInitialized += delegate { int round = 2; DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, 33, ref round, 4); };
            Deactivated += delegate { Finish(); };
            PreviewKeyDown += delegate(object o, KeyEventArgs e) { if (e.Key == Key.Escape) Finish(); };
        }

        public static Grid Build(PanelView view)
        {
            var g = new Grid { Width = PanelView.W, Height = PanelView.H };
            g.Children.Add(view);
            var b = (Button)XamlReader.Parse(@"<Button xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'
 Content='작업 관리자 열기' HorizontalAlignment='Right' VerticalAlignment='Bottom' Margin='0,0,24,18' Width='150' Height='30' Cursor='Hand'
 FontFamily='Malgun Gothic' FontSize='12.5' Foreground='#FFF3DC' Background='#2B1D66' FocusVisualStyle='{x:Null}'>
 <Button.Template><ControlTemplate TargetType='Button'>
  <Border x:Name='b' Background='{TemplateBinding Background}' BorderBrush='Transparent' BorderThickness='2' CornerRadius='15'>
   <ContentPresenter HorizontalAlignment='Center' VerticalAlignment='Center'/></Border>
  <ControlTemplate.Triggers>
   <Trigger Property='IsMouseOver' Value='True'><Setter TargetName='b' Property='Background' Value='#45309A'/></Trigger>
   <Trigger Property='IsKeyboardFocused' Value='True'><Setter TargetName='b' Property='BorderBrush' Value='#63F0C4'/></Trigger>
  </ControlTemplate.Triggers></ControlTemplate></Button.Template></Button>");
            b.Click += delegate { Program.OpenTaskManager(); };
            g.Children.Add(b);
            AutomationProperties.SetName(view, "컴퓨터 상태");
            return g;
        }

        public void ShowPanel()
        {
            var a = SystemParameters.WorkArea;
            Left = a.Right - Width - 12; Top = Math.Max(a.Top, a.Bottom - Height - 12);
            s.PanelOpen = true; view.ResetClock(); frames.Start();
            Show(); Activate();
        }

        // closing the panel ends its process, which hands all of its memory back
        void Finish()
        {
            if (done) return;
            done = true; frames.Stop(); Close();
        }
    }

    static class Program
    {
        public static void OpenTaskManager()
        {
            try { Process.Start(new ProcessStartInfo("taskmgr.exe") { UseShellExecute = true }); }
            catch (System.ComponentModel.Win32Exception) { }     // the permission prompt was declined
        }

        [STAThread]
        static int Main(string[] args)
        {
            string mode = args.Length > 0 ? args[0] : "";
            if (mode == "--panel" && args.Length == 2) { Panel(args[1]); return 0; }
            if (mode == "--assets" && args.Length == 2) { Assets(args[1]); return 0; }
            if (mode == "--sheet" && args.Length == 2) { Sheet(args[1]); return 0; }
            if (mode == "--shot" && args.Length == 3) { Shot(args[1], double.Parse(args[2], CultureInfo.InvariantCulture)); return 0; }
            Stay(mode == "--show");
            return 0;
        }

        // Kept apart so that starting the resident part does not load WPF.
        [MethodImpl(MethodImplOptions.NoInlining)]
        static void Stay(bool show)
        {
            bool first;
            using (var m = new Mutex(true, "CatPulse.SingleInstance", out first))
            {
                if (!first) return;
                Native.SetProcessDPIAware();
                WF.Application.EnableVisualStyles();
                using (var r = new Resident(show)) WF.Application.Run(r);
                GC.KeepAlive(m);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void Panel(string history)
        {
            var s = new Sensors();
            var h = history.Split(',');
            for (int i = 0; i < Math.Min(h.Length, Sensors.Samples); i++) { int v; if (int.TryParse(h[i], out v)) s.History[i] = Math.Max(0, Math.Min(1, v / 1000.0)); }
            s.Cpu = s.History[Sensors.Samples - 1];
            s.PanelOpen = true; s.Start();
            var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
            var w = new PanelWindow(s); app.MainWindow = w;
            var clock = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            clock.Tick += delegate { s.Sample(); };
            clock.Start();
            w.ShowPanel(); app.Run();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void Assets(string dir)
        {
            WriteIcon(Path.Combine(dir, "CatPulse.ico"));
            double k = 0.46 * Strip.Oversample * 1.5;       // sharp up to 300 % scaling
            int w = (int)Math.Ceiling(Cat.Width * k), h = (int)Math.Ceiling(Cat.Height * k);
            var v = new DrawingVisual();
            using (var dc = v.RenderOpen())
                for (int i = 0; i < Strip.CatFrames; i++)
                {
                    dc.PushTransform(new TranslateTransform(i * w, 0)); dc.PushClip(new RectangleGeometry(new Rect(0, 0, w, h)));
                    dc.PushTransform(new ScaleTransform(w / Cat.Width, h / Cat.Height));
                    Cat.Draw(dc, (i + 0.5) / Strip.CatFrames);
                    dc.Pop(); dc.Pop(); dc.Pop();
                }
            var b = new RenderTargetBitmap(w * Strip.CatFrames, h, 96, 96, PixelFormats.Pbgra32); b.Render(v);
            Save(b, Path.Combine(dir, "cats.png"));
            using (var sheet = new GDI.Bitmap(64 * 8, 64))
            {
                using (var g = GDI.Graphics.FromImage(sheet))
                    for (int i = 0; i < 8; i++) using (var f = Cat.Bitmap(i / 8.0, 64, GDI.Color.White)) g.DrawImage(f, i * 64, 0, 64, 64);
                sheet.Save(Path.Combine(dir, "tray.png"), GDI.Imaging.ImageFormat.Png);
            }
        }
        // still image of the panel with made-up load, for checking the design
        static void Shot(string path, double load)
        {
            var s = new Sensors(); s.Sample();
            for (int i = 0; i < Sensors.Samples; i++)
                s.History[i] = Math.Max(0.01, Math.Min(1, load * (0.75 + 0.3 * Math.Sin(i * 0.55) + 0.15 * Math.Sin(i * 1.7))));
            s.Cpu = load; s.Temp = 45 + 45 * load; s.BatteryLife = 0.85; s.Ssd = "ok"; s.DiskUsed = 0.4; s.DiskFreeGb = 61;
            s.Down = 3400000 * load; s.Up = 210000 * load;
            s.Apps = new[] { new AppLoad { Name = "Google Chrome", Cpu = load * 0.5 }, new AppLoad { Name = "아주 긴 이름을 가진 응용 프로그램 테스트 항목", Cpu = load * 0.2 }, new AppLoad { Name = "Claude", Cpu = load * 0.1 } };
            var g = PanelWindow.Build(new PanelView(s) { Settled = true });
            g.Measure(new Size(PanelView.W, PanelView.H)); g.Arrange(new Rect(0, 0, PanelView.W, PanelView.H)); g.UpdateLayout();
            var bmp = new RenderTargetBitmap((int)PanelView.W * 2, (int)PanelView.H * 2, 192, 192, PixelFormats.Pbgra32); bmp.Render(g);
            Save(bmp, path);
        }

        // contact sheet of the run cycle, for checking the drawing
        static void Sheet(string path)
        {
            var v = new DrawingVisual();
            using (var dc = v.RenderOpen())
            {
                dc.DrawRectangle(new LinearGradientBrush(Color.FromRgb(0x4B, 0x6A, 0xD0), Color.FromRgb(0x7A, 0xD8, 0xD0), 90), null, new Rect(0, 0, 1560, 620));
                for (int i = 0; i < 8; i++)
                {
                    dc.PushTransform(new TranslateTransform(10 + i % 4 * 390, 20 + i / 4 * 250)); dc.PushTransform(new ScaleTransform(3.1, 3.1));
                    Cat.Draw(dc, i / 8.0); dc.Pop(); dc.Pop();
                    foreach (int n in new[] { 16, 32 })
                        using (var b = Cat.Bitmap(i / 8.0, n, GDI.Color.FromArgb(0x22, 0x18, 0x4A)))
                        {
                            var src = Imaging.CreateBitmapSourceFromHBitmap(b.GetHbitmap(GDI.Color.White), IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                            dc.DrawImage(src, new Rect(20 + i * 190 + (n == 16 ? 0 : 60), 530, n * 2, n * 2));
                        }
                }
            }
            var r = new RenderTargetBitmap(1560, 620, 96, 96, PixelFormats.Pbgra32); r.Render(v); Save(r, path);
        }

        static void Save(BitmapSource b, string path)
        {
            var e = new PngBitmapEncoder(); e.Frames.Add(BitmapFrame.Create(b));
            using (var f = File.Create(path)) e.Save(f);
        }

        // application icon: the cat on its dusk sky, stored as PNG frames
        static void WriteIcon(string path)
        {
            var sizes = new[] { 16, 32, 48, 256 };
            var data = new List<byte[]>();
            foreach (int n in sizes)
            {
                var v = new DrawingVisual();
                using (var dc = v.RenderOpen())
                {
                    dc.PushTransform(new ScaleTransform(n / 256.0, n / 256.0));
                    dc.DrawRoundedRectangle(new LinearGradientBrush(Color.FromRgb(0x4B, 0x1A, 0x7A), Color.FromRgb(0xFF, 0xA0, 0x5C), 90), null, new Rect(0, 0, 256, 256), 56, 56);
                    dc.PushTransform(new TranslateTransform(12, 62)); dc.PushTransform(new ScaleTransform(1.95, 1.95));
                    Cat.Draw(dc, 0);
                }
                var b = new RenderTargetBitmap(n, n, 96, 96, PixelFormats.Pbgra32); b.Render(v);
                var e = new PngBitmapEncoder(); e.Frames.Add(BitmapFrame.Create(b));
                using (var ms = new MemoryStream()) { e.Save(ms); data.Add(ms.ToArray()); }
            }
            using (var w = new BinaryWriter(File.Create(path)))
            {
                w.Write((short)0); w.Write((short)1); w.Write((short)sizes.Length);
                int at = 6 + 16 * sizes.Length;
                for (int i = 0; i < sizes.Length; i++)
                {
                    w.Write((byte)(sizes[i] % 256)); w.Write((byte)(sizes[i] % 256)); w.Write((short)0);
                    w.Write((short)1); w.Write((short)32); w.Write(data[i].Length); w.Write(at); at += data[i].Length;
                }
                foreach (var d in data) w.Write(d);
            }
        }
    }
}

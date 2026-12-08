// 入口：单实例探测 + 参数解析 + 离屏渲染。
// 离屏路径与真窗口共用 Compose + Paint + LayeredSurface —— 验收里量到的四边留白
// 与圆角就是窗口里那一份，不是另画一套。
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace DshWidget
{
    internal static class Program
    {
        private const string MutexName = "Local\\DshProgressWidgetW32";

        [STAThread]
        private static int Main(string[] args)
        {
            string logPath = Data.DefaultLogPath();
            string configPath = Data.DefaultConfigPath();
            string renderPath = null;
            int parentPid = 0;
            bool demo = false;
            bool empty = false;
            bool dump = false;
            bool collapsed = false;
            bool hover = false;
            float hoverFade = -1f;
            bool light = Theme.IsLight();
            bool themeCli = false;          // --theme 显式给了色：来源行要如实写 cli，而不是假装是 DSH
            float dpi = 96f;
            string preset = "medium";
            float fine = 1f;
            float frame = -1f;
            int rows = 3;
            float flowPhase = 0.45f;
            string probeShape = null;
            string probeChip = null;
            string probeCr = null;
            float probeR = 28f;
            float demoP = -1f;
            bool flat = false;
            bool abc = false;
            bool menuProbe = false;
            string animProbe = null;

            for (int i = 0; i < args.Length; i++)
            {
                string arg = args[i];
                string next = i + 1 < args.Length ? args[i + 1] : null;
                if (arg == "--data" && next != null) { logPath = next; i++; }
                else if (arg == "--config" && next != null) { configPath = next; i++; }
                else if (arg == "--parent-pid" && next != null) { int.TryParse(next, out parentPid); i++; }
                else if (arg == "--render-png" && next != null) { renderPath = next; i++; }
                else if (arg == "--demo") { demo = true; }
                else if (arg == "--empty") { empty = true; }
                else if (arg == "--dump") { dump = true; }
                else if (arg == "--collapsed") { collapsed = true; }
                else if (arg == "--hover") { hover = true; }
                else if (arg == "--hover-fade" && next != null) { hoverFade = float.Parse(next, CultureInfo.InvariantCulture); i++; }
                else if (arg == "--theme" && next != null) { light = next == "light"; themeCli = true; i++; }
                else if (arg == "--dsh-settings" && next != null) { Theme.DshSettingsPath = next; i++; }
                else if (arg == "--size" && next != null) { preset = next; i++; }
                else if (arg == "--rows" && next != null) { int.TryParse(next, out rows); i++; }
                else if (arg == "--dpi" && next != null)
                {
                    float parsed;
                    if (float.TryParse(next, NumberStyles.Float, CultureInfo.InvariantCulture, out parsed) && parsed >= 48f)
                        dpi = parsed;
                    i++;
                }
                else if (arg == "--scale" && next != null)
                {
                    float parsed;
                    if (float.TryParse(next, NumberStyles.Float, CultureInfo.InvariantCulture, out parsed) && parsed > 0.3f)
                        fine = UserScale.Clamp(parsed);
                    i++;
                }
                else if (arg == "--frame" && next != null)
                {
                    float parsed;
                    if (float.TryParse(next, NumberStyles.Float, CultureInfo.InvariantCulture, out parsed))
                        frame = parsed;
                    i++;
                }
                else if (arg == "--flat") { flat = true; }
                else if (arg == "--menu-probe") { menuProbe = true; }
                else if (arg == "--anim-probe" && next != null) { animProbe = next; i++; }
                else if (arg == "--probe-shape" && next != null) { probeShape = next; i++; }
                else if (arg == "--probe-chip" && next != null) { probeChip = next; i++; }
                else if (arg == "--probe-cr" && next != null) { probeCr = next; i++; }
                else if (arg == "--probe-r" && next != null)
                {
                    float parsed;
                    if (float.TryParse(next, NumberStyles.Float, CultureInfo.InvariantCulture, out parsed) && parsed > 1f)
                        probeR = parsed;
                    i++;
                }
                else if (arg == "--demo-p" && next != null)
                {
                    // 验收取证用：把 demo 里保留的每一行的进度统一改成这个值（默认 -1 表示不改）
                    float parsed;
                    if (float.TryParse(next, NumberStyles.Float, CultureInfo.InvariantCulture, out parsed))
                        demoP = parsed;
                    i++;
                }
                else if (arg == "--card" && next != null)
                {
                    // 9.16 三个半径候选：卡半径 / 内距（行半径由同心链推出，三档都 = 24）
                    string key = next.ToUpperInvariant();
                    if (key == "A") { Preview.Card = "A"; Preview.CardRadiusDip = 40f; Preview.PadDip = 16f; }
                    else if (key == "B") { Preview.Card = "B"; Preview.CardRadiusDip = 48f; Preview.PadDip = 24f; }
                    else if (key == "C") { Preview.Card = "C"; Preview.CardRadiusDip = 44f; Preview.PadDip = 20f; }
                    else { Preview.Card = "deploy"; Preview.CardRadiusDip = 0f; Preview.PadDip = 0f; }
                    i++;
                }
                else if (arg == "--hairline" && next != null)
                {
                    // old = 压在卡片最外沿（v34 部署行为）；inset = 内缩 1 设备像素（新默认）；off = 不画
                    if (next == "old") Preview.Hairline = 1;
                    else if (next == "off") Preview.Hairline = 2;
                    else if (next == "edge") Preview.Hairline = 3;
                    else Preview.Hairline = 0;
                    i++;
                }
                else if (arg == "--fillcap" && next != null)
                {
                    // 9.22 右端形态（只影响预览）：A 直角竖切 / B 圆角帽 r=行半径（9.24 部署默认）/
                    // C 小圆角 r=8 / BC 反例：8% 窄进度下把帽压到 cutW/2 硬塞（会露灰月牙）
                    string key = next.ToUpperInvariant();
                    Preview.FillCap = (key == "B" || key == "BC") ? 1 : (key == "C" ? 2 : 0);
                    Squircle.NarrowCapClamp = key == "BC";
                    i++;
                }
                else if (arg == "--theme-log" && next != null) { Widget.ThemeLogPath = next; i++; }
                else if (arg == "--theme-flip-test") { Widget.FlipTest = true; }
                else if (arg == "--theme-msg-test") { Widget.MsgTest = true; }
                else if (arg == "--theme-flip-sec" && next != null)
                {
                    float parsed;
                    if (float.TryParse(next, NumberStyles.Float, CultureInfo.InvariantCulture, out parsed) && parsed >= 0.5f)
                        Widget.FlipSec = parsed;
                    i++;
                }
                else if (arg == "--abc") { abc = true; }
                else if (arg == "--bare") { Preview.Bare = true; }
                else if (arg == "--flow-phase" && next != null)
                {
                    float parsed;
                    if (float.TryParse(next, NumberStyles.Float, CultureInfo.InvariantCulture, out parsed))
                        flowPhase = parsed;
                    i++;
                }
            }

            // 9.25：--dsh-settings 可能已经把来源换掉了，这里按最终路径重判一次
            //（文件没动就命中 mtime 缓存，不会多读一遍 YAML）。
            if (!themeCli) light = Theme.IsLight();
            string themeSrc = themeCli ? "cli(--theme)" : Theme.Source;

            if (frame < 0f) frame = collapsed ? 0f : 1f;
            if (frame > 1f) frame = 1f;
            if (rows < 0) rows = 0;

            try
            {
                if (menuProbe)
                {
                    foreach (string p in new string[] { "small", "medium", "large", "custom" })
                    {
                        Console.Out.WriteLine("尺寸菜单 · preset=" + p + " effective=" + p);
                        Console.Out.Write(Tray.Describe(p, p == "custom" ? 1.05f : 1f));
                        Console.Out.WriteLine();
                    }
                    return 0;
                }

                if (probeChip != null)
                {
                    // 默认并排两枚：同心链算出来的 2.5（9.16 规格）与 v3.4 的 6，同高同内距只差半径
                    float[] crs = { 2.5f, 6f };
                    string[] crNotes = { "r = 2.5 DIP · 同心链", "r = 6 DIP · v3.4" };
                    if (!string.IsNullOrEmpty(probeCr))
                    {
                        string[] parts = probeCr.Split(',');
                        var list = new List<float>();
                        for (int k = 0; k < parts.Length; k++)
                        {
                            float v;
                            if (float.TryParse(parts[k].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out v) && v >= 0f)
                                list.Add(v);
                        }
                        if (list.Count > 0)
                        {
                            crs = list.ToArray();
                            crNotes = new string[crs.Length];
                            for (int k = 0; k < crs.Length; k++)
                                crNotes[k] = "r = " + crs[k].ToString("0.##", CultureInfo.InvariantCulture) + " DIP";
                        }
                    }
                    return ProbeChipRadii(probeChip, 2f, crs, crNotes, 24f, light);
                }

                if (probeShape == "path")
                {
                    Console.Out.WriteLine("unit-error   " + Squircle.UnitError.ToString("0.0000000", CultureInfo.InvariantCulture));
                    Console.Out.WriteLine("r=32         " + Squircle.ErrorAt(32f).ToString("0.0000", CultureInfo.InvariantCulture) + " px");
                    Console.Out.WriteLine("r=48         " + Squircle.ErrorAt(48f).ToString("0.0000", CultureInfo.InvariantCulture) + " px");
                    Console.Out.WriteLine("r=63         " + Squircle.ErrorAt(63f).ToString("0.0000", CultureInfo.InvariantCulture) + " px");
                    return 0;
                }
                if (probeShape != null && renderPath != null)
                {
                    float ps = dpi / 96f;
                    if (probeShape == "arc" || probeShape == "sq")
                        return ProbeRoundRect(renderPath, probeShape, ps);
                    return Probe(renderPath, ps, probeR);
                }

                if (dump || renderPath != null)
                    return Offline(logPath, configPath, demo, empty, light, dpi, preset, fine,
                        frame, rows, demoP, hover, hoverFade, flowPhase, dump, renderPath, flat, abc,
                        themeSrc);

                W.SetDpiAware();

                // 单实例：以「会话里是否已有一个 DshProgressWidgetW32 窗口」为准。
                // 只靠命名互斥体不可靠——旧进程被强杀后互斥体会被判成 abandoned。
                // 已有实例时不再静默 return：× 现在只是收进托盘，窗口可能不可见，
                // 而本机托盘可能被 MyDockFinder 接管、图标点不到，所以「再启动一次」
                // 就是兜底恢复路径——把已有窗口唤出来，然后本进程退出。
                IntPtr existing = FindExistingWindow();
                if (existing != IntPtr.Zero)
                {
                    for (int i = 0; i < 6; i++)
                    {
                        WakeExisting(existing);
                        Thread.Sleep(120);
                        if (W.IsWindowVisible(existing)) break;
                        existing = FindExistingWindow();   // 万一第一个窗口正在销毁
                        if (existing == IntPtr.Zero) break;
                    }
                    return 0;
                }

                using (var mutex = new Mutex(false, MutexName))
                {
                    try { mutex.WaitOne(TimeSpan.FromSeconds(2)); }
                    catch (AbandonedMutexException) { }
                    try
                    {
                        using (var widget = new Widget(logPath, configPath, parentPid, preset,
                            UserScale.PresetFactor(preset) * fine, collapsed, animProbe))
                            widget.Run();
                    }
                    finally
                    {
                        try { mutex.ReleaseMutex(); }
                        catch (Exception) { }
                    }
                }
                return 0;
            }
            catch (Exception error)
            {
                try
                {
                    File.WriteAllText(Path.Combine(Path.GetTempPath(), "dsh-widget-error.txt"),
                        DateTime.Now.ToString("O") + "\n" + error, new UTF8Encoding(false));
                }
                catch (Exception) { }
                return 1;
            }
        }

        private static IntPtr FindExistingWindow()
        {
            IntPtr found = IntPtr.Zero;
            string mine = Widget.ClassName;
            W.EnumWindows(delegate(IntPtr hwnd, IntPtr param)
            {
                if (W.ClassNameOf(hwnd) != mine) return true;
                found = hwnd;
                return false;
            }, IntPtr.Zero);
            return found;
        }

        // Widget 侧同值（Widget.WmWake）：收到就执行「从托盘恢复」。
        private const int WmWake = 0x8000 + 3;

        /// <summary>
        /// 唤醒已在跑的实例：先发消息让它把自己的 hidden 状态清掉（否则内部还认为
        /// 用户要它隐藏，下一次全屏切换又会把它藏起来），再直接 ShowWindow + 置前。
        /// 两条路都走，是因为 ShowWindow 跨进程能立刻生效但要等对方的标志位同步，
        /// 而只发消息要等对方消息泵。二者幂等。
        /// </summary>
        private static void WakeExisting(IntPtr hwnd)
        {
            try { W.PostMessage(hwnd, WmWake, IntPtr.Zero, IntPtr.Zero); }
            catch (Exception) { }
            try { W.ShowWindow(hwnd, W.SW_SHOWNOACTIVATE); }
            catch (Exception) { }
            try
            {
                uint pid;
                uint other = W.GetWindowThreadProcessId(hwnd, out pid);
                uint me = W.GetCurrentThreadId();
                if (other != 0 && other != me)
                {
                    W.AttachThreadInput(other, me, true);
                    W.SetForegroundWindow(hwnd);
                    W.BringWindowToTop(hwnd);
                    W.AttachThreadInput(other, me, false);
                }
                else
                {
                    W.SetForegroundWindow(hwnd);
                    W.BringWindowToTop(hwnd);
                }
            }
            catch (Exception) { }
        }

        // 验收用的栅格化对照：用同一套 Graphics 设置画一个已知半径的正圆，
        // 供 tools/measure.py 求出 GDI+ 抗锯齿对凸曲线的固定偏置，再从圆角读数里扣掉。
        private static int Probe(string path, float scale, float dipRadius)
        {
            if (path == null) return 1;
            float r = dipRadius * scale;
            int size = (int)Math.Ceiling(2f * r) + 8;
            using (var bmp = new Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppPArgb))
            {
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                    g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.Half;
                    g.Clear(Color.Transparent);
                    float c = size / 2f;
                    using (var p = Squircle.Capsule(c - r, c - r, 2f * r, 2f * r))
                    using (var b = new SolidBrush(Color.White))
                        g.FillPath(b, p);
                }
                string dir = Path.GetDirectoryName(Path.GetFullPath(path));
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
                bmp.Save(path, ImageFormat.Png);
            }
            Console.Out.WriteLine("probe " + path + " r=" + r.ToString("0.###", CultureInfo.InvariantCulture)
                + " center=" + ((int)Math.Ceiling(2f * r) + 8) / 2f);
            return 0;
        }

        /// <summary>对照实验：同一位置同一尺寸的圆角矩形，一次用 Squircle、一次用 GDI+ AddArc。</summary>
        private static int ProbeRoundRect(string path, string mode, float scale)
        {
            int w = (int)Math.Round(440 * scale), h = (int)Math.Round(260 * scale);
            float x = 10 * scale, y = 10 * scale, cw = 420 * scale, ch = 240 * scale, r = 28 * scale;
            using (var bmp = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppPArgb))
            {
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                    g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.Half;
                    g.Clear(Color.Transparent);
                    using (var p = mode == "arc" ? ArcRect(x, y, cw, ch, r) : Squircle.Rect(x, y, cw, ch, r))
                    using (var b = new SolidBrush(Color.White))
                        g.FillPath(b, p);
                }
                string dir = Path.GetDirectoryName(Path.GetFullPath(path));
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
                bmp.Save(path, ImageFormat.Png);
            }
            Console.Out.WriteLine("probe " + mode + " " + path + " " + w + "x" + h);
            return 0;
        }

        private static System.Drawing.Drawing2D.GraphicsPath ArcRect(float x, float y, float w, float h, float r)
        {
            var p = new System.Drawing.Drawing2D.GraphicsPath();
            float d = r * 2;
            p.AddArc(x, y, d, d, 180, 90);
            p.AddArc(x + w - d, y, d, d, 270, 90);
            p.AddArc(x + w - d, y + h - d, d, d, 0, 90);
            p.AddArc(x, y + h - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        /// <summary>
        /// 验收探针：同一行、同一底色上并排几枚 chip，只有半径不同（9.16）。
        /// 路径、字体、内距、文字颜色全部走真窗口那一份（Squircle.Rect + FontSet + Paint.TextProbe），
        /// 所以图上的差别就是半径本身的差别；宽/高/内距由同一套实测墨迹推，与卡内 chip 完全一致。
        /// </summary>
        private static int ProbeChipRadii(string path, float scale, float[] radii, string[] notes,
            float rowRadius, bool light)
        {
            if (path == null) return 1;
            var pal = Palette.Of(light);
            using (var fonts = new FontSet(scale))
            {
                const float W = 460f, H = 118f;
                const string text = "卡住";
                float padx = Metrics.ChipPadX * scale;
                float pady = Metrics.ChipPadY * scale;
                float chipH = fonts.ChipInkH + 2f * pady;
                RectangleF ink = Ink.Bounds(fonts.Chip, text);
                float chipW = ink.Width + 2f * padx;
                float cy = 46f * scale;

                using (var bmp = new Bitmap((int)Math.Round(W * scale), (int)Math.Round(H * scale),
                    System.Drawing.Imaging.PixelFormat.Format32bppPArgb))
                {
                    using (Graphics g = Graphics.FromImage(bmp))
                    {
                        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                        g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.Half;
                        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                        g.Clear(pal.Card);

                        // 一条真行的底：行高 64 DIP、行半径走同心链（9.16 展开态 = 24）
                        using (var row = Squircle.Rect(12f * scale, 14f * scale, (W - 24f) * scale, 64f * scale,
                            rowRadius * scale))
                        using (var b = new SolidBrush(pal.RowBase))
                            g.FillPath(b, row);

                        float x = 34f * scale;
                        for (int i = 0; i < radii.Length; i++)
                        {
                            float r = radii[i] * scale;
                            float top = cy - chipH / 2f;
                            using (var cp = Squircle.Rect(x, top, chipW, chipH, r))
                            using (var fill = new SolidBrush(Colors.ChipStuckFill))
                                g.FillPath(fill, cp);
                            Paint.TextProbe(g, text, fonts.Chip, Colors.ChipStuckText, Ink.DyFor(fonts.Chip, text),
                                x + padx - ink.Left, cy, 1f);

                            using (var pen = new Pen(Color.FromArgb(36, 255, 255, 255), 1f))
                            {
                                float lx = (float)Math.Round(x + chipW / 2f) + 0.5f;
                                g.DrawLine(pen, lx, top + chipH + 2f * scale, lx, 88f * scale);
                            }
                            float labelW = Paint.Measure(g, notes[i], fonts.Sub);
                            Paint.TextProbe(g, notes[i], fonts.Sub, pal.Secondary, fonts.DySub,
                                x + chipW / 2f - labelW / 2f, 98f * scale, 1f);

                            Console.Out.WriteLine(string.Format(CultureInfo.InvariantCulture,
                                "chip{0} r={1:0.###} w={2:0.###} h={3:0.###} padx={4:0.###} pady={5:0.###} "
                                + "inkW={6:0.###} inkH={7:0.###} inkL={8:0.###} note={9}",
                                i, r, chipW, chipH, padx, pady, ink.Width, ink.Height, ink.Left, notes[i]));
                            x += chipW + 26f * scale;
                        }
                    }

                    string dir = Path.GetDirectoryName(Path.GetFullPath(path));
                    if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
                    bmp.Save(path, ImageFormat.Png);
                }
                Console.Out.WriteLine("probe chip " + path + " " + (int)Math.Round(W * scale) + "x"
                    + (int)Math.Round(H * scale) + " scale=" + scale.ToString("0.##", CultureInfo.InvariantCulture)
                    + " chipH=" + chipH.ToString("0.###", CultureInfo.InvariantCulture));
            }
            return 0;
        }

        private static int Offline(string logPath, string configPath, bool demo, bool empty,
            bool light, float dpi, string preset, float fine, float frame, int rows, float demoP,
            bool hover, float hoverFade, float flowPhase, bool dump, string renderPath, bool flat,
            bool abc, string themeSrc)
        {
            float factor = UserScale.PresetFactor(preset);
            float scale = dpi / 96f * factor * fine;

            Snapshot snapshot;
            string bucket;
            if (empty)
            {
                snapshot = new Snapshot();
                snapshot.SavedAtUtc = DateTime.UtcNow;
                snapshot.Color = "#90AFFF";
                snapshot.Opacity = 0.55;
                bucket = "fresh";
            }
            else if (demo)
            {
                snapshot = Demo(rows, demoP, abc);
                bucket = "fresh";
            }
            else
            {
                snapshot = Data.Read(logPath, configPath);
                bucket = Compose.Bucket(snapshot, logPath);
            }

            using (var fonts = new FontSet(scale))
            {
                Composition composition = Compose.Build(snapshot, bucket, light, fonts, scale,
                    frame, flowPhase, false);
                Layout layout = composition.Layout;
                ViewModel view = composition.View;
                if (hover)
                {
                    view.Hover = 1f;
                    view.HoverWhich = 0;
                }
                if (hoverFade >= 0f)
                {
                    view.Hover = Math.Max(0f, Math.Min(1f, hoverFade));
                    view.HoverWhich = 0;
                }

                if (dump)
                    Console.Out.Write(Dump(composition, dpi, preset, factor, fine, scale, frame, themeSrc));

                if (renderPath != null)
                {
                    using (var surface = new LayeredSurface())
                    {
                        surface.Prepare(layout.W, layout.H, scale, layout.CardRect(),
                            layout.CardRadius, Metrics.ShadowBlur * scale, Metrics.ShadowOffset * scale,
                            view.Palette.ShadowStrength);

                        Graphics g = surface.ContentGraphics;
                        g.ResetClip();
                        g.ResetTransform();
                        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                        g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.Half;
                        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                        g.Clear(view.Palette.Card);
                        Paint.Card(g, layout, view);
                        // 带子不再由 DrawRow 画（真窗口里静态层必须不带带），离屏图也补同一层
                        Paint.Flow(g, layout, view);
                        surface.Compose(!flat);

                        string dir = Path.GetDirectoryName(Path.GetFullPath(renderPath));
                        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
                        using (Bitmap bitmap = surface.Snapshot())
                            bitmap.Save(renderPath, ImageFormat.Png);
                    }
                    Console.Out.WriteLine("saved " + renderPath + " " + layout.W + "x" + layout.H);
                }
            }
            return 0;
        }

        private static string Dump(Composition composition, float dpi, string preset, float factor,
            float fine, float scale, float frame, string themeSrc)
        {
            Layout L = composition.Layout;
            ViewModel vm = composition.View;
            var sb = new StringBuilder();
            var cc = CultureInfo.InvariantCulture;

            sb.AppendFormat(cc, "dpi={0:0.##} preset={1} factor={2:0.###} fine={3:0.###} scale={4:0.######} t={5:0.###}\n",
                dpi, preset, factor, fine, scale, frame);
            sb.AppendFormat(cc, "variant card={0} cardR={1:0.###} pad={2:0.###} hairline={3} insetPx={4:0.###} "
                                + "cardR_dip={5:0.###} pad_dip={6:0.###}\n",
                Preview.Card, L.CardRadius, L.Pad, Preview.HairlineName,
                Preview.Hairline == 0 ? Metrics.HairlineInset
                    : (Preview.Hairline == 1 ? 0.5f : 0f),
                Preview.CardRadius, Preview.Pad);
            sb.AppendFormat(cc, "theme source={0} dsh={1} system={2}\n",
                themeSrc,
                themeSrc != null && themeSrc.StartsWith("cli", StringComparison.Ordinal)
                    ? "-" : (Theme.LastDshPref ?? "-"),
                Theme.SystemIsLight() ? "light" : "dark");
            sb.AppendFormat(cc, "light={0} capsule={1} rows={2} total={3} more={4}\n",
                vm.Palette.Card.R > 200 ? "true" : "false",
                L.Capsule, L.Count, composition.TotalSessions, composition.TotalSessions - L.Count);
            sb.AppendFormat(cc, "window w={0} h={1}\n", L.W, L.H);
            sb.AppendFormat(cc, "card x={0} y={1} w={2} h={3} radius={4:0.###} rowh={5:0.###} gap={6:0.###}\n",
                L.CardX, L.CardY, L.CardW, L.CardH, L.CardRadius, L.RowH, L.Gap);
            sb.AppendFormat(cc, "shadow margin={0}\n", L.Shadow);
            sb.AppendFormat(cc, "pad={0:0.###} rowx={1:0.###} roww={2:0.###} rowradius={3:0.###}\n",
                L.Pad, L.RowX, L.RowW, L.RowRadius);
            // chip 的三围（9.16）：高 = 实测墨高 + 2 × pady；半径 = 行半径 − (行高 − 高) / 2；
            // 宽 = 实测**墨宽**（不是 advance 宽）+ 2 × padx。inkH 由 FontSet 用同一个 Font 量出来，
            // 所以同一档尺寸下的三张图里这个数必须一致 —— 这是「不写死」的验收口径。
            float chipH = vm.Fonts.ChipInkH + 2f * Metrics.ChipPadY * scale;
            float chipR = Math.Max(0f, L.RowRadius - (L.RowH - chipH) / 2f);
            float chipCap = chipH / 2f;
            float chipReff = Math.Min(chipR, chipCap);
            sb.AppendFormat(cc,
                "chip inkH={0:0.###} h={1:0.###} padx={2:0.###} pady={3:0.###} radius={4:0.###} "
                + "rowR={5:0.###} rowH={6:0.###} cap={7:0.###} effectiveR={8:0.###} pill={9} curved={10}\n",
                vm.Fonts.ChipInkH, chipH, Metrics.ChipPadX * scale, Metrics.ChipPadY * scale, chipR,
                L.RowRadius, L.RowH, chipCap, chipReff,
                chipReff >= chipCap - 0.01f ? "true" : "false",
                chipReff > 0.05f ? "true" : "false");
            for (int i = 0; i < vm.Rows.Count; i++)
            {
                RowModel r = vm.Rows[i];
                RectangleF ink = string.IsNullOrEmpty(r.Chip) ? RectangleF.Empty : Ink.Bounds(vm.Fonts.Chip, r.Chip);
                RectangleF mink = string.IsNullOrEmpty(r.More) ? RectangleF.Empty : Ink.Bounds(vm.Fonts.Chip, r.More);
                float chipW = r.Chip == null || r.Chip.Length == 0 ? 0f : ink.Width + 2f * Metrics.ChipPadX * scale;
                float moreW = r.More == null || r.More.Length == 0 ? 0f : mink.Width + 2f * Metrics.ChipPadX * scale;
                sb.AppendFormat(cc,
                    "chip{0} w={1:0.###} h={2:0.###} r={3:0.###} padx={4:0.###} pady={5:0.###} "
                    + "inkW={6:0.###} inkH={7:0.###} inkL={8:0.###} text={9} moreW={10:0.###}\n",
                    i, chipW, chipH, chipReff, Metrics.ChipPadX * scale, Metrics.ChipPadY * scale,
                    ink.Width, ink.Height, ink.Left, r.Chip, moreW);
            }
            // 「左右留白比上下宽」的那 2px 在哪：advance 宽含侧承空白，墨迹并不贴着原点。
            using (var probe = new Bitmap(1, 1, PixelFormat.Format32bppPArgb))
            using (var pg = Graphics.FromImage(probe))
            {
                string sample = "卡住";
                float adv = Paint.Measure(pg, sample, vm.Fonts.Chip);
                RectangleF ink = Ink.Bounds(vm.Fonts.Chip, sample);
                sb.AppendFormat(cc, "chipAdvance sample={0} advance={1:0.###} inkW={2:0.###} inkL={3:0.###} "
                                    + "inkR={4:0.###} sideBearingL={5:0.###} sideBearingR={6:0.###}\n",
                    sample, adv, ink.Width, ink.Left, ink.Right, ink.Left, adv - ink.Right);
            }
            // 名义半径与「路径工厂真正用到的半径」是两回事：Squircle.Rect 会把 r 夹到 min(w,h)/2，
            // 小尺寸下卡片会先撞 h/2。验收要的是画出来的那个半径，所以分开报。
            float capCard = Math.Min(L.CardW / 2f, L.CardH / 2f);
            float effCard = Math.Min(L.CardRadius, capCard);
            float effRow = Math.Min(L.RowRadius, L.RowH / 2f);
            sb.AppendFormat(cc, "effective cardR={0:0.###} rowR={1:0.###} (cap card={2:0.###} row={3:0.###}) "
                                + "cardPill={4} rowPill={5}\n",
                effCard, effRow, capCard, L.RowH / 2f,
                effCard >= capCard - 0.01f ? "true" : "false",
                effRow >= L.RowH / 2f - 0.01f ? "true" : "false");

            // 9.22 填充块几何：填充宽、右边界绝对 x、右端帽半径、左端有效半径（= 行半径，
            // 因为左端两角直接取自行路径，不再有 min(rr, fillW/2) 这个夹值）。
            for (int i = 0; i < vm.Rows.Count; i++)
            {
                RowModel fr = vm.Rows[i];
                float fw = L.RowW * fr.P / 100f;
                float capR = Preview.CapRadius(fr.FillCap >= 0 ? fr.FillCap : Preview.FillCap, L.RowRadius);
                sb.AppendFormat(cc,
                    "fill{0} p={1:0.###} w={2:0.####} xRight={3:0.####} cap={4} capR={5:0.###} "
                    + "leftR={6:0.###} fade={7:0.###} rowR={8:0.###} rowH={9:0.###}\n",
                    i, fr.P, fw, L.RowX + fw, capR > 0.05f ? "round" : "square", capR,
                    L.RowRadius, Metrics.FillFadeWidth * L.S, L.RowRadius, L.RowH);
            }

            for (int i = 0; i < L.Top.Length; i++)
            {
                sb.AppendFormat(cc, "row{0} top={1:0.###} bottom={2:0.###} winTop={3:0.###} winBottom={4:0.###}\n",
                    i, L.Top[i], L.Top[i] + L.RowH,
                    L.Top[i] + L.CardY, L.Top[i] + L.RowH + L.CardY);
            }

            if (L.Top.Length > 0)
            {
                sb.AppendFormat(cc, "insetLeft={0:0.###} insetRight={1:0.###} insetTop={2:0.###} insetBottom={3:0.###}\n",
                    L.RowX, L.CardW - (L.RowX + L.RowW),
                    L.Top[0], L.CardH - (L.Top[L.Top.Length - 1] + L.RowH));
                sb.AppendFormat(cc, "corner cardCx={0:0.###} rowCx={1:0.###} cardCyTop={2:0.###} rowCyTop={3:0.###} "
                                    + "cardCyBottom={4:0.###} rowCyBottom={5:0.###} radiusDelta={6:0.###}"
                                    + " (nominal {7:0.###}/{8:0.###} delta={9:0.###})\n",
                    effCard, L.RowX + effRow,
                    effCard, L.Top[0] + effRow,
                    L.CardH - effCard, L.Top[L.Top.Length - 1] + L.RowH - effRow,
                    effCard - effRow, L.CardRadius, L.RowRadius, L.RadiusDelta);
            }
            else
            {
                sb.AppendFormat(cc, "insetLeft={0:0.###} insetRight={1:0.###} insetTop={2:0.###} insetBottom={3:0.###}\n",
                    L.Pad, L.Pad, L.Pad, L.Pad);
            }

            RectangleF minus = L.ButtonRect(false);
            RectangleF close = L.ButtonRect(true);
            sb.AppendFormat(cc, "btn d={0:0.###} hit={1:0.###} cy={2:0.###} minusCx={3:0.###} closeCx={4:0.###}\n",
                L.BtnSize, L.BtnHit, L.BtnCy, L.MinusCx, L.CloseCx);
            sb.AppendFormat(cc, "btnMinusRect=[{0:0.###},{1:0.###},{2:0.###},{3:0.###}]\n",
                minus.X, minus.Y, minus.Width, minus.Height);
            sb.AppendFormat(cc, "btnCloseRect=[{0:0.###},{1:0.###},{2:0.###},{3:0.###}]\n",
                close.X, close.Y, close.Width, close.Height);
            sb.AppendFormat(cc, "cardRight={0:0.###} btnCloseRightEdge={1:0.###}\n",
                L.CardW, close.Right);

            sb.Append("fontBody=" + vm.Fonts.Body.Size.ToString("0.##", cc) + "px family="
                + vm.Fonts.Body.FontFamily.Name + "\n");
            sb.Append("fontSub=" + vm.Fonts.Sub.Size.ToString("0.##", cc) + "px\n");
            sb.Append("fontChip=" + vm.Fonts.Chip.Size.ToString("0.##", cc) + "px\n");
            sb.Append("fontNumber=" + vm.Fonts.NumBig.Size.ToString("0.##", cc) + "px family="
                + vm.Fonts.NumBig.FontFamily.Name + "\n");
            sb.Append("fontNumberSmall=" + vm.Fonts.NumSmall.Size.ToString("0.##", cc) + "px\n");
            sb.Append("fontCapsule=" + vm.Fonts.Capsule.Size.ToString("0.##", cc) + "px\n");
            sb.AppendFormat(cc, "dy body={0:0.##} sub={1:0.##} chip={2:0.##} numBig={3:0.##} numSmall={4:0.##} capsule={5:0.##}\n",
                vm.Fonts.DyBody, vm.Fonts.DySub, vm.Fonts.DyChip, vm.Fonts.DyNumBig, vm.Fonts.DyNumSmall, vm.Fonts.DyCapsule);
            sb.Append("accent=#90AFFF card=" + Hex(vm.Palette.Card) + " rowbase=" + Hex(vm.Palette.RowBase)
                + " track=" + Hex(vm.Palette.Track) + "\n");
            for (int i = 0; i < vm.Rows.Count; i++)
            {
                RowModel r = vm.Rows[i];
                sb.AppendFormat(cc, "rowN={0} id={1} p={2:0.#} title={3} sub={4} chip={5} more={6} flow={7}\n",
                    i, r.Id, r.P, r.Title, r.Subtitle, r.Chip, r.More, r.Flow);
            }
            sb.Append("capsuleText=" + vm.CapsuleText + "\n");
            return sb.ToString();
        }

        private static string Hex(Color color)
        {
            return "#" + color.R.ToString("X2") + color.G.ToString("X2") + color.B.ToString("X2");
        }

        private static Snapshot Demo(int rows, float demoP, bool abc)
        {
            if (abc) return AbcDemo(demoP);

            var snapshot = new Snapshot();
            snapshot.SavedAtUtc = DateTime.UtcNow;
            snapshot.Color = "#90AFFF";
            snapshot.Opacity = 0.55;

            SnapshotAdd(snapshot, "s1", "重构会话进度插件", 62, null, null, 3, 12, "读 Widget.cs 源码并重排行高");
            SnapshotAdd(snapshot, "s2", "写 Win32 自绘小窗", 31, "stuck", "flat", 2, 7, "同一段输出连刷三轮");
            SnapshotAdd(snapshot, "s3", "对齐苹果 HIG 视觉规范", 8, "warn", "retry", 1, 3, "重试上下文压缩");
            SnapshotAdd(snapshot, "s4", "离线出图与像素回读", 74, null, null, 0, 21, "比对四边内距");
            SnapshotAdd(snapshot, "s5", "真机 CPU 与内存复测", 45, null, null, 0, 15, "等 60 秒空转");
            SnapshotAdd(snapshot, "s6", "第九章验收报告", 12, null, null, 0, 2, "整理数字与证据");

            if (rows >= 0 && rows < snapshot.Sessions.Count)
                snapshot.Sessions.RemoveRange(rows, snapshot.Sessions.Count - rows);
            if (demoP >= 0f)
                foreach (Snap s in snapshot.Sessions)
                    s.P = demoP;
            return snapshot;
        }

        /// <summary>
        /// 9.22 对照样张（不部署）：同一张卡上并排三种右端形态，左端与进度宽度完全相同，
        /// 只有右端不同。A = 直角竖切（部署形态）/ B = 圆角帽 r = 行半径 / C = 小圆角 r = 8。
        /// </summary>
        private static Snapshot AbcDemo(float demoP)
        {
            var snapshot = new Snapshot();
            snapshot.SavedAtUtc = DateTime.UtcNow;
            snapshot.Color = "#90AFFF";
            snapshot.Opacity = 0.55;
            float p = demoP >= 0f ? demoP : 31f;

            if (Preview.Bare)
            {
                // 只留填充，文字全空：6× 放大看右端形态时不被字形干扰
                SnapshotAdd(snapshot, "a1", "", p, null, null, 3, 12, "");
                SnapshotAdd(snapshot, "a2", "", p, null, null, 2, 7, "");
                SnapshotAdd(snapshot, "a3", "", p, null, null, 1, 3, "");
            }
            else
            {
                SnapshotAdd(snapshot, "a1", "A 直角竖切（部署这版）", p, null, null, 3, 12, "填充 = 行按进度宽度截断");
                SnapshotAdd(snapshot, "a2", "B 右端圆角帽 r=行半径", p, null, null, 2, 7, "行端收圆，像胶囊端头");
                SnapshotAdd(snapshot, "a3", "C 右端小圆角 r=8", p, null, null, 1, 3, "只把直角磨掉一点");
            }
            snapshot.Sessions[0].Cap = 0;
            snapshot.Sessions[1].Cap = 1;
            snapshot.Sessions[2].Cap = 2;
            return snapshot;
        }

        private static void SnapshotAdd(Snapshot snapshot, string id, string title, double p,
            string level, string reason, int minutesAgo, int turn, string note)
        {
            var snap = new Snap();
            snap.Id = id;
            snap.Title = title;
            snap.P = p;
            snap.Level = level;
            snap.Reason = reason;
            snap.AtUtc = DateTime.UtcNow.AddMinutes(-minutesAgo);
            snap.Turn = turn;
            snap.Note = note;
            snapshot.Sessions.Add(snap);
        }
    }

    /// <summary>用户缩放：0.75–1.50、步进 0.05；三档系数 0.85 / 1.0 / 1.2。</summary>
    internal static class UserScale
    {
        public const float Min = 0.75f;
        public const float Max = 1.50f;
        public const float Step = 0.05f;
        public const float Default = 1.00f;

        public static float Clamp(float value)
        {
            if (value < Min) value = Min;
            if (value > Max) value = Max;
            int steps = (int)Math.Round((value - Min) / Step);
            return Min + steps * Step;
        }

        public static float PresetFactor(string preset)
        {
            if (preset == "small") return 0.85f;
            if (preset == "large") return 1.20f;
            return 1f;
        }

        public static string Percent(float value)
        {
            return ((int)Math.Round(value * 100f)).ToString(CultureInfo.InvariantCulture) + "%";
        }
    }
}

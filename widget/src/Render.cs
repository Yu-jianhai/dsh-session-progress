// 表现层：度量、布局、字体、绘制。
//
// v3 的全部几何都从这里出：卡片 / 行 / 填充块 / chip / 悬停钮 / 胶囊，圆角一律走 Squircle，
// 半径按「内 = 外 − 间距」同心推导（Squircle.Concentric），不再各写各的 AddArc。
//
// 展开 / 缩小不是两套版式，而是同一套参数在 t ∈ [0,1] 上连续插值：
//   rowH = lerp(24,56,t)  gap = lerp(6,6,t)  字号 / 行内基线 / 进度条位置全部随 t 走。
// 这样 240ms 的过渡就是真的逐帧改矩形，而不是淡入淡出两张图。
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;

namespace DshWidget
{
    internal static class Metrics
    {
        // 基准尺寸（scale = 1.0，展开态）
        // 9.21：只收卡的外框留白，行与字号一律不动 —— 内距 14→8，卡宽 360→348，
        // 于是行宽仍是 348 − 2×8 = 332（与 9.20 逐像素同宽），行高 56 / 行距 6 / 行半径不动。
        public const float CardWidth = 348f;
        // 9.21：卡 348×196（3 行）、内距 8、行 56、行宽 332。
        // 内距四边严格相等（同一 Pad 出），行距 8→6；收缩/空态行高 28→24。
        public const float Pad = 8f;
        public const float RowHeight = 56f;
        public const float RowGap = 6f;
        public const float RowHeightSmall = 24f;
        public const float RowGapSmall = 6f;
        public const float CapsuleRow = 24f;

        // 半径层级：卡 40 → 内距 16 → 行 24。24 < 行高 64 的一半（32），
        // 所以展开态的行是圆角矩形，不是胶囊。
        // 9.18 为什么不是卡 48：内距收到 16 后，若卡仍 48，同心链会推出行半径 32 = 行高一半，
        // 行就变成胶囊（用户已否掉的形态）。要同时满足「行半径 24 / 卡行同心」，卡半径只能 = 24 + 16 = 40。
        // 行半径不在这里写死：Layout 用 Squircle.Concentric(卡半径, pad, 行高) 推，
        // 这样卡半径是唯一输入，行半径不会变成第二个真值源。
        // 9.20：卡半径 = 内距 14 + 行半径 24 = 38（同心链 r = 38 − 14 = 24 恰好等于目标行半径）。
        // 9.21：内距 8 后同心链要求卡半径 = 8 + 24 = 32，行半径仍是 24（未动）。
        public const float CardRadius = 32f;
        // 无任务态（capsule）卡高只有 2×Pad + 24 = 40，32 ≥ 20 → Squircle 会退化成真胶囊。
        // 9.17 用户指定：空态卡半径单独封顶；9.21 卡高 40，半高 20，封 18 才不是胶囊。
        public const float EmptyCardRadiusCap = 18f;

        public const float ChipPadX = 6f;
        // 上下内距与左右等宽（9.16）：原来 chip 高是写死的 18，10px 字的实测墨高只有 ~8，
        // 上下只剩 2.5 —— 字看起来是贴着上下沿的。现在 高 = 实测墨高 + 2 × ChipPadY，
        // 墨高由 FontSet 用同一个 Font 在同一块探针位图上量（Ink.Bounds），不写死。
        public const float ChipPadY = 6f;
        public const float ChipSize = 10f;
        // chip 圆角：走同心链 r = 行半径 − (行高 − chip 高) / 2（9.16 用户指定）。
        // 展开态行半径 24、行高 64、chip 高 ≈ 22 → r ≈ 3：这是「与外框同心」的算术结果，
        // 读起来是一枚很方的小圆角矩形（不是胶囊，也不是胶囊的退化）。
        // 缩小态行高 24、行半径封顶 12、chip 高 ≈ 22 → r = 12 − 1 = 11（9.20：行高 28→24 后封顶更紧）。

        // 卡片描边：1 设备像素。9.16 定位到「两边白线」就是它 —— 压在卡片最外沿时，
        // 描边外侧的半像素被蒙版裁掉，紧贴着透明区留下一条硬阶梯。
        // 改成内缩 1 设备像素（颜色也降到 spec 附近的 5%/6%，见 Palette.HairlineInset）。
        public const float HairlineInset = 1f;

        public const float ShadowMargin = 10f;
        public const float ShadowBlur = 5f;
        public const float ShadowOffset = 2f;

        // 9.19：直径 14 → 12（视觉半径 6），命中区不变（20×20）。
        // 圆心 cy 由 Pad/2（=8）改为固定 9：上沿 3 / 下沿 15，仍在 16 的顶带内，不压行顶。
        // 两钮间距仍是 20，所以 gap = 20 − 12 = 8。
        // 9.21：内距 8 后顶带只有 8 高，直径 11 的钮放不进「行顶以上」，
        // 只能下移到行右上角的凹角里（用户已允许压弧外空白）。
        // 卡右弧心与行右弧心都在 (348−32, 32) = (316, 32)：钮心距弧心 25.08，+5.5 = 30.58 ≤ 32，
        // 整圆离卡边还有 1.42 DIP，不会被蒙版切；代价是全圆必与行角弧相交 4.42 DIP
        // （8 宽的环装不下 11 的圆，这是几何必然，详见 9.21 报告 9.21.4）。
        public const float ButtonSize = 11f;
        public const float ButtonGap = 9f;
        public const float ButtonHit = 20f;
        public const float ButtonCy = 9.0f;
        // 关闭钮：closeCx = 348 − 8 − 8.5 − 5.5 = 326，minusCx = 326 − 11 − 9 = 306。
        // 两钮对称于角心 x = 316（dx = ±10），dy = 32 − 9 = 23，d = √(10²+23²) = 25.08。
        public const float ButtonRightInset = 8.5f;

        public const float DotSize = 8f;
        public const float DotSizeSmall = 6f;
        public const float DotGap = 8f;

        public const float EdgePad = 12f;
        public const float BarWidth = 56f;
        public const float BarHeight = 3f;
        public const float FadeWidth = 14f;
        // 9.22：填充块右端改为直角竖切（0 = 无渐隐）。20 DIP 的渐隐在 8% 档（fillW ≈ 22px）
        // 会让整块都落在渐变里，读起来像个「蓝团子」；而且渐隐本身就是多列过渡，过不了
        // 「右边界单列过渡」的判据。FillBrush 的渐隐分支保留着，回退只需把这个常量改回 20。
        public const float FillFadeWidth = 0f;

        // 9.24 P1：填充块内沿的 1 DIP 描边。fillcap 改 B 之后边界仍是「淡蓝压在浅灰行底」，
        // 浅色只有 1.53:1、深色 2.79:1，都过不了非文本图形 3:1；沿填充内沿描一条深/浅边把
        // 边界抬起。笔宽开 2 倍再裁到填充路径里，只留内侧 1 DIP（见 DrawFillEdge）。
        public const float FillEdgeWidth = 1f;

        // 9.24 P2：悬停圆钮的 1 DIP 深描边，只压边缘，不改黄/红语义。
        // alpha 按主题分开（Palette.KnobEdgeAlpha）：浅色 0.40 才把 − 从 1.35 抬到 3.11，
        // 深色卡底本身就暗，0.40 会把 × 从 5.69 压到 2.82，只能取 0.15（4.44）。
        public const float KnobEdgeWidth = 1f;

        // 字号（DIP）
        public const float TitleSize = 13f;     // HIG Body
        public const float SubSize = 11f;       // HIG Subheadline
        public const float NumSize = 17f;       // HIG Title 2 Semibold
        public const float NumSizeSmall = 13f;  // Body Semibold
        public const float CapsuleSize = 13f;
        public const float LineGap = 9.5f;      // 标题 / 副标题相对行心的偏移

        // 动画
        public const float ExpandMs = 240f;
        public const float TextFadeMs = 150f;
        public const float NumberMs = 200f;
        public const float HoverMs = 150f;
        public const float FlowCycleMs = 1800f;
        public const float FlowIntervalMs = 1000f / 30f;

        public static float Lerp(float a, float b, float t) { return a + (b - a) * t; }
    }

    /// <summary>
    /// 9.16 预览旋钮：只由 CLI 的 --card / --hairline 写入。真窗口路径从不赋值，
    /// 所以留空就是部署行为；预览里显式给值才偏。语义层（Compose）不读它，几何只在 Layout 里读一次。
    /// </summary>
    internal static class Preview
    {
        /// <summary>deploy（= B）| A | B | C，只用于 dump 标签。</summary>
        public static string Card = "deploy";
        /// <summary>0 = 用 Metrics.CardRadius（48）。</summary>
        public static float CardRadiusDip;
        /// <summary>0 = 用 Metrics.Pad（24）。</summary>
        public static float PadDip;
        /// <summary>
        /// 0 = inset（内缩 1 设备像素）/ 1 = old（压在卡片最外沿，v34 行为）/ 2 = off（无描边）/ 3 = edge。
        /// 9.17 部署默认改成 2：用户要的就是「不画那条白线」，边界交给阴影。
        /// </summary>
        public static int Hairline = 2;

        /// <summary>
        /// 9.22 右端形态旋钮：只由 CLI 的 --fillcap / --abc 写入，真窗口路径从不赋值。
        /// 0 = A 直角竖切 / 1 = B 右端半圆帽 r = 行半径 / 2 = C 右端小圆角 r = 8。
        /// 9.24 起默认 **1（B）**：用户拍板「填充与行左弧同半径，是一条完整胶囊被截断」。
        /// </summary>
        public static int FillCap = 1;

        /// <summary>9.22 对照样张去文字（只由 --bare 写入）。</summary>
        public static bool Bare;

        public static float CapRadius(int cap, float rowRadius)
        {
            if (cap == 1) return rowRadius;
            if (cap == 2) return 8f;
            return 0f;
        }

        public static string FillCapName
        {
            get
            {
                if (FillCap == 1) return Squircle.NarrowCapClamp ? "B(clamp)" : "B";
                return FillCap == 2 ? "C" : "A";
            }
        }

        public static float CardRadius
        {
            get { return CardRadiusDip > 0f ? CardRadiusDip : Metrics.CardRadius; }
        }

        public static float Pad
        {
            get { return PadDip > 0f ? PadDip : Metrics.Pad; }
        }

        public static string HairlineName
        {
            get
            {
                if (Hairline == 1) return "old";
                if (Hairline == 2) return "off";
                if (Hairline == 3) return "edge";
                return "inset";
            }
        }
    }

    internal static class Colors
    {
        public static readonly Color Accent = Color.FromArgb(0x90, 0xAF, 0xFF);
        public static readonly Color ChipStuckFill = Color.FromArgb(0xFF, 0xCC, 0x4D);
        public static readonly Color ChipStuckText = Color.FromArgb(0x1C, 0x1C, 0x1E);
        public static readonly Color ChipWarnFillLight = Color.FromArgb(0xE4, 0xEA, 0xF3);
        public static readonly Color ChipWarnTextLight = Color.FromArgb(0x4A, 0x5A, 0x73);
        public static readonly Color ChipWarnFillDark = Color.FromArgb(0x2C, 0x34, 0x44);
        public static readonly Color ChipWarnTextDark = Color.FromArgb(0xAB, 0xB9, 0xCF);
        public static readonly Color ButtonMinus = Color.FromArgb(0xFF, 0xCC, 0x4D);
        public static readonly Color ButtonClose = Color.FromArgb(0xFF, 0x5F, 0x57);
        /// <summary>9.24 P2：圆钮的深描边色（与正文同色，深浅都压得住钮面）。</summary>
        public static readonly Color ButtonEdge = Color.FromArgb(0x1C, 0x1C, 0x1E);
    }

    // ------------------------------------------------------------------ 布局

    internal sealed class Layout
    {
        public float S;
        public int Shadow;
        public int W, H;

        public float CardX, CardY, CardW, CardH;
        public float Pad, RowH, Gap;
        public float RowX, RowW;
        public float[] Top;
        public int Count;
        public bool Capsule;
        public float T;

        public float CardRadius, RowRadius, RadiusDelta;
        public float BtnSize, BtnHit, BtnCy, CloseCx, MinusCx;
        public float BarW, BarH;
        public float DotSize;

        public static Layout Build(int count, bool capsule, float scale, float t)
        {
            var L = new Layout();
            L.S = scale;
            L.T = t;
            L.Capsule = capsule;
            L.Shadow = (int)Math.Round(Metrics.ShadowMargin * scale);
            // Pad / CardRadius 是同一族几何的唯一输入：行半径由 Concentric 推，
            // 所以「卡半径 = 行半径 + 内距」这条同心链只有一个真值源（9.16 三个候选靠改这两项）。
            L.Pad = Preview.Pad * scale;
            L.RowH = Metrics.Lerp(Metrics.RowHeightSmall, Metrics.RowHeight, t) * scale;
            L.Gap = Metrics.Lerp(Metrics.RowGapSmall, Metrics.RowGap, t) * scale;
            L.CardW = (float)Math.Round(Metrics.CardWidth * scale);
            L.CardX = L.Shadow;
            L.CardY = L.Shadow;

            if (capsule)
            {
                L.Count = 1;
                L.RowH = Metrics.CapsuleRow * scale;
                L.CardH = L.Pad * 2f + L.RowH;
            }
            else
            {
                L.Count = count;
                L.CardH = L.Pad * 2f + count * L.RowH + (count > 1 ? (count - 1) * L.Gap : 0f);
            }

            L.Top = new float[L.Count];
            for (int i = 0; i < L.Count; i++) L.Top[i] = L.Pad + i * (L.RowH + L.Gap);
            if (L.Count > 0) L.Top[L.Count - 1] = L.CardH - L.Pad - L.RowH; // 底边内距精确等于 Pad

            L.RowX = L.Pad;
            L.RowW = L.CardW - L.Pad * 2f;
            L.W = L.CardW2Int();
            L.H = (int)Math.Ceiling(L.CardH + L.Shadow * 2);

            L.CardRadius = Preview.CardRadius * scale;
            // 空态（capsule）卡高 = 2×Pad + 28 = 60（9.18 内距 16 前是 76），40 ≥ 30 会被 Squircle 判成真胶囊。
            // 9.17：空态单独封顶 24，保持圆角矩形；缩小态（非 capsule）不封顶，仍跟卡半径走。
            if (capsule && L.CardRadius > Metrics.EmptyCardRadiusCap * scale)
                L.CardRadius = Metrics.EmptyCardRadiusCap * scale;
            // 行半径仍按「未封顶」的卡半径推同心链：空态轨道要保持 28 高的胶囊（r=14），
            // 若拿封顶后的 24 去减内距会得 0，轨道就退化成直角带（9.17 首版实测踩到）。
            L.RowRadius = Squircle.Concentric(Preview.CardRadius * scale, L.Pad, L.RowH);
            L.RadiusDelta = L.CardRadius - L.RowRadius;

            L.BtnSize = Metrics.ButtonSize * scale;
            L.BtnHit = Metrics.ButtonHit * scale;
            L.BtnCy = Metrics.ButtonCy * scale;
            L.CloseCx = L.CardW - L.Pad - Metrics.ButtonRightInset * scale - L.BtnSize / 2f;
            L.MinusCx = L.CloseCx - L.BtnSize - Metrics.ButtonGap * scale;

            L.BarW = Metrics.BarWidth * scale;
            L.BarH = Metrics.BarHeight * scale;
            L.DotSize = Metrics.Lerp(Metrics.DotSizeSmall, Metrics.DotSize, t) * scale;
            return L;
        }

        private int CardW2Int()
        {
            return (int)Math.Round(CardW) + Shadow * 2;
        }

        public RectangleF CardRect()
        {
            return new RectangleF(CardX, CardY, CardW, CardH);
        }

        public float Px(float dip) { return dip * S; }

        public RectangleF ButtonRect(bool close)
        {
            float cx = close ? CloseCx : MinusCx;
            return new RectangleF(CardX + cx - BtnSize / 2f, CardY + BtnCy - BtnSize / 2f, BtnSize, BtnSize);
        }

        public RectangleF HitRect(bool close)
        {
            float cx = close ? CloseCx : MinusCx;
            return new RectangleF(CardX + cx - BtnHit / 2f, CardY + BtnCy - BtnHit / 2f, BtnHit, BtnHit);
        }
    }

    // ------------------------------------------------------------------ 字体

    internal sealed class FontSet : IDisposable
    {
        public readonly float S;
        public readonly Font Body, Sub, Chip, NumBig, NumSmall, Capsule;
        public readonly float DyBody, DySub, DyChip, DyNumBig, DyNumSmall, DyCapsule;
        /// <summary>chip 字号下的实测墨高（设备像素）——chip 高 = 它 + 2 × ChipPadY × scale。</summary>
        public readonly float ChipInkH;

        private readonly Dictionary<int, Font> _numCache = new Dictionary<int, Font>();
        private readonly FontFamily _ui;
        private readonly FontFamily _uiSemi;

        public FontSet(float scale)
        {
            S = scale;
            _ui = Pick("Segoe UI", "Microsoft YaHei UI", "Tahoma", "Arial");
            _uiSemi = Pick("Segoe UI Semibold", "Segoe UI", "Microsoft YaHei UI", "Tahoma", "Arial");

            Body = new Font(_ui, Metrics.TitleSize * scale, FontStyle.Regular, GraphicsUnit.Pixel);
            Sub = new Font(_ui, Metrics.SubSize * scale, FontStyle.Regular, GraphicsUnit.Pixel);
            Chip = new Font(_ui, Metrics.ChipSize * scale, FontStyle.Regular, GraphicsUnit.Pixel);
            NumBig = new Font(_uiSemi, Metrics.NumSize * scale, FontStyle.Regular, GraphicsUnit.Pixel);
            NumSmall = new Font(_uiSemi, Metrics.NumSizeSmall * scale, FontStyle.Regular, GraphicsUnit.Pixel);
            Capsule = new Font(_ui, Metrics.CapsuleSize * scale, FontStyle.Regular, GraphicsUnit.Pixel);

            DyBody = Ink.Shift(Body, "国");
            DySub = Ink.Shift(Sub, "国");
            DyChip = Ink.Shift(Chip, "国");
            DyCapsule = Ink.Shift(Capsule, "国");
            DyNumBig = Ink.Shift(NumBig, "0123456789");
            DyNumSmall = Ink.Shift(NumSmall, "0123456789");

            // chip 高不再写死：在**几个真实会出现的 chip 文案**上实测墨高，取最大。
            // 不用「国」当代表字：10px 下 GDI+ 的 hinting 会让不同字串的墨高差到 2px
            // （实测「国」= 9 而「卡住」= 11），拿一个样品字定高度会让上下内距变成 5。
            string[] chipSamples = { "卡住", "死循环", "打转", "停滞", "0123456789" };
            float inkH = 0f;
            for (int i = 0; i < chipSamples.Length; i++)
                inkH = Math.Max(inkH, Ink.Height(Chip, chipSamples[i]));
            ChipInkH = inkH;
        }

        private static FontFamily Pick(params string[] names)
        {
            for (int i = 0; i < names.Length; i++)
            {
                try
                {
                    var f = new FontFamily(names[i]);
                    return f;
                }
                catch { }
            }
            return new FontFamily("Arial");
        }

        public Font NumberAt(float px)
        {
            int key = (int)Math.Round(px * 4f);
            Font f;
            if (_numCache.TryGetValue(key, out f)) return f;
            f = new Font(_uiSemi, key / 4f, FontStyle.Regular, GraphicsUnit.Pixel);
            _numCache[key] = f;
            return f;
        }

        public float DyNumberAt(float px)
        {
            float t = (px / S - Metrics.NumSizeSmall) / (Metrics.NumSize - Metrics.NumSizeSmall);
            if (t < 0f) t = 0f; else if (t > 1f) t = 1f;
            return Metrics.Lerp(DyNumSmall, DyNumBig, t);
        }

        public void Dispose()
        {
            Body.Dispose(); Sub.Dispose(); Chip.Dispose();
            NumBig.Dispose(); NumSmall.Dispose(); Capsule.Dispose();
            foreach (var kv in _numCache) kv.Value.Dispose();
            _numCache.Clear();
        }
    }

    /// <summary>
    /// 墨水重心：GDI+ 的 DrawString 对齐的是行框（含升降部），中文看上去会偏高，
    /// 数字看上去会偏低。这里量一次字符串的墨水包围盒，返回修正量，让「视觉中心」落在 cy 上。
    /// </summary>
    internal static class Ink
    {
        private const int Probe = 128;

        /// <summary>
        /// 把字符串画在 128×128 透明位图上，量 alpha &gt; 24 的墨水包围盒（probe 坐标，
        /// right/bottom 为开区间）。x=0 / y=0 就是 Text() 里 DrawString 的原点，
        /// 所以返回的 Left/Top 可以直接当「字形原点相对墨迹的偏移」用。
        /// </summary>
        public static RectangleF Bounds(Font font, string sample)
        {
            if (font == null || string.IsNullOrEmpty(sample)) return RectangleF.Empty;
            try
            {
                using (var bmp = new Bitmap(Probe, Probe, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
                using (var g = Graphics.FromImage(bmp))
                {
                    g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                    g.Clear(Color.Transparent);
                    using (var sf = Paint.Typo())
                    using (var br = new SolidBrush(Color.White))
                        g.DrawString(sample, font, br, 0f, 0f, sf);
                    var data = bmp.LockBits(new Rectangle(0, 0, Probe, Probe),
                        System.Drawing.Imaging.ImageLockMode.ReadOnly,
                        System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                    int x0 = -1, x1 = -1, y0 = -1, y1 = -1;
                    try
                    {
                        int stride = data.Stride;
                        byte[] buf = new byte[stride * Probe];
                        System.Runtime.InteropServices.Marshal.Copy(data.Scan0, buf, 0, buf.Length);
                        for (int y = 0; y < Probe; y++)
                        {
                            for (int x = 0; x < Probe; x++)
                            {
                                if (buf[y * stride + x * 4 + 3] > 24)
                                {
                                    if (x < x0 || x0 < 0) x0 = x;
                                    if (x > x1) x1 = x;
                                    if (y0 < 0) y0 = y;
                                    y1 = y;
                                }
                            }
                        }
                    }
                    finally { bmp.UnlockBits(data); }
                    if (x0 < 0) return RectangleF.Empty;
                    return new RectangleF(x0, y0, x1 - x0 + 1, y1 - y0 + 1);
                }
            }
            catch { return RectangleF.Empty; }
        }

        /// <summary>墨迹的垂直重心修正（与 v3.x 完全同一口径：(top + bottom) / 2，闭区间）。</summary>
        public static float Shift(Font font, string sample)
        {
            RectangleF r = Bounds(font, sample);
            if (r.Height <= 0f) return 0f;
            float center = (r.Top + r.Bottom - 1f) / 2f;
            return Probe / 2f - center;
        }

        /// <summary>按给定墨迹上下沿算修正量：让墨迹几何中心落在 cy 上（chip 用）。</summary>
        public static float DyFor(Font font, string sample)
        {
            RectangleF r = Bounds(font, sample);
            if (r.Height <= 0f) return 0f;
            return Probe / 2f - (r.Top + r.Bottom) / 2f;
        }

        /// <summary>墨迹宽度（不是 advance 宽度：两侧的侧承空白不算）。</summary>
        public static float Width(Font font, string sample)
        {
            return Bounds(font, sample).Width;
        }

        /// <summary>墨迹高度。</summary>
        public static float Height(Font font, string sample)
        {
            return Bounds(font, sample).Height;
        }
    }

    // ------------------------------------------------------------------ 模型

    internal sealed class RowModel
    {
        public string Id;
        public string Title;
        public string Subtitle;
        public string Chip;
        public bool ChipStuck;
        public float P;
        public Color Dot;
        public bool Stale;
        public bool Flow;
        /// <summary>超过 3 条时挂在第 3 行末尾的「+N」药丸。</summary>
        public string More;
        public int Turn;
        public string Note;
        /// <summary>9.22 只给对照样张用：覆盖右端形态（-1 = 跟随 Preview.FillCap）。</summary>
        public int FillCap = -1;
    }

    internal sealed class ViewModel
    {
        public bool Capsule;
        public string CapsuleText;
        public List<RowModel> Rows = new List<RowModel>();
        public List<RowModel> AltRows;      // 状态切换时交叉淡出的旧文本
        public float Fade = 1f;             // 新文本的不透明度
        public FontSet Fonts;
        public Palette Palette;
        public float Hover;
        public int HoverWhich;
        public float T = 1f;
        public float FlowPhase;
        public bool ReduceMotion;
    }

    // ------------------------------------------------------------------ 绘制

    internal static class Paint
    {
        private static StringFormat _typo;

        public static StringFormat Typo()
        {
            if (_typo == null)
            {
                _typo = (StringFormat)StringFormat.GenericTypographic.Clone();
                _typo.FormatFlags |= StringFormatFlags.NoWrap;
                _typo.Trimming = StringTrimming.None;
            }
            return _typo;
        }

        /// <summary>蒙版等外部调用点用的入口：与卡片刻的是同一条超椭圆。</summary>
        public static GraphicsPath RoundRect(float x, float y, float w, float h, float r)
        {
            return Squircle.Rect(x, y, w, h, r);
        }

        public static float Measure(Graphics g, string s, Font f)
        {
            if (string.IsNullOrEmpty(s)) return 0f;
            return g.MeasureString(s, f, PointF.Empty, Typo()).Width;
        }

        public static string Fit(Graphics g, string s, Font f, float maxW)
        {
            if (string.IsNullOrEmpty(s) || maxW <= 1f) return "";
            if (Measure(g, s, f) <= maxW) return s;
            int lo = 0, hi = s.Length;
            while (lo < hi)
            {
                int mid = (lo + hi + 1) / 2;
                if (Measure(g, s.Substring(0, mid) + "…", f) <= maxW) lo = mid;
                else hi = mid - 1;
            }
            if (lo <= 0) return "";
            return s.Substring(0, lo) + "…";
        }

        private static int A(float alpha)
        {
            if (alpha <= 0f) return 0;
            if (alpha >= 1f) return 255;
            return (int)Math.Round(alpha * 255f);
        }

        private static Color WithAlpha(Color c, float a)
        {
            return Color.FromArgb(A(a), c.R, c.G, c.B);
        }

        /// <summary>文字：x 为左边，cy 为视觉中心线。</summary>
        private static void Text(Graphics g, string s, Font f, Color color, float dy,
            float x, float cy, float alpha)
        {
            if (string.IsNullOrEmpty(s) || alpha <= 0.004f) return;
            using (var brush = new SolidBrush(WithAlpha(color, alpha)))
                g.DrawString(s, f, brush, x, cy + dy - 64f, Typo());
        }

        /// <summary>验收探针入口：与卡内文字同一套墨水重心修正，避免探针图另写一套基线。</summary>
        public static void TextProbe(Graphics g, string s, Font f, Color color, float dy,
            float x, float cy, float alpha)
        {
            Text(g, s, f, color, dy, x, cy, alpha);
        }

        private static void TextRight(Graphics g, string s, Font f, Color color, float dy,
            float right, float cy, float alpha)
        {
            if (string.IsNullOrEmpty(s) || alpha <= 0.004f) return;
            float w = Measure(g, s, f);
            Text(g, s, f, color, dy, right - w, cy, alpha);
        }

        // ---------------------------------------------------------- 卡

        public static void Card(Graphics g, Layout L, ViewModel vm)
        {
            var pal = vm.Palette;
            g.ResetClip();
            g.ResetTransform();
            g.TranslateTransform(L.CardX, L.CardY);

            // 卡片本身：整窗底已由调用方 Clear 成 Card 色（不透明，保证 ClearType 有实底），
            // 这里只补一条头发丝描边，深浅两套都靠它定边界。
            //
            // 9.16：这条 1 设备像素的描边就是「两边白线」。它画在偏移 0.5 的路径上时，
            // 笔心落在卡片最外那一列像素上，外侧半像素被蒙版裁掉 → 紧贴透明区留一条硬阶梯
            // （实测深色 1× 第 10 列 = (51,51,53)，右列第 429 列同值；卡内是 (28,28,30)）。
            // 改法：整条描边内缩 1 设备像素（笔心 1.5），颜色降到 spec 附近的 5% / 6%。
            if (Preview.Hairline != 2)
            {
                bool old = Preview.Hairline == 1;
                float hi = old ? 0.5f : Metrics.HairlineInset + 0.5f;
                // edge 档：描边路径 = 蒙版那条超椭圆本身（不作 0.5 偏移，也不缩半径）。
                // 笔心落在轮廓线上，外侧半像素被蒙版裁掉，剩下的半像素落在 AA 边上，
                // 于是它只是给「边缘那一个像素」染色，不会在轮廓内侧浮出一条独立弧线。
                GraphicsPath hp = Preview.Hairline == 3
                    ? Squircle.Rect(0f, 0f, L.CardW, L.CardH, L.CardRadius)
                    : Squircle.Rect(hi, hi, L.CardW - 2f * hi, L.CardH - 2f * hi, L.CardRadius - hi);
                using (hp)
                using (var pen = new Pen(old ? pal.Hairline : pal.HairlineInset, 1f))
                    g.DrawPath(pen, hp);
            }

            if (vm.Capsule)
            {
                DrawCapsule(g, L, vm);
            }
            else
            {
                // 交叉淡出：先画旧文本（若有），再画新文本
                if (vm.AltRows != null && vm.Fade < 0.999f)
                {
                    for (int i = 0; i < vm.AltRows.Count && i < L.Count; i++)
                        DrawRow(g, L, vm.AltRows[i], i, vm, 1f - vm.Fade);
                }
                for (int i = 0; i < vm.Rows.Count && i < L.Count; i++)
                    DrawRow(g, L, vm.Rows[i], i, vm, vm.Fade);
            }

            DrawButtons(g, L, vm);
            g.ResetTransform();
        }

        // ---------------------------------------------------------- 行

        /// <summary>
        /// 填充块画笔：右端 fadeDip 宽的 alpha 1→0 渐隐，左段保持满 alpha。
        /// 填充比渐隐还窄时整块都在渐变里（起点仍是满 alpha），不会变成一条淡痕；
        /// 渐变矩形与填充等宽等高，路径不会伸出画笔矩形，免受 WrapMode 的镜像回声。
        /// </summary>
        private static Brush FillBrush(float x, float y, float fillW, float h, float alpha, float fadeDip)
        {
            Color solid = WithAlpha(Colors.Accent, alpha);
            float fadeW = Math.Min(fadeDip, fillW);
            if (fadeW <= 0.5f) return new SolidBrush(solid);

            var lg = new LinearGradientBrush(new RectangleF(x, y, fillW, h), solid, solid,
                LinearGradientMode.Horizontal);
            var blend = new ColorBlend(3);
            blend.Colors = new[] { solid, solid, WithAlpha(Colors.Accent, 0f) };
            blend.Positions = new[] { 0f, 1f - fadeW / fillW, 1f };
            lg.InterpolationColors = blend;
            return lg;
        }

        /// <summary>
        /// 9.24 P1：填充块**内沿**那条 1 DIP 描边。
        ///
        /// 笔宽先开成 2 倍（2·1·S），再把裁剪区设成填充路径自身 —— 笔的外半被裁掉，只剩内侧
        /// 1 DIP 落在路径里面。这与 9.22 那条「SetClip(行) 再填圆角块」的灰月牙不是一回事：
        /// 那次裁的是**填充自己的抗锯齿边**，边界外只剩行底色；这里描边铺在被填充块铺满的像素上，
        /// 裁掉的是笔的外半，路径边界仍由填充块自己的抗锯齿边承担。
        ///
        /// 颜色与 alpha 在 Palette.FillEdge / FillEdgeAlpha：浅色用 #3D66C2（指令里的色相），
        /// 深色改用亮色描边 —— 深色底色很暗，越深的描边越贴底色，反而是亮的一侧才拉得开对比度。
        /// </summary>
        private static void DrawFillEdge(Graphics g, GraphicsPath path, Palette pal, float s, float alpha)
        {
            float a = alpha * pal.FillEdgeAlpha;
            if (a <= 0.004f) return;
            float pen = Math.Max(1.2f, 2f * Metrics.FillEdgeWidth * s);
            var saved = g.Clip;
            g.SetClip(path, CombineMode.Intersect);
            using (var p = new Pen(WithAlpha(pal.FillEdge, a), pen))
                g.DrawPath(p, path);
            g.Clip = saved;
        }

        /// <summary>9.24 P2：悬停圆钮的 1 DIP 深描边（同样只留内侧一半，钮径不变）。</summary>
        private static void DrawKnobEdge(Graphics g, GraphicsPath path, Palette pal, float alpha, float s)
        {
            float a = alpha * pal.KnobEdgeAlpha;
            if (a <= 0.004f) return;
            float pen = Math.Max(1.2f, 2f * Metrics.KnobEdgeWidth * s);
            var saved = g.Clip;
            g.SetClip(path, CombineMode.Intersect);
            using (var p = new Pen(WithAlpha(Colors.ButtonEdge, a), pen))
                g.DrawPath(p, path);
            g.Clip = saved;
        }

        private static void DrawRow(Graphics g, Layout L, RowModel row, int i, ViewModel vm, float alphaMul)
        {
            var pal = vm.Palette;
            var F = vm.Fonts;
            float s = L.S;
            float x = L.RowX, y = L.Top[i], w = L.RowW, h = L.RowH;
            float rr = L.RowRadius;
            float cy = y + h / 2f;
            float t = L.T;

            using (var track = Squircle.Rect(x, y, w, h, rr))
            {
                // 行底
                using (var b = new SolidBrush(pal.RowBase))
                    g.FillPath(b, track);

                // 缩小态的细进度条（展开过程里淡出，被填充块接管）
                float barAlpha = Math.Max(0f, 1f - t * 1.15f) * alphaMul;
                if (barAlpha > 0.004f)
                {
                    float barW = L.BarW;
                    float barH = L.BarH;
                    float barRight = x + w - Metrics.EdgePad * s;
                    float barX0 = Metrics.Lerp(barRight - barW, x, t);
                    float barY = cy - barH / 2f;
                    using (var bp = Squircle.Capsule(barX0, barY, barW, barH))
                    using (var b = new SolidBrush(WithAlpha(pal.Track, barAlpha)))
                        g.FillPath(b, bp);
                    float fw = barW * row.P / 100f;
                    if (fw > 0.4f)
                    {
                        using (var fp = Squircle.Capsule(barX0, barY, fw, barH))
                        using (var b = new SolidBrush(WithAlpha(pal.BarFill, barAlpha * (0.55f + 0.45f * pal.FillAlpha))))
                            g.FillPath(b, fp);
                    }
                }

                // 进度填充块：几何截断的「行被进度宽度切开」，与行同一条边界曲线
                float fillW = w * row.P / 100f;
                float fillFade = Math.Max(0f, Math.Min(1f, t * 1.15f)) * alphaMul;
                if (fillW > 0.5f && fillFade > 0.004f)
                {
                    float fillAlpha = pal.FillAlpha * (row.Stale ? 0.38f : 1f) * fillFade;
                    float capR = Preview.CapRadius(row.FillCap >= 0 ? row.FillCap : Preview.FillCap, rr);
                    // 9.22：不再 SetClip 行路径 + 画自己的圆角块。GDI+ 裁剪是二值掩膜，会削掉
                    // 填充自己的抗锯齿边，行圆角处 1px 过渡带里只剩行底色 —— 就是「灰月牙」。
                    // 现在填充路径 = 行路径按 fillW 竖直截断（Squircle.Bar），左端两角与行
                    // 逐像素同曲线，既不露底色也不会溢出；右端由 capR 决定：
                    // 9.24 起 capR = 行半径（B，半圆帽），宽度放不下整只帽时 Bar 自动退回直角截断。
                    using (var fp = Squircle.Bar(x, y, w, h, rr, fillW, capR))
                    {
                        using (var b = FillBrush(x, y, fillW, h, fillAlpha, Metrics.FillFadeWidth * s))
                            g.FillPath(b, fp);
                        // 9.24 P1：内沿 1 DIP 描边，把「填充 vs 行底」的边界抬到 3:1 以上
                        DrawFillEdge(g, fp, pal, s, fillAlpha);
                    }
                    // 流光带只在 Paint.Flow 里画：静态缓存层必须是不带高光的纯内容，
                    // 否则复用时会贴回一条冻在某个相位的「幽灵带」。
                }

                // ---- 右列：百分比（固定列）
                float barRight2 = x + w - Metrics.EdgePad * s;
                float barX1 = Metrics.Lerp(barRight2 - L.BarW, x, t);
                float pctRight = Metrics.Lerp(barX1 - 10f * s, barRight2, t);
                float pctSize = Metrics.Lerp(Metrics.NumSizeSmall, Metrics.NumSize, t) * s;
                var numFont = F.NumberAt(pctSize);
                float pctW = Measure(g, "100%", numFont);
                float pctLeft = pctRight - pctW;
                float contentRight = pctLeft - 8f * s;

                // ---- 左列
                float dotD = L.DotSize;
                float dotCx = x + Metrics.EdgePad * s + dotD / 2f;
                float titleX = dotCx + dotD / 2f + Metrics.DotGap * s;
                // 两行文字的张开随 t 更快（1.5×），否则动画中段两行会挤在一起
                float open2 = Math.Min(1f, t * 1.5f);
                float nameCy = cy - Metrics.LineGap * s * open2;
                float subCy = cy + Metrics.LineGap * s * open2;

                // 圆点
                using (var dp = Squircle.Capsule(dotCx - dotD / 2f, nameCy - dotD / 2f, dotD, dotD))
                using (var b = new SolidBrush(WithAlpha(row.Dot, alphaMul)))
                    g.FillPath(b, dp);

                // 标题
                string title = Fit(g, row.Title, F.Body, contentRight - titleX);
                Text(g, title, F.Body, pal.Primary, F.DyBody, titleX, nameCy, alphaMul);

                // 副标题 + chip（只在展开态出现，随 t 淡入）
                if (t > 0.02f && !string.IsNullOrEmpty(row.Subtitle))
                {
                    float subAlpha = alphaMul * Math.Max(0f, Math.Min(1f, (t - 0.22f) / 0.45f));

                    // chip 的三围全部由「实测墨迹 + 等宽内距」推（9.16）：
                    //   高   = 墨高 + 2 × ChipPadY       （墨高由 FontSet 实测，不写死）
                    //   半径 = 行半径 − (行高 − 高) / 2    （同心链；角形仍走 Squircle n=5）
                    //   宽   = 墨宽 + 2 × ChipPadX
                    // 宽不再用 Paint.Measure（那是 advance 宽，含两侧侧承空白）——那部分空白让
                    // 左右留白看着比上下宽 1~2px，正是「padx=6 而上下只有 2.5」的另一半来源。
                    float chipPadX = Metrics.ChipPadX * s;
                    float chipH = F.ChipInkH + 2f * Metrics.ChipPadY * s;
                    float chipR = Math.Max(0f, L.RowRadius - (h - chipH) / 2f);
                    float chipW = string.IsNullOrEmpty(row.Chip) ? 0f
                        : Ink.Width(F.Chip, row.Chip) + 2f * chipPadX;
                    float moreW = string.IsNullOrEmpty(row.More) ? 0f
                        : Ink.Width(F.Chip, row.More) + 2f * chipPadX;
                    float tail = chipW + moreW;
                    float avail = contentRight - titleX - (tail > 0f ? tail + ((chipW > 0f && moreW > 0f) ? 12f : 8f) * s : 0f);
                    string sub = Fit(g, row.Subtitle, F.Sub, avail);
                    Text(g, sub, F.Sub, pal.Secondary, F.DySub, titleX, subCy, subAlpha);

                    float tailX = titleX + Measure(g, sub, F.Sub) + 8f * s;
                    if (chipW > 0f)
                    {
                        float chipX = tailX;
                        using (var cp = Squircle.Rect(chipX, subCy - chipH / 2f, chipW, chipH, chipR))
                        using (var b = new SolidBrush(WithAlpha(
                            row.ChipStuck ? Colors.ChipStuckFill
                                          : (pal.Light ? Colors.ChipWarnFillLight : Colors.ChipWarnFillDark), subAlpha)))
                            g.FillPath(b, cp);
                        var chipColor = row.ChipStuck ? Colors.ChipStuckText
                                          : (pal.Light ? Colors.ChipWarnTextLight : Colors.ChipWarnTextDark);
                        // 水平：把墨迹左沿对齐到 chipX + padx（扣掉字形原点到墨迹的偏移）；
                        // 垂直：把**这串字自己的**墨迹中心对齐到 subCy。两条合起来才是四边等宽。
                        RectangleF ink = Ink.Bounds(F.Chip, row.Chip);
                        Text(g, row.Chip, F.Chip, chipColor, Ink.DyFor(F.Chip, row.Chip),
                            chipX + chipPadX - ink.Left, subCy, subAlpha);
                        tailX = chipX + chipW + 6f * s;
                    }
                    if (moreW > 0f)
                    {
                        using (var mp = Squircle.Rect(tailX, subCy - chipH / 2f, moreW, chipH, chipR))
                        using (var b = new SolidBrush(WithAlpha(
                            pal.Light ? Color.FromArgb(0xE8, 0xE8, 0xEE) : Color.FromArgb(0x35, 0x35, 0x3C), subAlpha)))
                            g.FillPath(b, mp);
                        RectangleF mink = Ink.Bounds(F.Chip, row.More);
                        Text(g, row.More, F.Chip, pal.Secondary, Ink.DyFor(F.Chip, row.More),
                            tailX + chipPadX - mink.Left, subCy, subAlpha);
                    }
                }

                // 百分比
                TextRight(g, ((int)Math.Round(row.P)) + "%", numFont, pal.Primary,
                    F.DyNumberAt(pctSize), pctRight, cy, alphaMul * (row.Stale ? 0.6f : 1f));
            }
        }

        // ---------------------------------------------------------- 无任务胶囊

        /// <summary>进度流动的高光带：只画这一条，供逐帧重绘与「仅流动」快速通道共用。</summary>
        private static void DrawBand(Graphics g, Layout L, RowModel row, float x, float y, float w, float h,
            float fillW, ViewModel vm)
        {
            var pal = vm.Palette;
            float s = L.S;
            float bandW = Math.Max(8f, w * 0.30f);
            float bx = -bandW + vm.FlowPhase * (w + bandW);
            float bandLeft = x + bx;
            int peak = pal.Light ? 112 : 52;   // 深色下压低，别把白字冲淡
            float fadeW = Metrics.FillFadeWidth * s;
            float fadeStart = x + fillW - fadeW;   // 填充块右端渐隐区起点（卡内坐标）

            using (var lg = new LinearGradientBrush(
                new RectangleF(bandLeft, y, Math.Max(1f, bandW), h),
                Color.FromArgb(0, 255, 255, 255),
                Color.FromArgb(0, 255, 255, 255),
                LinearGradientMode.Horizontal))
            {
                if (fadeW <= 0.5f || fadeStart >= bandLeft + bandW - 0.5f)
                {
                    // 带子整条都在渐隐区左面：原样 5 停
                    var blend = new ColorBlend(5);
                    blend.Colors = new[]
                    {
                        Color.FromArgb(0, 255, 255, 255),
                        Color.FromArgb(peak / 2, 255, 255, 255),
                        Color.FromArgb(peak, 255, 255, 255),
                        Color.FromArgb(peak / 2, 255, 255, 255),
                        Color.FromArgb(0, 255, 255, 255)
                    };
                    blend.Positions = new[] { 0f, 0.25f, 0.5f, 0.75f, 1f };
                    lg.InterpolationColors = blend;
                }
                else
                {
                    // 带子和填充块右端的渐隐区相交：逐停把带子 alpha 乘上渐隐系数（1→0），
                    // 这样带子的右尾随填充一起消失，而不是在渐隐区里被裁出一条硬边。
                    const int n = 97;   // 96 等分，0.25/0.5/0.75 三个折点都落在采样点上
                    var colors = new Color[n];
                    var positions = new float[n];
                    for (int k = 0; k < n; k++)
                    {
                        float tt = k / (float)(n - 1);
                        positions[k] = tt;
                        float px = bandLeft + tt * bandW;
                        float f = (px - fadeStart) / fadeW;
                        if (f < 0f) f = 0f;
                        else if (f > 1f) f = 1f;
                        float a = BandAlpha(tt) * (1f - f) * peak;
                        colors[k] = Color.FromArgb(a <= 0f ? 0 : (a >= 255f ? 255 : (int)Math.Round(a)),
                            255, 255, 255);
                    }
                    lg.InterpolationColors = new ColorBlend { Colors = colors, Positions = positions };
                }
                g.FillRectangle(lg, bandLeft, y, bandW, h);
            }
        }

        /// <summary>带子的 alpha 轮廓（相对带宽 0..1，峰值归一为 1）；折点 0.25/0.5/0.75。</summary>
        private static float BandAlpha(float tt)
        {
            if (tt <= 0f || tt >= 1f) return 0f;
            if (tt < 0.25f) return tt * 2f;
            if (tt < 0.5f) return 0.5f + (tt - 0.25f) * 2f;
            if (tt < 0.75f) return 1f - (tt - 0.5f) * 2f;
            return 0.5f - (tt - 0.75f) * 2f;
        }

        /// <summary>仅重绘流动高光：调用方已把静态内容层贴回，这里只在填充块内扫一遍。</summary>
        public static void Flow(Graphics g, Layout L, ViewModel vm)
        {
            if (vm.ReduceMotion || vm.Capsule || vm.Fade < 0.999f) return;
            g.ResetClip();
            g.ResetTransform();
            g.TranslateTransform(L.CardX, L.CardY);
            for (int i = 0; i < vm.Rows.Count && i < L.Count; i++)
            {
                RowModel row = vm.Rows[i];
                if (!row.Flow || row.P <= 0.01f) continue;
                float x = L.RowX, y = L.Top[i], w = L.RowW, h = L.RowH;
                float fillW = w * row.P / 100f;
                if (fillW < 1f) continue;
                float capR = Preview.CapRadius(row.FillCap >= 0 ? row.FillCap : Preview.FillCap, L.RowRadius);
                using (var fp = Squircle.Bar(x, y, w, h, L.RowRadius, fillW, capR))
                {
                    var saved = g.Clip;
                    g.SetClip(fp, CombineMode.Intersect);
                    DrawBand(g, L, row, x, y, w, h, fillW, vm);
                    g.Clip = saved;
                }
            }
            g.ResetTransform();
        }

        private static void DrawCapsule(Graphics g, Layout L, ViewModel vm)
        {
            var pal = vm.Palette;
            float s = L.S;
            float x = L.RowX, y = L.Top[0], w = L.RowW, h = L.RowH;
            float cy = y + h / 2f;

            using (var track = Squircle.Rect(x, y, w, h, L.RowRadius))
            using (var b = new SolidBrush(pal.RowBase))
                g.FillPath(b, track);

            float dotD = Metrics.DotSizeSmall * s;
            float dotCx = x + Metrics.EdgePad * s + dotD / 2f;
            using (var dp = Squircle.Capsule(dotCx - dotD / 2f, cy - dotD / 2f, dotD, dotD))
            using (var b = new SolidBrush(WithAlpha(pal.Secondary, 0.7f)))
                g.FillPath(b, dp);

            float textX = dotCx + dotD / 2f + Metrics.DotGap * s;
            var f = vm.Fonts.Capsule;
            string text = Fit(g, vm.CapsuleText, f, x + w - Metrics.EdgePad * s - textX);
            Text(g, text, f, pal.Secondary, vm.Fonts.DyCapsule, textX, cy, 1f);
        }

        // ---------------------------------------------------------- 悬停圆钮

        private static void DrawButtons(Graphics g, Layout L, ViewModel vm)
        {
            if (vm.Hover <= 0.004f) return;
            float a = vm.Hover;
            var pal = vm.Palette;
            float d = L.BtnSize;
            // Card() 已经把 g 平移到 (CardX, CardY)，这里必须用卡内局部坐标。
            // 再叠加一次 CardX/CardY 会把两颗钮整体右下移 (Shadow, Shadow) = 10 px，
            // × 因此被推到 40 半径的圆角之外、被逐像素蒙版切出弦状缺口 ——
            // 这才是 9.18 缺陷的真因，与钮径 14/12 无关（9.19 实测：画在 (413,29)，
            // dump/HitRect 都在 (403,19)）。
            float cy = L.BtnCy;

            // 黄底「−」：收成缩小态。
            // 9.20：无任务态不画。空态卡只有 52 高、卡半径封顶 24，右上角心在 (336,24)，
            // 「−」那颗钮（心 312）离角心 29.1，+5.5 = 34.6 > 24 —— 半颗钮会落在圆角之外
            // 被逐像素蒙版切掉（v38 卡 420×60 时它在直边区，所以没露出来）。
            // 空态本来也没有可收缩的东西，所以只留「×」。
            if (!L.Capsule)
            {
                float mx = L.MinusCx;
                using (var p = Squircle.Capsule(mx - d / 2f, cy - d / 2f, d, d))
                {
                    using (var b = new SolidBrush(WithAlpha(Colors.ButtonMinus, a)))
                        g.FillPath(b, p);
                    DrawKnobEdge(g, p, pal, a, L.S);   // 9.24 P2
                }
                using (var pen = new Pen(WithAlpha(Color.FromArgb(0x1C, 0x1C, 0x1E), a), Math.Max(1.2f, 1.5f * L.S)))
                {
                    pen.StartCap = LineCap.Round;
                    pen.EndCap = LineCap.Round;
                    float half = d * 0.22f;
                    g.DrawLine(pen, mx - half, cy, mx + half, cy);
                }
            }

            // 红底「×」：退出
            float cx = L.CloseCx;
            using (var p = Squircle.Capsule(cx - d / 2f, cy - d / 2f, d, d))
            {
                using (var b = new SolidBrush(WithAlpha(Colors.ButtonClose, a)))
                    g.FillPath(b, p);
                DrawKnobEdge(g, p, pal, a, L.S);   // 9.24 P2
            }
            using (var pen = new Pen(WithAlpha(Color.White, a), Math.Max(1.2f, 1.5f * L.S)))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                float half = d * 0.19f;
                g.DrawLine(pen, cx - half, cy - half, cx + half, cy + half);
                g.DrawLine(pen, cx - half, cy + half, cx + half, cy - half);
            }
        }

        // ---------------------------------------------------------- 托盘图标

        public static Icon TrayGlyph(int size)
        {
            using (var bmp = new Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
            {
                using (var g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.Clear(Color.Transparent);
                    using (var p = Squircle.Capsule(0.5f, 0.5f, size - 1f, size - 1f))
                    using (var b = new SolidBrush(Color.FromArgb(0x1C, 0x1C, 0x1E)))
                        g.FillPath(b, p);
                    using (var b = new SolidBrush(Colors.Accent))
                    {
                        float w = size * 0.16f;
                        g.FillRectangle(b, size * 0.22f, size * 0.30f, w, size * 0.40f);
                        g.FillRectangle(b, size * 0.44f, size * 0.22f, w, size * 0.56f);
                        g.FillRectangle(b, size * 0.66f, size * 0.38f, w, size * 0.26f);
                    }
                }
                IntPtr h = bmp.GetHicon();
                return Icon.FromHandle(h);
            }
        }
    }
}

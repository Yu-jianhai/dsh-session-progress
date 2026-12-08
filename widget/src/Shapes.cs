// 几何层：超椭圆（squircle）路径工厂。
//
// v3 规格要求「所有圆角走同一个路径工厂」：|x|^n + |y|^n = 1，n = 5，用三次贝塞尔近似，
// 采样误差 < 0.3px。这里只有这一份实现——卡片、行、填充块、chip、悬停圆钮、蒙版全调它。
//
// 为什么先做单位角：超椭圆是自相似的，单位半径的角曲线只算一次，任意半径 r 时把控制点
// 乘 r 就是同一条曲线（误差也随 r 线性缩放，所以只要保证单位误差 × 最大半径 < 0.3）。
//
// 控制点怎么来：按**弧长**把角曲线等分成 Segments 段，取每点的单位切向量，控制点落在
// p0 + T0·chord/3 与 p3 − T1·chord/3。这就是三次 Hermite 的标准形式（圆弧单段近似用的
// 也是它：0.5236 对最优 0.5523），段数一多误差迅速掉到 1e-3 量级（见 ErrorAt）。
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;

namespace DshWidget
{
    internal static class Squircle
    {
        /// <summary>
        /// 9.24：右端帽放不下（cutW &lt; 2r）时的行为。false = 部署的直角截断；
        /// true = 把 r 压到 cutW/2 硬塞一只「压扁的帽」—— 只给验收报告的反例图用（--fillcap BC）。
        /// </summary>
        public static bool NarrowCapClamp;
        /// <summary>超椭圆指数：|x|^n + |y|^n = 1 的 n。</summary>
        public const double Exponent = 5.0;

        /// <summary>每个角的三次贝塞尔段数。10 段时单位误差 ≈ 1.2e-3，半径 63px 处 ≈ 0.08px。</summary>
        public const int Segments = 10;

        /// <summary>单位角的控制点表：Segments × 8 个 float（p0,c1,c2,p3 各 x,y）。</summary>
        private static readonly float[] Unit;

        /// <summary>单位半径（r = 1）下的最大径向采样误差，px。乘半径即实际误差。</summary>
        public static readonly float UnitError;

        static Squircle()
        {
            Unit = BuildUnit(out UnitError);
        }

        // ------------------------------------------------------------------ 单位角

        private static float[] BuildUnit(out float error)
        {
            const int Dense = 4096;
            double e = 2.0 / Exponent;

            // 1) 稠密采样 + 弧长累积
            double[] theta = new double[Dense + 1];
            double[] cum = new double[Dense + 1];
            double prevX = 1.0, prevY = 0.0;
            for (int i = 1; i <= Dense; i++)
            {
                theta[i] = Math.PI / 2.0 * i / Dense;
                double x = Math.Pow(Math.Cos(theta[i]), e);
                double y = Math.Pow(Math.Sin(theta[i]), e);
                cum[i] = cum[i - 1] + Math.Sqrt((x - prevX) * (x - prevX) + (y - prevY) * (y - prevY));
                prevX = x; prevY = y;
            }
            double total = cum[Dense];

            // 2) 按弧长等分取 Segments+1 个点
            double[] sx = new double[Segments + 1];
            double[] sy = new double[Segments + 1];
            int cursor = 0;
            for (int k = 0; k <= Segments; k++)
            {
                double target = total * k / Segments;
                while (cursor < Dense && cum[cursor + 1] < target) cursor++;
                int j = cursor;
                if (j >= Dense) j = Dense - 1;
                double span = cum[j + 1] - cum[j];
                double f = span > 1e-12 ? (target - cum[j]) / span : 0.0;
                if (f < 0) f = 0; else if (f > 1) f = 1;
                double t = theta[j] + (theta[j + 1] - theta[j]) * f;
                sx[k] = Math.Pow(Math.Cos(t), e);
                sy[k] = Math.Pow(Math.Sin(t), e);
            }

            // 3) 每段三次 Hermite：单位切向量 × 弦长/3
            var data = new float[Segments * 8];
            for (int k = 0; k < Segments; k++)
            {
                double ax = sx[k], ay = sy[k];
                double bx = sx[k + 1], by = sy[k + 1];
                double chord = Math.Sqrt((bx - ax) * (bx - ax) + (by - ay) * (by - ay));

                double t0x, t0y, t1x, t1y;
                Tangent(sx, sy, k, out t0x, out t0y);
                Tangent(sx, sy, k + 1, out t1x, out t1y);

                int o = k * 8;
                data[o + 0] = (float)ax;
                data[o + 1] = (float)ay;
                data[o + 2] = (float)(ax + t0x * chord / 3.0);
                data[o + 3] = (float)(ay + t0y * chord / 3.0);
                data[o + 4] = (float)(bx - t1x * chord / 3.0);
                data[o + 5] = (float)(by - t1y * chord / 3.0);
                data[o + 6] = (float)bx;
                data[o + 7] = (float)by;
            }

            // 4) 量误差：每段 256 个采样点，算 |q|_n − 1（该式梯度模长在 1 附近，等价法向距离）
            double worst = 0.0;
            for (int k = 0; k < Segments; k++)
            {
                int o = k * 8;
                for (int s = 0; s <= 256; s++)
                {
                    double t = s / 256.0;
                    double u = 1.0 - t;
                    double x = u * u * u * data[o] + 3 * u * u * t * data[o + 2]
                               + 3 * u * t * t * data[o + 4] + t * t * t * data[o + 6];
                    double y = u * u * u * data[o + 1] + 3 * u * u * t * data[o + 3]
                               + 3 * u * t * t * data[o + 5] + t * t * t * data[o + 7];
                    double f = Math.Pow(Math.Pow(Math.Abs(x), Exponent) + Math.Pow(Math.Abs(y), Exponent),
                        1.0 / Exponent) - 1.0;
                    if (Math.Abs(f) > worst) worst = Math.Abs(f);
                }
            }
            error = (float)worst;
            return data;
        }

        /// <summary>第 k 个角点处的单位切向量（首尾用单侧差分，曲线在端点是竖直/水平切线）。</summary>
        private static void Tangent(double[] sx, double[] sy, int k,
            out double tx, out double ty)
        {
            double ax, ay, bx, by;
            if (k == 0)
            {
                ax = sx[0]; ay = sy[0];
                bx = sx[1]; by = sy[1];
            }
            else if (k == Segments)
            {
                ax = sx[Segments]; ay = sy[Segments];
                bx = sx[Segments - 1]; by = sy[Segments - 1];
                double dx0 = ax - bx, dy0 = ay - by;
                double len0 = Math.Sqrt(dx0 * dx0 + dy0 * dy0);
                tx = dx0 / len0; ty = dy0 / len0;
                return;
            }
            else
            {
                ax = sx[k + 1]; ay = sy[k + 1];
                bx = sx[k - 1]; by = sy[k - 1];
            }
            double dx = ax - bx, dy = ay - by;
            double len = Math.Sqrt(dx * dx + dy * dy);
            if (len < 1e-9) { tx = 0; ty = 1; return; }
            tx = dx / len; ty = dy / len;
        }

        // ------------------------------------------------------------------ 路径

        /// <summary>任意半径下的最大径向误差（px）。验收要求 &lt; 0.3。</summary>
        public static float ErrorAt(float radius)
        {
            return UnitError * radius;
        }

        /// <summary>内层半径 = 外层半径 − 层间距；超过高度一半按胶囊封顶。</summary>
        public static float Concentric(float outer, float inset, float height)
        {
            float r = outer - inset;
            float cap = height / 2f;
            if (r > cap) r = cap;
            if (r < 0f) r = 0f;
            return r;
        }

        /// <summary>超椭圆圆角矩形。r 会被夹到 min(w,h)/2。</summary>
        public static GraphicsPath Rect(float x, float y, float w, float h, float r)
        {
            var path = new GraphicsPath();
            if (w <= 0f || h <= 0f)
            {
                path.AddRectangle(new RectangleF(x, y, Math.Max(0f, w), Math.Max(0f, h)));
                return path;
            }

            float capX = w / 2f, capY = h / 2f;
            float cap = capX < capY ? capX : capY;
            if (r >= cap - 0.01f)
            {
                // 半径撞到高度一半：这是胶囊，端头必须是真半圆而不是 n=5 的超椭圆角。
                // 超椭圆在 r=h/2 时四个「角」在中线相接，画出来是圆角方块（8px 的圆点看着像方点），
                // 所以这里改走同一工厂的胶囊分支。
                AddCapsule(path, x, y, w, h);
                return path;
            }
            if (r > cap) r = cap;
            if (r < 0.05f)
            {
                path.AddRectangle(new RectangleF(x, y, w, h));
                return path;
            }

            path.StartFigure();
            // 上边（左 → 右）
            path.AddLine(x + r, y, x + w - r, y);
            // 右上角：从上端点走到右端点
            AddCorner(path, x + w - r, y + r, r, true, +1, -1);
            path.AddLine(x + w, y + r, x + w, y + h - r);
            AddCorner(path, x + w - r, y + h - r, r, false, +1, +1);
            path.AddLine(x + w - r, y + h, x + r, y + h);
            AddCorner(path, x + r, y + h - r, r, true, -1, +1);
            path.AddLine(x, y + h - r, x, y + r);
            AddCorner(path, x + r, y + r, r, false, -1, -1);
            path.CloseFigure();
            return path;
        }

        /// <summary>胶囊：半径 = 高的一半，走同一个工厂。</summary>
        public static GraphicsPath Capsule(float x, float y, float w, float h)
        {
            return Rect(x, y, w, h, Math.Min(w, h) / 2f);
        }

        /// <summary>
        /// 9.22 进度填充块：<b>行形状</b>按 x + cutW 竖直截断，左端两个角与行共用同一条曲线。
        ///
        /// 为什么不是「SetClip(行) 再填一个圆角块」：GDI+ 的裁剪是二值掩膜（SmoothingMode 管不到
        /// 裁剪），行路径在圆角处有 1px 的抗锯齿过渡带；裁剪把填充自己的抗锯齿边裁掉之后，过渡带里
        /// 只剩行底色的部分覆盖 —— 那就是用户看到的「灰月牙」。这里改成几何截断：填充的边界与行
        /// 边界是同一条扁折线（Flatten 0.02px），两边的覆盖率逐像素相同，叠出来就不会露底色。
        ///
        /// rRight = 0 → 右端直角竖切（部署形态）；rRight &gt; 0 → 右端加圆角帽（只给对照样张用）。
        /// </summary>
        public static GraphicsPath Bar(float x, float y, float wFull, float h, float r,
            float cutW, float rRight)
        {
            var path = new GraphicsPath();
            path.FillMode = FillMode.Winding;   // 右端帽与直段重叠时必须并集，不能 even-odd 挖洞
            if (cutW <= 0.05f || wFull <= 0f || h <= 0f) return path;

            using (var row = Rect(x, y, wFull, h, r))
            {
                PointF[] poly = FlattenDense(row);

                if (rRight <= 0.05f)
                {
                    List<PointF> body = ClipAxis(poly, x + cutW, true);
                    if (body.Count >= 3) path.AddPolygon(body.ToArray());
                    return path;
                }

                float rCap = Math.Min(rRight, h / 2f);
                if (2f * rCap > cutW + 0.01f)
                {
                    // 9.24：帽直径比填充宽度还大 —— 放不下一整只「行端」。
                    // 部署行为（NarrowCapClamp = false）：退回行自身的直角截断。
                    // 实测（8%，fillW = 24 < 2r = 48）：把 r 压到 cutW/2 会得到一只 24×46 的
                    // 行内小胶囊，上下各露 5 DIP 行底色 —— 就是用户两次点名的「灰月牙」回来了。
                    // 硬塞 r = 24（不压）则帽比行宽、蓝色溢出到行圆角之外。三条路只有直角截断是干净的。
                    if (!NarrowCapClamp)
                    {
                        List<PointF> solo = ClipAxis(poly, x + cutW, true);
                        if (solo.Count >= 3) path.AddPolygon(solo.ToArray());
                        return path;
                    }
                    rCap = Math.Min(rRight, Math.Min(cutW, h) / 2f);
                }

                float cutX = x + cutW - rCap;
                List<PointF> straight = ClipAxis(poly, cutX, true);

                // 帽 = 一个「右端圆角 = rCap」的块，其右端切点刚好落在 cutX = cutW - rCap 上，
                // 所以直段在 cutX 处是满高、帽在同一 x 处也是满高 —— 两边严丝合缝。
                // 宽度取 2rCap + 2 是刻意的：Rect 在 r = min(w,h)/2 时会走胶囊分支，那条路径
                // 内部带弦（AddLine 从当前点连过去），被 ClipAxis 切开后多出 (cutX,24) 这类弦交点，
                // 缝进外轮廓就是一个缺口（02:29 的 62% 图就是这么坏的）。+2 让它走超椭圆分支。
                using (var endShape = Rect(x + cutW - 2f * rCap - 2f, y, 2f * rCap + 2f, h, rCap))
                {
                    List<PointF> cap = ClipAxis(FlattenDense(endShape), cutX, false);

                    // 9.24：把「直段 + 帽」缝成一条闭合多边形。
                    // 分成两个子路径时填充看不出来（Winding 求并），但 1px 内描边会沿着接缝
                    // 那条「本该被盖住」的竖直边描一道 —— 62% 的 2× 图上就是一条穿帽的深线。
                    // 缝成一条之后填充与描边都只有一个外轮廓，接缝不存在。
                    List<PointF> merged = UnionAtCut(straight, cap, cutX, y, y + h);
                    if (merged != null && merged.Count >= 3) path.AddPolygon(merged.ToArray());
                    else
                    {
                        if (straight.Count >= 3) path.AddPolygon(straight.ToArray());
                        if (cap.Count >= 3) path.AddPolygon(cap.ToArray());
                    }
                }
            }
            return path;
        }

        /// <summary>稠密折线化（0.02px 容差，远小于 1 设备像素）。</summary>
        private static PointF[] FlattenDense(GraphicsPath source)
        {
            using (var copy = (GraphicsPath)source.Clone())
            {
                copy.Flatten(null, 0.02f);
                return copy.PathPoints;
            }
        }

        /// <summary>半平面裁剪：keepLeft = true 保留 x ≤ cut，false 保留 x ≥ cut（Sutherland–Hodgman）。</summary>
        private static List<PointF> ClipAxis(PointF[] poly, float cut, bool keepLeft)
        {
            var outp = new List<PointF>(poly.Length + 4);
            for (int i = 0; i < poly.Length; i++)
            {
                PointF a = poly[i], b = poly[(i + 1) % poly.Length];
                bool ain = keepLeft ? a.X <= cut : a.X >= cut;
                bool bin = keepLeft ? b.X <= cut : b.X >= cut;
                if (ain) outp.Add(a);
                if (ain != bin && Math.Abs(b.X - a.X) > 1e-6f)
                    outp.Add(new PointF(cut, a.Y + (b.Y - a.Y) * (cut - a.X) / (b.X - a.X)));
            }
            return outp;
        }

        /// <summary>
        /// 把「被 x = cutX 截断的直段」与「右半帽」缝成同一条闭合多边形。
        ///
        /// 前提：两个多边形都恰好经过 (cutX, yTop) 与 (cutX, yBot) 两个切点，且切线本身不贡献
        /// 中间顶点 —— 于是「沿切线直达」的那条链只有两个端点是可识别的，另一条链就是外轮廓。
        /// 拼法：直段的外轮廓（上切点 → 下切点）+ 帽的外轮廓（下切点 → 上切点），去掉重复端点。
        /// 失败（找不到切点 / 退化）返回 null，由调用方退回两条子路径的老做法。
        /// </summary>
        private static List<PointF> UnionAtCut(List<PointF> body, List<PointF> cap,
            float cutX, float yTop, float yBot)
        {
            if (body == null || cap == null || body.Count < 3 || cap.Count < 3) return null;
            int bTop = NearestCut(body, cutX, yTop), bBot = NearestCut(body, cutX, yBot);
            int cTop = NearestCut(cap, cutX, yTop), cBot = NearestCut(cap, cutX, yBot);
            if (bTop < 0 || bBot < 0 || cTop < 0 || cBot < 0 || bTop == bBot || cTop == cBot)
                return null;

            List<PointF> outerBody = OuterChain(body, bTop, bBot);
            List<PointF> outerCap = OuterChain(cap, cTop, cBot);
            if (outerBody == null || outerCap == null) return null;

            // 直段链固定成「上 → 下」，帽链必须从下切点接到上切点才能闭合
            if (Math.Abs(outerBody[0].Y - yTop) > 0.05f) outerBody.Reverse();
            if (Math.Abs(outerCap[outerCap.Count - 1].Y - yBot) < 0.05f) outerCap.Reverse();

            var outp = new List<PointF>(outerBody.Count + outerCap.Count);
            outp.AddRange(outerBody);
            for (int i = 1; i < outerCap.Count - 1; i++) outp.Add(outerCap[i]);
            return outp;
        }

        /// <summary>在 poly 里找最接近 (cutX, y) 的顶点下标；超出 0.3px 视为不存在。</summary>
        private static int NearestCut(List<PointF> poly, float cutX, float y)
        {
            int best = -1;
            float bestD = 0.09f;   // 0.3px²
            for (int i = 0; i < poly.Count; i++)
            {
                float dx = poly[i].X - cutX, dy = poly[i].Y - y;
                float d = dx * dx + dy * dy;
                if (d < bestD) { bestD = d; best = i; }
            }
            return best;
        }

        /// <summary>从 i 沿顶点序走到 j（含两端）。</summary>
        private static List<PointF> WalkChain(List<PointF> poly, int i, int j)
        {
            var r = new List<PointF>();
            int n = poly.Count, k = i;
            r.Add(poly[k]);
            while (k != j)
            {
                k = (k + 1) % n;
                r.Add(poly[k]);
                if (r.Count > n + 1) break;
            }
            return r;
        }

        /// <summary>两条链里取外轮廓那条：切线那段没有中间顶点，点数多的才是外轮廓。</summary>
        private static List<PointF> OuterChain(List<PointF> poly, int a, int b)
        {
            List<PointF> forward = WalkChain(poly, a, b);
            List<PointF> backward = WalkChain(poly, b, a);
            if (forward.Count == backward.Count) return null;
            return forward.Count > backward.Count ? forward : backward;
        }

        /// <summary>胶囊 / 正圆：端头是真半圆（四段三次贝塞尔，k = 0.5522847）。</summary>
        private static void AddCapsule(GraphicsPath path, float x, float y, float w, float h)
        {
            path.StartFigure();
            if (Math.Abs(w - h) < 0.02f)
            {
                AddCircle(path, x + w / 2f, y + h / 2f, Math.Min(w, h) / 2f);
                path.CloseFigure();
                return;
            }
            if (w > h)
            {
                float r = h / 2f;
                path.AddArc(x, y, h, h, 90f, 180f);
                path.AddLine(x + r, y + h, x + w - r, y + h);
                path.AddArc(x + w - h, y, h, h, 270f, 180f);
                path.AddLine(x + w - r, y, x + r, y);
            }
            else
            {
                float r = w / 2f;
                path.AddArc(x, y, w, w, 180f, 180f);
                path.AddLine(x, y + r, x, y + h - r);
                path.AddArc(x, y + h - w, w, w, 0f, 180f);
                path.AddLine(x + w, y + h - r, x + w, y + r);
            }
            path.CloseFigure();
        }

        private static void AddCircle(GraphicsPath path, float cx, float cy, float r)
        {
            const float K = 0.5522847498f;
            float k = r * K;
            path.AddBezier(cx, cy - r, cx + k, cy - r, cx + r, cy - k, cx + r, cy);
            path.AddBezier(cx + r, cy, cx + r, cy + k, cx + k, cy + r, cx, cy + r);
            path.AddBezier(cx, cy + r, cx - k, cy + r, cx - r, cy + k, cx - r, cy);
            path.AddBezier(cx - r, cy, cx - r, cy - k, cx - k, cy - r, cx, cy - r);
        }

        /// <summary>
        /// 追加四分之一超椭圆。swap 决定 (u,v) 是否互换，sxSign/sySign 是象限符号。
        /// 单位角从 (1,0) 走到 (0,1)，所以：
        ///   TR  swap=true   sx=+1 sy=-1   (cx+rv, cy-ru)
        ///   BR  swap=false  sx=+1 sy=+1   (cx+ru, cy+rv)
        ///   BL  swap=true   sx=-1 sy=+1   (cx-rv, cy+ru)
        ///   TL  swap=false  sx=-1 sy=-1   (cx-ru, cy-rv)
        /// sy 由「上角/下角」决定，与 sx 无关——早先用一个布尔同时推两者，BR 与 TL 的 y 符号会翻错。
        /// </summary>
        private static void AddCorner(GraphicsPath path, float cx, float cy, float r,
            bool swap, int sxSign, int sySign)
        {
            float sx = sxSign > 0 ? r : -r;
            float sy = sySign > 0 ? r : -r;
            for (int k = 0; k < Segments; k++)
            {
                int o = k * 8;
                path.AddBezier(
                    Map(cx, cy, sx, sy, swap, Unit[o + 0], Unit[o + 1]),
                    Map(cx, cy, sx, sy, swap, Unit[o + 2], Unit[o + 3]),
                    Map(cx, cy, sx, sy, swap, Unit[o + 4], Unit[o + 5]),
                    Map(cx, cy, sx, sy, swap, Unit[o + 6], Unit[o + 7]));
            }
        }

        private static PointF Map(float cx, float cy, float sx, float sy, bool swap, float u, float v)
        {
            float a = swap ? v : u;
            float b = swap ? u : v;
            return new PointF(cx + sx * a, cy + sy * b);
        }
    }
}

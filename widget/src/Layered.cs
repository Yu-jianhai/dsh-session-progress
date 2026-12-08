// 分层窗口合成层。
//
// 为什么要它：卡片要 48 DIP 的**抗锯齿**圆角，而 SetWindowRgn / color-key 只能给出硬锯齿；
// DWM 的 DWMWCP_ROUND 又不给点值（且只作用于有系统外框的窗口）。所以自己画：
//
//   1) 内容层 —— 32bppRgb 不透明位图，GDI+ 正常画（能保留 ClearType 子像素抗锯齿）；
//   2) 蒙版   —— 把卡片圆角矩形填进 32bppRgb 后读 R 通道，得到逐像素覆盖率 a；
//   3) 阴影   —— 蒙版做 3 遍盒式模糊、下移 ShadowOffset，乘强度得 s；
//   4) 合成   —— 卡片 over 阴影：aOut = a + s*(1-a)，premul = C*a + Cs*s*(1-a)，
//                写成预乘 BGRA 交给 UpdateLayeredWindow(ULW_ALPHA)。
//
// 卡片因此可以贴着窗口内的透明边画阴影：窗口矩形 = 卡片 + 2×ShadowMargin，
// 四边内距从卡片 bbox（alpha=255 区域）量，而不是从窗口矩形量。
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace DshWidget
{
    internal static class Layered
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct SIZE
        {
            public int Cx;
            public int Cy;
            public SIZE(int cx, int cy) { Cx = cx; Cy = cy; }
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct BLENDFUNCTION
        {
            public byte BlendOp;
            public byte BlendFlags;
            public byte SourceConstantAlpha;
            public byte AlphaFormat;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct BITMAPINFOHEADER
        {
            public int biSize;
            public int biWidth;
            public int biHeight;
            public short biPlanes;
            public short biBitCount;
            public int biCompression;
            public int biSizeImage;
            public int biXPelsPerMeter;
            public int biYPelsPerMeter;
            public int biClrUsed;
            public int biClrImportant;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct BITMAPINFO
        {
            public BITMAPINFOHEADER Header;
            public int Colors;   // BI_RGB + 32bpp 时不使用，但结构体要给位
        }

        public const int ULW_ALPHA = 0x02;
        public const byte AC_SRC_OVER = 0x00;
        public const byte AC_SRC_ALPHA = 0x01;

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr screenDc, IntPtr dstPoint,
            ref SIZE size, IntPtr srcDc, ref W.POINT srcPoint, int colorKey,
            ref BLENDFUNCTION blend, int flags);

        [DllImport("gdi32.dll", SetLastError = true)]
        public static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFO info, uint usage,
            out IntPtr bits, IntPtr section, uint offset);

        // ---------------------------------------------------------------- 光标 / 滚轮 / 鼠标钩子

        public const int WH_MOUSE_LL = 14;
        public const int WM_MOUSEWHEEL = 0x020A;
        public const int WM_MOUSELEAVE = 0x02A3;
        public const int TME_LEAVE = 0x00000002;
        public const int IDC_HAND = 32649;
        public const int VK_CONTROL = 0x11;

        [StructLayout(LayoutKind.Sequential)]
        public struct TRACKMOUSEEVENT
        {
            public int cbSize;
            public int dwFlags;
            public IntPtr hwndTrack;
            public int dwHoverTime;
        }

        public delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool TrackMouseEvent(ref TRACKMOUSEEVENT tme);

        [DllImport("user32.dll")]
        public static extern IntPtr SetCursor(IntPtr cursor);

        [DllImport("user32.dll")]
        public static extern IntPtr LoadCursor(IntPtr instance, IntPtr name);

        [DllImport("user32.dll")]
        public static extern short GetAsyncKeyState(int key);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr SetWindowsHookEx(int idHook, HookProc proc, IntPtr module, uint threadId);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool UnhookWindowsHookEx(IntPtr hook);

        [DllImport("user32.dll")]
        public static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);
    }

    /// <summary>
    /// 一张分层窗口用的画布：内容位图 + 蒙版 + 阴影 + 预乘像素 + DIB。
    /// 只在尺寸/缩放/DPI 变化时重建蒙版与 DIB；每帧只重读内容层再合成。
    /// </summary>
    internal sealed class LayeredSurface : IDisposable
    {
        private int _w, _h;
        private float _scale = -1f;
        private float _radius = -1f;
        private RectangleF _card;
        private float _blur;
        private float _offset;
        private float _strength = 0.42f;

        private Bitmap _content;
        private Graphics _contentGraphics;
        private float[] _mask;
        private float[] _shadow;
        private float[] _scratch;
        private byte[] _contentPixels;
        private byte[] _pixels;
        private byte[] _maskBits;
        private int[] _solidL;     // 每行覆盖率 = 255 的第一列（-1 = 该行没有实心区）
        private int[] _solidR;

        private IntPtr _screenDc;
        private IntPtr _memDc;
        private IntPtr _dib;
        private IntPtr _dibBits;
        private IntPtr _oldBitmap;

        public int Width { get { return _w; } }
        public int Height { get { return _h; } }
        public Graphics ContentGraphics { get { return _contentGraphics; } }

        /// <summary>内容层位图本身（不透明 32bppRgb，alpha 由蒙版在 Compose 时给）。</summary>
        public Bitmap ContentBitmap { get { return _content; } }

        /// <summary>尺寸/缩放不变时是空操作；变了一次性重建内容层、蒙版、阴影与 DIB。</summary>
        public void Prepare(int width, int height, float scale, RectangleF card, float radius,
            float blur, float offset, float strength)
        {
            if (_content != null && width == _w && height == _h
                && Math.Abs(scale - _scale) < 0.0001f && Math.Abs(radius - _radius) < 0.0001f
                && Math.Abs(blur - _blur) < 0.0001f && Math.Abs(offset - _offset) < 0.0001f
                && Math.Abs(strength - _strength) < 0.0001f
                && card == _card)
                return;

            ReleaseSurface();

            _w = width; _h = height; _scale = scale; _radius = radius; _blur = blur; _offset = offset;
            _strength = strength;
            _card = card;

            int count = _w * _h;
            _mask = new float[count];
            _shadow = new float[count];
            _scratch = new float[count];
            _contentPixels = new byte[count * 4];
            _pixels = new byte[count * 4];
            _maskBits = new byte[count * 4];

            _content = new Bitmap(_w, _h, PixelFormat.Format32bppRgb);
            _contentGraphics = Graphics.FromImage(_content);
            _contentGraphics.SmoothingMode = SmoothingMode.AntiAlias;
            _contentGraphics.PixelOffsetMode = PixelOffsetMode.Half;

            BuildMask();
            BuildShadow();
            EnsureDib();
        }

        /// <summary>把圆角矩形填进临时位图，读回逐像素覆盖率（0..1）。</summary>
        private void BuildMask()
        {
            using (var bmp = new Bitmap(_w, _h, PixelFormat.Format32bppRgb))
            {
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.PixelOffsetMode = PixelOffsetMode.Half;
                    g.Clear(Color.Black);
                    using (var path = Paint.RoundRect(_card.X, _card.Y, _card.Width, _card.Height, _radius))
                    using (var brush = new SolidBrush(Color.White))
                        g.FillPath(brush, path);
                }

                BitmapData data = bmp.LockBits(new Rectangle(0, 0, _w, _h),
                    ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
                try
                {
                    Marshal.Copy(data.Scan0, _maskBits, 0, _maskBits.Length);
                }
                finally
                {
                    bmp.UnlockBits(data);
                }
            }

            int n = _w * _h;
            for (int i = 0; i < n; i++)
                _mask[i] = _maskBits[i * 4] / 255f;   // BGRX：R 在低字节

            // 卡片内部覆盖率恒为 255：这些像素 Compose 时只是「内容原样 + alpha 255」，
            // 逐行记下实心区间，合成时直接拷字节，跳过整片浮点运算（圆角外仍是通用路径）。
            _solidL = new int[_h];
            _solidR = new int[_h];
            for (int y = 0; y < _h; y++)
            {
                int row = y * _w;
                int l = -1, r = -1;
                for (int x = 0; x < _w; x++)
                {
                    if (_mask[row + x] >= 0.999f) { if (l < 0) l = x; r = x; }
                }
                _solidL[y] = l;
                _solidR[y] = r;
            }
        }

        /// <summary>阴影 = 蒙版模糊、向下位移 ShadowOffset，再做一次软衰减。</summary>
        private void BuildShadow()
        {
            int n = _w * _h;
            Array.Copy(_mask, _shadow, n);

            int radius = (int)Math.Round(_blur);
            if (radius < 1) radius = 1;
            for (int pass = 0; pass < 3; pass++)
            {
                BlurHorizontal(_shadow, _scratch, _w, _h, radius);
                BlurVertical(_scratch, _shadow, _w, _h, radius);
            }

            int dy = (int)Math.Round(_offset);
            if (dy > 0)
            {
                for (int y = _h - 1; y >= 0; y--)
                {
                    int src = y - dy;
                    for (int x = 0; x < _w; x++)
                    {
                        int i = y * _w + x;
                        _shadow[i] = src >= 0 ? _shadow[src * _w + x] : 0f;
                    }
                }
            }
            else if (dy < 0)
            {
                int up = -dy;
                for (int y = 0; y < _h; y++)
                {
                    int src = y + up;
                    for (int x = 0; x < _w; x++)
                    {
                        int i = y * _w + x;
                        _shadow[i] = src < _h ? _shadow[src * _w + x] : 0f;
                    }
                }
            }
        }

        private static void BlurHorizontal(float[] src, float[] dst, int w, int h, int radius)
        {
            int span = radius * 2 + 1;
            for (int y = 0; y < h; y++)
            {
                int row = y * w;
                float sum = 0f;
                for (int k = -radius; k <= radius; k++)
                    sum += src[row + Clamp(k, 0, w - 1)];
                for (int x = 0; x < w; x++)
                {
                    dst[row + x] = sum / span;
                    sum -= src[row + Clamp(x - radius, 0, w - 1)];
                    sum += src[row + Clamp(x + radius + 1, 0, w - 1)];
                }
            }
        }

        private static void BlurVertical(float[] src, float[] dst, int w, int h, int radius)
        {
            int span = radius * 2 + 1;
            for (int x = 0; x < w; x++)
            {
                float sum = 0f;
                for (int k = -radius; k <= radius; k++)
                    sum += src[Clamp(k, 0, h - 1) * w + x];
                for (int y = 0; y < h; y++)
                {
                    dst[y * w + x] = sum / span;
                    sum -= src[Clamp(y - radius, 0, h - 1) * w + x];
                    sum += src[Clamp(y + radius + 1, 0, h - 1) * w + x];
                }
            }
        }

        private static int Clamp(int v, int lo, int hi)
        {
            if (v < lo) return lo;
            if (v > hi) return hi;
            return v;
        }

        /// <summary>
        /// 读内容层 → 按蒙版/阴影合成为预乘 BGRA。
        /// 阴影色是纯黑，强度 0.42；两遍叠加用 source-over。
        /// </summary>
        public void Compose()
        {
            Compose(true);
        }

        /// <summary>withShadow=false 时只按蒙版裁形、不叠阴影：几何回读用（阴影会压暗边缘、把 50% 轮廓推外）。</summary>
        public void Compose(bool withShadow)
        {
            BitmapData data = _content.LockBits(new Rectangle(0, 0, _w, _h),
                ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
            try
            {
                Marshal.Copy(data.Scan0, _contentPixels, 0, _contentPixels.Length);
            }
            finally
            {
                _content.UnlockBits(data);
            }

            float ShadowStrength = _strength;   // 9.23：浅色档 0.16、深色档 0.42（原来写死 0.42）
            for (int y = 0; y < _h; y++)
            {
                int row = y * _w;
                int l = _solidL[y];
                int r = _solidR[y];
                int x = 0;
                if (l >= 0)
                {
                    for (; x < l; x++) EdgePixel(row + x, withShadow, ShadowStrength);
                    // 实心区：a = 1，阴影被完全盖住，输出就是内容层本身
                    for (; x <= r; x++)
                    {
                        int o = (row + x) * 4;
                        _pixels[o] = _contentPixels[o];
                        _pixels[o + 1] = _contentPixels[o + 1];
                        _pixels[o + 2] = _contentPixels[o + 2];
                        _pixels[o + 3] = 255;
                    }
                }
                for (; x < _w; x++) EdgePixel(row + x, withShadow, ShadowStrength);
            }
        }

        /// <summary>圆角边缘 + 阴影环上的单像素合成（原来的全帧逻辑，只是改成按需调用）。</summary>
        private void EdgePixel(int i, bool withShadow, float shadowStrength)
        {
            int o = i * 4;
            float a = _mask[i];
            float s = withShadow ? _shadow[i] * shadowStrength : 0f;
            if (s > 1f) s = 1f;
            if (s < 0f) s = 0f;

            if (a >= 0.999f)
            {
                _pixels[o] = _contentPixels[o];
                _pixels[o + 1] = _contentPixels[o + 1];
                _pixels[o + 2] = _contentPixels[o + 2];
                _pixels[o + 3] = 255;
                return;
            }
            if (a <= 0f && s <= 0f)
            {
                _pixels[o] = 0; _pixels[o + 1] = 0; _pixels[o + 2] = 0; _pixels[o + 3] = 0;
                return;
            }

            float wShadow = s * (1f - a);
            float aOut = a + wShadow;
            float b = _contentPixels[o] * a;
            float gr = _contentPixels[o + 1] * a;
            float r = _contentPixels[o + 2] * a;

            _pixels[o] = ClampByte(b);
            _pixels[o + 1] = ClampByte(gr);
            _pixels[o + 2] = ClampByte(r);
            _pixels[o + 3] = ClampByte(aOut * 255f);
        }

        private static byte ClampByte(float v)
        {
            if (v <= 0f) return 0;
            if (v >= 255f) return 255;
            return (byte)(v + 0.5f);
        }

        private void EnsureDib()
        {
            if (_dib != IntPtr.Zero && _dibWidth == _w && _dibHeight == _h) return;
            ReleaseDib();

            _screenDc = W.GetDC(IntPtr.Zero);
            _memDc = W.CreateCompatibleDC(_screenDc);

            var info = new Layered.BITMAPINFO();
            info.Header.biSize = Marshal.SizeOf(typeof(Layered.BITMAPINFOHEADER));
            info.Header.biWidth = _w;
            info.Header.biHeight = -_h;      // 负数 = 自上而下，与 GDI+ 的扫描行序一致
            info.Header.biPlanes = 1;
            info.Header.biBitCount = 32;
            info.Header.biCompression = 0;   // BI_RGB

            IntPtr bits;
            _dib = Layered.CreateDIBSection(_memDc, ref info, 0, out bits, IntPtr.Zero, 0);
            _dibBits = bits;
            if (_dib != IntPtr.Zero && _dibBits != IntPtr.Zero)
                _oldBitmap = W.SelectObject(_memDc, _dib);

            _dibWidth = _w;
            _dibHeight = _h;
        }

        private int _dibWidth, _dibHeight;

        /// <summary>把当前预乘像素贴到窗口。位置不动，只管内容和尺寸。</summary>
        public bool Push(IntPtr hwnd)
        {
            EnsureDib();
            if (_dib == IntPtr.Zero || _dibBits == IntPtr.Zero) return false;

            Marshal.Copy(_pixels, 0, _dibBits, _pixels.Length);

            var size = new Layered.SIZE(_w, _h);
            var src = new W.POINT();
            var blend = new Layered.BLENDFUNCTION();
            blend.BlendOp = Layered.AC_SRC_OVER;
            blend.BlendFlags = 0;
            blend.SourceConstantAlpha = 255;
            blend.AlphaFormat = Layered.AC_SRC_ALPHA;

            // dstPoint 传 NULL：只换内容与尺寸，窗口位置由 SetWindowPos 负责
            return Layered.UpdateLayeredWindow(hwnd, _screenDc, IntPtr.Zero, ref size,
                _memDc, ref src, 0, ref blend, Layered.ULW_ALPHA);
        }

        /// <summary>给 --render-png 用：把同一份预乘像素存成 PNG（与真窗口同源）。</summary>
        public Bitmap Snapshot()
        {
            var bmp = new Bitmap(_w, _h, PixelFormat.Format32bppPArgb);
            BitmapData data = bmp.LockBits(new Rectangle(0, 0, _w, _h),
                ImageLockMode.WriteOnly, PixelFormat.Format32bppPArgb);
            try
            {
                Marshal.Copy(_pixels, 0, data.Scan0, _pixels.Length);
            }
            finally
            {
                bmp.UnlockBits(data);
            }
            return bmp;
        }

        private void ReleaseDib()
        {
            if (_memDc != IntPtr.Zero)
            {
                if (_oldBitmap != IntPtr.Zero) W.SelectObject(_memDc, _oldBitmap);
                W.DeleteDC(_memDc);
            }
            if (_dib != IntPtr.Zero) W.DeleteObject(_dib);

            if (_screenDc != IntPtr.Zero) W.ReleaseDC(IntPtr.Zero, _screenDc);

            _memDc = IntPtr.Zero;
            _dib = IntPtr.Zero;
            _dibBits = IntPtr.Zero;
            _oldBitmap = IntPtr.Zero;
            _screenDc = IntPtr.Zero;
            _dibWidth = 0;
            _dibHeight = 0;
        }

        private void ReleaseSurface()
        {
            ReleaseDib();
            if (_contentGraphics != null) _contentGraphics.Dispose();
            if (_content != null) _content.Dispose();
            _contentGraphics = null;
            _content = null;
            _mask = null;
            _shadow = null;
            _scratch = null;
            _contentPixels = null;
            _pixels = null;
            _maskBits = null;
            _solidL = null;
            _solidR = null;
        }

        public void Dispose()
        {
            ReleaseSurface();
        }
    }

    /// <summary>
    /// 光标在卡片上时才挂的低级鼠标钩子。
    /// 窗口是 WS_EX_NOACTIVATE，永远拿不到焦点，WM_MOUSEWHEEL 根本不会来；
    /// 只有 WH_MOUSE_LL 能看见「Ctrl + 滚轮」这一次输入。挂得越短越好：离开就卸。
    /// </summary>
    internal sealed class WheelHook : IDisposable
    {
        private Layered.HookProc _proc;
        private IntPtr _hook = IntPtr.Zero;
        public Func<int, bool> OnWheel;

        public bool Installed { get { return _hook != IntPtr.Zero; } }

        public WheelHook()
        {
            _proc = Callback;   // 必须留住委托实例，否则被 GC 后钩子会回调到野指针
        }

        public bool Install()
        {
            if (_hook != IntPtr.Zero) return true;
            _hook = Layered.SetWindowsHookEx(Layered.WH_MOUSE_LL, _proc, IntPtr.Zero, 0);
            return _hook != IntPtr.Zero;
        }

        public void Uninstall()
        {
            if (_hook == IntPtr.Zero) return;
            Layered.UnhookWindowsHookEx(_hook);
            _hook = IntPtr.Zero;
        }

        private IntPtr Callback(int code, IntPtr wParam, IntPtr lParam)
        {
            if (code >= 0 && wParam.ToInt32() == Layered.WM_MOUSEWHEEL && OnWheel != null)
            {
                // 钩子拿到的 lParam 是 MSLLHOOKSTRUCT，其 mouseData 低 16 位才是滚轮增量
                int delta = (short)((long)lParam.ToInt64() >> 16);
                try
                {
                    if (OnWheel(delta)) return new IntPtr(1);   // 吞掉，避免喂给别处
                }
                catch (Exception) { }
            }
            return Layered.CallNextHookEx(_hook, code, wParam, lParam);
        }

        public void Dispose()
        {
            Uninstall();
            OnWheel = null;
            _proc = null;
        }
    }
}

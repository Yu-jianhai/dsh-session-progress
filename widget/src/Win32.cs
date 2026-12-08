// DSH 进度小窗 · Win32 原生绘制
// Win32 互操作层：窗口、GDI/GDI+ 缓冲、DWM、托盘、显示器与 DPI。
using System;
using System.Runtime.InteropServices;
using System.Text;

namespace DshWidget
{
    internal static class W
    {
        // ---- 消息
        public const int WM_NULL = 0x0000;
        public const int WM_DESTROY = 0x0002;
        public const int WM_CLOSE = 0x0010;
        public const int WM_PAINT = 0x000F;
        public const int WM_ERASEBKGND = 0x0014;
        public const int WM_SETTINGCHANGE = 0x001A;
        public const int WM_TIMER = 0x0113;
        public const int WM_NCCALCSIZE = 0x0083;
        public const int WM_NCHITTEST = 0x0084;
        public const int WM_DPICHANGED = 0x02E0;
        public const int WM_MOUSEMOVE = 0x0200;
        public const int WM_LBUTTONDOWN = 0x0201;
        public const int WM_LBUTTONUP = 0x0202;
        public const int WM_RBUTTONUP = 0x0205;
        public const int WM_LBUTTONDBLCLK = 0x0203;
        public const int WM_SYSCOMMAND = 0x0112;
        public const int WM_APP = 0x8000;
        public const int WM_TRAY = WM_APP + 1;

        // ---- 样式
        public const int WS_POPUP = unchecked((int)0x80000000);
        public const int WS_VISIBLE = 0x10000000;
        public const int WS_THICKFRAME = 0x00040000;
        public const int WS_CAPTION = 0x00C00000;
        public const int WS_MAXIMIZE = 0x01000000;

        public const int WS_EX_TOOLWINDOW = 0x00000080;
        public const int WS_EX_TOPMOST = 0x00000008;
        public const int WS_EX_NOACTIVATE = 0x08000000;
        public const int WS_EX_LAYERED = 0x00080000;

        public const int GWL_STYLE = -16;
        public const int GWL_EXSTYLE = -20;

        public const int SW_HIDE = 0;
        public const int SW_SHOWNOACTIVATE = 4;
        public const int SW_RESTORE = 9;
        public const int SW_SHOW = 5;

        public const uint SWP_NOSIZE = 0x0001;
        public const uint SWP_NOMOVE = 0x0002;
        public const uint SWP_NOZORDER = 0x0004;
        public const uint SWP_NOACTIVATE = 0x0010;
        public const uint SWP_SHOWWINDOW = 0x0040;

        public const int HTCLIENT = 1;
        public const int HTTRANSPARENT = -1;
        public static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);

        public const int SC_RESTORE = 0xF120;

        // ---- 显示器
        public const uint MONITOR_DEFAULTTONEAREST = 2;

        // ---- 托盘
        public const uint NIM_ADD = 0;
        public const uint NIM_MODIFY = 1;
        public const uint NIM_DELETE = 2;
        public const uint NIF_MESSAGE = 1;
        public const uint NIF_ICON = 2;
        public const uint NIF_TIP = 4;
        public const uint ABM_GETTASKBARPOS = 5;

        public const uint TPM_RIGHTBUTTON = 0x0002;
        public const uint TPM_RETURNCMD = 0x0100;
        public const uint MF_STRING = 0x0000;
        public const uint MF_SEPARATOR = 0x0800;
        public const uint MF_CHECKED = 0x0008;
        public const uint MF_UNCHECKED = 0x0000;
        public const uint MF_POPUP = 0x0010;
        public const uint MF_GRAYED = 0x0001;

        // ---- DWM
        public const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
        public const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
        public const int DWMWA_BORDER_COLOR = 34;
        public const int DWMWCP_ROUND = 2;
        public const int DWMWCP_DONOTROUND = 1;

        // ---- 结构

        [StructLayout(LayoutKind.Sequential)]
        public struct RECT { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        public struct POINT { public int X, Y; }

        [StructLayout(LayoutKind.Sequential)]
        public struct MONITORINFO
        {
            public int cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public uint dwFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct APPBARDATA
        {
            public int cbSize;
            public IntPtr hWnd;
            public uint uCallbackMessage;
            public uint uEdge;
            public RECT rc;
            public IntPtr lParam;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct NOTIFYICONDATA
        {
            public int cbSize;
            public IntPtr hWnd;
            public uint uID;
            public uint uFlags;
            public uint uCallbackMessage;
            public IntPtr hIcon;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
            public uint dwState;
            public uint dwStateMask;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
            public uint uVersion;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
            public uint dwInfoFlags;
            public Guid guidItem;
            public IntPtr hBalloonIcon;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct WNDCLASSEX
        {
            public int cbSize;
            public uint style;
            public IntPtr lpfnWndProc;
            public int cbClsExtra;
            public int cbWndExtra;
            public IntPtr hInstance;
            public IntPtr hIcon;
            public IntPtr hCursor;
            public IntPtr hbrBackground;
            public string lpszMenuName;
            public string lpszClassName;
            public IntPtr hIconSm;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct MSG
        {
            public IntPtr hwnd;
            public uint message;
            public IntPtr wParam;
            public IntPtr lParam;
            public uint time;
            public POINT pt;
        }

        public delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
        public delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr param);

        // ---- user32
        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern ushort RegisterClassEx(ref WNDCLASSEX wc);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr CreateWindowEx(int exStyle, string className, string windowName,
            int style, int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
        [DllImport("user32.dll")]
        public static extern IntPtr DefWindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")]
        public static extern bool DestroyWindow(IntPtr hwnd);
        [DllImport("user32.dll")]
        public static extern bool ShowWindow(IntPtr hwnd, int command);
        [DllImport("user32.dll")]
        public static extern bool IsWindowVisible(IntPtr hwnd);
        [DllImport("user32.dll")]
        public static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll")]
        public static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
        [DllImport("user32.dll")]
        public static extern bool InvalidateRect(IntPtr hwnd, IntPtr rect, bool erase);
        [DllImport("user32.dll")]
        public static extern bool UpdateWindow(IntPtr hwnd);
        [DllImport("user32.dll")]
        public static extern IntPtr BeginPaint(IntPtr hwnd, out PAINTSTRUCT ps);
        [DllImport("user32.dll")]
        public static extern bool EndPaint(IntPtr hwnd, ref PAINTSTRUCT ps);
        [DllImport("user32.dll")]
        public static extern UIntPtr SetTimer(IntPtr hwnd, UIntPtr id, uint elapse, IntPtr proc);
        [DllImport("user32.dll")]
        public static extern bool KillTimer(IntPtr hwnd, UIntPtr id);
        [DllImport("user32.dll")]
        public static extern IntPtr SetCapture(IntPtr hwnd);
        [DllImport("user32.dll")]
        public static extern bool ReleaseCapture();
        [DllImport("user32.dll")]
        public static extern bool GetCursorPos(out POINT point);
        [DllImport("user32.dll")]
        public static extern int GetSystemMetrics(int index);
        [DllImport("user32.dll")]
        public static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")]
        public static extern bool SetForegroundWindow(IntPtr hwnd);
        [DllImport("user32.dll")]
        public static extern bool BringWindowToTop(IntPtr hwnd);
        [DllImport("user32.dll")]
        public static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")]
        public static extern bool IsIconic(IntPtr hwnd);
        [DllImport("user32.dll")]
        public static extern int GetMenuItemCount(IntPtr menu);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int GetMenuString(IntPtr menu, uint item, System.Text.StringBuilder text, int max, uint flags);

        [DllImport("user32.dll")]
        public static extern uint GetMenuState(IntPtr menu, uint item, uint flags);

        /// <summary>把一条菜单项读成「文本 [勾选]」形式，供 --menu-probe 使用。</summary>
        public static string DescribeMenuItem(IntPtr menu, int index, string indent)
        {
            uint state = GetMenuState(menu, (uint)index, 0x400);
            var sb = new System.Text.StringBuilder(256);
            GetMenuString(menu, (uint)index, sb, 256, 0x400);
            string text = sb.ToString();
            if ((state & 0x800) != 0) return indent + "---";
            string marks = "";
            if ((state & 0x8) != 0) marks += " [checked]";
            if ((state & 0x1) != 0) marks += " [grayed]";
            if ((state & 0x10) != 0)
            {
                IntPtr sub = GetSubMenu(menu, index);
                var inner = new System.Text.StringBuilder();
                int n = GetMenuItemCount(sub);
                for (int i = 0; i < n; i++)
                    inner.AppendLine(DescribeMenuItem(sub, i, indent + "    "));
                return indent + text + ":" + Environment.NewLine + inner.ToString().TrimEnd();
            }
            return indent + text + marks;
        }

        [DllImport("user32.dll")]
        public static extern IntPtr GetSubMenu(IntPtr menu, int pos);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern void SwitchToThisWindow(IntPtr hwnd, bool altTab);
        [DllImport("user32.dll")]
        public static extern int GetWindowLong(IntPtr hwnd, int index);
        [DllImport("user32.dll")]
        public static extern int SetWindowLong(IntPtr hwnd, int index, int value);
        [DllImport("user32.dll")]
        public static extern bool EnumWindows(EnumWindowsProc callback, IntPtr param);
        [DllImport("user32.dll")]
        public static extern int GetWindowTextLength(IntPtr hwnd);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int max);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int GetClassName(IntPtr hwnd, StringBuilder name, int count);
        [DllImport("user32.dll")]
        public static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
        [DllImport("user32.dll")]
        public static extern uint GetWindowThreadProcessId(IntPtr hwnd, IntPtr pid);
        [DllImport("kernel32.dll")]
        public static extern uint GetCurrentThreadId();
        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();
        [DllImport("kernel32.dll")]
        private static extern bool SetProcessWorkingSetSize(IntPtr process, IntPtr minimum, IntPtr maximum);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
        [DllImport("kernel32.dll")]
        public static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);
        [DllImport("kernel32.dll")]
        public static extern bool CloseHandle(IntPtr handle);
        public const uint SYNCHRONIZE = 0x00100000;
        public const uint WAIT_OBJECT_0 = 0;

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int RegGetValueW(IntPtr key, string subkey, string value, uint flags, out uint type, ref int data, ref uint size);

        /// <summary>直读注册表 DWORD，不经过 Registry 类（每秒调用一次，避免分配）。</summary>
        public static bool RegDword(IntPtr root, string subkey, string value)
        {
            int data = 0;
            uint size = sizeof(int);
            uint type = 0;
            try
            {
                // RRF_RT_REG_DWORD = 0x10（0x2 是 REG_SZ，用错会直接返回 ERROR_UNSUPPORTED_TYPE，永远判成深色）
                if (RegGetValueW(root, subkey, value, 0x00000010, out type, ref data, ref size) != 0) return false;
            }
            catch (Exception)
            {
                return false;
            }
            return data != 0;
        }

        /// <summary>把驻留页交还系统（私有字节不变，只是工作集变小）；常驻小窗空闲时用。</summary>
        public static void TrimWorkingSet()
        {
            try { SetProcessWorkingSetSize(GetCurrentProcess(), new IntPtr(-1), new IntPtr(-1)); }
            catch (Exception) { }
        }
        [DllImport("user32.dll")]
        public static extern bool AttachThreadInput(uint attach, uint attachTo, bool on);
        [DllImport("user32.dll")]
        public static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
        [DllImport("user32.dll")]
        public static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFO info);
        [DllImport("user32.dll")]
        public static extern uint GetDpiForWindow(IntPtr hwnd);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern bool SystemParametersInfo(uint action, uint param, ref int data, uint winIni);

        /// <summary>SPI_GETCLIENTAREAANIMATION：系统「减少动态效果」开着时返回 0。</summary>
        public static bool SystemAnimations()
        {
            try
            {
                int value = 1;
                if (!SystemParametersInfo(0x1042, 0, ref value, 0)) return true;
                return value != 0;
            }
            catch (Exception) { return true; }
        }
        [DllImport("user32.dll")]
        public static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
        [DllImport("user32.dll")]
        public static extern bool SetProcessDpiAwarenessContext(IntPtr context);
        [DllImport("user32.dll")]
        public static extern bool SetProcessDPIAware();
        [DllImport("shcore.dll")]
        public static extern int SetProcessDpiAwareness(int value);
        [DllImport("user32.dll")]
        public static extern IntPtr LoadCursor(IntPtr instance, IntPtr name);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        public static extern IntPtr GetModuleHandle(string name);
        [DllImport("user32.dll")]
        public static extern int GetMessage(out MSG msg, IntPtr hwnd, uint min, uint max);
        [DllImport("user32.dll")]
        public static extern bool TranslateMessage(ref MSG msg);
        [DllImport("user32.dll")]
        public static extern IntPtr DispatchMessage(ref MSG msg);
        [DllImport("user32.dll")]
        public static extern void PostQuitMessage(int code);
        [DllImport("user32.dll")]
        public static extern bool SetMenuDefaultItem(IntPtr menu, uint item, uint byPos);
        [DllImport("user32.dll")]
        public static extern IntPtr GetDC(IntPtr hwnd);
        [DllImport("user32.dll")]
        public static extern int ReleaseDC(IntPtr hwnd, IntPtr hdc);

        [StructLayout(LayoutKind.Sequential)]
        public struct PAINTSTRUCT
        {
            public IntPtr hdc;
            public bool fErase;
            public RECT rcPaint;
            public bool fRestore;
            public bool fIncUpdate;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)] public byte[] rgbReserved;
        }

        // ---- gdi32
        [DllImport("gdi32.dll")]
        public static extern IntPtr CreateCompatibleDC(IntPtr hdc);
        [DllImport("gdi32.dll")]
        public static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int width, int height);
        [DllImport("gdi32.dll")]
        public static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
        [DllImport("gdi32.dll")]
        public static extern bool DeleteObject(IntPtr obj);
        [DllImport("gdi32.dll")]
        public static extern bool DeleteDC(IntPtr hdc);
        [DllImport("gdi32.dll")]
        public static extern bool BitBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, uint rop);
        public const uint SRCCOPY = 0x00CC0020;

        // ---- shell32
        [DllImport("shell32.dll")]
        public static extern IntPtr SHAppBarMessage(uint message, ref APPBARDATA data);
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        public static extern bool Shell_NotifyIcon(uint message, ref NOTIFYICONDATA data);
        [DllImport("user32.dll")]
        public static extern IntPtr CreatePopupMenu();
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern bool AppendMenu(IntPtr menu, uint flags, UIntPtr id, string text);
        [DllImport("user32.dll")]
        public static extern bool DestroyMenu(IntPtr menu);
        [DllImport("user32.dll")]
        public static extern int TrackPopupMenu(IntPtr menu, uint flags, int x, int y, int reserved, IntPtr hwnd, IntPtr rect);
        [DllImport("user32.dll")]
        public static extern bool CheckMenuRadioItem(IntPtr menu, uint first, uint last, uint check, uint flags);
        [DllImport("user32.dll")]
        public static extern bool EnableMenuItem(IntPtr menu, uint item, uint flags);
        [DllImport("user32.dll")]
        public static extern bool SetCursorPos(int x, int y);
        // 9.23 自检用：把自己发的 WM_SETTINGCHANGE 送进本进程的消息循环
        [DllImport("user32.dll")]
        public static extern IntPtr SendMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

        // ---- dwmapi
        [DllImport("dwmapi.dll")]
        public static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

        // ---- 便捷封装

        public static IntPtr CursorArrow()
        {
            return LoadCursor(IntPtr.Zero, new IntPtr(32512));
        }

        public static string ClassNameOf(IntPtr hwnd)
        {
            var buffer = new StringBuilder(256);
            GetClassName(hwnd, buffer, buffer.Capacity);
            return buffer.ToString();
        }

        public static string TitleOf(IntPtr hwnd)
        {
            int len = GetWindowTextLength(hwnd);
            if (len <= 0) return "";
            var buffer = new StringBuilder(len + 2);
            GetWindowText(hwnd, buffer, buffer.Capacity);
            return buffer.ToString();
        }

        public static void SetDpiAware()
        {
            // per-monitor v2；老系统逐级退到 v1 / system aware。
            try
            {
                if (SetProcessDpiAwarenessContext(new IntPtr(-4))) return;
            }
            catch (Exception) { }
            try
            {
                if (SetProcessDpiAwareness(2) == 0) return;
            }
            catch (Exception) { }
            try { SetProcessDPIAware(); }
            catch (Exception) { }
        }

        public static float ScaleOf(IntPtr hwnd)
        {
            try
            {
                uint dpi = GetDpiForWindow(hwnd);
                if (dpi >= 48) return dpi / 96f;
            }
            catch (Exception) { }
            return 1f;
        }

        public static void CornerRound(IntPtr hwnd)
        {
            try
            {
                int pref = DWMWCP_ROUND;
                DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref pref, 4);
            }
            catch (Exception) { }
        }

        /// <summary>
        /// 关掉 DWM 系统圆角。分层窗口自己画 48 DIP 抗锯齿圆角，
        /// 系统再按 8px 半径裁一刀就会把自绘边和阴影切掉。
        /// </summary>
        public static void CornerNone(IntPtr hwnd)
        {
            try
            {
                int pref = DWMWCP_DONOTROUND;
                DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref pref, 4);
            }
            catch (Exception) { }
        }

        public static void DarkFrame(IntPtr hwnd, bool dark)
        {
            try
            {
                int flag = dark ? 1 : 0;
                DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref flag, 4);
            }
            catch (Exception) { }
        }

        [DllImport("uxtheme.dll", EntryPoint = "#135")]
        private static extern int SetPreferredAppMode(int mode);

        /// <summary>让原生弹出菜单跟着深浅走（2 = ForceDark，0 = 跟随系统）。未公开 API，失败就算了。</summary>
        public static void DarkMenus(bool dark)
        {
            try { SetPreferredAppMode(dark ? 2 : 0); }
            catch (Exception) { }
        }

        public static void FrameBorder(IntPtr hwnd, int bgr)
        {
            // 0x00BBGGRR；让 DWM 的边框线跟卡片同色，边缘不留一条异色细线。
            try
            {
                int color = bgr;
                DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref color, 4);
            }
            catch (Exception) { }
        }

        public static RECT WorkArea(IntPtr hwnd)
        {
            IntPtr monitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
            var info = new MONITORINFO();
            info.cbSize = Marshal.SizeOf(typeof(MONITORINFO));
            if (monitor != IntPtr.Zero && GetMonitorInfo(monitor, ref info))
                return info.rcWork;
            var fallback = new RECT();
            fallback.Right = GetSystemMetrics(0);
            fallback.Bottom = GetSystemMetrics(1);
            return fallback;
        }

        /// <summary>任务栏自动隐藏时 WorkArea 会贴到屏幕边，用 ABM 拿它的真实矩形。</summary>
        public static int TaskbarTop()
        {
            try
            {
                var data = new APPBARDATA();
                data.cbSize = Marshal.SizeOf(typeof(APPBARDATA));
                if (SHAppBarMessage(ABM_GETTASKBARPOS, ref data) != IntPtr.Zero &&
                    data.rc.Bottom > data.rc.Top && data.rc.Top > data.rc.Bottom / 2)
                    return data.rc.Top;
            }
            catch (Exception) { }
            return int.MinValue;
        }
    }
}

// 托盘：右键菜单（含「尺寸」三档）＋ 双击显隐。
using System;
using System.Drawing;
using System.Runtime.InteropServices;

namespace DshWidget
{
    internal sealed class Tray : IDisposable
    {
        public const int IdToggle = 1;
        public const int IdTopmost = 2;
        public const int IdOpen = 3;
        public const int IdExit = 4;
        public const int IdCollapse = 5;
        public const int IdMinimize = 6;
        public const int IdSizeSmall = 110;
        public const int IdSizeMedium = 111;
        public const int IdSizeLarge = 112;

        private const int WM_TRAY = 0x8000 + 1;   // WM_APP + 1
        private const uint NIM_ADD = 0;
        private const uint NIM_MODIFY = 1;
        private const uint NIM_DELETE = 2;
        private const uint NIF_MESSAGE = 1;
        private const uint NIF_ICON = 2;
        private const uint NIF_TIP = 4;

        private const uint MF_STRING = 0x00000000;
        private const uint MF_GRAYED = 0x00000001;
        private const uint MF_CHECKED = 0x00000008;
        private const uint MF_POPUP = 0x00000010;
        private const uint MF_SEPARATOR = 0x00000800;

        private readonly IntPtr _hwnd;
        private Icon _icon;
        private bool _added;

        public Tray(IntPtr hwnd)
        {
            _hwnd = hwnd;
            try
            {
                _icon = Paint.TrayGlyph(16);
                var data = new W.NOTIFYICONDATA();
                data.cbSize = Marshal.SizeOf(typeof(W.NOTIFYICONDATA));
                data.hWnd = hwnd;
                data.uID = 1;
                data.uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP;
                data.uCallbackMessage = WM_TRAY;
                data.hIcon = _icon.Handle;
                data.szTip = "DSH 进度";
                _added = W.Shell_NotifyIcon(NIM_ADD, ref data);
            }
            catch (Exception) { }
        }

        public void SetTip(string text)
        {
            if (!_added) return;
            try
            {
                var data = new W.NOTIFYICONDATA();
                data.cbSize = Marshal.SizeOf(typeof(W.NOTIFYICONDATA));
                data.hWnd = _hwnd;
                data.uID = 1;
                data.uFlags = NIF_TIP;
                data.szTip = text ?? "DSH 进度";
                W.Shell_NotifyIcon(NIM_MODIFY, ref data);
            }
            catch (Exception) { }
        }

        private static UIntPtr Id(int value) { return new UIntPtr((uint)value); }

        /// <summary>建一份菜单树（调用方负责 DestroyMenu）。</summary>
        private static IntPtr BuildMenu(bool topmost, bool hidden, bool collapsed,
            string preset, float effective, out IntPtr sizeMenu)
        {
            IntPtr menu = W.CreatePopupMenu();
            IntPtr size = W.CreatePopupMenu();
            sizeMenu = size;
            try
            {
                W.AppendMenu(menu, MF_STRING, Id(IdCollapse), collapsed ? "展开" : "收起");
                W.AppendMenu(menu, MF_STRING, Id(IdMinimize), "最小化");
                W.AppendMenu(menu, MF_SEPARATOR, UIntPtr.Zero, null);

                W.AppendMenu(size, MF_STRING, Id(IdSizeSmall), "小   85%");
                W.AppendMenu(size, MF_STRING, Id(IdSizeMedium), "中   100%");
                W.AppendMenu(size, MF_STRING, Id(IdSizeLarge), "大   120%");
                W.AppendMenu(size, MF_SEPARATOR, UIntPtr.Zero, null);
                string custom = preset == "custom"
                    ? "自定义   " + (int)Math.Round(effective * 100) + "%"
                    : "自定义";
                W.AppendMenu(size, preset == "custom" ? MF_STRING | MF_GRAYED : MF_STRING,
                    UIntPtr.Zero, custom);
                // 三档互斥勾选；「自定义」不打勾，靠文案显示当前百分比
                uint checkedId = preset == "small" ? (uint)IdSizeSmall
                    : preset == "medium" ? (uint)IdSizeMedium
                    : preset == "large" ? (uint)IdSizeLarge : 0u;
                if (checkedId != 0)
                    W.CheckMenuRadioItem(size, (uint)IdSizeSmall, (uint)IdSizeLarge, checkedId, 0);

                W.AppendMenu(menu, MF_POPUP, new UIntPtr((uint)size.ToInt32()), "尺寸");
                W.AppendMenu(menu, MF_SEPARATOR, UIntPtr.Zero, null);
                W.AppendMenu(menu, MF_STRING, Id(IdTopmost), topmost ? "取消置顶" : "窗口置顶");
                W.AppendMenu(menu, MF_STRING, Id(IdToggle), hidden ? "显示小窗" : "隐藏小窗");
                W.AppendMenu(menu, MF_STRING, Id(IdOpen), "打开 DSH");
                W.AppendMenu(menu, MF_SEPARATOR, UIntPtr.Zero, null);
                W.AppendMenu(menu, MF_STRING, Id(IdExit), "退出");
                return menu;
            }
            catch (Exception)
            {
                if (menu != IntPtr.Zero) W.DestroyMenu(menu);
                if (size != IntPtr.Zero) W.DestroyMenu(size);
                throw;
            }
        }

        /// <summary>弹菜单，返回选中的命令 id（0 = 取消）。</summary>
        public int ShowMenu(int x, int y, bool topmost, bool hidden, bool collapsed,
            string preset, float effective)
        {
            IntPtr size;
            IntPtr menu = BuildMenu(topmost, hidden, collapsed, preset, effective, out size);
            try
            {
                W.SetForegroundWindow(_hwnd);
                int cmd = W.TrackPopupMenu(menu, 0x0100 | 0x0002, x, y, 0, _hwnd, IntPtr.Zero);
                W.PostMessage(_hwnd, 0x0000, IntPtr.Zero, IntPtr.Zero);
                return cmd;
            }
            finally
            {
                if (menu != IntPtr.Zero) W.DestroyMenu(menu);
            }
        }

        /// <summary>验收用：不弹窗，只把菜单树（含勾选状态）打出来。</summary>
        public static string Describe(string preset, float effective)
        {
            IntPtr size;
            IntPtr menu = BuildMenu(true, false, false, preset, effective, out size);
            var sb = new System.Text.StringBuilder();
            try
            {
                int count = W.GetMenuItemCount(menu);
                for (int i = 0; i < count; i++)
                {
                    sb.AppendLine("  " + W.DescribeMenuItem(menu, i, ""));
                }
            }
            finally
            {
                if (menu != IntPtr.Zero) W.DestroyMenu(menu);
            }
            return sb.ToString();
        }

        public void Dispose()
        {
            try
            {
                if (_added)
                {
                    var data = new W.NOTIFYICONDATA();
                    data.cbSize = Marshal.SizeOf(typeof(W.NOTIFYICONDATA));
                    data.hWnd = _hwnd;
                    data.uID = 1;
                    W.Shell_NotifyIcon(NIM_DELETE, ref data);
                    _added = false;
                }
                if (_icon != null) { _icon.Dispose(); _icon = null; }
            }
            catch (Exception) { }
        }
    }
}

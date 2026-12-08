// 窗口层：消息循环、放置、命中、动画时钟。
//
// 三层时钟：
//   TimerWatch   1s     —— 父进程 / 主题 / 全屏 / 300s trim / 数据新鲜度
//   TimerDebounce 180ms —— 文件事件合并
//   TimerAnim    16ms   —— 展开-收缩 / 文字淡入 / 数值补间 / 悬停淡入（有活才开）
//   TimerFlow    50ms   —— 进度高光扫过（只给「运行中」的行，20fps）
// 展开不是换两张图：Layout.Build 拿到的是连续的 t，窗口矩形与整帧位图逐帧重画后 Push。
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace DshWidget
{
    internal sealed class Widget : IDisposable
    {
        public const string ClassName = "DshProgressWidgetW32";

        private const int TimerWatch = 1;
        private const int TimerDebounce = 2;
        private const int TimerAnim = 3;
        private const int TimerFlow = 4;
        private const int WmFileEvent = 0x8000 + 2;   // WM_APP + 2
        private const int WmTray = 0x8000 + 1;        // WM_APP + 1，与 Tray.cs 的回调消息同值
        private const int WmWake = 0x8000 + 3;        // 第二个实例启动时发来的「显示出来」
        private const uint DebounceMs = 180;
        private const uint FlowMs = 50;

        private const int PressNone = 0;
        private const int PressMinus = 1;
        private const int PressClose = 2;

        private static readonly Stopwatch Clock = Stopwatch.StartNew();
        private static float NowMs { get { return (float)Clock.Elapsed.TotalMilliseconds; } }

        // ---- 9.23 主题跟随：调试开关与落盘日志（只有 --theme-flip-test / --theme-log 才生效）
        internal static bool FlipTest;
        internal static float FlipSec = 3f;
        internal static bool MsgTest;          // --theme-msg-test：启动 1.5s 后向自己发 WM_SETTINGCHANGE
        internal static string ThemeLogPath;
        private float _flipNextAt = 1200f;
        private float _flipTicks;
        private bool _msgTestDone;

        private readonly string _probeDir;
        private bool _probeArmed, _probeDone;
        private float _probeStart;
        private int _probeIndex;
        private readonly string _logPath;
        private readonly string _configPath;
        private readonly int _parentPid;
        private readonly string _statePath;
        private readonly string _legacyStatePath;

        private IntPtr _hwnd;
        private W.WndProcDelegate _proc;
        private readonly LayeredSurface _surface = new LayeredSurface();
        private Bitmap _static;      // 静态内容层缓存（流动逐帧重绘时只贴这张再叠高光）
        private bool _staticDirty = true;   // 内容层变了、但还没在静止态重拍缓存
        private int _staticHoverWhich = -1; // 缓存里烘进去的悬停钮属于哪一行
        private WheelHook _wheel;
        private Tray _tray;
        private FileSystemWatcher _watcher;

        private Snapshot _snapshot = new Snapshot();
        private List<RowModel> _rows = new List<RowModel>();
        private readonly ViewModel _vm = new ViewModel();
        private Layout _layout;
        private FontSet _fonts;
        private Palette _pal = Palette.Of(true);

        private float _dpi = 1f;
        private float _fine = 1f;          // Ctrl+滚轮细调（0.75–1.5 的乘积因子）
        private float _factor = 1f;        // 档位系数：小 0.85 / 中 1.0 / 大 1.2
        private string _preset = "medium";
        private float _scale = 1f;

        private bool _light = true;
        private string _bucket = "dead";
        private bool _capsule;
        private string _capsuleText = "";

        private int _width = 100, _height = 100;
        private int _left, _top;
        private bool _topmost = true;
        private bool _hiddenByUser;
        private bool _autoHidden;
        private bool _userPositioned;
        private bool _stateNeedsNormalize;   // 旧状态文件缺 sizePreset → 放置完成后补写一次

        private float _expand = 1f, _expandFrom = 1f, _expandTarget = 1f, _expandStart;
        private float _fade = 1f, _fadeStart;
        private List<RowModel> _altRows;

        private float _hover, _hoverTarget, _hoverLast;
        private int _hoverWhich;
        private int _press = PressNone;

        private float _flowPhase;
        private bool _flowOn;

        private bool _reduceMotion;
        private float _lastTrim;
        private int _parentMisses;

        private bool _dragging, _moved;
        private int _dragCursorX, _dragCursorY, _dragWinX, _dragWinY;

        private readonly Dictionary<string, Tween> _tweens = new Dictionary<string, Tween>(StringComparer.Ordinal);

        private sealed class Tween
        {
            public float From, To, Value;
            public float Start;
            public bool Active;
        }

        public Widget(string logPath, string configPath, int parentPid, string preset, float userScale, bool collapsed)
            : this(logPath, configPath, parentPid, preset, userScale, collapsed, null)
        {
        }

        public Widget(string logPath, string configPath, int parentPid, string preset, float userScale,
            bool collapsed, string probeDir)
        {
            _probeDir = probeDir;
            _logPath = logPath;
            _configPath = configPath;
            _parentPid = parentPid;
            _statePath = StatePath();
            _legacyStatePath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "DSHProgressWidget", "state.json");
            _preset = preset ?? "medium";
            _factor = PresetFactor(_preset);
            _fine = _factor > 0f ? userScale / _factor : userScale;
            if (_fine < 0.4f) _fine = 0.4f;
            _expandTarget = collapsed ? 0f : 1f;
            _expandFrom = _expandTarget;
            _expand = _expandTarget;
        }

        // ------------------------------------------------------------------ 启动

        public void Run()
        {
            W.SetDpiAware();
            LoadState();
            // 启动一律显示（下面无条件 ShowWindow）：状态文件里的 hidden 只描述上一个进程，
            // 不跨进程沿用，否则菜单会显示「显示小窗」而窗口明明看得见。
            _hiddenByUser = false;
            _light = Theme.IsLight();
            _pal = Palette.Of(_light);
            _reduceMotion = !W.SystemAnimations();
            LogTheme("START", "initial read from HKCU AppsUseLightTheme");

            IntPtr instance = W.GetModuleHandle(null);
            _proc = WindowProc;
            var wc = new W.WNDCLASSEX();
            wc.cbSize = Marshal.SizeOf(typeof(W.WNDCLASSEX));
            wc.style = 0;
            wc.lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_proc);
            wc.hInstance = instance;
            wc.hCursor = W.CursorArrow();
            wc.lpszClassName = ClassName;
            if (W.RegisterClassEx(ref wc) == 0)
                throw new InvalidOperationException("RegisterClassEx 失败");

            int exStyle = 0x00000080 | 0x08000000 | 0x00080000;   // TOOLWINDOW | NOACTIVATE | LAYERED
            if (_topmost) exStyle |= 0x00000008;
            _hwnd = W.CreateWindowEx(exStyle, ClassName, "DSH 进度",
                unchecked((int)0x80000000), 0, 0, 100, 100, IntPtr.Zero, IntPtr.Zero, instance, IntPtr.Zero);
            if (_hwnd == IntPtr.Zero) throw new InvalidOperationException("CreateWindowEx 失败");

            _dpi = W.ScaleOf(_hwnd);
            _scale = _dpi * _factor * _fine;
            RebuildFonts();
            W.CornerNone(_hwnd);
            ApplyFrame();

            Rebuild(false);
            if (_userPositioned && _savedLeft != int.MinValue) PlaceAt(_savedLeft, _savedTop);
            else PlaceDefault();
            ClampToWork(_width, _height);
            SetBounds(_left, _top, _width, _height);
            W.ShowWindow(_hwnd, W.SW_SHOWNOACTIVATE);
            if (_stateNeedsNormalize)
            {
                // 必须在 PlaceAt/SetBounds 之后：否则 _left/_top 还是 0，会冲掉已保存的 1716,42。
                _stateNeedsNormalize = false;
                SaveState();
            }

            _tray = new Tray(_hwnd);
            _tray.SetTip(Tip());
            StartWatcher();
            W.SetTimer(_hwnd, new UIntPtr(TimerWatch), 1000, IntPtr.Zero);
            RefreshFlow();

            W.MSG msg;
            while (W.GetMessage(out msg, IntPtr.Zero, 0, 0) > 0)
            {
                W.TranslateMessage(ref msg);
                W.DispatchMessage(ref msg);
            }
            _surface.Dispose();
        }

        private int _savedLeft = int.MinValue, _savedTop = int.MinValue;

        // ------------------------------------------------------------------ 消息

        private IntPtr WindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            switch (msg)
            {
                case 0x0024: // WM_NCHITTEST
                    {
                        W.POINT pt;
                        W.GetCursorPos(out pt);
                        W.RECT r;
                        W.GetWindowRect(hwnd, out r);
                        if (OverCard(pt.X - r.Left, pt.Y - r.Top)) return new IntPtr(1);  // HTCLIENT
                        return new IntPtr(-1);                                            // HTTRANSPARENT
                    }
                case 0x000F: // WM_PAINT
                    {
                        W.PAINTSTRUCT ps;
                        W.BeginPaint(hwnd, out ps);
                        W.EndPaint(hwnd, ref ps);
                        RenderFrame();
                        return IntPtr.Zero;
                    }
                case 0x0113: // WM_TIMER
                    {
                        int id = wParam.ToInt32();
                        if (id == TimerWatch) OnWatch();
                        else if (id == TimerDebounce) { W.KillTimer(hwnd, new UIntPtr(TimerDebounce)); Reload(true); }
                        else if (id == TimerAnim) OnAnim();
                        else if (id == TimerFlow) OnFlow();
                        return IntPtr.Zero;
                    }
                case WmFileEvent:
                    W.SetTimer(hwnd, new UIntPtr(TimerDebounce), DebounceMs, IntPtr.Zero);
                    return IntPtr.Zero;
                case WmTray:
                    {
                        // NOTIFYICON 的 lParam 低字是鼠标消息（v1 回调风格，Tray.cs 就是这么注册的）。
                        int mouse = (int)(lParam.ToInt64() & 0xFFFF);
                        if (mouse == 0x0202 || mouse == 0x0203) RestoreFromTray();       // 左键单击 / 双击
                        else if (mouse == 0x0205 || mouse == 0x007B) ShowMenuHere();      // 右键 / 上下文菜单
                        return IntPtr.Zero;
                    }
                case WmWake:
                    RestoreFromTray();          // 另一个实例启动时发来的唤醒
                    return IntPtr.Zero;
                case 0x001A: // WM_SETTINGCHANGE：lParam 指向区域名；与外观相关的只有 ImmersiveColorSet
                    {
                        string area = ReadArea(lParam);
                        string tag = "WM_SETTINGCHANGE lParam=0x" + lParam.ToInt64().ToString("X")
                                     + " len=" + (area == null ? -1 : area.Length)
                                     + " area=\"" + (area == null ? "(null)" : area) + "\"";
                        if (area == null || area.Length == 0 ||
                            string.Equals(area, "ImmersiveColorSet", StringComparison.OrdinalIgnoreCase))
                            ApplyThemeFromSystem(tag);
                        else
                            LogTheme(tag, "ignored (not an appearance area)");
                        return IntPtr.Zero;
                    }
                case 0x031A: // WM_THEMECHANGED
                    ApplyThemeFromSystem("WM_THEMECHANGED");
                    return IntPtr.Zero;
                case 0x02E0: // WM_DPICHANGED
                    OnDpiChanged(lParam);
                    return IntPtr.Zero;
                case 0x0200: // WM_MOUSEMOVE
                    OnMouseMove(lParam);
                    return IntPtr.Zero;
                case 0x02A3: // WM_MOUSELEAVE
                    _hoverTarget = 0f;
                    EnsureAnim();
                    UninstallWheel();
                    return IntPtr.Zero;
                case 0x0201: // WM_LBUTTONDOWN
                    OnLeftDown(lParam);
                    return IntPtr.Zero;
                case 0x0202: // WM_LBUTTONUP
                    OnLeftUp(lParam);
                    return IntPtr.Zero;
                case 0x0205: // WM_RBUTTONUP
                    ShowMenuHere();
                    return IntPtr.Zero;
                case 0x020A: // WM_MOUSEWHEEL
                    return IntPtr.Zero;
                case 0x0010: // WM_CLOSE
                    W.PostQuitMessage(0);
                    return IntPtr.Zero;
                case 0x0002: // WM_DESTROY
                    W.PostQuitMessage(0);
                    return IntPtr.Zero;
            }
            return W.DefWindowProc(hwnd, msg, wParam, lParam);
        }

        // ------------------------------------------------------------------ 数据

        private void Reload(bool render)
        {
            Snapshot fresh = Data.Read(_logPath, _configPath);
            string bucket = Compose.Bucket(fresh, _logPath);
            bool bucketChanged = bucket != _bucket;

            // 文本内容变了才做 150ms 交叉淡出（note 每 30s 刷一次，直接换会跳）
            bool textChanged = false;
            List<RowModel> old = _rows;
            Snapshot previous = _snapshot;
            _snapshot = fresh;
            _bucket = bucket;

            var cc = Compose.Build(fresh, bucket, _light, _fonts, _scale, _expand, _flowPhase, _reduceMotion);
            _capsule = cc.Capsule;
            _capsuleText = cc.View.CapsuleText;
            _rows = cc.View.Rows;

            for (int i = 0; i < _rows.Count; i++)
            {
                RowModel row = _rows[i];
                Tween tw;
                if (!_tweens.TryGetValue(row.Id, out tw))
                {
                    tw = new Tween { Value = row.P, To = row.P };
                    _tweens[row.Id] = tw;
                }
                else if (Math.Abs(tw.To - row.P) > 0.35f && !_reduceMotion)
                {
                    tw.From = tw.Value;
                    tw.To = row.P;
                    tw.Start = NowMs;
                    tw.Active = true;
                }
                else
                {
                    tw.Value = row.P;
                    tw.To = row.P;
                    tw.Active = false;
                }
                row.P = tw.Value;
            }

            if (old.Count > 0 && previous != null)
            {
                for (int i = 0; i < Math.Min(old.Count, _rows.Count); i++)
                {
                    if (!string.Equals(old[i].Subtitle, _rows[i].Subtitle, StringComparison.Ordinal)
                        || !string.Equals(old[i].Title, _rows[i].Title, StringComparison.Ordinal)
                        || !string.Equals(old[i].Chip, _rows[i].Chip, StringComparison.Ordinal))
                    {
                        textChanged = true;
                        break;
                    }
                }
                if (textChanged && !_reduceMotion && _expand > 0.9f)
                {
                    _altRows = old;
                    _fade = 0f;
                    _fadeStart = NowMs;
                }
            }
            if (!textChanged) _altRows = null;

            // 尺寸变化：以右上角为锚点
            Layout probe = Layout.Build(_rows.Count, _capsule, _scale, _expand);
            if (probe.W != _width && _userPositioned)
            {
                _left += _width - probe.W;
                ClampToWork(probe.W, probe.H);
            }

            if (render) RenderFrame();
            EnsureAnim();
            RefreshFlow();
            if (bucketChanged && _tray != null) _tray.SetTip(Tip());
            if (_tray != null) _tray.SetTip(Tip());
        }

        /// <summary>只重算版式并整帧重画（动画每帧都走这里，不读盘）。</summary>
        private void RenderFrame() { RenderFrame(false); }

        /// <summary>flowOnly=true 时复用缓存的静态层，只重画流动高光（20fps 通道，省掉整帧文字与圆角）。</summary>
        private void RenderFrame(bool flowOnly)
        {
            if (_hwnd == IntPtr.Zero) return;
            Layout L = Layout.Build(_rows.Count, _capsule, _scale, _expand);
            _layout = L;

            _vm.Rows = _rows;
            _vm.AltRows = _altRows;
            _vm.Fade = _fade;
            _vm.Capsule = _capsule;
            _vm.CapsuleText = _capsuleText;
            _vm.Palette = _pal;
            _vm.Fonts = _fonts;
            _vm.T = _expand;
            _vm.Hover = _hover;
            _vm.HoverWhich = _hoverWhich;
            _vm.FlowPhase = _flowPhase;
            _vm.ReduceMotion = _reduceMotion;

            if (L.W != _width || L.H != _height)
            {
                _width = L.W;
                _height = L.H;
                SetBounds(_left, _top, _width, _height);
            }

            _surface.Prepare(L.W, L.H, _scale, L.CardRect(), L.CardRadius,
                Metrics.ShadowBlur * _scale, Metrics.ShadowOffset * _scale, _pal.ShadowStrength);

            // 静止且缓存没脏才复用。悬停淡入结束后（hover=1）也允许复用——按钮已经烘进静态层；
            // 但只要换了悬停行，缓存就作废（_staticHoverWhich 跟不上 _hoverWhich）。
            bool rest = _expand >= 0.999f && _fade >= 0.999f
                && (_hover <= 0.001f || (_hover >= 0.999f && _staticHoverWhich == _hoverWhich));
            bool reuse = flowOnly && !_staticDirty && rest
                && _static != null && _static.Width == L.W && _static.Height == L.H;

            Graphics g = _surface.ContentGraphics;
            g.ResetClip();
            g.ResetTransform();
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

            if (reuse)
            {
                g.CompositingMode = CompositingMode.SourceCopy;
                g.DrawImageUnscaled(_static, 0, 0);
                g.CompositingMode = CompositingMode.SourceOver;
            }
            else
            {
                g.Clear(_pal.Card);
                Paint.Card(g, L, _vm);   // 纯内容，不含流光带

                if (rest)
                {
                    if (_static == null || _static.Width != L.W || _static.Height != L.H)
                    {
                        if (_static != null) _static.Dispose();
                        _static = new Bitmap(L.W, L.H, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
                    }
                    using (var sg = Graphics.FromImage(_static))
                    {
                        sg.CompositingMode = CompositingMode.SourceCopy;
                        sg.DrawImageUnscaled(_surface.ContentBitmap, 0, 0);
                    }
                    _staticDirty = false;
                    _staticHoverWhich = _hoverWhich;
                }
                else
                {
                    _staticDirty = true;
                }
            }

            // 流光单独叠一层：静态缓存与复用帧走同一条路径，因此不会出现「冻结的高光带」。
            g.CompositingMode = CompositingMode.SourceOver;
            Paint.Flow(g, L, _vm);

            _surface.Compose();
            _surface.Push(_hwnd);
        }

        // ------------------------------------------------------------------ 时钟

        private void OnWatch()
        {
            if (_probeDir != null && !_probeDone && !_probeArmed && NowMs > 1500f) SetCollapsed(true);
            if (ParentGone()) { Exit(); return; }

            if (MsgTest && !_msgTestDone && NowMs > 1500f)
            {
                // 进程内自检：把真实指针送进真实窗口过程，走 area == ImmersiveColorSet 这条分支。
                // 与跨进程 SendMessage 的区别只在「谁来投递」，处理器一侧完全一致。
                _msgTestDone = true;
                IntPtr p = Marshal.StringToHGlobalUni("ImmersiveColorSet");   // 同进程投递走 UTF-16 副本（跨进程那一路由 Python 侧用 ANSI 缓冲取证）
                LogTheme("MSGTEST pre", "p=0x" + p.ToInt64().ToString("X") + " read=\"" + ReadArea(p) + "\"");
                try { W.SendMessage(_hwnd, 0x001A, IntPtr.Zero, p); }
                finally { Marshal.FreeHGlobal(p); }
            }

            if (FlipTest && NowMs >= _flipNextAt)
            {
                // 调试开关：每 FlipSec 秒把「取色结果」翻一次，走的是同一条
                // Theme.IsLight() -> Palette.Of -> ApplyFrame -> Rebuild 链路。
                // 取色本身被 Theme.Override 顶替（不写注册表、不动系统主题），
                // 注册表那一段由验收报告 9.23.5 的 SendMessage 实测单独取证。
                _flipNextAt = NowMs + FlipSec * 1000f;
                _flipTicks += 1f;
                Theme.Override = !_light;
                ApplyThemeFromSystem("FLIP-TEST #" + ((int)_flipTicks).ToString(CultureInfo.InvariantCulture));
            }

            bool light = Theme.IsLight();
            bool anim = W.SystemAnimations();
            if (light != _light || anim == _reduceMotion)
            {
                string from = _light ? "light" : "dark";
                _light = light;
                _reduceMotion = !anim;
                _pal = Palette.Of(_light);
                ApplyFrame();
                Rebuild(true);
                // 9.25：轮询这条路径以前是静默重绘，DSH 侧改 preference 时取不到时间戳，补一行。
                LogTheme("WATCH " + from + "->" + (_light ? "light" : "dark"),
                    "poll src=" + Theme.Source);
            }

            float now = NowMs;
            if (now - _lastTrim > 300000f)
            {
                _lastTrim = now;
                GC.Collect();
                GC.WaitForPendingFinalizers();
                W.TrimWorkingSet();
            }

            string bucket = Compose.Bucket(_snapshot, _logPath);
            if (bucket != _bucket) { _bucket = bucket; Rebuild(true); }

            bool fs = ForegroundIsFullscreen();
            if (fs && !_autoHidden)
            {
                _autoHidden = true;
                W.ShowWindow(_hwnd, W.SW_HIDE);
            }
            else if (!fs && _autoHidden)
            {
                _autoHidden = false;
                if (!_hiddenByUser) W.ShowWindow(_hwnd, W.SW_SHOWNOACTIVATE);
            }

            if (_capsule)
            {
                string text = Compose.CapsuleText(_snapshot, _bucket);
                if (text != _capsuleText)
                {
                    _capsuleText = text;
                    RenderFrame();
                }
            }
        }

        private void Rebuild(bool render)
        {
            _snapshot = Data.Read(_logPath, _configPath);
            _bucket = Compose.Bucket(_snapshot, _logPath);
            Composition cc = Compose.Build(_snapshot, _bucket, _light, _fonts, _scale,
                _expand, _flowPhase, _reduceMotion);
            _capsule = cc.Capsule;
            _capsuleText = cc.View.CapsuleText;
            _rows = cc.View.Rows;
            Layout L = Layout.Build(_rows.Count, _capsule, _scale, _expand);
            _width = L.W;
            _height = L.H;
            if (render) RenderFrame();
            RefreshFlow();
        }

        private void OnAnim()
        {
            float now = NowMs;
            bool busy = false;
            float dt = now - _hoverLast;
            _hoverLast = now;
            if (dt > 120f) dt = 120f;
            if (dt < 0f) dt = 0f;

            if (Math.Abs(_expand - _expandTarget) > 0.0008f)
            {
                float p = (now - _expandStart) / Metrics.ExpandMs;
                if (p >= 1f)
                {
                    _expand = _expandTarget;
                }
                else
                {
                    if (p < 0f) p = 0f;
                    _expand = Metrics.Lerp(_expandFrom, _expandTarget, Ease(p));
                    busy = true;
                }
                if (!busy) ClampToWorkAfterAnim();
            }

            if (_fade < 0.999f)
            {
                float p = (now - _fadeStart) / Metrics.TextFadeMs;
                if (p >= 1f) { _fade = 1f; _altRows = null; }
                else { _fade = Math.Max(0f, p); busy = true; }
            }

            if (Math.Abs(_hover - _hoverTarget) > 0.003f)
            {
                float step = dt / Metrics.HoverMs;
                float d = _hoverTarget - _hover;
                if (Math.Abs(d) <= step) _hover = _hoverTarget;
                else _hover += (d > 0 ? step : -step);
                busy = true;
            }

            bool tweeting = false;
            foreach (KeyValuePair<string, Tween> pair in _tweens)
            {
                Tween tw = pair.Value;
                if (!tw.Active) continue;
                float p = (now - tw.Start) / Metrics.NumberMs;
                if (p >= 1f) { tw.Value = tw.To; tw.Active = false; }
                else { tw.Value = Metrics.Lerp(tw.From, tw.To, Ease(p)); tweeting = true; }
            }
            if (tweeting)
            {
                for (int i = 0; i < _rows.Count; i++)
                {
                    Tween tw;
                    if (_rows[i].Id != null && _tweens.TryGetValue(_rows[i].Id, out tw)) _rows[i].P = tw.Value;
                }
                busy = true;
            }

            RenderFrame();
            CaptureProbe();
            if (!busy) W.KillTimer(_hwnd, new UIntPtr(TimerAnim));
            RefreshFlow();
        }

        /// <summary>20fps：1.8s 的循环走 36 帧，相位步进 1/36；带子 116px 宽，单帧位移约 14px，看不出顿挫。</summary>
        private void OnFlow()
        {
            _flowPhase += FlowMs / Metrics.FlowCycleMs;
            if (_flowPhase >= 1f) _flowPhase -= 1f;
            RenderFrame(true);
        }

        /// <summary>
        /// 验收用：真窗口的一次展开/收缩补间里，按墙钟在 40/100/160ms 三处把
        /// 已经 Push 到窗口的同一份像素存成 PNG，证明每帧都在插值（不是淡入淡出）。
        /// </summary>
        private void CaptureProbe()
        {
            if (!_probeArmed || _probeDir == null) return;
            float el = NowMs - _probeStart;
            float[] marks = { 40f, 100f, 160f };
            while (_probeIndex < marks.Length && el >= marks[_probeIndex])
            {
                try
                {
                    if (!Directory.Exists(_probeDir)) Directory.CreateDirectory(_probeDir);
                    string name = "anim-" + ((int)marks[_probeIndex]).ToString("000") + ".png";
                    string path = Path.Combine(_probeDir, name);
                    using (Bitmap bmp = _surface.Snapshot()) bmp.Save(path, ImageFormat.Png);
                    string line = string.Format(CultureInfo.InvariantCulture,
                        "{0} t={1:0.000} t_ms={2:0.0} cardH={3:0.00} rowH={4:0.00} radius={5:0.00} w={6} h={7}",
                        name, _expand, el, _layout.CardH, _layout.RowH, _layout.CardRadius, _width, _height);
                    File.AppendAllText(Path.Combine(_probeDir, "anim-probe.txt"), line + Environment.NewLine);
                    Console.Out.WriteLine(line);
                }
                catch (Exception ex)
                {
                    try { File.AppendAllText(Path.Combine(_probeDir, "anim-probe.txt"), "ERR " + ex.Message + Environment.NewLine); }
                    catch (Exception) { }
                }
                _probeIndex++;
            }
            if (_probeIndex >= marks.Length) _probeDone = true;
        }

        private void EnsureAnim()
        {
            _hoverLast = NowMs;
            W.SetTimer(_hwnd, new UIntPtr(TimerAnim), 16, IntPtr.Zero);
        }

        private void RefreshFlow()
        {
            bool want = !_reduceMotion && _expand > 0.45f;
            if (want)
            {
                bool any = false;
                for (int i = 0; i < _rows.Count; i++) if (_rows[i].Flow) { any = true; break; }
                want = any;
            }
            if (want && !_flowOn)
            {
                W.SetTimer(_hwnd, new UIntPtr(TimerFlow), FlowMs, IntPtr.Zero);
                _flowOn = true;
            }
            else if (!want && _flowOn)
            {
                W.KillTimer(_hwnd, new UIntPtr(TimerFlow));
                _flowOn = false;
            }
        }

        private static float Ease(float t)
        {
            if (t <= 0f) return 0f;
            if (t >= 1f) return 1f;
            float u = 1f - t;
            return 1f - u * u * u;
        }

        // ------------------------------------------------------------------ 展开 / 收缩

        private void SetCollapsed(bool collapsed)
        {
            float target = collapsed ? 0f : 1f;
            if (Math.Abs(target - _expand) < 0.0008f && Math.Abs(target - _expandTarget) < 0.0008f) return;
            if (_reduceMotion)
            {
                _expand = target;
                _expandTarget = target;
                RenderFrame();
                RefreshFlow();
                return;
            }
            _expandFrom = _expand;
            _expandTarget = target;
            _expandStart = NowMs;
            if (_probeDir != null && !_probeDone && !_probeArmed)
            {
                _probeArmed = true;
                _probeStart = NowMs;
            }
            EnsureAnim();
        }

        private void ClampToWorkAfterAnim()
        {
            ClampToWork(_width, _height);
            SetBounds(_left, _top, _width, _height);
            RefreshFlow();
        }

        // ------------------------------------------------------------------ 鼠标

        private void OnMouseMove(IntPtr lParam)
        {
            int cx = (short)(lParam.ToInt32() & 0xFFFF);
            int cy = (short)((lParam.ToInt32() >> 16) & 0xFFFF);

            if (_dragging)
            {
                W.POINT pt;
                W.GetCursorPos(out pt);
                int dx = pt.X - _dragCursorX, dy = pt.Y - _dragCursorY;
                if (!_moved && Math.Abs(dx) + Math.Abs(dy) > (int)(4 * _scale)) _moved = true;
                if (_moved)
                {
                    _left = _dragWinX + dx;
                    _top = _dragWinY + dy;
                    SetBounds(_left, _top, _width, _height);
                }
                return;
            }

            bool over = OverCard(cx, cy);
            int which = HitButton(cx, cy);
            _hoverTarget = over ? 1f : 0f;
            _hoverWhich = which;
            EnsureAnim();
            Layered.SetCursor(W.LoadCursor(IntPtr.Zero, new IntPtr(which != 0 ? 32649 : 32512)));

            var tme = new Layered.TRACKMOUSEEVENT();
            tme.cbSize = Marshal.SizeOf(typeof(Layered.TRACKMOUSEEVENT));
            tme.dwFlags = 0x00000002;   // TME_LEAVE
            tme.hwndTrack = _hwnd;
            Layered.TrackMouseEvent(ref tme);

            if (over) InstallWheel(); else UninstallWheel();
        }

        private void InstallWheel()
        {
            if (_wheel != null) return;
            _wheel = new WheelHook();
            _wheel.OnWheel = OnWheelHook;
            if (!_wheel.Install()) { _wheel = null; }
        }

        private void UninstallWheel()
        {
            if (_wheel == null) return;
            _wheel.Dispose();
            _wheel = null;
        }

        private bool OnWheelHook(int delta)
        {
            if ((Layered.GetAsyncKeyState(0x11) & 0x8000) == 0) return false;
            W.POINT pt;
            W.GetCursorPos(out pt);
            W.RECT r;
            W.GetWindowRect(_hwnd, out r);
            if (!OverCard(pt.X - r.Left, pt.Y - r.Top)) return false;
            StepScale(delta > 0 ? 1 : -1);
            return true;
        }

        private void OnLeftDown(IntPtr lParam)
        {
            int cx = (short)(lParam.ToInt32() & 0xFFFF);
            int cy = (short)((lParam.ToInt32() >> 16) & 0xFFFF);
            int which = HitButton(cx, cy);
            if (which != 0)
            {
                _press = which == 2 ? PressClose : PressMinus;
                W.SetCapture(_hwnd);
                return;
            }

            _dragging = true;
            _moved = false;
            W.POINT pt;
            W.GetCursorPos(out pt);
            _dragCursorX = pt.X;
            _dragCursorY = pt.Y;
            _dragWinX = _left;
            _dragWinY = _top;
            W.SetCapture(_hwnd);
        }

        private void OnLeftUp(IntPtr lParam)
        {
            int cx = (short)(lParam.ToInt32() & 0xFFFF);
            int cy = (short)((lParam.ToInt32() >> 16) & 0xFFFF);
            W.ReleaseCapture();

            if (_press != PressNone)
            {
                int which = HitButton(cx, cy);
                int id = _press;
                _press = PressNone;
                if (id == PressClose && which == PressClose) { HideToTray(); return; }
                if (id == PressMinus && which == PressMinus)
                {
                    bool collapse = _expand > 0.5f;
                    SetCollapsed(collapse);
                    SaveState();
                }
                return;
            }

            if (_dragging)
            {
                _dragging = false;
                if (!_moved) { JumpToDsh(); return; }
                _userPositioned = true;
                _savedLeft = _left;
                _savedTop = _top;
                ClampToWork(_width, _height);
                SetBounds(_left, _top, _width, _height);
                SaveState();
            }
        }

        private bool OverCard(int cx, int cy)
        {
            if (_layout == null) return false;
            float x = _layout.CardX, y = _layout.CardY, w = _layout.CardW, h = _layout.CardH;
            return cx >= x && cx <= x + w && cy >= y && cy <= y + h;
        }

        private int HitButton(int cx, int cy)
        {
            if (_layout == null) return 0;
            RectangleF close = _layout.HitRect(true);
            if (close.Contains(cx, cy)) return PressClose;
            // 9.20：无任务态没有「−」（见 Render.DrawButtons 的说明），命中区一并去掉，
            // 免得「看不见的地方还能点」。
            if (!_layout.Capsule)
            {
                RectangleF minus = _layout.HitRect(false);
                if (minus.Contains(cx, cy)) return PressMinus;
            }
            return 0;
        }

        // ------------------------------------------------------------------ 放置 / 缩放

        private void PlaceDefault()
        {
            W.RECT work = W.WorkArea(_hwnd);
            _left = work.Right - _width - (int)Math.Round(22 * _scale);
            _top = work.Top + (int)Math.Round(72 * _scale);
        }

        private void PlaceAt(int left, int top)
        {
            _left = left;
            _top = top;
            ClampToWork(_width, _height);
        }

        private void ClampToWork(int w, int h)
        {
            W.RECT work = W.WorkArea(_hwnd);
            int bottom = W.TaskbarTop();
            if (bottom == int.MinValue) bottom = work.Bottom;
            if (_left + w > work.Right) _left = work.Right - w;
            if (_left < work.Left) _left = work.Left;
            if (_top + h > bottom) _top = bottom - h;
            if (_top < work.Top) _top = work.Top;
        }

        private void SetBounds(int x, int y, int w, int h)
        {
            if (w <= 0 || h <= 0) return;
            _left = x; _top = y;
            W.SetWindowPos(_hwnd, IntPtr.Zero, x, y, w, h, 0x0004 | 0x0010); // NOZORDER|NOACTIVATE（0x0002 是 NOMOVE，会把位移吃掉）
        }

        private float Effective { get { return _factor * _fine; } }

        private static float PresetFactor(string preset)
        {
            if (preset == "small") return 0.85f;
            if (preset == "large") return 1.2f;
            if (preset == "medium") return 1f;
            return 1f;
        }

        private static string MatchPreset(float value)
        {
            if (Math.Abs(value - 0.85f) < 0.012f) return "small";
            if (Math.Abs(value - 1.00f) < 0.012f) return "medium";
            if (Math.Abs(value - 1.20f) < 0.012f) return "large";
            return "custom";
        }

        private void ApplyPreset(string preset)
        {
            _preset = preset;
            _factor = PresetFactor(preset);
            _fine = 1f;
            ApplyScale();
        }

        private void StepScale(int dir)
        {
            float eff = Effective + dir * 0.05f;
            if (eff < 0.75f) eff = 0.75f;
            if (eff > 1.5f) eff = 1.5f;
            _fine = eff / _factor;
            _preset = MatchPreset(eff);
            ApplyScale();
        }

        private void ApplyScale()
        {
            float previousW = _width, previousH = _height;
            _scale = _dpi * _factor * _fine;
            RebuildFonts();
            if (_rightAnchored && previousW > 0)
                _left += (int)Math.Round(previousW - _layout.W);
            _layout = null;
            Rebuild(true);
            ClampToWork(_width, _height);
            SetBounds(_left, _top, _width, _height);
            SaveState();
            if (_tray != null) _tray.SetTip(Tip());
        }

        private bool _rightAnchored = true;

        private void RebuildFonts()
        {
            if (_fonts != null) _fonts.Dispose();
            _fonts = new FontSet(_scale);
        }

        // ------------------------------------------------------------------ 主题 / DPI

        /// <summary>
        /// 系统主题变化时唯一入口：取色 -> 重建调色板 -> 换非客户区 -> 整帧重绘 -> 落日志。
        /// 消息通道（WM_SETTINGCHANGE / WM_THEMECHANGED）与 1s 轮询都走这里。
        /// </summary>
        private void ApplyThemeFromSystem(string why)
        {
            bool light = Theme.IsLight();
            bool changed = light != _light;
            _light = light;
            _reduceMotion = !W.SystemAnimations();
            _pal = Palette.Of(_light);
            ApplyFrame();
            Rebuild(true);
            LogTheme(why, changed ? "palette CHANGED" : "palette unchanged, repainted");
        }

        private void RefreshTheme()
        {
            ApplyThemeFromSystem("RefreshTheme");
        }

        /// <summary>安全读 WM_SETTINGCHANGE 的 lParam：跨进程指针可能不可读，限长 64 字符并吞异常。</summary>
        private static string ReadArea(IntPtr lParam)
        {
            // WM_SETTINGCHANGE 的 lParam 是「区域名」字符串，但落到窗口过程里的编码不止一种：
            //  · 同进程 / 系统广播给 Unicode 窗口：USER32 已转成 UTF-16（实测 lParam 指向的副本是 UTF-16）
            //  · 跨进程 SendMessage：USER32 原样搬运发送方字节，于是拿到的是 ANSI
            // 编码不稳会让 area 比对静默失配（v44 第一版按 UTF-16 读，跨进程只读到 "I"），
            // 所以这里按字节自己判：ASCII 字符在 UTF-16 下每隔一个字节出现一个 0。
            if (lParam == IntPtr.Zero) return null;
            try
            {
                const int Max = 128;
                var bytes = new byte[Max];
                for (int i = 0; i < Max; i++) bytes[i] = Marshal.ReadByte(lParam, i);
                int len = Array.IndexOf(bytes, (byte)0);
                if (len == 0) return "";
                if (len < 0) len = Max;
                int odd = 0, oddZero = 0;
                for (int i = 1; i < len; i += 2) { odd++; if (bytes[i] == 0) oddZero++; }
                bool utf16 = odd > 0 && oddZero * 2 > odd;
                if (utf16)
                {
                    if (len % 2 != 0) len--;
                    return Encoding.Unicode.GetString(bytes, 0, len);
                }
                return Encoding.Default.GetString(bytes, 0, len);   // ANSI（本机 CP936，区域名是纯 ASCII）
            }
            catch (Exception)
            {
                return "?";
            }
        }

        /// <summary>主题日志：一行一次，带调色板关键值。未指定 --theme-log 时是空操作。</summary>
        private void LogTheme(string evt, string detail)
        {
            try
            {
                if (string.IsNullOrEmpty(ThemeLogPath)) return;
                var sb = new StringBuilder();
                sb.Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture));
                sb.Append(" | ").Append(evt);
                sb.Append(" | ").Append(detail);
                sb.Append(" | light=").Append(_light ? "1" : "0");
                sb.Append(" card=").Append(HexOf(_pal.Card));
                sb.Append(" primary=").Append(HexOf(_pal.Primary));
                sb.Append(" secondary=").Append(HexOf(_pal.Secondary));
                sb.Append(" rowbase=").Append(HexOf(_pal.RowBase));
                sb.Append(" track=").Append(HexOf(_pal.Track));
                sb.Append(" barfill=").Append(HexOf(_pal.BarFill));
                sb.Append(" fillalpha=").Append(((int)Math.Round(_pal.FillAlpha * 100f)).ToString(CultureInfo.InvariantCulture));
                sb.Append(" shadow=").Append(((int)Math.Round(_pal.ShadowStrength * 100f)).ToString(CultureInfo.InvariantCulture));
                sb.Append(" src=").Append(Theme.Source);
                sb.Append(" dsh=").Append(Theme.LastDshPref ?? "-");
                sb.Append(" dshpath=").Append(Theme.LastPath ?? "-");
                sb.Append(" hwnd=0x").Append(_hwnd.ToInt64().ToString("X"));
                sb.Append(" pid=").Append(Process.GetCurrentProcess().Id.ToString(CultureInfo.InvariantCulture));
                File.AppendAllText(ThemeLogPath, sb.ToString() + Environment.NewLine, Encoding.UTF8);
            }
            catch (Exception)
            {
            }
        }

        private static string HexOf(Color c)
        {
            return string.Format(CultureInfo.InvariantCulture, "#{0:X2}{1:X2}{2:X2}{3:X2}", c.A, c.R, c.G, c.B);
        }

        private void ApplyFrame()
        {
            W.DarkFrame(_hwnd, !_light);
            W.DarkMenus(!_light);
            W.FrameBorder(_hwnd, _light ? 0x00F2F2F7 : 0x001C1C1E);
        }

        private void OnDpiChanged(IntPtr lParam)
        {
            float dpi = W.ScaleOf(_hwnd);
            if (dpi > 0f) _dpi = dpi;
            _scale = _dpi * _factor * _fine;
            RebuildFonts();
            Rebuild(true);
        }

        // ------------------------------------------------------------------ 跳回 DSH

        private void JumpToDsh()
        {
            IntPtr target = FindDshWindow();
            if (target == IntPtr.Zero) return;
            if (W.IsIconic(target))
            {
                W.PostMessage(target, 0x0112, new IntPtr(0xF120), IntPtr.Zero);  // SC_RESTORE
                System.Threading.Thread.Sleep(120);
                W.ShowWindow(target, W.SW_RESTORE);
            }
            W.SwitchToThisWindow(target, true);
            ForceForeground(target);
        }

        private void ForceForeground(IntPtr target)
        {
            try
            {
                uint me = W.GetCurrentThreadId();
                uint other = W.GetWindowThreadProcessId(target, IntPtr.Zero);
                if (me != other)
                {
                    W.AttachThreadInput(other, me, true);
                    W.SetForegroundWindow(target);
                    W.BringWindowToTop(target);
                    W.AttachThreadInput(other, me, false);
                }
                else W.SetForegroundWindow(target);
            }
            catch (Exception) { }
        }

        private IntPtr FindDshWindow()
        {
            IntPtr best = IntPtr.Zero;
            long bestArea = 0;
            IntPtr chrome = IntPtr.Zero;
            long chromeArea = 0;
            W.EnumWindows(delegate(IntPtr h, IntPtr param)
            {
                if (!W.IsWindowVisible(h)) return true;
                string title = W.TitleOf(h);
                string cls = W.ClassNameOf(h);
                if (string.IsNullOrEmpty(title) && string.IsNullOrEmpty(cls)) return true;
                W.RECT r;
                if (!W.GetWindowRect(h, out r)) return true;
                long area = (long)(r.Right - r.Left) * (r.Bottom - r.Top);
                if (!string.IsNullOrEmpty(title) && title.IndexOf("DeepSeek", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    if (area > bestArea) { bestArea = area; best = h; }
                }
                else if (!string.IsNullOrEmpty(cls) && cls.StartsWith("Chrome_WidgetWin", StringComparison.Ordinal))
                {
                    if (area > chromeArea) { chromeArea = area; chrome = h; }
                }
                return true;
            }, IntPtr.Zero);
            return best != IntPtr.Zero ? best : chrome;
        }

        // ------------------------------------------------------------------ 托盘 / 显隐

        private void ShowMenuHere()
        {
            W.POINT pt;
            W.GetCursorPos(out pt);
            int cmd = _tray.ShowMenu(pt.X, pt.Y, _topmost, _hiddenByUser, _expand < 0.5f, _preset, Effective);
            switch (cmd)
            {
                case Tray.IdCollapse:
                    SetCollapsed(_expand > 0.5f);
                    SaveState();
                    break;
                case Tray.IdSizeSmall: ApplyPreset("small"); break;
                case Tray.IdSizeMedium: ApplyPreset("medium"); break;
                case Tray.IdSizeLarge: ApplyPreset("large"); break;
                case Tray.IdMinimize:
                    SetCollapsed(true);
                    SaveState();
                    break;
                case Tray.IdTopmost:
                    _topmost = !_topmost;
                    ApplyTopmost();
                    SaveState();
                    break;
                case Tray.IdToggle:
                    ToggleVisible();
                    break;
                case Tray.IdOpen:
                    JumpToDsh();
                    break;
                case Tray.IdExit:
                    Exit();
                    break;
            }
        }

        private void ApplyTopmost()
        {
            int ex = W.GetWindowLong(_hwnd, -20);
            if (_topmost) ex |= 0x00000008; else ex &= ~0x00000008;
            W.SetWindowLong(_hwnd, -20, ex);
            W.SetWindowPos(_hwnd, _topmost ? new IntPtr(-1) : new IntPtr(-2),
                _left, _top, _width, _height, 0x0004 | 0x0010);
        }

        private void ToggleVisible()
        {
            if (_hiddenByUser) RestoreFromTray(); else HideToTray();
        }

        /// <summary>× ＝ 收进托盘：只藏窗口，进程照旧读日志、刷数据；托盘菜单「退出」才是真退出。</summary>
        private void HideToTray()
        {
            if (_hiddenByUser && !W.IsWindowVisible(_hwnd)) return;
            _hiddenByUser = true;
            W.ShowWindow(_hwnd, W.SW_HIDE);
            SaveState();
        }

        /// <summary>恢复显示：托盘左键单击/双击、托盘菜单「显示小窗」、再启动一次 exe 都走这里。</summary>
        private void RestoreFromTray()
        {
            bool changed = _hiddenByUser;
            _hiddenByUser = false;
            _autoHidden = false;   // 全屏自动隐藏也一并解除，否则要在下一次全屏切换前一直不显示
            W.ShowWindow(_hwnd, W.SW_SHOWNOACTIVATE);
            W.BringWindowToTop(_hwnd);
            W.SetForegroundWindow(_hwnd);
            RenderFrame();         // 隐藏期间内容可能已经变了，先重画一帧再露出来
            if (changed) SaveState();
        }

        private string Tip()
        {
            if (_capsule) return "DSH 进度 · " + _capsuleText;
            return "DSH 进度 · " + _rows.Count + " 条在跑";
        }

        // ------------------------------------------------------------------ 监视

        private void StartWatcher()
        {
            try
            {
                string dir = Path.GetDirectoryName(_logPath);
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
                _watcher = new FileSystemWatcher(dir, "session-progress.*.json");
                _watcher.NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName;
                _watcher.Changed += delegate { Ping(); };
                _watcher.Created += delegate { Ping(); };
                _watcher.Renamed += delegate { Ping(); };
                _watcher.EnableRaisingEvents = true;
            }
            catch (Exception) { }
        }

        private void Ping()
        {
            try { W.PostMessage(_hwnd, WmFileEvent, IntPtr.Zero, IntPtr.Zero); }
            catch (Exception) { }
        }

        private bool ParentGone()
        {
            if (_parentPid <= 0) return false;
            try
            {
                Process p = Process.GetProcessById(_parentPid);
                if (!p.HasExited) { _parentMisses = 0; return false; }
            }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
            _parentMisses++;
            return _parentMisses >= 3;
        }

        private void Exit()
        {
            try
            {
                if (_watcher != null) { _watcher.EnableRaisingEvents = false; _watcher.Dispose(); _watcher = null; }
                if (_wheel != null) { _wheel.Dispose(); _wheel = null; }
                if (_tray != null) { _tray.Dispose(); _tray = null; }
                if (_static != null) { _static.Dispose(); _static = null; }
                W.DestroyWindow(_hwnd);
            }
            catch (Exception) { }
            W.PostQuitMessage(0);
        }

        public void Dispose()
        {
            try
            {
                if (_fonts != null) { _fonts.Dispose(); _fonts = null; }
                UninstallWheel();
                if (_watcher != null) { _watcher.EnableRaisingEvents = false; _watcher.Dispose(); _watcher = null; }
                if (_tray != null) { _tray.Dispose(); _tray = null; }
                if (_static != null) { _static.Dispose(); _static = null; }
                _surface.Dispose();
            }
            catch (Exception) { }
        }

        private bool ForegroundIsFullscreen()
        {
            try
            {
                IntPtr fg = W.GetForegroundWindow();
                if (fg == IntPtr.Zero || fg == _hwnd) return false;
                string cls = W.ClassNameOf(fg);
                if (cls == "Progman" || cls == "WorkerW" || cls == "Shell_TrayWnd") return false;
                if ((W.GetWindowLong(fg, -16) & 0x00C00000) != 0) return false;   // WS_CAPTION
                if ((W.GetWindowLong(fg, -16) & 0x01000000) != 0) return false;   // WS_MAXIMIZE
                W.RECT r;
                if (!W.GetWindowRect(fg, out r)) return false;
                IntPtr mon = W.MonitorFromWindow(fg, 2);
                var info = new W.MONITORINFO();
                info.cbSize = Marshal.SizeOf(typeof(W.MONITORINFO));
                if (!W.GetMonitorInfo(mon, ref info)) return false;
                return Math.Abs(r.Left - info.rcMonitor.Left) <= 2
                    && Math.Abs(r.Top - info.rcMonitor.Top) <= 2
                    && Math.Abs(r.Right - info.rcMonitor.Right) <= 2
                    && Math.Abs(r.Bottom - info.rcMonitor.Bottom) <= 2;
            }
            catch (Exception) { return false; }
        }

        // ------------------------------------------------------------------ 状态

        private static string StatePath()
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".dsh", "dsh-progress-widget.json");
        }

        private void LoadState()
        {
            try
            {
                string path = _statePath;
                if (!File.Exists(path) && File.Exists(_legacyStatePath)) path = _legacyStatePath;
                if (!File.Exists(path)) return;
                string text;
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var reader = new StreamReader(stream, Encoding.UTF8))
                    text = reader.ReadToEnd();
                Dictionary<string, object> root = Json.Object(Json.Parse(text));
                if (root == null) return;
                // v3.0 的状态文件只有 "scale"，没有 "sizePreset"；迁移结果只活在内存里，
                // 这里记一笔，等窗口放好、_left/_top 有真值之后再规范化落盘一次。
                _stateNeedsNormalize = !root.ContainsKey("sizePreset");

                _topmost = Json.Num(root, "topmost", 1) != 0;
                _hiddenByUser = Json.Num(root, "hidden", 0) != 0;
                _userPositioned = Json.Num(root, "userPositioned", 0) != 0;
                int left = (int)Json.Num(root, "left", int.MinValue);
                int top = (int)Json.Num(root, "top", int.MinValue);
                if (left != int.MinValue) { _savedLeft = left; _savedTop = top; }

                string preset = Json.Str(root, "sizePreset");
                if (!string.IsNullOrEmpty(preset) && preset != "custom")
                {
                    _preset = preset;
                    _factor = PresetFactor(preset);
                    _fine = (float)Json.Num(root, "fine", 1);
                }
                else
                {
                    double legacy = Json.Num(root, "scale", 0.9);
                    _factor = 1f;
                    _fine = (float)legacy;
                    // v2 的默认 0.90 不是用户选择，按 v3 的「中 = 1.00」基准迁移；
                    // 其余旧值原样当细调保留。
                    if (Math.Abs(legacy - 0.90) < 0.012) { _preset = "medium"; _factor = 1f; _fine = 1f; }
                    else
                    {
                        _preset = MatchPreset(_fine);
                        if (_preset != "custom") _factor = PresetFactor(_preset);
                    }
                }
                if (_fine < 0.4f) _fine = 0.4f;
                if (_fine > 2.2f) _fine = 2.2f;

                string collapsed = Json.Str(root, "collapsed");
                bool isCollapsed = collapsed == "1" || collapsed == "true"
                    || Json.Num(root, "collapsed", 0) != 0;
                _expand = isCollapsed ? 0f : 1f;
                _expandTarget = _expand;
            }
            catch (Exception) { }
        }

        private void SaveState()
        {
            try
            {
                string dir = Path.GetDirectoryName(_statePath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
                var sb = new StringBuilder();
                sb.Append("{\"sizePreset\":\"").Append(_preset).Append("\",");
                sb.Append("\"sizeFactor\":").Append(_factor.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)).Append(',');
                sb.Append("\"scale\":").Append(Effective.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)).Append(',');
                sb.Append("\"fine\":").Append(_fine.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)).Append(',');
                sb.Append("\"collapsed\":").Append(_expandTarget < 0.5f ? "true" : "false").Append(',');
                sb.Append("\"left\":").Append(_left).Append(',');
                sb.Append("\"top\":").Append(_top).Append(',');
                sb.Append("\"topmost\":").Append(_topmost ? "true" : "false").Append(',');
                sb.Append("\"hidden\":").Append(_hiddenByUser ? "true" : "false").Append(',');
                sb.Append("\"userPositioned\":").Append(_userPositioned ? "true" : "false").Append('}');
                string temp = _statePath + ".tmp";
                File.WriteAllText(temp, sb.ToString(), new UTF8Encoding(false));
                if (File.Exists(_statePath)) File.Delete(_statePath);
                File.Move(temp, _statePath);
            }
            catch (Exception) { }
        }
    }
}

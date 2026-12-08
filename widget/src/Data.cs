// 数据层：只读 ~/.dsh/session-progress.log.json、config.json、host.json。
// 与 WPF 版保持同一套取值/排序/折叠规则，行为不因重写而改变。
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Text;
using Microsoft.Win32;

namespace DshWidget
{
    internal sealed class Snap
    {
        public string Id = "";
        public string Title = "";
        public string Note = "";
        public string Level;    // null / warn / stuck
        public string Reason;   // flat / retry
        public double P;
        public int Turn;        // log entries 的 turn：副标题「第 N 轮」用它
        public DateTime AtUtc;
        /// <summary>9.22 只给对照样张用：右端形态覆盖（-1 = 跟随 Preview.FillCap）。</summary>
        public int Cap = -1;
    }

    internal sealed class Snapshot
    {
        public readonly List<Snap> Sessions = new List<Snap>();
        public DateTime SavedAtUtc;
        public string Color = "#90AFFF";
        public double Opacity = 0.55;
        public bool Flow = true;
        public string Error;
    }

    internal static class Data
    {
        public static string DefaultLogPath()
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".dsh", "session-progress.log.json");
        }

        public static string DefaultConfigPath()
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".dsh", "session-progress.config.json");
        }

        public static string BeatPath(string logPath)
        {
            string dir = Path.GetDirectoryName(logPath);
            return string.IsNullOrEmpty(dir)
                ? "session-progress.host.json"
                : Path.Combine(dir, "session-progress.host.json");
        }

        private static DateTime ParseTime(object value)
        {
            string text = value as string;
            if (string.IsNullOrEmpty(text)) return DateTime.MinValue;
            DateTimeOffset parsed;
            if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out parsed))
                return parsed.UtcDateTime;
            return DateTime.MinValue;
        }

        private static string ReadAll(string path)
        {
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                       FileShare.ReadWrite | FileShare.Delete))
            using (var reader = new StreamReader(stream, Encoding.UTF8))
                return reader.ReadToEnd();
        }

        /// <summary>半截 JSON 重试三次：插件侧已改原子写，旧版本仍可能直接覆盖写。</summary>
        public static Snapshot Read(string logPath, string configPath)
        {
            string text = null;
            Exception last = null;
            for (int attempt = 0; attempt < 3 && text == null; attempt++)
            {
                try { text = ReadAll(logPath); }
                catch (Exception error)
                {
                    last = error;
                    System.Threading.Thread.Sleep(60);
                }
            }
            if (text == null)
                return new Snapshot { Error = last != null ? last.Message : "日志不可读" };

            Dictionary<string, object> root;
            try
            {
                root = Json.Object(Json.Parse(text));
            }
            catch (Exception error)
            {
                return new Snapshot { Error = "解析失败：" + error.Message };
            }
            if (root == null) return new Snapshot { Error = "日志为空" };

            var snapshot = new Snapshot();
            snapshot.SavedAtUtc = ParseTime(Json.Get(root, "savedAt"));

            List<object> entries = Json.Array(Json.Get(root, "entries"));
            if (entries == null) return snapshot;

            var latest = new Dictionary<string, Snap>(StringComparer.Ordinal);
            foreach (object raw in entries)
            {
                Dictionary<string, object> entry = Json.Object(raw);
                if (entry == null) continue;
                string id = Json.Str(entry, "sessionId");
                if (string.IsNullOrEmpty(id)) continue;

                DateTime at = ParseTime(Json.Get(entry, "at"));
                Snap existing;
                if (latest.TryGetValue(id, out existing) && existing.AtUtc >= at) continue;

                var snap = new Snap();
                snap.Id = id;
                snap.Title = Json.Str(entry, "sessionTitle") ?? "";
                snap.P = Json.Num(entry, "p", 0);
                snap.Note = Json.Str(entry, "note") ?? "";
                snap.Turn = (int)Json.Num(entry, "turn", 0);
                snap.AtUtc = at;

                // phase=active 只是「没关掉」；是否还在跑由 savedAt 的新鲜度兜底。
                string phase = Json.Str(entry, "phase");
                if (phase != "active")
                {
                    latest.Remove(id);
                    continue;
                }

                Dictionary<string, object> stall = Json.Object(Json.Get(entry, "stall"));
                if (stall != null)
                {
                    snap.Level = Json.Str(stall, "level");
                    snap.Reason = Json.Str(stall, "reason");
                }
                latest[id] = snap;
            }

            foreach (KeyValuePair<string, Snap> pair in latest)
                snapshot.Sessions.Add(pair.Value);

            // 紧急度：卡住 > 停滞 > 在跑；同级按最近一次采样倒序。
            snapshot.Sessions.Sort(delegate(Snap a, Snap b)
            {
                int ra = Rank(a), rb = Rank(b);
                if (ra != rb) return ra.CompareTo(rb);
                return b.AtUtc.CompareTo(a.AtUtc);
            });

            ReadLook(configPath, snapshot);
            return snapshot;
        }

        public static int Rank(Snap s)
        {
            if (s.Level == "stuck") return 0;
            if (s.Level == "warn") return 1;
            return 2;
        }

        private static void ReadLook(string configPath, Snapshot snapshot)
        {
            try
            {
                if (string.IsNullOrEmpty(configPath) || !File.Exists(configPath)) return;
                Dictionary<string, object> cfg = Json.Object(Json.Parse(ReadAll(configPath)));
                if (cfg == null) return;
                string color = Json.Str(cfg, "color");
                if (!string.IsNullOrEmpty(color) && color.Length == 7 && color[0] == '#')
                    snapshot.Color = color;
                object flow = null;
                if (cfg.ContainsKey("flow")) flow = cfg["flow"];
                if (flow is bool) snapshot.Flow = (bool)flow;
                double opacity = Json.Num(cfg, "opacity", 0.55);
                snapshot.Opacity = Math.Max(0.25, Math.Min(0.8, opacity));
            }
            catch (Exception) { }
        }

        public static string ShortTitle(Snap snap)
        {
            string title = snap.Title;
            if (string.IsNullOrEmpty(title))
                title = snap.Id.Length > 10 ? snap.Id.Substring(0, 8) : snap.Id;
            return title.Trim();
        }

        public static string ChipLabel(Snap snap)
        {
            if (snap.Level == "stuck") return snap.Reason == "retry" ? "死循环" : "卡住";
            if (snap.Level == "warn") return snap.Reason == "retry" ? "打转" : "停滞";
            return null;
        }

        /// <summary>lib/client.js 的 hueOf：同一会话在侧栏、面板、小窗永远同色。</summary>
        public static double HueOf(string id)
        {
            int h = 7;
            if (id == null) return h;
            for (int i = 0; i < id.Length; i++) h = (h * 31 + id[i]) % 360;
            return h;
        }

        public static Color HslToRgb(double h, double s, double l)
        {
            h = ((h % 360) + 360) % 360 / 360.0;
            double c = (1 - Math.Abs(2 * l - 1)) * s;
            double x = c * (1 - Math.Abs((h * 6) % 2 - 1));
            double m = l - c / 2;
            double r = 0, g = 0, b = 0;
            if (h < 1.0 / 6) { r = c; g = x; }
            else if (h < 2.0 / 6) { r = x; g = c; }
            else if (h < 3.0 / 6) { g = c; b = x; }
            else if (h < 4.0 / 6) { g = x; b = c; }
            else if (h < 5.0 / 6) { r = x; b = c; }
            else { r = c; b = x; }
            return Color.FromArgb(
                (int)Math.Round((r + m) * 255),
                (int)Math.Round((g + m) * 255),
                (int)Math.Round((b + m) * 255));
        }

        public static Color Accent(Snapshot snapshot)
        {
            try
            {
                string hex = snapshot != null ? snapshot.Color : "#90AFFF";
                return Color.FromArgb(
                    byte.Parse(hex.Substring(1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture),
                    byte.Parse(hex.Substring(3, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture),
                    byte.Parse(hex.Substring(5, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
            }
            catch (Exception)
            {
                return Color.FromArgb(0x90, 0xAF, 0xFF);
            }
        }

        public static bool HostBeatFresh(string logPath, double seconds)
        {
            try
            {
                string beat = BeatPath(logPath);
                if (!File.Exists(beat)) return false;
                return (DateTime.UtcNow - File.GetLastWriteTimeUtc(beat)).TotalSeconds < seconds;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }

    internal static class Theme
    {
        private const string Key = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";

        /// <summary>
        /// 仅 --theme-flip-test 用：非 null 时 IsLight() 直接返回它。
        /// 目的不是绕开取色，而是让「Theme.IsLight() → Palette.Of → ApplyFrame → Rebuild」
        /// 这条真实链路在系统主题不变的前提下被驱动一遍（取色这一步换成替身，其余原封不动）。
        /// 正常运行时恒为 null，代码路径与之前完全相同。
        /// </summary>
        public static bool? Override;

        /// <summary>
        /// 9.25：主题来源改为「跟随 DSH」。优先级 Override（仅 --theme-flip-test 用）> DSH 设置 > 系统。
        /// DSH 侧读 profile 的 cordis.patch.yml 里 ui-theme 块的 preference：
        /// light / dark 直接用；preference: system 才**回落到注册表**（那本来就是「跟随系统」的语义，
        /// DSH 客户端也是这么解的），所以这一档不算 fallback，来源记作 system。
        /// 解析不出来（文件缺失 / 没有 ui-theme 块 / 没有 preference / 值不认识）时回落系统，
        /// 来源记作 system-fallback(&lt;原因&gt;)，原因同时进 --dump 与主题日志。
        /// </summary>
        public static bool IsLight()
        {
            if (Override.HasValue)
            {
                Source = "override";
                return Override.Value;
            }

            string path = string.IsNullOrEmpty(DshSettingsPath) ? DefaultDshSettings() : DshSettingsPath;
            string why;
            string pref = DshPreference(path, out why);
            LastDshPref = pref;
            LastWhy = why;
            LastPath = path;

            if (pref == "light") { Source = "dsh-light"; return true; }
            if (pref == "dark") { Source = "dsh-dark"; return false; }

            bool light = SystemIsLight();
            Source = pref == "system" ? "system" : "system-fallback(" + why + ")";
            return light;
        }

        /// <summary>真正的系统取色（9.25 之前 IsLight 的全部逻辑原样搬过来）。</summary>
        public static bool SystemIsLight()
        {
            return W.RegDword(new IntPtr(unchecked((int)0x80000001)), Key, "AppsUseLightTheme");
        }

        // ---------------------------------------------------------------- 9.25 DSH 设置源

        /// <summary>--dsh-settings <path>：非空时顶替默认 profile 路径（反面断言 / 旁路取证用）。</summary>
        public static string DshSettingsPath;

        /// <summary>上一次判定实际走的来源：dsh-light / dsh-dark / system / system-fallback(...) / override。</summary>
        public static string Source = "unresolved";

        /// <summary>上一次解析到的 preference（light/dark/system），解析失败为 null。</summary>
        public static string LastDshPref;

        /// <summary>上一次解析失败的原因（dsh-missing / dsh-no-theme-block / …），成功时为 null。</summary>
        public static string LastWhy;

        /// <summary>上一次实际读的配置文件路径（日志用）。</summary>
        public static string LastPath;

        // mtime + 长度 作为缓存键：每秒轮询只 stat 一次，文件没动就不重读不重解析。
        private static string _cachedPath;
        private static DateTime _cachedMtime;
        private static long _cachedLen = -1L;
        private static string _cachedPref;
        private static string _cachedWhy = "dsh-missing";

        public static string DefaultDshSettings()
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrEmpty(home)) home = ".";
            return Path.Combine(home, ".dsh" + Path.DirectorySeparatorChar + "profiles"
                + Path.DirectorySeparatorChar + "desktop", "cordis.patch.yml");
        }

        private static string DshPreference(string path, out string why)
        {
            why = "dsh-missing";
            DateTime mtime;
            long len;
            try
            {
                if (!File.Exists(path))
                {
                    if (_cachedPath == path)
                    {
                        _cachedPath = null;
                        _cachedMtime = DateTime.MinValue;
                        _cachedLen = -1L;
                        _cachedPref = null;
                        _cachedWhy = "dsh-missing";
                    }
                    return null;
                }
                var fi = new FileInfo(path);
                mtime = fi.LastWriteTimeUtc;
                len = fi.Length;
            }
            catch (Exception)
            {
                why = "dsh-stat-failed";
                return null;
            }

            if (_cachedPath == path && _cachedMtime == mtime && _cachedLen == len)
            {
                why = _cachedWhy;
                return _cachedPref;
            }

            string pref;
            string reason;
            ParseDshProfile(path, out pref, out reason);
            _cachedPath = path;
            _cachedMtime = mtime;
            _cachedLen = len;
            _cachedPref = pref;
            _cachedWhy = reason;
            why = reason;
            return pref;
        }

        /// <summary>
        /// 只认 YAML 子集：顶层数组项 `- id: ui-theme` 之后、到下一个同级 `- ` 项或缩进退回之前，
        /// 第一个 `preference:` 键。注释行与行尾注释一律跳过；键值两侧引号剥掉。
        /// </summary>
        private static void ParseDshProfile(string path, out string pref, out string why)
        {
            pref = null;
            why = "dsh-missing";

            string[] lines;
            try
            {
                lines = File.ReadAllLines(path, Encoding.UTF8);
            }
            catch (Exception)
            {
                why = "dsh-unreadable";
                return;
            }

            int start = -1;
            int blockIndent = 0;
            for (int i = 0; i < lines.Length; i++)
            {
                string raw = lines[i];
                if (IsBlankOrComment(raw)) continue;
                int ind = IndentOf(raw);
                string body = raw.Substring(ind);
                if (body.Length < 3 || body[0] != '-' || body[1] != ' ') continue;
                string k, v;
                if (!TryKeyValue(body.Substring(2).Trim(), out k, out v)) continue;
                if (k == "id" && Unquote(v) == "ui-theme") { start = i + 1; blockIndent = ind; break; }
            }
            if (start < 0) { why = "dsh-no-theme-block"; return; }

            for (int i = start; i < lines.Length; i++)
            {
                string raw = lines[i];
                if (IsBlankOrComment(raw)) continue;
                int ind = IndentOf(raw);
                string body = raw.Substring(ind).TrimEnd();
                if (ind < blockIndent) break;                                  // 退出数组
                if (ind == blockIndent && body.Length > 1 && body[0] == '-' && body[1] == ' ') break;  // 下一个顶层项

                string k, v;
                if (!TryKeyValue(body, out k, out v)) continue;
                if (k != "preference") continue;

                string val = Unquote(v);
                if (val == "light" || val == "dark" || val == "system") { pref = val; why = null; }
                else why = "dsh-bad-preference";
                return;
            }
            why = "dsh-no-preference";
        }

        private static bool IsBlankOrComment(string raw)
        {
            string t = raw.Trim();
            return t.Length == 0 || t[0] == '#';
        }

        private static int IndentOf(string raw)
        {
            int i = 0;
            while (i < raw.Length && (raw[i] == ' ' || raw[i] == '\t')) i++;
            return i;
        }

        private static bool TryKeyValue(string body, out string key, out string value)
        {
            key = null;
            value = null;
            int colon = body.IndexOf(':');
            if (colon <= 0) return false;
            key = body.Substring(0, colon).Trim();
            if (key.Length == 0) return false;
            string rest = body.Substring(colon + 1);
            for (int i = 0; i < rest.Length; i++)
            {
                // 只在空白后的 '#' 才算注释起点：本机实测 profile 里的值没有带空格井号的情况
                if (rest[i] == '#' && (i == 0 || rest[i - 1] == ' ' || rest[i - 1] == '\t'))
                {
                    rest = rest.Substring(0, i);
                    break;
                }
            }
            value = rest.Trim();
            return true;
        }

        private static string Unquote(string v)
        {
            if (v == null) return null;
            string t = v.Trim();
            if (t.Length >= 2)
            {
                char a = t[0];
                char b = t[t.Length - 1];
                if ((a == '"' && b == '"') || (a == '\'' && b == '\'')) t = t.Substring(1, t.Length - 2);
            }
            return t.Trim();
        }
    }

    /// <summary>一套配色：浅色走 F2F2F7 系，深色走 1C1C1E 系。</summary>
    internal sealed class Palette
    {
        public Color Card;
        public Color Hairline;      // 9.16 的 old 档（压在卡片最外沿，v34 部署行为）
        public Color HairlineInset; // 9.16 起用的档：内缩 1 设备像素 + 降到 spec 附近
        public Color Primary;
        public Color Secondary;
        public Color RowBase;
        public Color Track;      // 缩小态细进度条的底
        public Color BarFill;    // 缩小态细进度条的进度色（浅色下 #90AFFF 对浅底不够，单独给一支）
        /// <summary>9.24 P1：进度填充块内沿 1 DIP 描边的颜色（RGB 部分）。</summary>
        public Color FillEdge;
        /// <summary>9.24 P1：描边 alpha（再乘填充块自身 alpha，跟随淡出/停滞）。</summary>
        public float FillEdgeAlpha;
        /// <summary>9.24 P2：悬停圆钮 1 DIP 描边的 alpha（再乘悬停淡入 alpha）。</summary>
        public float KnobEdgeAlpha;
        public float FillAlpha;  // 进度填充块的整体不透明度（深色下压暗，保证白字对比度）
        public float ShadowStrength; // 卡片外阴影强度（浅底上 0.42 太重，见 9.23）
        public bool Light;

        public static Palette Of(bool light)
        {
            var p = new Palette();
            p.Light = light;
            if (light)
            {
                // 9.23 浅色档：按 HIG 的 base/elevated 分层与 4.5:1 文字底线重定，
                // 逐项数字见验收报告 9.23.4 的对比度表。改一个值就要重跑 contrast.py。
                p.Card = Color.FromArgb(0xF2, 0xF2, 0xF7);
                p.Hairline = Color.FromArgb(20, 0, 0, 0);          // 黑 8%（old 档）
                p.HairlineInset = Color.FromArgb(15, 0, 0, 0);      // 黑 6%（内缩档）
                p.Primary = Color.FromArgb(0x1C, 0x1C, 0x1E);
                // 原为 60%（#3C3C43@150）。60% 在卡底上只有 3.30:1、在填充块上 2.48:1，
                // 10px 副标题两端都不够；改实色后卡底 9.04:1、填充块 4.69:1。
                p.Secondary = Color.FromArgb(0x3C, 0x3C, 0x43);
                // 原为黑 6.7%（Δ16/255、1.13:1），浅色下行底几乎看不出；10.2% 后 Δ24、1.24:1
                p.RowBase = Color.FromArgb(26, 0, 0, 0);
                p.Track = Color.FromArgb(0xC9, 0xC9, 0xD2);        // 缩小态细条底
                p.FillAlpha = 1.00f;   // #90AFFF 原样；卡底色字 7.91:1
                p.BarFill = Color.FromArgb(0x3D, 0x66, 0xC2);      // 细条进度色：对 Track 3.51:1、对卡底 4.83:1
                // 9.24 P1：#3D66C2 压在被填充块铺满的像素上。指令给的是 @30%，
                // 但 30% 实测只有 1.97:1（对行底 #D9D9DE），按同一条 3:1 判据只能往上抬：
                // 75% 是首个过线的值（3.006），这里取 85% 留余量。
                // 取 80% 时名义色 3.137 过线，但渲染像素实测描边内侧最深一列只有 #5076CD = 3.101
                // （笔外侧半像素被抗锯齿摊薄），余量太薄，所以再抬到 85%。
                p.FillEdge = Color.FromArgb(0x3D, 0x66, 0xC2);
                p.FillEdgeAlpha = 0.85f;
                // 9.24 P2：钮真正压着的面是行底 #D9D9DE（不是卡底 #F2F2F7 —— 第一版按卡底算
                // 才取 0.40，实测像素一看周围是行底）。按行底算 0.40 只有 2.49，
                // 首个过线是 0.50（3.18），取 0.55 留余量：− 3.64、× 5.72。
                p.KnobEdgeAlpha = 0.55f;
                p.ShadowStrength = 0.16f;                          // 浅底不需要 0.42 的黑影
            }
            else
            {
                p.Card = Color.FromArgb(0x1C, 0x1C, 0x1E);
                p.Hairline = Color.FromArgb(26, 0xFF, 0xFF, 0xFF);  // 白 10%（old 档）
                p.HairlineInset = Color.FromArgb(13, 0xFF, 0xFF, 0xFF); // 白 5%（内缩档，28 → 39）
                p.Primary = Color.FromArgb(0xF2, 0xF2, 0xF7);
                p.Secondary = Color.FromArgb(140, 0xEB, 0xEB, 0xF5);
                p.RowBase = Color.FromArgb(16, 0xFF, 0xFF, 0xFF);
                p.Track = Color.FromArgb(0x3A, 0x3A, 0x40);
                // #90AFFF 直接铺在深底上，白字只有 2.2:1；压到 50% 后近似 #56688E，白字 5.2:1
                p.FillAlpha = 0.50f;
                p.BarFill = Color.FromArgb(0x90, 0xAF, 0xFF);       // 深色细条沿用 Accent
                // 9.24 P1：深色行底 #2A2A2C 很暗，再压深描边只会贴近行底（#3D66C2@30% 实测 2.73，
                // 比改前 2.79 还低），所以深色这一侧必须往亮走：同一支 Accent 提亮到 18% → 3.2:1。
                p.FillEdge = Color.FromArgb(0x90, 0xAF, 0xFF);
                // 18% 名义 3.291，渲染实测最深列 #61729E = 3.007（贴线）；24% 实测 3.068 仍薄，
                // 34% 实测 3.28，留出与浅色侧相同的余量。
                p.FillEdgeAlpha = 0.34f;
                // 9.24 P2：深色不能沿用 0.40 —— 卡底 #1C1C1E 太暗，深描边把 × （#FF5F57）
                // 压成 #A44440、只有 2.82，比不加边还差；降到 15% 后 #DD554E = 4.44（− 8.53）。
                p.KnobEdgeAlpha = 0.15f;
                p.ShadowStrength = 0.42f;                           // 深色档原值，不动
            }
            return p;
        }
    }
}

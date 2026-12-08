// 语义层：把 log 快照折成「卡片上要画什么」。只做决定，不碰坐标和像素。
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;

namespace DshWidget
{
    internal sealed class Composition
    {
        public ViewModel View;
        public Layout Layout;
        public string Bucket;
        public int TotalSessions;
        public int ShownSessions;
        public bool Capsule;

        public int Width { get { return Layout.W; } }
        public int Height { get { return Layout.H; } }
    }

    internal static class Compose
    {
        public const int MaxRows = 3;
        public const int NoteChars = 18;

        public static Composition Build(Snapshot snapshot, string bucket, bool light,
            FontSet fonts, float scale, float t, float flowPhase, bool reduceMotion)
        {
            var cc = new Composition();
            cc.Bucket = bucket;
            cc.TotalSessions = snapshot.Sessions.Count;

            var view = new ViewModel();
            view.Palette = Palette.Of(light);
            view.Fonts = fonts;
            view.T = t;
            view.FlowPhase = flowPhase;
            view.ReduceMotion = reduceMotion;

            bool stale = bucket != "fresh";
            int total = snapshot.Sessions.Count;

            if (total == 0)
            {
                view.Capsule = true;
                view.CapsuleText = CapsuleText(snapshot, bucket);
                cc.Capsule = true;
                cc.ShownSessions = 0;
            }
            else
            {
                int shown = Math.Min(total, MaxRows);
                int real = Math.Min(total, MaxRows);   // 3 行真，第 3 行末尾挂「+N」
                for (int i = 0; i < real; i++)
                {
                    Snap s = snapshot.Sessions[i];
                    var row = new RowModel();
                    row.Id = s.Id;
                    row.Title = Data.ShortTitle(s);
                    row.Turn = s.Turn;
                    row.Note = s.Note;
                    row.Subtitle = Subtitle(s);
                    row.Chip = Data.ChipLabel(s);
                    row.ChipStuck = s.Reason != "retry";   // 停滞/卡住 = 黄 chip；打转/死循环 = 蓝灰 chip
                    row.P = (float)Math.Max(0.0, Math.Min(100.0, s.P));
                    row.Dot = DotColor(s.Id, light);
                    row.Stale = stale;
                    row.Flow = snapshot.Flow && s.Level == null && !stale;
                    row.FillCap = s.Cap;   // 9.22 对照样张用，真数据永远是 -1
                    view.Rows.Add(row);
                }
                if (total > real && real > 0)
                    view.Rows[real - 1].More = "+" + (total - real);
                cc.ShownSessions = view.Rows.Count;
            }

            cc.Layout = Layout.Build(view.Rows.Count, cc.Capsule, scale, t);
            cc.View = view;
            return cc;
        }

        /// <summary>「第 N 轮 · {note}」，note 取 log entries 最新一条，截 18 字；空则给估计口径。</summary>
        public static string Subtitle(Snap s)
        {
            string note = (s.Note ?? "").Trim();
            if (note.Length > NoteChars) note = note.Substring(0, NoteChars) + "…";
            if (note.Length == 0) note = "12 次估计";
            if (s.Turn > 0) return "第 " + s.Turn.ToString(CultureInfo.InvariantCulture) + " 轮 · " + note;
            return note;
        }

        public static string Bucket(Snapshot snapshot, string logPath)
        {
            if (snapshot == null) return "dead";
            if (snapshot.Error != null) return "dead";
            if (Data.HostBeatFresh(logPath, 12)) return "fresh";
            if (snapshot.SavedAtUtc == DateTime.MinValue) return "dead";
            double age = (DateTime.UtcNow - snapshot.SavedAtUtc).TotalSeconds;
            if (age <= 90) return "fresh";
            if (age <= 300) return "stale";
            return "dead";
        }

        public static string CapsuleText(Snapshot snapshot, string bucket)
        {
            if (snapshot.Error != null) return "读不到进度 · " + Clock(DateTime.Now);
            if (bucket == "dead") return "未连接 · 等 DSH 回来";
            DateTime at = snapshot.SavedAtUtc == DateTime.MinValue
                ? DateTime.Now : snapshot.SavedAtUtc.ToLocalTime();
            return "没有任务在跑 · " + Clock(at) + " 更新";
        }

        private static string Clock(DateTime local)
        {
            return local.ToString("HH:mm", CultureInfo.InvariantCulture);
        }

        public static Color DotColor(string id, bool light)
        {
            double hue = Data.HueOf(id);
            return light ? Data.HslToRgb(hue, 0.62, 0.50) : Data.HslToRgb(hue, 0.66, 0.62);
        }
    }
}

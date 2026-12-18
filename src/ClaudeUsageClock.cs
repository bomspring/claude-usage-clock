// ClaudeUsageClock — 화면에 떠 있는 가로형 Claude 사용량 위젯 (시계형 6종 + 레이스 4종)
// 사용량은 있는 곳에서 모아 칸마다 가장 새 값을 쓴다(리셋이 늦은 창 → 같은 창이면 큰 값):
//   · Claude Code 상태줄 — 메뉴에서 연결하면 Claude Code 가 상태줄을 그릴 때 이 exe(--clock-statusline)에 5시간 · 7일 값을 넘겨준다
//   · Claude 데스크톱 앱 「설정 → 사용량」 화면 — 앱 창이 맨 앞일 때 화면의 진행 막대를 UI Automation 으로 읽는다(페이블 값은 여기에만 있다)
//   · ClaudeUsageTray(별도 트레이 도구)가 있으면 그 파일(%LOCALAPPDATA%\ClaudeUsageTray)
// 토큰 · 쿠키 · 서버 조회는 쓰지 않는다.
// 빌드: Build.ps1 — Windows 기본 .NET Framework 4 csc(C# 5 문법)만 쓴다.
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
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using System.Windows.Automation;
using Microsoft.Win32;

namespace ClaudeUsageClock
{
    static class Program
    {
        [DllImport("user32.dll")] static extern bool SetProcessDPIAware();

        [STAThread]
        static int Main(string[] args)
        {
            if (args.Length > 0 && args[0] == StatusLine.Switch) return StatusLine.Run(args);   // Claude Code 상태줄로 불린 경우(창 없이 바로 끝남)
            try { SetProcessDPIAware(); } catch { }
            var opt = Options.Parse(args);
            if (opt.Render != null || opt.IconOut != null) return Preview.Run(opt);
            bool created;
            using (var mutex = new Mutex(true, "ClaudeUsageClock_Singleton", out created))
            {
                if (!created) return 0;
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new ClockForm());
                GC.KeepAlive(mutex);
            }
            return 0;
        }
    }

    // 미리보기 PNG 를 뽑는 개발용 옵션: --render out.png [--theme all|clock|race|<테마 키>] [--scale 1] [--session 37] [--weekly 68]
    //                                    [--fable 94] [--dotcolor yellow|green|orange|white|blue|all] [--countdown 2:14] [--anim 0.3] [--hover] [--drag] [--stale] [--dim]
    //               작업 표시줄 아이콘: --icon out.png
    sealed class Options
    {
        public string Render, Theme = "all", Countdown = "2:14", IconOut, Dots = "yellow";
        public float Scale = 1f, Anim = -1f;
        public int Session = 37, Weekly = 68, Fable = 94;
        public bool Hover, Drag, Stale, Dim;

        public static Options Parse(string[] a)
        {
            var o = new Options();
            for (int i = 0; i < a.Length; i++)
            {
                string v = i + 1 < a.Length ? a[i + 1] : "";
                switch (a[i].ToLowerInvariant())
                {
                    case "--render": o.Render = v; i++; break;
                    case "--theme": o.Theme = v; i++; break;
                    case "--scale": o.Scale = float.Parse(v, CultureInfo.InvariantCulture); i++; break;
                    case "--anim": o.Anim = float.Parse(v, CultureInfo.InvariantCulture); i++; break;
                    case "--session": o.Session = int.Parse(v, CultureInfo.InvariantCulture); i++; break;
                    case "--weekly": o.Weekly = int.Parse(v, CultureInfo.InvariantCulture); i++; break;
                    case "--fable": o.Fable = int.Parse(v, CultureInfo.InvariantCulture); i++; break;
                    case "--countdown": o.Countdown = v; i++; break;
                    case "--hover": o.Hover = true; break;
                    case "--drag": o.Drag = true; break;
                    case "--stale": o.Stale = true; break;
                    case "--dim": o.Dim = true; break;
                    case "--icon": o.IconOut = v; i++; break;
                    case "--dotcolor": o.Dots = v; i++; break;
                }
            }
            return o;
        }
    }

    // ───────────────────────────── 데이터 ─────────────────────────────

    // 데이터 폴더. 시험할 때는 환경 변수로 다른 폴더를 쓴다(실제 위젯 · Claude Code 설정을 건드리지 않게).
    static class ClockPaths
    {
        static string Env(string name, string fallback)
        {
            string v = Environment.GetEnvironmentVariable(name);
            return string.IsNullOrEmpty(v) ? fallback : v;
        }
        static string Local { get { return Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData); } }
        public static string Home { get { return Env("CLAUDE_USAGE_CLOCK_DIR", Path.Combine(Local, "ClaudeUsageClock")); } }
        public static string Tray { get { return Env("CLAUDE_USAGE_TRAY_DIR", Path.Combine(Local, "ClaudeUsageTray")); } }
        public static string ClaudeConfig
        {
            get { return Env("CLAUDE_CONFIG_DIR", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude")); }
        }
    }

    // 사용량 막대 하나: 비율(0~100) · 리셋 시각 · 읽은 시각(둘 다 Unix 초, 리셋을 모르면 0)
    sealed class Meter
    {
        public string Key;
        public double Pct;
        public long Reset, At;
    }

    // 시계가 직접 받은 값(Claude Code 상태줄 · Claude 앱 화면)을 남기는 작은 TSV — 한 줄 = 키 \t 비율 \t 리셋 \t 읽은 시각
    static class MeterStore
    {
        public const string CodeFile = "code-usage.tsv", DesktopFile = "desktop-usage.tsv";
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        static readonly DateTime Epoch0 = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        public static long Now { get { return ToEpoch(DateTime.UtcNow); } }
        public static long ToEpoch(DateTime utc) { return (long)(utc - Epoch0).TotalSeconds; }
        public static DateTime FromEpoch(long s) { return Epoch0.AddSeconds(s); }

        public static Dictionary<string, Meter> Load(string path)
        {
            var d = new Dictionary<string, Meter>(StringComparer.Ordinal);
            try
            {
                if (!File.Exists(path)) return d;
                string text;
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var sr = new StreamReader(fs, new UTF8Encoding(false), true)) text = sr.ReadToEnd();
                foreach (var line in text.Split('\n'))
                {
                    var f = line.TrimEnd('\r').Split('\t');
                    double pct; long reset, at;
                    if (f.Length != 4 || f[0].Length == 0) continue;
                    if (!double.TryParse(f[1], NumberStyles.Float, Inv, out pct) || !long.TryParse(f[2], NumberStyles.Integer, Inv, out reset)
                        || !long.TryParse(f[3], NumberStyles.Integer, Inv, out at)) continue;
                    d[f[0]] = new Meter { Key = f[0], Pct = pct, Reset = reset, At = at };
                }
            }
            catch { }
            return d;
        }

        // fresh 를 합쳐 저장한다(바뀐 게 있을 때만, 바꿨으면 true).
        // monotonic = 상태줄처럼 Claude Code 창 여러 개가 순서 없이 쓰는 값: 같은 창(리셋 시각)에서 줄어든 값 · 지난 창 값은 버린다.
        public static bool Merge(string dir, string file, IList<Meter> fresh, bool monotonic)
        {
            if (fresh == null || fresh.Count == 0) return false;
            try
            {
                using (var gate = new Mutex(false, @"Local\ClaudeUsageClock_" + file.Replace('.', '_')))
                {
                    bool owned;
                    try { owned = gate.WaitOne(1500); } catch (AbandonedMutexException) { owned = true; }
                    if (!owned) return false;
                    try
                    {
                        string path = Path.Combine(dir, file);
                        var cur = Load(path);
                        bool changed = false;
                        foreach (var m in fresh)
                        {
                            Meter old;
                            if (cur.TryGetValue(m.Key, out old))
                            {
                                if (monotonic && old.Reset > 0 && m.Reset > 0)
                                {
                                    if (old.Reset > m.Reset + 120) continue;                                   // 이미 다음 창 값이 있다
                                    if (Math.Abs(old.Reset - m.Reset) <= 120 && m.Pct < old.Pct) continue;     // 같은 창에서 늦게 온 옛 값
                                }
                                if (Math.Abs(old.Pct - m.Pct) < .01 && Math.Abs(old.Reset - m.Reset) <= 120 && m.At - old.At < 60) continue;   // 그대로면 1분 안엔 다시 안 씀
                            }
                            cur[m.Key] = m;
                            changed = true;
                        }
                        if (!changed) return false;
                        var sb = new StringBuilder();
                        foreach (var m in cur.Values)
                            sb.Append(m.Key).Append('\t').Append(m.Pct.ToString("0.##", Inv)).Append('\t')
                              .Append(m.Reset.ToString(Inv)).Append('\t').Append(m.At.ToString(Inv)).Append('\n');
                        Directory.CreateDirectory(dir);
                        string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                        try
                        {
                            File.WriteAllText(tmp, sb.ToString(), new UTF8Encoding(false));
                            if (File.Exists(path)) File.Replace(tmp, path, null); else File.Move(tmp, path);
                        }
                        finally { try { if (File.Exists(tmp)) File.Delete(tmp); } catch { } }
                        return true;
                    }
                    finally { gate.ReleaseMutex(); }
                }
            }
            catch { return false; }
        }
    }

    sealed class UsageSnapshot
    {
        public int Session = -1, Weekly = -1, Fable = -1;
        public DateTime? SessionReset, WeeklyReset, FetchedAt, FableReset, FableAt, SessionAt, WeeklyAt;   // 모두 UTC
        public bool Ok, Found;   // Found = 값 파일이 하나라도 있음 · Ok = 쓸 값이 하나라도 있음
        public string SessionFrom = "", WeeklyFrom = "", FableFrom = "";   // 어디서 온 값인지(메뉴에 표시)
    }

    // 값은 있는 곳에서 모은다: ClaudeUsageTray 파일(웹 · Claude 앱 화면 · Claude Code 상태줄) + 시계가 직접 받은 Claude Code 상태줄 · Claude 앱 화면.
    // 칸마다 가장 새 값을 고른다(Pick). 파일을 쓰는 중이라 못 읽으면 그 파일의 직전 내용을 쓴다.
    static class UsageSource
    {
        public const string FileName = "_web-usage.json", DesktopFileName = "_desktop-usage.json", CodeFileName = "_code-usage.tsv";
        public static string Dir { get { return ClockPaths.Tray; } }
        static readonly Dictionary<string, Dictionary<string, object>> lastJson = new Dictionary<string, Dictionary<string, object>>();

        sealed class Cand
        {
            public int Pct;
            public DateTime? Reset;
            public DateTime At;
            public string From;
        }

        public static UsageSnapshot Read()
        {
            var u = new UsageSnapshot();
            var session = new List<Cand>();
            var weekly = new List<Cand>();
            var fable = new List<Cand>();
            bool found = false;

            var web = LoadJson(Path.Combine(Dir, FileName));
            if (web != null)
            {
                found = true;
                object ok;
                var at = Time(web, "FetchedAt");
                if (web.TryGetValue("Ok", out ok) && ok is bool && (bool)ok && at.HasValue)
                {
                    Add(session, Int(web, "FiveHourPct"), Time(web, "FiveHourReset"), at.Value, "트레이(웹)");
                    Add(weekly, Int(web, "SevenDayPct"), Time(web, "SevenDayReset"), at.Value, "트레이(웹)");
                }
            }

            // ClaudeUsageTray가 Claude 데스크톱 앱 화면에서 읽어 둔 값(페이블 같은 모델별 주간 한도는 여기에만 있다)
            var desk = LoadJson(Path.Combine(Dir, DesktopFileName));
            if (desk != null)
            {
                found = true;
                var at = Time(desk, "FetchedAt");
                object dok;
                if (at.HasValue && !(desk.TryGetValue("Ok", out dok) && dok is bool && !(bool)dok))
                {
                    Add(session, Int(desk, "FiveHourPct"), Time(desk, "FiveHourReset"), at.Value, "트레이(Claude 앱)");
                    Add(weekly, Int(desk, "SevenDayPct"), Time(desk, "SevenDayReset"), at.Value, "트레이(Claude 앱)");
                    object scoped;
                    if (desk.TryGetValue("Scoped", out scoped) && scoped != null)
                    {
                        var list = scoped as object[];
                        if (list == null && scoped is System.Collections.ArrayList) list = ((System.Collections.ArrayList)scoped).ToArray();
                        if (list == null && scoped is Dictionary<string, object>) list = new[] { scoped };
                        if (list != null)
                            foreach (var o in list)
                            {
                                var m = o as Dictionary<string, object>;
                                object name;
                                if (m == null || !m.TryGetValue("Name", out name) || name == null) continue;
                                if (name.ToString().IndexOf("fable", StringComparison.OrdinalIgnoreCase) < 0) continue;
                                Add(fable, Int(m, "Pct"), Time(m, "Reset"), at.Value, "트레이(Claude 앱)");
                                break;
                            }
                    }
                }
            }

            if (ReadTrayCode(session, weekly)) found = true;
            if (AddMeters(Path.Combine(ClockPaths.Home, MeterStore.CodeFile), "Claude Code", session, weekly, fable)) found = true;
            if (AddMeters(Path.Combine(ClockPaths.Home, MeterStore.DesktopFile), "Claude 앱", session, weekly, fable)) found = true;

            u.Found = found;
            Cand c = Pick(session);
            if (c != null) { u.Session = c.Pct; u.SessionReset = c.Reset; u.SessionAt = c.At; u.SessionFrom = c.From; }
            c = Pick(weekly);
            if (c != null) { u.Weekly = c.Pct; u.WeeklyReset = c.Reset; u.WeeklyAt = c.At; u.WeeklyFrom = c.From; }
            c = Pick(fable);
            if (c != null) { u.Fable = c.Pct; u.FableReset = c.Reset; u.FableAt = c.At; u.FableFrom = c.From; }
            u.Ok = u.Session >= 0 || u.Weekly >= 0;
            if (u.SessionAt.HasValue && (!u.WeeklyAt.HasValue || u.SessionAt.Value >= u.WeeklyAt.Value)) u.FetchedAt = u.SessionAt;
            else u.FetchedAt = u.WeeklyAt;
            return u;
        }

        // 칸 하나에 쓸 값: 리셋 시각이 더 늦은 값(= 더 새 창)이 이긴다. 같은 창이면 사용률이 큰 값(창 안에서는 줄지 않으니 더 최근 값), 같으면 더 최근에 읽은 값.
        // Claude 앱 설정 화면은 열어 둔 채로 두면 갱신되지 않아서, 읽은 시각만 보면 옛 화면 값이 새 값처럼 보인다.
        static Cand Pick(List<Cand> list)
        {
            Cand best = null;
            foreach (var c in list)
                if (best == null || Better(c, best)) best = c;
            return best;
        }

        static bool Better(Cand a, Cand b)
        {
            if (a.Reset.HasValue && b.Reset.HasValue)
            {
                double gap = (a.Reset.Value - b.Reset.Value).TotalMinutes;
                if (gap > 10) return true;
                if (gap < -10) return false;
                if (a.Pct != b.Pct) return a.Pct > b.Pct;
                return a.At > b.At;
            }
            if (a.At != b.At) return a.At > b.At;
            return a.Reset.HasValue && !b.Reset.HasValue;
        }

        static void Add(List<Cand> list, int pct, DateTime? reset, DateTime at, string from)
        {
            if (pct < 0 || pct > 100 || at > DateTime.UtcNow.AddMinutes(10)) return;
            list.Add(new Cand { Pct = pct, Reset = reset, At = at, From = from });
        }

        // ClaudeUsageTray가 받은 Claude Code 상태줄 값: 1줄 = 5시간, 2줄 = 7일 — 비율 \t 리셋(Unix 초) \t 읽은 시각(Unix 초)
        static bool ReadTrayCode(List<Cand> session, List<Cand> weekly)
        {
            string path = Path.Combine(Dir, CodeFileName);
            try
            {
                if (!File.Exists(path)) return false;
                string text;
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var sr = new StreamReader(fs, true)) text = sr.ReadToEnd();
                var rows = text.Replace("\r", "").Split('\n');
                for (int i = 0; i < 2 && i < rows.Length; i++)
                {
                    var f = rows[i].Split('\t');
                    double pct; long reset, at;
                    if (f.Length != 3 || !double.TryParse(f[0], NumberStyles.Float, CultureInfo.InvariantCulture, out pct)
                        || !long.TryParse(f[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out reset)
                        || !long.TryParse(f[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out at)) continue;
                    Add(i == 0 ? session : weekly, (int)Math.Round(pct), MeterStore.FromEpoch(reset), MeterStore.FromEpoch(at), "트레이(Claude Code)");
                }
                return true;
            }
            catch { return false; }
        }

        static bool AddMeters(string path, string from, List<Cand> session, List<Cand> weekly, List<Cand> fable)
        {
            var d = MeterStore.Load(path);
            if (d.Count == 0) return false;
            foreach (var m in d.Values)
            {
                List<Cand> list = m.Key == "five_hour" ? session : m.Key == "seven_day" ? weekly
                    : m.Key.IndexOf("fable", StringComparison.OrdinalIgnoreCase) >= 0 ? fable : null;
                if (list != null) Add(list, (int)Math.Round(m.Pct), m.Reset > 0 ? (DateTime?)MeterStore.FromEpoch(m.Reset) : null, MeterStore.FromEpoch(m.At), from);
            }
            return true;
        }

        static Dictionary<string, object> LoadJson(string path)
        {
            if (!File.Exists(path)) { lock (lastJson) lastJson.Remove(path); return null; }
            try
            {
                string text;
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var sr = new StreamReader(fs, true)) text = sr.ReadToEnd();
                var d = new JavaScriptSerializer().DeserializeObject(text) as Dictionary<string, object>;
                if (d != null) { lock (lastJson) lastJson[path] = d; return d; }
            }
            catch { }
            lock (lastJson) { Dictionary<string, object> old; return lastJson.TryGetValue(path, out old) ? old : null; }
        }

        static int Int(Dictionary<string, object> d, string k)
        {
            object v;
            if (!d.TryGetValue(k, out v) || v == null) return -1;
            try { return (int)Math.Round(Convert.ToDouble(v, CultureInfo.InvariantCulture)); } catch { return -1; }
        }

        static DateTime? Time(Dictionary<string, object> d, string k)
        {
            object v;
            if (!d.TryGetValue(k, out v) || v == null) return null;
            if (v is DateTime)
            {
                var t = (DateTime)v;
                return t.Kind == DateTimeKind.Local ? t.ToUniversalTime() : DateTime.SpecifyKind(t, DateTimeKind.Utc);
            }
            string s = v.ToString();
            var m = Regex.Match(s, @"Date\((-?\d+)");
            if (m.Success) return new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMilliseconds(long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture));
            DateTimeOffset o;
            if (DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out o)) return o.UtcDateTime;
            if (DateTimeOffset.TryParse(s, CultureInfo.CurrentCulture, DateTimeStyles.AssumeLocal, out o)) return o.UtcDateTime;
            return null;
        }
    }

    // Claude Code 상태줄 연결: Claude Code 가 상태줄을 그릴 때마다 이 exe 를 부르며 넘겨주는 rate_limits(5시간 · 7일 사용률 · 리셋 시각)를 받아 둔다.
    // 원래 쓰던 상태줄 명령이 있으면 같은 입력으로 그대로 실행해 그 출력을 내보낸다(표시는 그대로, 값만 같이 받음). WinForms 는 쓰지 않는다(빨리 끝나게).
    static class StatusLine
    {
        public const string Switch = "--clock-statusline";
        public const string ShellHint = " \"${BASH}\"";   // Git Bash 가 부르면 bash 경로, PowerShell 이 부르면 빈 값
        static readonly UTF8Encoding Utf8 = new UTF8Encoding(false);

        public static int Run(string[] args)
        {
            byte[] input;
            try { var ms = new MemoryStream(); Console.OpenStandardInput().CopyTo(ms); input = ms.ToArray(); }
            catch { input = new byte[0]; }
            List<Meter> meters = null;
            try
            {
                meters = Parse(input, MeterStore.Now);
                MeterStore.Merge(ClockPaths.Home, MeterStore.CodeFile, meters, true);
            }
            catch { }
            string packed = args.Length > 1 ? args[1] : "-";
            string bash = args.Length > 2 ? args[2] : null;
            if (!string.IsNullOrEmpty(packed) && packed != "-")
            {
                try { return RunOriginal(Unpack(packed), bash, input); } catch { }
            }
            try
            {
                var o = Console.OpenStandardOutput();
                var b = Utf8.GetBytes(Text(meters));
                o.Write(b, 0, b.Length);
                o.Flush();
            }
            catch { }
            return 0;
        }

        // {"rate_limits":{"five_hour":{"used_percentage":23.5,"resets_at":1738425600},"seven_day":{...}}}
        public static List<Meter> Parse(byte[] input, long now)
        {
            var list = new List<Meter>();
            if (input == null || input.Length == 0) return list;
            var root = new JavaScriptSerializer().DeserializeObject(Utf8.GetString(input).TrimStart('﻿')) as Dictionary<string, object>;
            object o;
            if (root == null || !root.TryGetValue("rate_limits", out o)) return list;
            var rates = o as Dictionary<string, object>;
            if (rates == null) return list;
            foreach (var kv in rates)
            {
                var w = kv.Value as Dictionary<string, object>;
                object pv, rv;
                if (w == null || !w.TryGetValue("used_percentage", out pv) || pv == null || pv is bool) continue;
                double pct;
                try { pct = Convert.ToDouble(pv, CultureInfo.InvariantCulture); } catch { continue; }
                if (double.IsNaN(pct) || pct < 0 || pct > 100) continue;
                long reset = w.TryGetValue("resets_at", out rv) ? Epoch(rv) : 0;
                long span = kv.Key == "five_hour" ? 5 * 3600 : 7 * 86400;
                if (reset != 0 && (reset <= now || reset > now + span + 600)) continue;   // 이미 지난 창 · 엉뚱한 값
                string key = kv.Key == "five_hour" || kv.Key == "seven_day" ? kv.Key : "scoped:" + kv.Key;
                list.Add(new Meter { Key = key, Pct = pct, Reset = reset, At = now });
            }
            return list;
        }

        static long Epoch(object v)
        {
            if (v == null || v is bool) return 0;
            var s = v as string;
            if (s != null)
            {
                long n;
                if (long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out n)) return n > 100000000000L ? n / 1000 : n;
                DateTimeOffset t;
                if (DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out t)) return MeterStore.ToEpoch(t.UtcDateTime);
                return 0;
            }
            try
            {
                long n = (long)Convert.ToDouble(v, CultureInfo.InvariantCulture);
                return n > 100000000000L ? n / 1000 : n;
            }
            catch { return 0; }
        }

        public static string Text(List<Meter> meters)
        {
            var parts = new List<string>();
            if (meters != null)
                foreach (var key in new[] { "five_hour", "seven_day" })
                    foreach (var m in meters)
                        if (m.Key == key) parts.Add((key == "five_hour" ? "5h " : "7d ") + Math.Round(m.Pct).ToString(CultureInfo.InvariantCulture) + "%");
            return string.Join("  ", parts.ToArray());
        }

        public static string Pack(string s) { return Convert.ToBase64String(Utf8.GetBytes(s)).TrimEnd('=').Replace('+', '-').Replace('/', '_'); }
        public static string Unpack(string s)
        {
            s = s.Replace('-', '+').Replace('_', '/');
            return Utf8.GetString(Convert.FromBase64String(s.PadRight((s.Length + 3) / 4 * 4, '=')));
        }

        // 원래 상태줄 명령을 Claude Code 가 쓰던 셸(Git Bash 면 bash, 아니면 PowerShell)로 같은 입력을 주고 실행한다. 출력은 그대로 Claude Code 로 간다.
        static int RunOriginal(string packedJson, string bashHint, byte[] input)
        {
            string original = new JavaScriptSerializer().Deserialize<string>(packedJson);
            string bash = FindBash(bashHint);
            ProcessStartInfo si;
            if (bash != null) si = new ProcessStartInfo(bash, "-c " + Quote(original));
            else si = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
                "-NoLogo -NoProfile -NonInteractive -OutputFormat Text -EncodedCommand " + Convert.ToBase64String(Encoding.Unicode.GetBytes(
                    "$ProgressPreference='SilentlyContinue'; [Console]::InputEncoding=[Text.UTF8Encoding]::new($false); [Console]::OutputEncoding=[Text.UTF8Encoding]::new($false);\n" + original)));
            si.UseShellExecute = false;
            si.CreateNoWindow = true;
            si.RedirectStandardInput = true;
            try { Console.InputEncoding = Utf8; } catch { }   // 자식 입력 앞에 BOM 이 붙지 않게(콘솔이 없으면 원래 BOM 없는 인코딩)
            using (var p = Process.Start(si))
            {
                try { p.StandardInput.BaseStream.Write(input, 0, input.Length); }
                catch (IOException) { }
                finally { try { p.StandardInput.BaseStream.Close(); } catch { } }
                if (!p.WaitForExit(15000)) { try { p.Kill(); } catch { } return 1; }
                return p.ExitCode;
            }
        }

        static string FindBash(string hint)
        {
            if (string.IsNullOrEmpty(hint)) return null;   // PowerShell 이 부른 경우
            foreach (var f in new[] { hint, hint + ".exe", Environment.GetEnvironmentVariable("CLAUDE_CODE_GIT_BASH_PATH"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"Git\bin\bash.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Programs\Git\bin\bash.exe") })
            {
                try
                {
                    if (!string.IsNullOrEmpty(f) && Path.IsPathRooted(f) && Path.GetFileName(f).Equals("bash.exe", StringComparison.OrdinalIgnoreCase) && File.Exists(f)) return f;
                }
                catch { }
            }
            return null;
        }

        // Windows 명령줄 규칙으로 bash -c 의 인자 하나를 감싼다
        static string Quote(string arg)
        {
            return "\"" + Regex.Replace(Regex.Replace(arg, @"(\\*)""", "$1$1\\\""), @"(\\+)$", "$1$1") + "\"";
        }
    }

    // Claude Code 설정(~/.claude/settings.json)의 statusLine 을 이 시계로 연결 · 해제한다.
    // statusLine 부분만 글자 그대로 바꾸고 다른 설정은 건드리지 않는다. 원래 명령은 시계 명령 안에 담아 두었다가 해제하면 그대로 되돌린다.
    static class ClaudeCodeLink
    {
        public enum State { None, Ours, Tray, Other, Unsupported, Broken }
        static readonly Regex Tokens = new Regex(@"""(?:[^""\\]|\\.)*""|[{}\[\],:]|[^\s{}\[\],:""]+");
        static readonly JavaScriptSerializer Json = new JavaScriptSerializer();

        public static string SettingsFile { get { return Path.Combine(ClockPaths.ClaudeConfig, "settings.json"); } }
        static string Exe { get { return typeof(ClaudeCodeLink).Assembly.Location; } }

        sealed class Span
        {
            public int Key, First, End, CommaBefore = -1, CommaAfter = -1;
        }

        // 검증된 JSON 에서 객체(start = '{' 자리)의 직속 키 하나의 자리를 찾는다
        static Span Locate(string text, int start, string key)
        {
            Match m = Tokens.Match(text, start);
            if (!m.Success || m.Value != "{") return null;
            m = m.NextMatch();
            int prevComma = -1;
            while (m.Success && m.Value != "}")
            {
                int keyPos = m.Index;
                string name = Json.Deserialize<string>(m.Value);
                m = m.NextMatch().NextMatch();   // ':' 다음 = 값 시작
                int first = m.Index, depth = 0, end;
                do
                {
                    if (m.Value == "{" || m.Value == "[") depth++;
                    else if (m.Value == "}" || m.Value == "]") depth--;
                    end = m.Index + m.Length;
                    m = m.NextMatch();
                } while (depth > 0 && m.Success);
                var span = new Span { Key = keyPos, First = first, End = end, CommaBefore = prevComma, CommaAfter = m.Success && m.Value == "," ? m.Index : -1 };
                if (name == key) return span;
                if (!m.Success || m.Value != ",") break;
                prevComma = m.Index;
                m = m.NextMatch();
            }
            return null;
        }

        // 드라이브 글자로 시작하는 작은따옴표 경로 — PowerShell · Bash 모두에서 명령 이름으로 읽힌다
        static string Prefix(string exe)
        {
            string p = Path.GetFullPath(exe).Replace('\\', '/');
            return p.Substring(0, 2) + "'" + p.Substring(2).Replace("'", "'\"'\"'") + "' " + StatusLine.Switch + " ";
        }

        // JSON 문자열 표기(따옴표 · 역슬래시 · 제어 문자만 이스케이프 — 작은따옴표 등은 그대로 둬서 설정 파일에서 읽기 쉽게)
        static string JsonString(string s)
        {
            var sb = new StringBuilder("\"");
            foreach (char ch in s)
            {
                if (ch == '"' || ch == '\\') sb.Append('\\').Append(ch);
                else if (ch < ' ') sb.Append("\\u").Append(((int)ch).ToString("x4", CultureInfo.InvariantCulture));
                else sb.Append(ch);
            }
            return sb.Append('"').ToString();
        }

        // 시계 명령에서 원래 명령을 담은 인자(없으면 "-")를 꺼낸다. exe 위치가 바뀌었어도 찾는다.
        static string OurArg(string command)
        {
            int at = command.IndexOf(StatusLine.Switch + " ", StringComparison.Ordinal);
            if (at < 0 || !command.EndsWith(StatusLine.ShellHint, StringComparison.Ordinal)) return null;
            int from = at + StatusLine.Switch.Length + 1, len = command.Length - StatusLine.ShellHint.Length - from;
            return len > 0 ? command.Substring(from, len) : null;
        }

        static bool Read(out string text, out bool exists, out Dictionary<string, object> root)
        {
            exists = File.Exists(SettingsFile);
            text = exists ? File.ReadAllText(SettingsFile) : "{}";
            root = null;
            try { root = Json.DeserializeObject(text) as Dictionary<string, object>; } catch { }
            return root != null;
        }

        public static State Current()
        {
            string text; bool exists; Dictionary<string, object> root;
            try { if (!Read(out text, out exists, out root)) return State.Broken; }
            catch { return State.Broken; }
            object sl;
            if (!root.TryGetValue("statusLine", out sl) || sl == null) return State.None;
            var obj = sl as Dictionary<string, object>;
            object type, cmd;
            if (obj == null || !obj.TryGetValue("type", out type) || (type as string) != "command" || !obj.TryGetValue("command", out cmd) || !(cmd is string))
                return State.Unsupported;
            string c = (string)cmd;
            if (c.Contains(StatusLine.Switch)) return State.Ours;
            if (c.Contains("--tray-statusline")) return State.Tray;
            return State.Other;
        }

        // 연결(connect) · 해제. 설정 파일을 바꿨으면 true, message = 사용자 안내
        public static bool Configure(bool connect, out string message)
        {
            message = null;
            try
            {
                string text; bool exists; Dictionary<string, object> root;
                if (!Read(out text, out exists, out root)) { message = "Claude Code 설정 파일을 해석하지 못했습니다.\n" + SettingsFile; return false; }
                string prefix = Prefix(Exe), revised, intended = null;
                int open = Tokens.Match(text).Index, expect;
                var status = Locate(text, open, "statusLine");
                if (status == null)
                {
                    if (!connect) { message = "연결돼 있지 않습니다."; return false; }
                    intended = prefix + "-" + StatusLine.ShellHint;
                    string entry = "\"statusLine\": {\"type\": \"command\", \"command\": " + JsonString(intended) + "}";
                    int p = open + 1;
                    while (p < text.Length && char.IsWhiteSpace(text[p])) p++;
                    string ws = text.Substring(open + 1, p - open - 1);   // 첫 키 앞 줄바꿈 · 들여쓰기를 그대로 따라 쓴다
                    revised = root.Count > 0 ? text.Insert(open + 1, (ws.IndexOf('\n') >= 0 ? ws : "") + entry + ",") : text.Insert(open + 1, entry);
                    expect = root.Count + 1;
                }
                else
                {
                    var obj = root["statusLine"] as Dictionary<string, object>;
                    object type, value;
                    if (obj == null || !obj.TryGetValue("type", out type) || (type as string) != "command" || !obj.TryGetValue("command", out value) || !(value is string))
                    { message = "지금 Claude Code 상태줄 설정이 명령 방식이 아니라서 연결할 수 없습니다."; return false; }
                    string current = (string)value;
                    var cmd = Locate(text, status.First, "command");
                    if (cmd == null) { message = "Claude Code 상태줄 설정을 해석하지 못했습니다."; return false; }
                    if (connect)
                    {
                        if (current.Contains(StatusLine.Switch)) { message = "이미 연결돼 있습니다."; return false; }
                        if (current.Contains("--tray-statusline")) { message = "트레이가 이미 Claude Code 상태줄에 연결돼 있어서 시계는 트레이 값을 같이 씁니다."; return false; }
                        intended = prefix + StatusLine.Pack(text.Substring(cmd.First, cmd.End - cmd.First)) + StatusLine.ShellHint;
                        if (intended.Length > 30000) { message = "지금 상태줄 명령이 너무 길어서 연결할 수 없습니다."; return false; }
                        revised = text.Remove(cmd.First, cmd.End - cmd.First).Insert(cmd.First, JsonString(intended));
                        expect = root.Count;
                    }
                    else
                    {
                        if (!current.Contains(StatusLine.Switch)) { message = "연결돼 있지 않습니다."; return false; }
                        string arg = OurArg(current);
                        if (arg == null) { message = "시계 연결 명령 모양이 달라서 그대로 두었습니다. Claude Code 설정에서 statusLine 을 직접 정리해 주세요."; return false; }
                        if (arg == "-")
                        {   // 시계가 새로 넣은 statusLine — 통째로 뺀다(뒤 쉼표와 그 뒤 공백까지, 마지막 키면 앞 쉼표부터)
                            int first = status.CommaAfter < 0 && status.CommaBefore >= 0 ? status.CommaBefore : status.Key;
                            int end = status.End;
                            if (status.CommaAfter >= 0)
                            {
                                end = status.CommaAfter + 1;
                                while (end < text.Length && char.IsWhiteSpace(text[end])) end++;
                            }
                            revised = text.Remove(first, end - first);
                            expect = root.Count - 1;
                        }
                        else
                        {
                            string raw = StatusLine.Unpack(arg);
                            Json.Deserialize<string>(raw);   // 원래 명령이 JSON 문자열인지 확인
                            revised = text.Remove(cmd.First, cmd.End - cmd.First).Insert(cmd.First, raw);
                            expect = root.Count;
                        }
                    }
                }
                // 결과가 올바른 JSON 이고, 키 수가 맞고, 넣으려던 명령이 들어갔는지 확인한 뒤에만 쓴다
                var check = Json.DeserializeObject(revised) as Dictionary<string, object>;
                if (check == null || check.Count != expect) { message = "설정을 바꾸는 중 확인에 실패해 그대로 두었습니다."; return false; }
                if (intended != null)
                {
                    object sl; var so = check.TryGetValue("statusLine", out sl) ? sl as Dictionary<string, object> : null;
                    object cv;
                    if (so == null || !so.TryGetValue("command", out cv) || (cv as string) != intended) { message = "설정을 바꾸는 중 확인에 실패해 그대로 두었습니다."; return false; }
                }
                string file = SettingsFile, tmp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
                Directory.CreateDirectory(Path.GetDirectoryName(file));
                try
                {
                    byte[] bytes = exists ? File.ReadAllBytes(file) : new byte[0];
                    bool bom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
                    File.WriteAllText(tmp, revised, new UTF8Encoding(bom));
                    if (exists)
                    {
                        if (File.ReadAllText(file) != text) { message = "그사이 Claude Code 설정이 바뀌었습니다. 다시 시도해 주세요."; return false; }
                        File.Replace(tmp, file, connect ? file + ".pre-clock-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".bak" : null);
                    }
                    else File.Move(tmp, file);
                }
                finally { try { if (File.Exists(tmp)) File.Delete(tmp); } catch { } }
                message = connect ? "Claude Code 에 연결했습니다. 다음 답변부터 값이 들어옵니다." : "Claude Code 연결을 해제하고 원래 설정으로 되돌렸습니다.";
                return true;
            }
            catch (Exception ex)
            {
                message = "Claude Code 설정을 바꾸지 못했습니다: " + ex.Message;
                return false;
            }
        }
    }

    // Claude 앱 화면의 리셋 문구 → 리셋 시각(Unix 초, 모르면 0).
    // 「오후 7:20에 재설정」 · 「목 오전 10:00에 재설정」 · 「12월 20일 오전 6:00에 재설정」 · 「4시간 32분 후 재설정」 · 「Resets 7:20 PM」 · 「Resets Thu 10:00 AM」 · 「Resets in 4 hr 32 min」
    static class ResetLabel
    {
        static readonly Regex Keyword = new Regex(@"초기화|재설정|리셋|reset", RegexOptions.IgnoreCase);
        static readonly Regex Clock = new Regex(@"(?<!\d)(오전|오후)?\s*(\d{1,2}):(\d{2})\s*(AM|PM)?(?!\d)", RegexOptions.IgnoreCase);
        static readonly Regex Hours = new Regex(@"(\d+)\s*(?:시간|hours?|hrs?)", RegexOptions.IgnoreCase);
        static readonly Regex Minutes = new Regex(@"(\d+)\s*(?:분|minutes?|mins?)", RegexOptions.IgnoreCase);
        static readonly Regex Days = new Regex(@"(\d+)\s*(?:일|days?)(?![a-z])", RegexOptions.IgnoreCase);
        static readonly Regex KDate = new Regex(@"(\d{1,2})\s*월\s*(\d{1,2})\s*일");
        static readonly Regex EDate = new Regex(@"\b(Jan|Feb|Mar|Apr|May|Jun|Jul|Aug|Sep|Oct|Nov|Dec)[a-z]*\.?\s+(\d{1,2})\b", RegexOptions.IgnoreCase);
        static readonly Regex Weekday = new Regex(@"\(([일월화수목금토])\)|([일월화수목금토])요일|(?:^|\s)([일월화수목금토])(?=\s)|\b(Sun|Mon|Tue|Wed|Thu|Fri|Sat)[a-z]*\b", RegexOptions.IgnoreCase);

        public static long Parse(string label, DateTime nowLocal, bool session)
        {
            if (string.IsNullOrEmpty(label) || !Keyword.IsMatch(label)) return 0;
            var clock = Clock.Match(label);
            if (!clock.Success)
            {   // 「4시간 32분 후」 · 「in 3 days」 같은 남은 시간 — 분 단위로 맞춘다
                var d = KDate.IsMatch(label) ? Match.Empty : Days.Match(label);
                var h = Hours.Match(label);
                var mi = Minutes.Match(label);
                if (!d.Success && !h.Success && !mi.Success) return 0;
                var at = nowLocal.AddDays(d.Success ? int.Parse(d.Groups[1].Value, CultureInfo.InvariantCulture) : 0)
                                 .AddHours(h.Success ? int.Parse(h.Groups[1].Value, CultureInfo.InvariantCulture) : 0)
                                 .AddMinutes(mi.Success ? int.Parse(mi.Groups[1].Value, CultureInfo.InvariantCulture) : 0);
                at = new DateTime(at.Year, at.Month, at.Day, at.Hour, at.Minute, 0, DateTimeKind.Local).AddMinutes(at.Second >= 30 ? 1 : 0);
                return MeterStore.ToEpoch(at.ToUniversalTime());
            }
            int hh = int.Parse(clock.Groups[2].Value, CultureInfo.InvariantCulture), mm = int.Parse(clock.Groups[3].Value, CultureInfo.InvariantCulture);
            string mer = (clock.Groups[1].Value + clock.Groups[4].Value).ToUpperInvariant();
            if (mm > 59 || hh > 23 || (mer != "" && (hh == 0 || hh > 12))) return 0;
            if (mer != "") hh = hh % 12 + (mer == "오후" || mer == "PM" ? 12 : 0);
            DateTime t = nowLocal.Date.AddHours(hh).AddMinutes(mm);
            var kd = KDate.Match(label);
            var ed = EDate.Match(label);
            var wd = Weekday.Match(label);
            if (kd.Success || ed.Success)
            {
                int month = kd.Success ? int.Parse(kd.Groups[1].Value, CultureInfo.InvariantCulture)
                    : "janfebmaraprmayjunjulaugsepoctnovdec".IndexOf(ed.Groups[1].Value.Substring(0, 3).ToLowerInvariant(), StringComparison.Ordinal) / 3 + 1;
                int day = int.Parse((kd.Success ? kd.Groups[2] : ed.Groups[2]).Value, CultureInfo.InvariantCulture);
                if (month < 1 || month > 12 || day < 1 || day > DateTime.DaysInMonth(nowLocal.Year, month)) return 0;
                t = new DateTime(nowLocal.Year, month, day, hh, mm, 0, DateTimeKind.Local);
                if (t < nowLocal.AddDays(-1)) t = t.AddYears(1);
            }
            else if (wd.Success)
            {
                string k = wd.Groups[1].Value + wd.Groups[2].Value + wd.Groups[3].Value;
                int idx = k.Length > 0 ? "일월화수목금토".IndexOf(k[0])
                    : Array.IndexOf(new[] { "sun", "mon", "tue", "wed", "thu", "fri", "sat" }, wd.Groups[4].Value.Substring(0, 3).ToLowerInvariant());
                if (idx < 0) return 0;
                t = t.AddDays((7 + idx - (int)t.DayOfWeek) % 7);
                if (t <= nowLocal) t = t.AddDays(7);
            }
            else
            {
                if (t <= nowLocal) t = t.AddDays(1);
                if (session && t > nowLocal.AddHours(5).AddMinutes(1)) t = t.AddDays(-1);
            }
            return MeterStore.ToEpoch(t.ToUniversalTime());
        }
    }

    // Claude 데스크톱 앱의 「설정 → 사용량」 화면이 맨 앞에 열려 있으면 화면의 진행 막대(현재 세션 · 모든 모델 · 모델별)를 읽는다.
    // Windows 접근성(UI Automation)으로 화면에 보이는 값만 읽는다 — 로그인 정보 · 서버 요청 없음. 앱에 부담을 덜 주려고 앱 창이 맨 앞일 때만 본다.
    static class DesktopReader
    {
        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
        [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageName(IntPtr process, int flags, StringBuilder name, ref int size);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);
        static readonly Dictionary<int, bool> known = new Dictionary<int, bool>();
        static readonly System.Windows.Automation.Condition SettingsPane = new AndCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Window),
            new OrCondition(new PropertyCondition(AutomationElement.NameProperty, "설정", PropertyConditionFlags.IgnoreCase),
                            new PropertyCondition(AutomationElement.NameProperty, "Settings", PropertyConditionFlags.IgnoreCase)));
        static readonly System.Windows.Automation.Condition Bar = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ProgressBar);
        static readonly Regex ModelOnly = new Regex(@"^(?:Claude )?(?:Fable|Opus|Sonnet|Haiku)(?: [\d.]+)?(?: only|만| 전용)?$", RegexOptions.IgnoreCase);

        static bool IsDesktop(int pid)
        {
            bool yes;
            lock (known) if (known.TryGetValue(pid, out yes)) return yes;
            yes = false;
            try
            {
                string exe = null;
                IntPtr h = OpenProcess(0x1000, false, (uint)pid);   // PROCESS_QUERY_LIMITED_INFORMATION — 경로만 묻는다
                if (h != IntPtr.Zero)
                {
                    try
                    {
                        var sb = new StringBuilder(1024);
                        int size = sb.Capacity;
                        if (QueryFullProcessImageName(h, 0, sb, ref size)) exe = sb.ToString(0, size);
                    }
                    finally { CloseHandle(h); }
                }
                if (exe != null && Path.GetFileName(exe).Equals("Claude.exe", StringComparison.OrdinalIgnoreCase))
                {
                    if (exe.IndexOf(@"\WindowsApps\Claude_", StringComparison.OrdinalIgnoreCase) >= 0 && exe.EndsWith(@"\app\Claude.exe", StringComparison.OrdinalIgnoreCase)) yes = true;
                    else
                    {
                        var info = FileVersionInfo.GetVersionInfo(exe);
                        yes = string.Equals(info.ProductName, "Claude", StringComparison.OrdinalIgnoreCase) && (info.CompanyName ?? "").StartsWith("Anthropic", StringComparison.OrdinalIgnoreCase);
                    }
                }
            }
            catch { }
            lock (known) { if (known.Count > 256) known.Clear(); known[pid] = yes; }
            return yes;
        }

        // 읽은 막대 목록(없으면 null)
        public static List<Meter> TryRead(DateTime nowLocal)
        {
            IntPtr fg = GetForegroundWindow();
            if (fg == IntPtr.Zero) return null;
            uint pid;
            GetWindowThreadProcessId(fg, out pid);
            if (pid == 0 || !IsDesktop((int)pid)) return null;
            try
            {
                var pane = AutomationElement.FromHandle(fg).FindFirst(TreeScope.Subtree, SettingsPane);   // 설정이 따로 뜬 창이면 그 창 자신
                if (pane == null) return null;
                long at = MeterStore.ToEpoch(nowLocal.ToUniversalTime());
                var list = new List<Meter>();
                bool main = false;
                foreach (AutomationElement bar in pane.FindAll(TreeScope.Descendants, Bar))
                {
                    string name = (bar.Current.Name ?? "").Trim();
                    string key = name == "현재 세션" || name.Equals("Current session", StringComparison.OrdinalIgnoreCase) ? "five_hour"
                        : name == "모든 모델" || name.Equals("All models", StringComparison.OrdinalIgnoreCase) ? "seven_day"
                        : ModelOnly.IsMatch(name) ? "scoped:" + name : null;
                    if (key == null) continue;
                    object pat;
                    if (!bar.TryGetCurrentPattern(RangeValuePattern.Pattern, out pat)) continue;
                    var range = ((RangeValuePattern)pat).Current;
                    double pct = range.Value;
                    if (range.Minimum != 0 || range.Maximum != 100 || double.IsNaN(pct) || pct < 0 || pct > 100) continue;
                    var sib = TreeWalker.ControlViewWalker.GetPreviousSibling(bar);
                    string label = sib != null && sib.Current.ControlType == ControlType.Text ? sib.Current.Name : null;
                    list.Add(new Meter { Key = key, Pct = pct, Reset = ResetLabel.Parse(label, nowLocal, key == "five_hour"), At = at });
                    if (key == "five_hour" || key == "seven_day") main = true;
                }
                return main ? list : null;
            }
            catch { return null; }
        }
    }

    sealed class Settings
    {
        public int X = int.MinValue, Y = int.MinValue, Opacity = 100;
        public double Scale = .8;
        public string Theme = "flap", FlipDotColor = "yellow";
        public bool TopMost = true, ClickThrough, HideOnFullscreen = true, Alarm = true, ReadDesktopApp = true;

        static string FilePath
        {
            get { return Path.Combine(ClockPaths.Home, "settings.json"); }
        }

        public static bool Exists { get { return File.Exists(FilePath); } }

        public static Settings Load()
        {
            try
            {
                if (File.Exists(FilePath))
                {
                    var s = new JavaScriptSerializer().Deserialize<Settings>(File.ReadAllText(FilePath));
                    if (s != null) return s.Clean();
                }
            }
            catch { }
            return new Settings();
        }

        Settings Clean()
        {
            Opacity = Math.Max(20, Math.Min(100, Opacity));
            Scale = Math.Max(.4, Math.Min(2.0, Scale));
            if (Looks.Find(Theme) == null) Theme = "flap";
            if (DotColor.Find(FlipDotColor) == null) FlipDotColor = "yellow";
            return this;
        }

        public void Save()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
                string tmp = FilePath + ".tmp";
                File.WriteAllText(tmp, new JavaScriptSerializer().Serialize(this));
                if (File.Exists(FilePath)) File.Replace(tmp, FilePath, null); else File.Move(tmp, FilePath);
            }
            catch { }
        }
    }

    // 숫자 칸 하나. Prev → Cur 로 바뀌는 동안 T 가 0→1 로 간다(음수면 순서 기다리는 중).
    sealed class Slot
    {
        public char Cur = ' ', Prev = ' ';
        public float T = 1f;
        public void Set(char c, bool animate, float delay)
        {
            if (c == Cur) return;
            Prev = Cur; Cur = c;
            T = animate && Prev != ' ' ? -delay : 1f;
        }
        public float Progress { get { return Math.Max(0f, Math.Min(1f, T)); } }
        public bool Moving { get { return T < 1f; } }
        public char Shown { get { return T < 0f ? Prev : Cur; } }
    }

    sealed class ClockState
    {
        public readonly Slot[] Session = Make(3), Countdown = Make(4), Weekly = Make(3);
        public int SessionPct = -1, WeeklyPct = -1;
        public string SessionSub = "", WeeklySub = "", Status = "";
        public bool Stale = true, ColonOn = true, Blink = true, AlarmEnabled = true;
        // 레이스 테마: 레인 4줄(0 세션 · 1 주간 · 2 리셋까지 · 3 페이블)의 위치. 0 = 출발선 · 1 = 결승선.
        public int FablePct = -1, ResetLeftMin = -1;
        public string ResetClock = "", WeekShort = "", FableSub = "";
        public bool RaceActive;   // 레이스 테마일 때만 달려가는 동작을 만든다(아니면 위치만 맞춰 둔다)
        public bool ShotMode;          // 국궁: 위치 = 화살이 꽂힌 자리, 움직임 한 번 = 한 발(LaneFrom = 이전 화살 자리)
        public float ReshootSeconds;   // 국궁: 쉬는 레인은 이 시간마다 같은 자리로 다시 쏜다(0 = 안 쏨)
        readonly float[] laneIdle = { 0f, 3.5f, 7f, 10.5f };
        public readonly float[] LanePhase = { 0f, .29f, .58f, .87f };   // 레인마다 팔다리 동작 주기(서로 어긋나게)
        static readonly float[] LaneSpeed = { 1f, .93f, 1.07f, .97f };
        public readonly float[] LanePos = new float[4];
        readonly float[] laneFrom = new float[4], laneTo = new float[4], laneT = { 1f, 1f, 1f, 1f }, laneDur = { 1f, 1f, 1f, 1f };
        bool raceReady;

        static Slot[] Make(int n) { var a = new Slot[n]; for (int i = 0; i < n; i++) a[i] = new Slot(); return a; }

        public IEnumerable<Slot> AllSlots()
        {
            foreach (var s in Session) yield return s;
            foreach (var s in Countdown) yield return s;
            foreach (var s in Weekly) yield return s;
        }
        public bool Animating { get { foreach (var s in AllSlots()) if (s.Moving) return true; return RaceAnimating; } }
        public bool RaceAnimating { get { foreach (var t in laneT) if (t < 1f) return true; return false; } }
        public bool LaneRunning(int i) { return laneT[i] >= 0f && laneT[i] < 1f; }   // 새 자리로 달려가는 중
        public float LaneFrom(int i) { return laneFrom[i]; }
        public float LaneTo(int i) { return laneTo[i]; }
        public float LaneT(int i) { return laneT[i]; }   // 0~1 진행(음수 = 차례 기다림, 1 = 멈춤)

        public void UseLook(Look k)
        {
            var race = k as RaceLook;
            RaceActive = race != null;
            ShotMode = race != null && race.ShotMode;
            ReshootSeconds = race != null ? race.ReshootSeconds : 0f;
        }

        float Dur(float from, float to) { return ShotMode ? 1.6f + .5f * to : Math.Min(3.2f, .9f + 2.4f * Math.Abs(to - from)); }
        public bool LaneActive(int i)
        {   // 값을 아는 레인만 움직인다(모르면 출발선에서 쉰다)
            switch (i) { case 0: return SessionPct >= 0; case 1: return WeeklyPct >= 0; case 2: return ResetLeftMin >= 0; default: return FablePct >= 0; }
        }
        public void Step(float amount) { foreach (var s in AllSlots()) if (s.T < 1f) s.T = Math.Min(1f, s.T + amount); }

        static void Fill(Slot[] slots, string text, bool animate, float stagger)
        {
            for (int i = 0; i < slots.Length; i++) slots[i].Set(i < text.Length ? text[i] : ' ', animate, i * stagger);
        }

        public void Apply(UsageSnapshot u, DateTime nowUtc, bool animate, float stagger)
        {
            // 리셋 시각이 지난 값은 화면에서 바로 0 으로 돌린다(새 값은 다음에 Claude 를 쓸 때 들어온다).
            // 주간 · 페이블은 매주 같은 요일 · 시각에 리셋되니 다음 리셋을 7일 뒤로 넘겨 둔다. 세션(5시간)은 다음 첫 사용부터 새로 시작해서 미리 알 수 없다.
            int session = u.Session, weekly = u.Weekly, fable = u.Fable;
            DateTime? sReset = u.SessionReset, wReset = u.WeeklyReset, fReset = u.FableReset;
            bool fRolled = false;
            if (session >= 0 && sReset.HasValue && sReset.Value <= nowUtc) session = 0;
            if (weekly >= 0 && wReset.HasValue && wReset.Value <= nowUtc) { weekly = 0; wReset = NextWeek(wReset.Value, nowUtc); }
            if (fable >= 0 && fReset.HasValue && fReset.Value <= nowUtc) { fable = 0; fReset = NextWeek(fReset.Value, nowUtc); fRolled = true; }
            SessionPct = u.Found ? session : -1;
            WeeklyPct = u.Found ? weekly : -1;
            Fill(Session, SessionPct < 0 ? "---" : Math.Min(100, SessionPct).ToString("D3", CultureInfo.InvariantCulture), animate, stagger);
            Fill(Weekly, WeeklyPct < 0 ? "---" : Math.Min(100, WeeklyPct).ToString("D3", CultureInfo.InvariantCulture), animate, stagger);
            string cd = "-:--";
            if (sReset.HasValue)
            {
                var left = sReset.Value - nowUtc;
                if (left < TimeSpan.Zero) left = TimeSpan.Zero;
                int h = (int)left.TotalHours, m = left.Minutes;
                if (h > 9) { h = 9; m = 59; }
                cd = h.ToString(CultureInfo.InvariantCulture) + ":" + m.ToString("D2", CultureInfo.InvariantCulture);
            }
            Fill(Countdown, cd, animate, stagger);
            SessionSub = sReset.HasValue ? "리셋 " + sReset.Value.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture) : "";
            WeeklySub = wReset.HasValue ? WeekText(wReset.Value.ToLocalTime()) : "";
            // 값은 Claude 를 쓸 때만 바뀌므로 오래된 값도 경고하지 않고, 마지막으로 받은 시각만 보여 준다
            Stale = !u.Ok;
            if (!u.Found) Status = "데이터 없음 · 메뉴에서 연결";
            else if (!u.Ok) Status = "값 없음 · 메뉴에서 연결";
            else Status = u.FetchedAt.HasValue ? Basis(u.FetchedAt.Value) + " 기준" : "";

            ResetLeftMin = -1; ResetClock = "";
            if (sReset.HasValue)
            {
                ResetLeftMin = Math.Max(0, Math.Min(300, (int)Math.Floor((sReset.Value - nowUtc).TotalMinutes)));
                ResetClock = sReset.Value.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture);
            }
            WeekShort = wReset.HasValue ? ShortDay(wReset.Value.ToLocalTime()) + " 리셋" : "";
            FablePct = fable;
            if (FablePct < 0) FableSub = "";
            else if (!fRolled && u.FableAt.HasValue && (nowUtc - u.FableAt.Value).TotalMinutes >= 30) FableSub = Basis(u.FableAt.Value) + " 기준";
            else FableSub = fReset.HasValue ? ShortDay(fReset.Value.ToLocalTime()) + " 리셋" : "주간 한도";
            float[] goal = { Frac(SessionPct), Frac(WeeklyPct), ResetLeftMin < 0 ? 0f : 1f - ResetLeftMin / 300f, Frac(FablePct) };
            for (int i = 0; i < 4; i++) SetLane(i, goal[i], animate && RaceActive && raceReady, i * .12f);
            raceReady = true;
        }

        static float Frac(int pct) { return pct < 0 ? 0f : Math.Min(1f, pct / 100f); }

        static DateTime NextWeek(DateTime reset, DateTime nowUtc)
        {
            while (reset <= nowUtc) reset = reset.AddDays(7);
            return reset;
        }

        // 받은 시각: 오늘이면 HH:mm, 아니면 M/d HH:mm
        static string Basis(DateTime utc)
        {
            var t = utc.ToLocalTime();
            return t.ToString(t.Date == DateTime.Now.Date ? "HH:mm" : "M/d HH:mm", CultureInfo.InvariantCulture);
        }

        // 값이 늘면 지금 자리에서 새 자리까지 달려간다. 줄면(리셋 = 새 경주) 출발선으로 돌아가 다시 달린다.
        void SetLane(int i, float goal, bool animate, float delay)
        {
            if (Math.Abs(goal - laneTo[i]) < .0005f) return;
            bool back = goal < laneTo[i];
            float prev = laneTo[i];
            laneTo[i] = goal;
            if (!animate || (back && goal <= 0f)) { LanePos[i] = laneFrom[i] = goal; laneT[i] = 1f; return; }   // 출발선 그 자리로 바로
            if (back) LanePos[i] = 0f;
            laneFrom[i] = ShotMode ? (back ? 0f : prev) : LanePos[i];
            laneDur[i] = Dur(laneFrom[i], goal);
            laneT[i] = -delay;
            laneIdle[i] = 0f;
        }

        // 위젯을 켜거나 레이스 테마를 고를 때: 모두 출발선에서 한 번 달려 나간다
        public void RaceFromStart()
        {
            for (int i = 0; i < 4; i++)
            {
                LanePos[i] = laneFrom[i] = 0f;
                laneDur[i] = Dur(0f, laneTo[i]);
                laneT[i] = laneTo[i] > 0f ? -i * .12f : 1f;
            }
        }

        public void SnapRace() { for (int i = 0; i < 4; i++) { LanePos[i] = laneFrom[i] = laneTo[i]; laneT[i] = 1f; } }

        // 팔다리는 늘 돌리고(달려가는 동안은 1.6배 빠르게), 위치는 달려가는 레인만 옮긴다
        public void StepRace(float dt, float hz)
        {
            for (int i = 0; i < 4; i++)
            {
                LanePhase[i] += dt * hz * LaneSpeed[i] * (LaneRunning(i) && !ShotMode ? 1.6f : 1f);
                if (LanePhase[i] > 1000f) LanePhase[i] -= 1000f;
                if (laneT[i] >= 1f)
                {   // 국궁: 쉬는 레인은 가끔 같은 자리로 다시 쏜다
                    if (ReshootSeconds > 0f && laneTo[i] > 0f && LaneActive(i) && (laneIdle[i] += dt) >= ReshootSeconds)
                    {
                        laneIdle[i] = 0f;
                        laneFrom[i] = laneTo[i];
                        laneDur[i] = Dur(laneTo[i], laneTo[i]);
                        laneT[i] = 0f;
                    }
                    continue;
                }
                laneT[i] = Math.Min(1f, laneT[i] + dt / laneDur[i]);
                float t = Math.Max(0f, laneT[i]);
                LanePos[i] = laneFrom[i] + (laneTo[i] - laneFrom[i]) * (1f - (float)Math.Cos(Math.PI * t)) / 2f;
            }
        }

        // 미리보기: 모두 출발선에서 t(0~1) 만큼 달려 나간 장면
        public void PreviewRace(float t)
        {
            for (int i = 0; i < 4; i++)
            {
                laneFrom[i] = 0f; laneT[i] = t;
                LanePos[i] = laneTo[i] * (1f - (float)Math.Cos(Math.PI * t)) / 2f;
            }
            for (int i = 0; i < 4; i++) LanePhase[i] = t * 2.7f + i * .29f;
        }

        static string ShortDay(DateTime d)
        {
            return d.ToString("M/d", CultureInfo.InvariantCulture) + "(" + "일월화수목금토"[(int)d.DayOfWeek] + ")";
        }

        static string WeekText(DateTime d)
        {
            return "리셋 " + d.ToString("M/d", CultureInfo.InvariantCulture) + "(" + "일월화수목금토"[(int)d.DayOfWeek] + ") " + d.ToString("HH:mm", CultureInfo.InvariantCulture);
        }
    }

    // ───────────────────────────── 그리기 공통 ─────────────────────────────

    static class Gfx
    {
        public static readonly FontFamily Condensed = Pick("Bahnschrift SemiBold Condensed", "Bahnschrift Condensed", "Arial Narrow", "Segoe UI");
        public static readonly Font Label = new Font("Malgun Gothic", 14f, FontStyle.Bold, GraphicsUnit.Pixel);
        public static readonly Font Small = new Font("Malgun Gothic", 12f, FontStyle.Regular, GraphicsUnit.Pixel);
        public static readonly Font SmallBold = new Font("Malgun Gothic", 12f, FontStyle.Bold, GraphicsUnit.Pixel);
        static readonly Dictionary<int, RectangleF> refBounds = new Dictionary<int, RectangleF>();

        static FontFamily Pick(params string[] names)
        {
            foreach (var n in names)
            {
                try { var f = new FontFamily(n); if (f.IsStyleAvailable(FontStyle.Regular)) return f; } catch { }
            }
            return FontFamily.GenericSansSerif;
        }

        public static Color Hex(string h) { return ColorTranslator.FromHtml(h); }

        // 밝기: f < 1 = 어둡게(곱하기) · f > 1 = 흰색 쪽으로 (f - 1) 만큼
        public static Color Shade(Color c, float f)
        {
            if (f <= 1f) return Color.FromArgb(c.A, (int)(c.R * f), (int)(c.G * f), (int)(c.B * f));
            float k = Math.Min(1f, f - 1f);
            return Color.FromArgb(c.A, c.R + (int)((255 - c.R) * k), c.G + (int)((255 - c.G) * k), c.B + (int)((255 - c.B) * k));
        }

        public static GraphicsPath Round(RectangleF r, float rad)
        {
            var p = new GraphicsPath();
            float d = Math.Max(.1f, Math.Min(rad * 2, Math.Min(r.Width, r.Height)));
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        // 위쪽(또는 아래쪽) 모서리만 둥근 사각형 — 플랩 카드 반쪽
        public static GraphicsPath HalfRound(RectangleF r, float rad, bool top)
        {
            var p = new GraphicsPath();
            float d = Math.Max(.1f, Math.Min(rad * 2, Math.Min(r.Width, r.Height * 2)));
            if (top)
            {
                p.AddArc(r.X, r.Y, d, d, 180, 90);
                p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
                p.AddLine(r.Right, r.Bottom, r.X, r.Bottom);
            }
            else
            {
                p.AddLine(r.X, r.Y, r.Right, r.Y);
                p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
                p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            }
            p.CloseFigure();
            return p;
        }

        public static LinearGradientBrush Grad(RectangleF r, float angle, params Color[] stops)
        {
            var rr = r;
            rr.Inflate(.6f, .6f);
            if (rr.Width < 1) rr.Width = 1;
            if (rr.Height < 1) rr.Height = 1;
            var b = new LinearGradientBrush(rr, stops[0], stops[stops.Length - 1], angle);
            if (stops.Length > 2)
            {
                var cb = new ColorBlend(stops.Length);
                cb.Colors = stops;
                for (int i = 0; i < stops.Length; i++) cb.Positions[i] = (float)i / (stops.Length - 1);
                b.InterpolationColors = cb;
            }
            return b;
        }

        public static void FillRound(Graphics g, RectangleF r, float rad, float angle, params Color[] stops)
        {
            if (r.Width <= 0 || r.Height <= 0) return;
            using (var p = Round(r, rad))
            using (var b = Grad(r, angle, stops)) g.FillPath(b, p);
        }

        public static void StrokeRound(Graphics g, RectangleF r, float rad, Color c, float w)
        {
            using (var p = Round(r, rad))
            using (var pen = new Pen(c, w)) g.DrawPath(pen, p);
        }

        public static void Text(Graphics g, string s, Font f, Color c, RectangleF r, StringAlignment a)
        {
            if (string.IsNullOrEmpty(s)) return;
            using (var b = new SolidBrush(c))
            using (var sf = new StringFormat())
            {
                sf.Alignment = a;
                sf.LineAlignment = StringAlignment.Center;
                sf.Trimming = StringTrimming.EllipsisCharacter;
                sf.FormatFlags = StringFormatFlags.NoWrap;
                g.DrawString(s, f, b, r, sf);
            }
        }

        // 좁은 굵은 숫자 글자 모양. 세로는 '0' 기준으로 맞춰서 칸마다 높이가 흔들리지 않게 한다.
        public static GraphicsPath Glyph(char ch, RectangleF cell, float em)
        {
            var p = new GraphicsPath(FillMode.Winding);   // 겹친 윤곽(예: '4')이 구멍으로 뚫리지 않게
            using (var sf = new StringFormat(StringFormat.GenericTypographic))
                p.AddString(ch.ToString(), Condensed, (int)FontStyle.Regular, em, PointF.Empty, sf);
            if (p.PointCount == 0) return p;
            var refB = RefBounds(em);
            var b = p.GetBounds();
            using (var m = new Matrix())
            {
                m.Translate(cell.X + cell.Width / 2 - (b.X + b.Width / 2), cell.Y + cell.Height / 2 - (refB.Y + refB.Height / 2));
                p.Transform(m);
            }
            return p;
        }

        static RectangleF RefBounds(float em)
        {
            int key = (int)Math.Round(em * 10);
            RectangleF r;
            if (refBounds.TryGetValue(key, out r)) return r;
            using (var p = new GraphicsPath())
            using (var sf = new StringFormat(StringFormat.GenericTypographic))
            {
                p.AddString("0", Condensed, (int)FontStyle.Regular, em, PointF.Empty, sf);
                r = p.GetBounds();
            }
            refBounds[key] = r;
            return r;
        }

        public static float Ease(float t)
        {
            t = Math.Max(0f, Math.Min(1f, t));
            return t < .5f ? 4 * t * t * t : 1 - (float)Math.Pow(-2 * t + 2, 3) / 2;
        }

        public static Pen Wire(Color c, float w)
        {
            var p = new Pen(c, w);
            p.LineJoin = LineJoin.Round;
            p.StartCap = p.EndCap = LineCap.Round;
            return p;
        }
    }

    abstract class Look
    {
        public abstract string Key { get; }
        public abstract string Name { get; }
        public float CellW = 50, CellH = 84, Gap = 6, ColonW = 18, PctW = 28, Corner = 18, Duration = .35f, Stagger = .18f;
        public Color LabelInk = Color.FromArgb(214, 211, 202), SubInk = Color.FromArgb(142, 139, 132);
        public Color StatusInk = Color.FromArgb(142, 139, 132), StaleInk = Color.FromArgb(240, 150, 60);
        public int Alarm;   // 0 보통 · 1 경고(어두운 박자) · 2 경고(밝은 박자) — Painter 가 % 숫자를 그릴 때만 켠다
        public virtual bool BlinkColon { get { return false; } }       // 콜론이 1초마다 깜빡이는지
        public virtual bool PercentInWindow { get { return false; } }  // % 를 숫자 창 안에 함께 넣는지
        public virtual bool IsRace { get { return false; } }           // 레인 4줄 레이스 화면인지(RaceLook)

        public abstract void DrawBody(Graphics g, RectangleF body);
        public virtual void DrawWindow(Graphics g, RectangleF r) { }
        public virtual void DrawWindowFront(Graphics g, RectangleF r) { }
        public abstract void DrawDigit(Graphics g, RectangleF cell, Slot s);
        public abstract void DrawColon(Graphics g, RectangleF cell, bool on);
        public abstract void DrawPercent(Graphics g, RectangleF cell);
        public abstract void DrawBar(Graphics g, RectangleF r, float frac);
        public virtual void DrawText(Graphics g, string text, Font font, Color ink, RectangleF r, StringAlignment align)
        {
            Gfx.Text(g, text, font, ink, r, align);
        }
    }

    static class Looks
    {
        public static readonly Look[] All = { new NixieLook(), new FlapLook(), new DrumLook(), new VfdLook(), new FlipDotLook(), new LcdLook(),
            new SwimLook(), new HorseLook(), new TrackLook(), new ArcheryLook() };
        public static Look Find(string key)
        {
            foreach (var l in All) if (l.Key == key) return l;
            return null;
        }
    }

    // ───────────────────────────── 스플릿 플랩 ─────────────────────────────

    sealed class FlapLook : Look
    {
        public override string Key { get { return "flap"; } }
        public override string Name { get { return "스플릿 플랩"; } }
        static readonly Color InkTop = Color.FromArgb(246, 244, 236), InkLow = Color.FromArgb(222, 219, 210),
            AlarmTop = Color.FromArgb(255, 112, 84), AlarmLow = Color.FromArgb(236, 92, 66),
            AlarmDimTop = Color.FromArgb(122, 52, 40), AlarmDimLow = Color.FromArgb(106, 44, 34);

        Color Ink(bool top)
        {
            if (Alarm == 2) return top ? AlarmTop : AlarmLow;
            if (Alarm == 1) return top ? AlarmDimTop : AlarmDimLow;
            return top ? InkTop : InkLow;
        }

        public FlapLook()
        {
            CellW = 52; CellH = 84; Gap = 6; ColonW = 18; PctW = 30; Corner = 18; Duration = .34f; Stagger = .22f;
        }

        public override void DrawBody(Graphics g, RectangleF b)
        {
            Gfx.FillRound(g, b, Corner, 90, Gfx.Hex("#303135"), Gfx.Hex("#202124"), Gfx.Hex("#151618"));
            Gfx.StrokeRound(g, RectangleF.Inflate(b, -.5f, -.5f), Corner, Color.FromArgb(255, 6, 6, 7), 1f);
            Gfx.StrokeRound(g, RectangleF.Inflate(b, -1.5f, -1.5f), Corner - 1, Color.FromArgb(30, 255, 255, 255), 1f);
        }

        public override void DrawWindow(Graphics g, RectangleF r)
        {
            var rail = RectangleF.Inflate(r, 6, 6);
            Gfx.FillRound(g, rail, 9, 90, Gfx.Hex("#0a0b0c"), Gfx.Hex("#121315"));
            using (var pen = new Pen(Color.FromArgb(36, 255, 255, 255), 1f)) g.DrawLine(pen, rail.X + 8, rail.Bottom + .5f, rail.Right - 8, rail.Bottom + .5f);
        }

        static RectangleF HalfRect(RectangleF cell, bool top)
        {
            float mid = cell.Height / 2f;
            return top ? new RectangleF(cell.X, cell.Y, cell.Width, mid - .7f)
                       : new RectangleF(cell.X, cell.Y + mid + .7f, cell.Width, mid - .7f);
        }

        void Half(Graphics g, RectangleF cell, char ch, bool top, float em)
        {
            var r = HalfRect(cell, top);
            using (var path = Gfx.HalfRound(r, 6, top))
            {
                using (var b = top ? Gfx.Grad(r, 90, Gfx.Hex("#3d3f44"), Gfx.Hex("#2c2e32")) : Gfx.Grad(r, 90, Gfx.Hex("#26282b"), Gfx.Hex("#1b1c1f")))
                    g.FillPath(b, path);
                var st = g.Save();
                g.SetClip(path, CombineMode.Intersect);
                if (ch != ' ')
                    using (var glyph = Gfx.Glyph(ch, cell, em))
                    using (var ink = new SolidBrush(Ink(top))) g.FillPath(ink, glyph);
                if (top)
                {
                    using (var hl = new Pen(Color.FromArgb(44, 255, 255, 255), 1f)) g.DrawLine(hl, r.X + 5, r.Y + .8f, r.Right - 5, r.Y + .8f);
                }
                else
                {
                    var shadow = new RectangleF(r.X, r.Y, r.Width, 10);
                    using (var sh = Gfx.Grad(shadow, 90, Color.FromArgb(135, 0, 0, 0), Color.FromArgb(0, 0, 0, 0))) g.FillRectangle(sh, shadow);
                }
                g.Restore(st);
            }
        }

        // 넘어가는 잎: 이음매를 축으로 세로로 접히듯 줄어든다(k=1 펼침, 0 접힘).
        void Leaf(Graphics g, RectangleF cell, char ch, bool top, float k, float em)
        {
            if (k <= .02f) return;
            float y0 = cell.Y + cell.Height / 2f;
            var st = g.Save();
            g.TranslateTransform(0, y0);
            g.ScaleTransform(1f, k);
            g.TranslateTransform(0, -y0);
            Half(g, cell, ch, top, em);
            using (var path = Gfx.HalfRound(HalfRect(cell, top), 6, top))
            using (var dim = new SolidBrush(Color.FromArgb((int)((1 - k) * (top ? 150 : 110)), 0, 0, 0))) g.FillPath(dim, path);
            g.Restore(st);
        }

        static void Seam(Graphics g, RectangleF cell, bool hinges)
        {
            float y0 = cell.Y + cell.Height / 2f;
            using (var pen = new Pen(Color.FromArgb(255, 5, 5, 6), 1.4f)) g.DrawLine(pen, cell.X, y0, cell.Right, y0);
            if (!hinges) return;
            foreach (float x in new[] { cell.X - 2.6f, cell.Right - .4f })
                Gfx.FillRound(g, new RectangleF(x, y0 - 6, 3f, 12), 1.2f, 0, Gfx.Hex("#24262a"), Gfx.Hex("#7d828a"), Gfx.Hex("#2a2c30"));
        }

        public override void DrawDigit(Graphics g, RectangleF cell, Slot s)
        {
            float em = cell.Height * 1.0f;
            if (!s.Moving || s.T < 0f)
            {
                Half(g, cell, s.Shown, true, em);
                Half(g, cell, s.Shown, false, em);
                Seam(g, cell, true);
                return;
            }
            float t = s.Progress;
            Half(g, cell, s.Cur, true, em);     // 뒤에 새 숫자 위쪽
            Half(g, cell, s.Prev, false, em);   // 아래엔 아직 옛 숫자
            if (t < .5f) Leaf(g, cell, s.Prev, true, 1f - t * 2f, em);
            else Leaf(g, cell, s.Cur, false, (t - .5f) * 2f, em);
            Seam(g, cell, true);
        }

        public override void DrawColon(Graphics g, RectangleF c, bool on)
        {
            float d = 7f, x = c.X + (c.Width - d) / 2;
            foreach (float fy in new[] { .35f, .65f })
                Gfx.FillRound(g, new RectangleF(x, c.Y + c.Height * fy - d / 2, d, d), 1.6f, 90, Gfx.Hex("#f2efe7"), Gfx.Hex("#c8c5bd"));
        }

        public override void DrawPercent(Graphics g, RectangleF c)
        {
            var card = new RectangleF(c.X, c.Bottom - 42, c.Width, 42);
            Half(g, card, '%', true, 34);
            Half(g, card, '%', false, 34);
            Seam(g, card, false);
        }

        public override void DrawBar(Graphics g, RectangleF r, float f)
        {
            Gfx.FillRound(g, r, r.Height / 2, 90, Gfx.Hex("#0a0b0c"), Gfx.Hex("#151618"));
            if (f <= 0) return;
            var fill = new RectangleF(r.X, r.Y, Math.Max(r.Height, r.Width * Math.Min(1f, f)), r.Height);
            if (f >= Painter.CautionPct / 100f) Gfx.FillRound(g, fill, r.Height / 2, 90, Gfx.Hex("#ff9a6a"), Gfx.Hex("#f0603a"), Gfx.Hex("#b8401f"));
            else Gfx.FillRound(g, fill, r.Height / 2, 90, Gfx.Hex("#ffd75e"), Gfx.Hex("#f2b705"), Gfx.Hex("#c98f00"));
        }
    }

    // ───────────────────────────── 닉시관 ─────────────────────────────

    static class Nixie
    {
        // 40 x 76 칸의 숫자 전극(포니 닉시 테마와 같은 곡선) + %
        static GraphicsPath Raw(char digit)
        {
            var p = new GraphicsPath();
            switch (digit)
            {
                case '0': p.AddBezier(0, 38, 0, -13, 40, -13, 40, 38); p.AddBezier(40, 38, 40, 89, 0, 89, 0, 38); p.CloseFigure(); break;
                case '1': p.AddLine(5, 16, 23, 0); p.AddLine(23, 0, 23, 76); break;
                case '2': p.AddBezier(0, 18, 3, -10, 42, -4, 39, 20); p.AddBezier(39, 20, 38, 36, 3, 52, 0, 76); p.AddLine(0, 76, 40, 76); break;
                case '3':
                    p.AddBezier(1, 12, 12, -8, 39, -1, 38, 17); p.AddBezier(38, 17, 38, 29, 28, 35, 15, 35);
                    p.AddBezier(15, 35, 31, 34, 40, 43, 40, 55); p.AddBezier(40, 55, 40, 78, 10, 85, 0, 62); break;
                case '4': p.AddLine(30, 76, 30, 0); p.AddLine(30, 0, 0, 50); p.AddLine(0, 50, 41, 50); break;
                case '5': p.AddLine(37, 0, 4, 0); p.AddLine(4, 0, 2, 35); p.AddBezier(2, 35, 18, 19, 41, 28, 40, 52); p.AddBezier(40, 52, 39, 79, 12, 84, 0, 65); break;
                case '6':
                case '9':
                    p.AddBezier(37, 4, 18, -13, -1, 20, 0, 52); p.StartFigure(); p.AddEllipse(0, 30, 40, 46);
                    if (digit == '9') using (var flip = new Matrix(-1, 0, 0, -1, 40, 76)) p.Transform(flip);
                    break;
                case '7': p.AddLine(0, 0, 40, 0); p.AddBezier(40, 0, 23, 27, 14, 53, 12, 76); break;
                case '8': p.AddEllipse(3, 0, 34, 35); p.StartFigure(); p.AddEllipse(0, 35, 40, 41); break;
                case '%': p.AddEllipse(1, 4, 14, 20); p.StartFigure(); p.AddLine(37, 1, 3, 75); p.StartFigure(); p.AddEllipse(25, 52, 14, 20); break;
                default: p.AddLine(6, 38, 34, 38); break;
            }
            return p;
        }

        public static GraphicsPath Cathode(char digit, RectangleF r, float k)
        {
            var p = Raw(digit);
            float s = Math.Min(r.Width / 40f, r.Height / 76f) * k;
            using (var m = new Matrix())
            {
                m.Translate(r.X + r.Width / 2 - 20 * s, r.Y + r.Height / 2 - 38 * s);
                m.Scale(s, s);
                p.Transform(m);
            }
            return p;
        }
    }

    sealed class NixieLook : Look
    {
        public override string Key { get { return "nixie"; } }
        public override string Name { get { return "닉시관"; } }
        public override bool BlinkColon { get { return true; } }

        public NixieLook()
        {
            CellW = 46; CellH = 98; Gap = 8; ColonW = 16; PctW = 30; Corner = 18; Duration = .7f; Stagger = .12f;
            LabelInk = Gfx.Hex("#f3e5ca"); SubInk = Gfx.Hex("#d2b693"); StatusInk = Gfx.Hex("#d2b693"); StaleInk = Gfx.Hex("#ffb35c");
        }

        public override void DrawBody(Graphics g, RectangleF b)
        {
            Gfx.FillRound(g, b, Corner, 90, Gfx.Hex("#5a3620"), Gfx.Hex("#3f2515"), Gfx.Hex("#2a180c"));
            var st = g.Save();
            using (var clip = Gfx.Round(b, Corner)) g.SetClip(clip, CombineMode.Intersect);
            var rnd = new Random(11);   // 나뭇결 — 매번 같은 무늬
            for (int i = 0; i < 46; i++)
            {
                float y = b.Y + (float)rnd.NextDouble() * b.Height, amp = 2 + (float)rnd.NextDouble() * 6, ph = (float)rnd.NextDouble() * 6.28f;
                var color = i % 3 == 0 ? Color.FromArgb(22 + rnd.Next(18), 255, 214, 160) : Color.FromArgb(40 + rnd.Next(40), 20, 10, 4);
                using (var pen = new Pen(color, .6f + (float)rnd.NextDouble() * 1.4f))
                {
                    var pts = new PointF[24];
                    for (int j = 0; j < pts.Length; j++)
                    {
                        float x = b.X + b.Width * j / (pts.Length - 1);
                        pts[j] = new PointF(x, y + amp * (float)Math.Sin(ph + j * .45f + i));
                    }
                    g.DrawCurve(pen, pts, .5f);
                }
            }
            var gloss = new RectangleF(b.X, b.Y, b.Width, b.Height * .5f);
            using (var br = Gfx.Grad(gloss, 90, Color.FromArgb(44, 255, 236, 210), Color.FromArgb(0, 255, 236, 210))) g.FillRectangle(br, gloss);
            g.Restore(st);
            Gfx.StrokeRound(g, RectangleF.Inflate(b, -1, -1), Corner - 1, Gfx.Hex("#c9a35a"), 2f);
            Gfx.StrokeRound(g, RectangleF.Inflate(b, -3, -3), Corner - 3, Color.FromArgb(120, 60, 36, 14), 1f);
        }

        static RectangleF GlassOf(RectangleF c) { return new RectangleF(c.X + 1, c.Y, c.Width - 2, c.Height - 12); }

        static GraphicsPath GlassPath(RectangleF r)
        {
            var p = new GraphicsPath();
            float d = r.Width;
            p.AddArc(r.X, r.Y, d, d, 180, 180);
            p.AddLine(r.Right, r.Y + d / 2, r.Right, r.Bottom - 4);
            p.AddArc(r.Right - 8, r.Bottom - 8, 8, 8, 0, 90);
            p.AddArc(r.X, r.Bottom - 8, 8, 8, 90, 90);
            p.CloseFigure();
            return p;
        }

        static void Back(Graphics g, RectangleF glass)
        {
            using (var path = GlassPath(glass))
            {
                using (var b = Gfx.Grad(glass, 0, Color.FromArgb(235, 72, 68, 66), Color.FromArgb(238, 28, 24, 22), Color.FromArgb(242, 12, 10, 10), Color.FromArgb(238, 30, 24, 21), Color.FromArgb(235, 80, 78, 80)))
                    g.FillPath(b, path);
                var st = g.Save();
                g.SetClip(path, CombineMode.Intersect);
                using (var pen = new Pen(Color.FromArgb(44, 214, 170, 128), .7f))
                {
                    int row = 0;
                    for (float yy = glass.Y + 14; yy < glass.Bottom - 6; yy += 5.5f, row++)
                        for (float xx = glass.X + 4 + (row % 2) * 3; xx < glass.Right - 2; xx += 6)
                        {
                            g.DrawLine(pen, xx - 3, yy - 1.5f, xx, yy);
                            g.DrawLine(pen, xx, yy, xx, yy + 3);
                        }
                }
                g.Restore(st);
            }
        }

        static void Front(Graphics g, RectangleF glass, RectangleF c)
        {
            using (var pen = Gfx.Wire(Color.FromArgb(130, 255, 255, 255), 1.7f))
            {
                g.DrawArc(pen, glass.X + 3, glass.Y + 3, glass.Width - 6, glass.Width - 6, 200, 70);
                g.DrawLine(pen, glass.X + 3.5f, glass.Y + glass.Width / 2, glass.X + 3.5f, glass.Bottom - glass.Height * .35f);
            }
            using (var shine = new SolidBrush(Color.FromArgb(52, 245, 248, 255))) g.FillEllipse(shine, glass.X + glass.Width * .28f, glass.Y + 4, glass.Width * .44f, 5);
            using (var pen = new Pen(Color.FromArgb(150, 178, 185, 195), 1f))
            using (var p = GlassPath(glass)) g.DrawPath(pen, p);
            var sock = new RectangleF(c.X - 1, c.Bottom - 13, c.Width + 2, 13);
            Gfx.FillRound(g, sock, 3, 90, Gfx.Hex("#74787d"), Gfx.Hex("#2b2d30"), Gfx.Hex("#101112"));
            using (var pen = new Pen(Color.FromArgb(120, 235, 235, 235), .8f)) g.DrawLine(pen, sock.X + 3, sock.Y + 1, sock.Right - 3, sock.Y + 1);
        }

        static void Cathodes(Graphics g, RectangleF glass, char ch, float glow, bool rear, bool red)
        {
            var inner = new RectangleF(glass.X + glass.Width * .17f, glass.Y + glass.Height * .2f, glass.Width * .66f, glass.Height * .62f);
            if (rear)
                foreach (char back in "80")
                    if (back != ch)
                        using (var p = Nixie.Cathode(back, inner, .93f))
                        using (var pen = Gfx.Wire(Color.FromArgb(64, 200, 140, 96), 1.1f)) g.DrawPath(pen, p);
            if (ch == ' ') return;
            using (var p = Nixie.Cathode(ch, inner, 1f))
            {
                if (ch == '-')
                {
                    using (var pen = Gfx.Wire(Color.FromArgb((int)(210 * glow), 255, 120, 40), 2.4f)) g.DrawPath(pen, p);
                    return;
                }
                for (int w = 16; w >= 5; w -= 3)
                    using (var pen = Gfx.Wire(Color.FromArgb(Math.Min(255, (int)(300f / w * glow)), 255, red ? 28 : 70, 0), w)) g.DrawPath(pen, p);
                using (var pen = Gfx.Wire(Color.FromArgb((int)(255 * glow), 255, red ? 58 : 96, red ? 24 : 10), 4.2f)) g.DrawPath(pen, p);
                using (var pen = Gfx.Wire(Color.FromArgb((int)(255 * glow), 255, red ? 118 : 168, red ? 76 : 52), 2.8f)) g.DrawPath(pen, p);
                using (var pen = Gfx.Wire(Color.FromArgb((int)(255 * glow), 255, red ? 206 : 238, red ? 184 : 170), 1.3f)) g.DrawPath(pen, p);
            }
        }

        void Tube(Graphics g, RectangleF c, char ch, float glow, bool rear, bool red)
        {
            var glass = GlassOf(c);
            Back(g, glass);
            Cathodes(g, glass, ch, glow, rear, red);
            Front(g, glass, c);
        }

        public override void DrawDigit(Graphics g, RectangleF c, Slot s)
        {
            char shown = s.Shown;
            float glow = 1f;
            if (s.Moving && s.T >= 0f && char.IsDigit(s.Cur))
            {
                float t = s.Progress;
                if (t < .6f)
                {   // 닉시 시계처럼 숫자가 빠르게 돌다가
                    int start = char.IsDigit(s.Prev) ? s.Prev - '0' : 0;
                    shown = (char)('0' + (start + (int)(t * 28)) % 10);
                }
                else glow = .35f + .65f * (t - .6f) / .4f;   // 새 숫자로 서서히 밝아진다
            }
            if (Alarm == 1) glow *= .22f;   // 경고 — 어두운 박자
            Tube(g, c, shown, glow, true, Alarm > 0);
        }

        public override void DrawColon(Graphics g, RectangleF c, bool on)
        {
            foreach (float fy in new[] { .38f, .62f })
            {
                var bulb = new RectangleF(c.X + c.Width / 2 - 4.5f, c.Y + c.Height * fy - 6, 9, 12);
                using (var b = Gfx.Grad(bulb, 0, Color.FromArgb(200, 64, 60, 58), Color.FromArgb(220, 20, 18, 18), Color.FromArgb(200, 74, 74, 76))) g.FillEllipse(b, bulb);
                if (on)
                {
                    for (int w = 14; w >= 5; w -= 3)
                        using (var br = new SolidBrush(Color.FromArgb(440 / w, 255, 80, 0))) g.FillEllipse(br, RectangleF.Inflate(bulb, w / 3f - 3, w / 3f - 3));
                    using (var core = new SolidBrush(Color.FromArgb(255, 255, 172, 72))) g.FillEllipse(core, RectangleF.Inflate(bulb, -2.6f, -3.4f));
                }
                using (var pen = new Pen(Color.FromArgb(120, 210, 215, 220), .8f)) g.DrawEllipse(pen, bulb);
            }
        }

        public override void DrawPercent(Graphics g, RectangleF c)
        {
            var small = new RectangleF(c.X, c.Bottom - c.Height * .62f, c.Width, c.Height * .62f);
            Tube(g, small, '%', 1f, false, false);
        }

        public override void DrawBar(Graphics g, RectangleF r, float f)
        {   // IN-9 막대 닉시관처럼 유리관 안에서 길이로 빛난다
            var tube = RectangleF.Inflate(r, 0, 1.5f);
            Gfx.FillRound(g, tube, tube.Height / 2, 90, Color.FromArgb(232, 42, 36, 33), Color.FromArgb(242, 14, 12, 12), Color.FromArgb(232, 38, 34, 32));
            if (f > 0)
            {
                float x1 = r.X + 3, x2 = r.X + 3 + (r.Width - 6) * Math.Min(1f, f), y = r.Y + r.Height / 2;
                bool hot = f >= Painter.CautionPct / 100f;   // 85% 이상 — 더 붉게
                for (int w = 12; w >= 4; w -= 4)
                    using (var pen = Gfx.Wire(Color.FromArgb(60 + (12 - w) * 12, 255, hot ? 26 : 80, 0), w)) g.DrawLine(pen, x1, y, x2, y);
                using (var pen = Gfx.Wire(Color.FromArgb(255, 255, hot ? 92 : 150, hot ? 56 : 50), 2.6f)) g.DrawLine(pen, x1, y, x2, y);
                using (var pen = Gfx.Wire(Color.FromArgb(255, 255, hot ? 204 : 232, hot ? 186 : 172), 1f)) g.DrawLine(pen, x1, y, x2, y);
            }
            Gfx.StrokeRound(g, tube, tube.Height / 2, Color.FromArgb(140, 205, 210, 215), .8f);
            using (var pen = new Pen(Color.FromArgb(90, 255, 255, 255), .8f)) g.DrawLine(pen, tube.X + tube.Height / 2, tube.Y + 1.4f, tube.Right - tube.Height / 2, tube.Y + 1.4f);
        }
    }

    // ───────────────────────────── 드럼 디스플레이 ─────────────────────────────

    sealed class DrumLook : Look
    {
        public override string Key { get { return "drum"; } }
        public override string Name { get { return "드럼 디스플레이"; } }
        static readonly Color Engrave = Gfx.Hex("#262a2f"), NumeralInk = Gfx.Hex("#f4f2e9"), AlarmInk = Gfx.Hex("#ff5d3d"), AlarmDimInk = Gfx.Hex("#7a2a1c");

        public DrumLook()
        {
            CellW = 46; CellH = 78; Gap = 2; ColonW = 16; PctW = 26; Corner = 16; Duration = .55f; Stagger = .16f;
            LabelInk = Engrave; SubInk = Gfx.Hex("#4a5058"); StatusInk = Gfx.Hex("#4a5058"); StaleInk = Gfx.Hex("#a3471c");
        }

        public override void DrawBody(Graphics g, RectangleF b)
        {
            Gfx.FillRound(g, b, Corner, 90, Gfx.Hex("#eff1f3"), Gfx.Hex("#d1d6da"), Gfx.Hex("#b3b9be"));
            var st = g.Save();
            using (var clip = Gfx.Round(b, Corner)) g.SetClip(clip, CombineMode.Intersect);
            var rnd = new Random(5);   // 헤어라인 가공 결
            for (float y = b.Y; y < b.Bottom; y += 1.3f)
            {
                var color = rnd.Next(2) == 0 ? Color.FromArgb(rnd.Next(10, 28), 255, 255, 255) : Color.FromArgb(rnd.Next(6, 16), 0, 0, 0);
                using (var pen = new Pen(color, .7f)) g.DrawLine(pen, b.X, y, b.Right, y);
            }
            g.Restore(st);
            Gfx.StrokeRound(g, RectangleF.Inflate(b, -.5f, -.5f), Corner, Gfx.Hex("#6d737a"), 1f);
            Gfx.StrokeRound(g, RectangleF.Inflate(b, -1.5f, -1.5f), Corner - 1, Color.FromArgb(170, 255, 255, 255), 1f);
            foreach (var pt in new[] { new PointF(b.X + 12, b.Y + 12), new PointF(b.Right - 12, b.Y + 12), new PointF(b.X + 12, b.Bottom - 12), new PointF(b.Right - 12, b.Bottom - 12) })
                Screw(g, pt);
        }

        static void Screw(Graphics g, PointF p)
        {
            var r = new RectangleF(p.X - 4, p.Y - 4, 8, 8);
            using (var b = Gfx.Grad(r, 45, Gfx.Hex("#f6f7f8"), Gfx.Hex("#8a9198"))) g.FillEllipse(b, r);
            using (var pen = new Pen(Gfx.Hex("#5d636a"), .8f))
            {
                g.DrawEllipse(pen, r);
                g.DrawLine(pen, p.X - 2.6f, p.Y + 1.2f, p.X + 2.6f, p.Y - 1.2f);
            }
        }

        public override void DrawWindow(Graphics g, RectangleF r)
        {
            var w = RectangleF.Inflate(r, 5, 5);
            Gfx.FillRound(g, RectangleF.Inflate(w, 1.5f, 1.5f), 8.5f, 90, Gfx.Hex("#7a8188"), Gfx.Hex("#f8f9fa"));
            Gfx.FillRound(g, w, 7, 90, Gfx.Hex("#040405"), Gfx.Hex("#141518"));
        }

        public override void DrawWindowFront(Graphics g, RectangleF r)
        {
            var w = RectangleF.Inflate(r, 5, 5);
            var band = new RectangleF(w.X + 3, w.Y + 3, w.Width - 6, w.Height * .3f);
            using (var b = Gfx.Grad(band, 90, Color.FromArgb(34, 255, 255, 255), Color.FromArgb(0, 255, 255, 255)))
            using (var p = Gfx.Round(band, 5)) g.FillPath(b, p);
        }

        void Numeral(Graphics g, RectangleF c, char ch, float dy, float em)
        {
            if (ch == ' ') return;
            using (var p = Gfx.Glyph(ch, new RectangleF(c.X, c.Y + dy, c.Width, c.Height), em))
            using (var ink = new SolidBrush(Alarm == 2 ? AlarmInk : Alarm == 1 ? AlarmDimInk : NumeralInk)) g.FillPath(ink, p);
        }

        public override void DrawDigit(Graphics g, RectangleF c, Slot s)
        {
            var st = g.Save();
            g.SetClip(c, CombineMode.Intersect);
            using (var b = Gfx.Grad(c, 90, Gfx.Hex("#08090a"), Gfx.Hex("#2b2e33"), Gfx.Hex("#3b3e44"), Gfx.Hex("#2b2e33"), Gfx.Hex("#08090a"))) g.FillRectangle(b, c);
            float em = c.Height * .8f, pitch = c.Height * .86f;
            if (s.Moving && s.T >= 0f)
            {   // 드럼이 위로 굴러가며 다음 숫자가 아래에서 올라온다
                float off = -Gfx.Ease(s.Progress) * pitch;
                Numeral(g, c, s.Prev, off, em);
                Numeral(g, c, s.Cur, off + pitch, em);
            }
            else
            {
                char ch = s.Shown;
                Numeral(g, c, ch, 0, em);
                if (char.IsDigit(ch))
                {
                    Numeral(g, c, (char)('0' + (ch - '0' + 9) % 10), -pitch, em);
                    Numeral(g, c, (char)('0' + (ch - '0' + 1) % 10), pitch, em);
                }
            }
            using (var sh = Gfx.Grad(c, 90, Color.FromArgb(238, 0, 0, 0), Color.FromArgb(70, 0, 0, 0), Color.FromArgb(0, 0, 0, 0), Color.FromArgb(0, 0, 0, 0), Color.FromArgb(80, 0, 0, 0), Color.FromArgb(238, 0, 0, 0)))
                g.FillRectangle(sh, c);
            g.Restore(st);
            using (var pen = new Pen(Color.FromArgb(210, 0, 0, 0), 1.2f)) g.DrawLine(pen, c.Right + Gap / 2f, c.Y, c.Right + Gap / 2f, c.Bottom);
        }

        public override void DrawColon(Graphics g, RectangleF c, bool on)
        {
            foreach (float fy in new[] { .36f, .64f })
            {
                var d = new RectangleF(c.X + c.Width / 2 - 3.5f, c.Y + c.Height * fy - 3.5f, 7, 7);
                using (var hl = new SolidBrush(Color.FromArgb(170, 255, 255, 255))) g.FillEllipse(hl, d.X, d.Y + 1, d.Width, d.Height);
                using (var dk = new SolidBrush(Engrave)) g.FillEllipse(dk, d);
            }
        }

        public override void DrawPercent(Graphics g, RectangleF c)
        {
            using (var p = Gfx.Glyph('%', new RectangleF(c.X, c.Bottom - 40, c.Width, 34), 34))
            {
                var st = g.Save();
                g.TranslateTransform(0, 1);
                using (var hl = new SolidBrush(Color.FromArgb(170, 255, 255, 255))) g.FillPath(hl, p);
                g.Restore(st);
                using (var dk = new SolidBrush(Engrave)) g.FillPath(dk, p);
            }
        }

        public override void DrawBar(Graphics g, RectangleF r, float f)
        {
            Gfx.FillRound(g, RectangleF.Inflate(r, 1, 1), r.Height / 2 + 1, 90, Gfx.Hex("#7a8188"), Gfx.Hex("#f8f9fa"));
            Gfx.FillRound(g, r, r.Height / 2, 90, Gfx.Hex("#1b1d20"), Gfx.Hex("#2d3034"));
            if (f <= 0) return;
            var fill = new RectangleF(r.X, r.Y, Math.Max(r.Height, r.Width * Math.Min(1f, f)), r.Height);
            if (f >= Painter.CautionPct / 100f) Gfx.FillRound(g, fill, r.Height / 2, 90, Gfx.Hex("#f2724c"), Gfx.Hex("#c8401f"), Gfx.Hex("#9a2e13"));
            else Gfx.FillRound(g, fill, r.Height / 2, 90, Gfx.Hex("#ffd75e"), Gfx.Hex("#f2b705"), Gfx.Hex("#c98f00"));
        }

        public override void DrawText(Graphics g, string text, Font font, Color ink, RectangleF r, StringAlignment a)
        {   // 금속판에 새긴 글씨
            var lo = r;
            lo.Offset(0, 1);
            Gfx.Text(g, text, font, Color.FromArgb(170, 255, 255, 255), lo, a);
            Gfx.Text(g, text, font, ink, r, a);
        }
    }

    // ───────────────────────────── 7세그먼트 공통(VFD · LCD) ─────────────────────────────

    static class Seg
    {
        // 칸 비트: a=1 위 · b=2 오른쪽 위 · c=4 오른쪽 아래 · d=8 아래 · e=16 왼쪽 아래 · f=32 왼쪽 위 · g=64 가운데
        public static int Mask(char ch)
        {
            switch (ch)
            {
                case '0': return 0x3F;
                case '1': return 0x06;
                case '2': return 0x5B;
                case '3': return 0x4F;
                case '4': return 0x66;
                case '5': return 0x6D;
                case '6': return 0x7D;
                case '7': return 0x07;
                case '8': return 0x7F;
                case '9': return 0x6F;
                case '-': return 0x40;
                default: return 0;
            }
        }

        // 칸 7개(a~g)의 육각형 경로. slant 만큼 이탤릭으로 기울인다.
        public static GraphicsPath[] Paths(RectangleF c, float t, float gap, float slant)
        {
            float h = t / 2, L = c.X + h, R = c.Right - h, T = c.Y + h, B = c.Bottom - h, M = (T + B) / 2;
            var p = new[]
            {
                Horz(L + gap, R - gap, T, h), Vert(R, T + gap, M - gap, h), Vert(R, M + gap, B - gap, h),
                Horz(L + gap, R - gap, B, h), Vert(L, M + gap, B - gap, h), Vert(L, T + gap, M - gap, h),
                Horz(L + gap, R - gap, M, h)
            };
            if (slant != 0)
                using (var m = new Matrix(1, 0, -slant, 1, slant * (c.Y + c.Height / 2), 0))
                    foreach (var s in p) s.Transform(m);
            return p;
        }

        static GraphicsPath Horz(float x0, float x1, float y, float h)
        {
            var g = new GraphicsPath();
            g.AddPolygon(new[] { new PointF(x0, y), new PointF(x0 + h, y - h), new PointF(x1 - h, y - h), new PointF(x1, y), new PointF(x1 - h, y + h), new PointF(x0 + h, y + h) });
            return g;
        }

        static GraphicsPath Vert(float x, float y0, float y1, float h)
        {
            var g = new GraphicsPath();
            g.AddPolygon(new[] { new PointF(x, y0), new PointF(x + h, y0 + h), new PointF(x + h, y1 - h), new PointF(x, y1), new PointF(x - h, y1 - h), new PointF(x - h, y0 + h) });
            return g;
        }

        public static void Dispose(GraphicsPath[] paths) { foreach (var p in paths) p.Dispose(); }

        // % 기호 — 작은 동그라미 둘과 사선(펜으로 그린다)
        public static GraphicsPath Percent(RectangleF r)
        {
            var p = new GraphicsPath();
            float d = Math.Min(r.Width * .4f, r.Height * .28f);
            p.AddEllipse(r.X + 1, r.Y + 1, d, d);
            p.StartFigure();
            p.AddLine(r.Right - 2, r.Y + 1, r.X + 2, r.Bottom - 1);
            p.StartFigure();
            p.AddEllipse(r.Right - 1 - d, r.Bottom - 1 - d, d, d);
            return p;
        }
    }

    // ───────────────────────────── VFD(형광 표시관) ─────────────────────────────

    sealed class VfdLook : Look
    {
        public override string Key { get { return "vfd"; } }
        public override string Name { get { return "VFD"; } }
        public override bool BlinkColon { get { return true; } }
        public override bool PercentInWindow { get { return true; } }
        static readonly Color Halo = Color.FromArgb(40, 240, 205), Fill = Color.FromArgb(150, 255, 236),
            HotHalo = Color.FromArgb(255, 84, 40), HotFill = Color.FromArgb(255, 186, 156), GhostInk = Color.FromArgb(18, 140, 220, 205);

        public VfdLook()
        {
            CellW = 44; CellH = 80; Gap = 10; ColonW = 14; PctW = 30; Corner = 14; Duration = .45f; Stagger = .14f;
            LabelInk = Color.FromArgb(146, 232, 216); SubInk = Color.FromArgb(78, 156, 144); StatusInk = Color.FromArgb(78, 156, 144); StaleInk = Color.FromArgb(255, 150, 80);
        }

        public override void DrawBody(Graphics g, RectangleF b)
        {
            Gfx.FillRound(g, b, Corner, 90, Gfx.Hex("#1e2124"), Gfx.Hex("#121416"), Gfx.Hex("#0a0b0c"));
            Gfx.StrokeRound(g, RectangleF.Inflate(b, -.5f, -.5f), Corner, Color.FromArgb(255, 4, 4, 5), 1f);
            Gfx.StrokeRound(g, RectangleF.Inflate(b, -1.5f, -1.5f), Corner - 1, Color.FromArgb(26, 255, 255, 255), 1f);
        }

        static RectangleF Glass(RectangleF r) { return RectangleF.Inflate(r, 8, 7); }

        public override void DrawWindow(Graphics g, RectangleF r)
        {   // 짙은 청록 유리 + 화면을 가로지르는 필라멘트
            var w = Glass(r);
            Gfx.FillRound(g, w, 6, 90, Gfx.Hex("#051311"), Gfx.Hex("#020a09"), Gfx.Hex("#040e0d"));
            using (var pen = new Pen(Color.FromArgb(30, 170, 225, 215), .5f))
                for (int i = 1; i <= 3; i++) { float y = w.Y + w.Height * i / 4f; g.DrawLine(pen, w.X + 4, y, w.Right - 4, y); }
        }

        public override void DrawWindowFront(Graphics g, RectangleF r)
        {   // 그리드 망과 유리 반사
            var w = Glass(r);
            var st = g.Save();
            using (var clip = Gfx.Round(w, 6)) g.SetClip(clip, CombineMode.Intersect);
            using (var pen = new Pen(Color.FromArgb(44, 0, 0, 0), .6f))
                for (float x = w.X - w.Height; x < w.Right; x += 4.5f)
                {
                    g.DrawLine(pen, x, w.Bottom, x + w.Height, w.Y);
                    g.DrawLine(pen, x, w.Y, x + w.Height, w.Bottom);
                }
            var band = new RectangleF(w.X, w.Y, w.Width, w.Height * .45f);
            using (var br = Gfx.Grad(band, 90, Color.FromArgb(26, 210, 255, 248), Color.FromArgb(0, 210, 255, 248))) g.FillRectangle(br, band);
            g.Restore(st);
            Gfx.StrokeRound(g, w, 6, Color.FromArgb(150, 0, 0, 0), 1f);
            using (var pen = new Pen(Color.FromArgb(22, 255, 255, 255), 1f)) g.DrawLine(pen, w.X + 6, w.Bottom + .5f, w.Right - 6, w.Bottom + .5f);
        }

        static void Glow(Graphics g, GraphicsPath p, float k, bool hot, float halo)
        {
            if (k <= .01f) return;
            Color h = hot ? HotHalo : Halo, f = hot ? HotFill : Fill;
            for (int i = 3; i >= 1; i--)
                using (var pen = new Pen(Color.FromArgb(Math.Min(255, (int)(34 * k)), h), halo * i / 3f))
                {
                    pen.LineJoin = LineJoin.Round;
                    g.DrawPath(pen, p);
                }
            using (var br = new SolidBrush(Color.FromArgb(Math.Min(255, (int)(245 * k)), f))) g.FillPath(br, p);
        }

        static void Ghost(Graphics g, GraphicsPath p)
        {   // 꺼진 칸도 유리 너머로 희미하게 보인다
            using (var br = new SolidBrush(GhostInk)) g.FillPath(br, p);
        }

        public override void DrawDigit(Graphics g, RectangleF c, Slot s)
        {
            var segs = Seg.Paths(c, c.Width * .17f, 1.5f, .07f);
            try
            {
                bool moving = s.Moving && s.T >= 0f;
                int oldMask = Seg.Mask(moving ? s.Prev : s.Shown), newMask = Seg.Mask(moving ? s.Cur : s.Shown);
                float t = moving ? s.Progress : 1f;
                float kOld = t < .4f ? 1 - t / .4f : 0, kNew = t < .4f ? 0 : (t - .4f) / .6f;   // 옛 칸이 사그라든 뒤 새 칸이 켜진다
                float dim = Alarm == 1 ? .22f : 1f;
                for (int i = 0; i < 7; i++)
                {
                    bool a = (oldMask >> i & 1) != 0, b = (newMask >> i & 1) != 0;
                    Ghost(g, segs[i]);
                    float k = a && b ? 1 : a ? kOld : b ? kNew : 0;
                    Glow(g, segs[i], k * dim, Alarm > 0, 9f);
                }
            }
            finally { Seg.Dispose(segs); }
        }

        public override void DrawColon(Graphics g, RectangleF c, bool on)
        {
            float d = 5.5f, cy = c.Y + c.Height / 2;
            foreach (float fy in new[] { .33f, .67f })
            {
                float y = c.Y + c.Height * fy, x = c.X + c.Width / 2 - .07f * (y - cy);
                using (var p = new GraphicsPath())
                {
                    p.AddEllipse(x - d / 2, y - d / 2, d, d);
                    Ghost(g, p);
                    if (on) Glow(g, p, 1f, false, 8f);
                }
            }
        }

        public override void DrawPercent(Graphics g, RectangleF c)
        {
            var r = new RectangleF(c.X + 3, c.Bottom - 32, c.Width - 5, 28);
            using (var p = Seg.Percent(r))
            {
                for (int i = 3; i >= 1; i--)
                    using (var pen = new Pen(Color.FromArgb(34, Halo), 2.4f + 6f * i / 3f)) { pen.StartCap = pen.EndCap = LineCap.Round; g.DrawPath(pen, p); }
                using (var pen = new Pen(Color.FromArgb(245, Fill), 2.4f)) { pen.StartCap = pen.EndCap = LineCap.Round; g.DrawPath(pen, p); }
            }
        }

        public override void DrawBar(Graphics g, RectangleF r, float f)
        {   // VFD 레벨 미터 — 칸이 차례로 켜진다
            Gfx.FillRound(g, RectangleF.Inflate(r, 4, 3), 3, 90, Gfx.Hex("#051311"), Gfx.Hex("#020a09"));
            const int n = 24;
            float gap = 2f, cw = (r.Width - gap * (n - 1)) / n;
            int lit = f <= 0 ? 0 : (int)Math.Ceiling(Math.Min(1f, f) * n);
            bool hot = f >= Painter.CautionPct / 100f;
            for (int i = 0; i < n; i++)
                using (var p = new GraphicsPath())
                {
                    p.AddRectangle(new RectangleF(r.X + i * (cw + gap), r.Y, cw, r.Height));
                    Ghost(g, p);
                    if (i < lit) Glow(g, p, 1f, hot, 5f);
                }
        }
    }

    // ───────────────────────────── 플립닷 ─────────────────────────────

    static class DotFont
    {
        static readonly Dictionary<char, string[]> Rows = new Dictionary<char, string[]>
        {
            { '0', new[] { "01110", "10001", "10001", "10001", "10001", "10001", "01110" } },
            { '1', new[] { "00100", "01100", "00100", "00100", "00100", "00100", "01110" } },
            { '2', new[] { "01110", "10001", "00001", "00010", "00100", "01000", "11111" } },
            { '3', new[] { "11111", "00010", "00100", "00010", "00001", "10001", "01110" } },
            { '4', new[] { "00010", "00110", "01010", "10010", "11111", "00010", "00010" } },
            { '5', new[] { "11111", "10000", "11110", "00001", "00001", "10001", "01110" } },
            { '6', new[] { "00110", "01000", "10000", "11110", "10001", "10001", "01110" } },
            { '7', new[] { "11111", "00001", "00010", "00100", "01000", "01000", "01000" } },
            { '8', new[] { "01110", "10001", "10001", "01110", "10001", "10001", "01110" } },
            { '9', new[] { "01110", "10001", "10001", "01111", "00001", "00010", "01100" } },
            { '-', new[] { "00000", "00000", "00000", "11111", "00000", "00000", "00000" } },
            { '%', new[] { "11000", "11001", "00010", "00100", "01000", "10011", "00011" } },
        };

        public static bool On(char ch, int col, int row)
        {
            string[] r;
            return Rows.TryGetValue(ch, out r) && r[row][col] == '1';
        }
    }

    // 플립닷 원판 색(메뉴 → 테마 → 플립닷 색상)
    sealed class DotColor
    {
        public readonly string Key, Name;
        public readonly Color Face, Deep;
        DotColor(string key, string name, string face, string deep) { Key = key; Name = name; Face = Gfx.Hex(face); Deep = Gfx.Hex(deep); }

        public static readonly DotColor[] All =
        {
            new DotColor("yellow", "노랑", "#f6e21e", "#c7a900"),
            new DotColor("green", "초록", "#9be342", "#579e1c"),
            new DotColor("orange", "주황", "#ffa23c", "#c96a0a"),
            new DotColor("white", "흰색", "#f3f2ec", "#b3b2aa"),
            new DotColor("blue", "하늘", "#5cc4ff", "#1f80c9"),
        };

        public static DotColor Find(string key) { foreach (var c in All) if (c.Key == key) return c; return null; }

        public static Bitmap Swatch(DotColor c)
        {   // 메뉴 글자 옆에 붙는 작은 원판
            var b = new Bitmap(16, 16, PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(b))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                var r = new RectangleF(1.5f, 1.5f, 13, 13);
                using (var br = Gfx.Grad(r, 65, c.Face, c.Deep)) g.FillEllipse(br, r);
                using (var pen = new Pen(Color.FromArgb(160, 20, 20, 20), 1f)) g.DrawEllipse(pen, r.X, r.Y, r.Width, r.Height);
            }
            return b;
        }
    }

    sealed class FlipDotLook : Look
    {
        public override string Key { get { return "flipdot"; } }
        public override string Name { get { return "플립닷"; } }
        public override bool PercentInWindow { get { return true; } }
        const float Pitch = 11f;
        static readonly Color Red = Gfx.Hex("#ff3b2f"), RedDeep = Gfx.Hex("#b5180e"),   // 경고 = 빨강(어떤 원판 색과도 구별되게)
            RedDim = Gfx.Hex("#5e1610"), RedDimDeep = Gfx.Hex("#3d0c08"), Off = Gfx.Hex("#2b2d30"), OffDeep = Gfx.Hex("#131415");
        DotColor ink = DotColor.All[0];
        public string ColorKey { get { return ink.Key; } set { ink = DotColor.Find(value) ?? DotColor.All[0]; } }

        public FlipDotLook()
        {
            CellW = Pitch * 5; CellH = Pitch * 7; Gap = 7; ColonW = Pitch; PctW = 34; Corner = 12; Duration = .7f; Stagger = .12f;
            LabelInk = Gfx.Hex("#ece6d2"); SubInk = Gfx.Hex("#9c978a"); StatusInk = Gfx.Hex("#9c978a"); StaleInk = Gfx.Hex("#ffb040");
        }

        public override void DrawBody(Graphics g, RectangleF b)
        {   // 알루미늄 테 + 무광 검정 판
            Gfx.FillRound(g, b, Corner, 90, Gfx.Hex("#8d9399"), Gfx.Hex("#5d6268"), Gfx.Hex("#3e4247"));
            var board = RectangleF.Inflate(b, -4, -4);
            Gfx.FillRound(g, board, Corner - 3, 90, Gfx.Hex("#151617"), Gfx.Hex("#0c0d0e"));
            Gfx.StrokeRound(g, board, Corner - 3, Color.FromArgb(200, 0, 0, 0), 1f);
            using (var rivet = new SolidBrush(Gfx.Hex("#3a3d41")))
                foreach (var pt in new[] { new PointF(board.X + 7, board.Y + 7), new PointF(board.Right - 7, board.Y + 7), new PointF(board.X + 7, board.Bottom - 7), new PointF(board.Right - 7, board.Bottom - 7) })
                    g.FillEllipse(rivet, pt.X - 2.2f, pt.Y - 2.2f, 4.4f, 4.4f);
        }

        // 원판 하나. squeeze 1 = 정면, 0 = 옆면(뒤집히는 중)
        static void Dot(Graphics g, float cx, float cy, float d, Color face, Color deep, float squeeze, bool shine)
        {
            using (var hole = new SolidBrush(Color.FromArgb(255, 4, 4, 5))) g.FillEllipse(hole, cx - d / 2 - .5f, cy - d / 2 - .1f, d + 1f, d + 1f);
            float w = Math.Max(1.1f, d * squeeze);
            var r = new RectangleF(cx - w / 2, cy - d / 2, w, d);
            using (var br = Gfx.Grad(r, 65, face, deep)) g.FillEllipse(br, r);
            if (shine && squeeze > .55f)
                using (var hl = new SolidBrush(Color.FromArgb(80, 255, 255, 255))) g.FillEllipse(hl, r.X + r.Width * .2f, r.Y + r.Height * .14f, r.Width * .32f, r.Height * .24f);
        }

        void Disc(Graphics g, float cx, float cy, float d, bool on, float squeeze)
        {
            if (!on) Dot(g, cx, cy, d, Off, OffDeep, squeeze, false);
            else if (Alarm == 2) Dot(g, cx, cy, d, Red, RedDeep, squeeze, true);
            else if (Alarm == 1) Dot(g, cx, cy, d, RedDim, RedDimDeep, squeeze, false);
            else Dot(g, cx, cy, d, ink.Face, ink.Deep, squeeze, true);
        }

        public override void DrawDigit(Graphics g, RectangleF c, Slot s)
        {
            float d = Pitch * .84f;
            bool moving = s.Moving && s.T >= 0f;
            char oldCh = moving ? s.Prev : s.Shown, newCh = moving ? s.Cur : s.Shown;
            for (int col = 0; col < 5; col++)
            {
                // 왼쪽 열부터 차례로 뒤집힌다
                float p = moving ? Math.Max(0f, Math.Min(1f, (s.Progress - col * .1f) / .5f)) : 1f;
                float sq = Math.Max(.06f, Math.Abs((float)Math.Cos(p * Math.PI)));
                for (int row = 0; row < 7; row++)
                {
                    bool a = DotFont.On(oldCh, col, row), b = DotFont.On(newCh, col, row);
                    float cx = c.X + Pitch * (col + .5f), cy = c.Y + Pitch * (row + .5f);
                    if (a == b) Disc(g, cx, cy, d, b, 1f);
                    else Disc(g, cx, cy, d, p < .5f ? a : b, sq);
                }
            }
        }

        public override void DrawColon(Graphics g, RectangleF c, bool on)
        {
            float d = Pitch * .84f;
            for (int row = 0; row < 7; row++)
                Disc(g, c.X + c.Width / 2, c.Y + Pitch * (row + .5f), d, on && (row == 2 || row == 4), 1f);
        }

        public override void DrawPercent(Graphics g, RectangleF c)
        {
            float pitch = Math.Min(c.Width / 5f, c.Height * .62f / 7f), d = pitch * .84f;
            float x0 = c.X + (c.Width - pitch * 5) / 2, y0 = c.Bottom - pitch * 7;
            for (int col = 0; col < 5; col++)
                for (int row = 0; row < 7; row++)
                    Disc(g, x0 + pitch * (col + .5f), y0 + pitch * (row + .5f), d, DotFont.On('%', col, row), 1f);
        }

        public override void DrawBar(Graphics g, RectangleF r, float f)
        {   // 작은 원판 한 줄
            const float pitch = 7.2f;
            int n = (int)(r.Width / pitch), lit = f <= 0 ? 0 : (int)Math.Ceiling(Math.Min(1f, f) * n);
            bool hot = f >= Painter.CautionPct / 100f;
            float d = pitch * .8f, cy = r.Y + r.Height / 2, x0 = r.X + (r.Width - n * pitch) / 2;
            for (int i = 0; i < n; i++)
            {
                float cx = x0 + pitch * (i + .5f);
                if (i >= lit) Dot(g, cx, cy, d, Off, OffDeep, 1f, false);
                else if (hot) Dot(g, cx, cy, d, Red, RedDeep, 1f, true);
                else Dot(g, cx, cy, d, ink.Face, ink.Deep, 1f, true);
            }
        }
    }

    // ───────────────────────────── LCD(액정) ─────────────────────────────

    sealed class LcdLook : Look
    {
        public override string Key { get { return "lcd"; } }
        public override string Name { get { return "LCD"; } }
        public override bool BlinkColon { get { return true; } }
        public override bool PercentInWindow { get { return true; } }
        static readonly Color Ink = Color.FromArgb(228, 22, 28, 18), AlarmInk = Color.FromArgb(235, 150, 26, 14),
            CautionInk = Color.FromArgb(225, 128, 30, 18), GhostInk = Color.FromArgb(22, 30, 40, 18);

        public LcdLook()
        {
            CellW = 42; CellH = 76; Gap = 9; ColonW = 12; PctW = 28; Corner = 16; Duration = .24f; Stagger = .05f;
            LabelInk = Gfx.Hex("#26301e"); SubInk = Gfx.Hex("#4a563e"); StatusInk = Gfx.Hex("#4a563e"); StaleInk = Gfx.Hex("#9a3412");
        }

        public override void DrawBody(Graphics g, RectangleF b)
        {   // 검은 플라스틱 케이스 안에 액정 한 장 — 글자 · 숫자 · 막대가 모두 이 위에 찍힌다
            Gfx.FillRound(g, b, Corner, 90, Gfx.Hex("#3b3d41"), Gfx.Hex("#26282b"), Gfx.Hex("#161719"));
            Gfx.StrokeRound(g, RectangleF.Inflate(b, -.5f, -.5f), Corner, Color.FromArgb(255, 8, 8, 9), 1f);
            Gfx.StrokeRound(g, RectangleF.Inflate(b, -1.5f, -1.5f), Corner - 1, Color.FromArgb(42, 255, 255, 255), 1f);
            var lcd = RectangleF.Inflate(b, -8, -6);
            Gfx.FillRound(g, RectangleF.Inflate(lcd, 1.5f, 1.5f), 9.5f, 90, Gfx.Hex("#0b0c0d"), Gfx.Hex("#55585d"));
            Gfx.FillRound(g, lcd, 8, 90, Gfx.Hex("#c5ceb0"), Gfx.Hex("#b6c19f"), Gfx.Hex("#a8b392"));
            var st = g.Save();
            using (var clip = Gfx.Round(lcd, 8)) g.SetClip(clip, CombineMode.Intersect);
            var edge = new RectangleF(lcd.X, lcd.Y, lcd.Width, 7);
            using (var sh = Gfx.Grad(edge, 90, Color.FromArgb(60, 0, 0, 0), Color.FromArgb(0, 0, 0, 0))) g.FillRectangle(sh, edge);
            using (var refl = new GraphicsPath())
            {   // 사선 반사
                float x = lcd.X + lcd.Width * .58f, slope = lcd.Height * .6f;
                refl.AddPolygon(new[] { new PointF(x, lcd.Y), new PointF(x + 70, lcd.Y), new PointF(x + 70 - slope, lcd.Bottom), new PointF(x - slope, lcd.Bottom) });
                using (var br = new SolidBrush(Color.FromArgb(22, 255, 255, 255))) g.FillPath(br, refl);
            }
            g.Restore(st);
        }

        static void Segment(Graphics g, GraphicsPath p, float k, Color ink)
        {
            using (var ghost = new SolidBrush(GhostInk)) g.FillPath(ghost, p);   // 꺼진 칸이 희미하게 비침
            if (k <= .01f) return;
            var st = g.Save();
            g.TranslateTransform(1.2f, 1.5f);   // 반사판에 비친 그림자
            using (var sh = new SolidBrush(Color.FromArgb((int)(38 * k), 0, 0, 0))) g.FillPath(sh, p);
            g.Restore(st);
            using (var br = new SolidBrush(Color.FromArgb((int)(ink.A * k), ink.R, ink.G, ink.B))) g.FillPath(br, p);
        }

        public override void DrawDigit(Graphics g, RectangleF c, Slot s)
        {
            var segs = Seg.Paths(c, c.Width * .19f, 1.3f, .08f);
            try
            {
                bool moving = s.Moving && s.T >= 0f;
                int oldMask = Seg.Mask(moving ? s.Prev : s.Shown), newMask = Seg.Mask(moving ? s.Cur : s.Shown);
                float t = moving ? s.Progress : 1f;
                Color ink = Alarm == 2 ? AlarmInk : Ink;
                for (int i = 0; i < 7; i++)
                {
                    bool a = (oldMask >> i & 1) != 0, b = (newMask >> i & 1) != 0;
                    float k = a && b ? 1 : a ? 1 - t : b ? t : 0;   // 액정 반응 — 옛 칸은 옅어지고 새 칸은 짙어진다
                    if (Alarm == 1) k = 0;   // 경고 — 꺼진 박자
                    Segment(g, segs[i], k, ink);
                }
            }
            finally { Seg.Dispose(segs); }
        }

        public override void DrawColon(Graphics g, RectangleF c, bool on)
        {
            float d = 5f, cy = c.Y + c.Height / 2;
            foreach (float fy in new[] { .33f, .67f })
            {
                float y = c.Y + c.Height * fy, x = c.X + c.Width / 2 - .08f * (y - cy);
                using (var p = new GraphicsPath())
                {
                    p.AddRectangle(new RectangleF(x - d / 2, y - d / 2, d, d));
                    Segment(g, p, on ? 1 : 0, Ink);
                }
            }
        }

        public override void DrawPercent(Graphics g, RectangleF c)
        {
            var r = new RectangleF(c.X + 3, c.Bottom - 30, c.Width - 5, 26);
            using (var p = Seg.Percent(r))
            {
                var st = g.Save();
                g.TranslateTransform(1.2f, 1.5f);
                using (var pen = new Pen(Color.FromArgb(38, 0, 0, 0), 2.6f)) g.DrawPath(pen, p);
                g.Restore(st);
                using (var pen = new Pen(Ink, 2.6f)) g.DrawPath(pen, p);
            }
        }

        public override void DrawBar(Graphics g, RectangleF r, float f)
        {
            const int n = 24;
            float gap = 2f, cw = (r.Width - gap * (n - 1)) / n;
            int lit = f <= 0 ? 0 : (int)Math.Ceiling(Math.Min(1f, f) * n);
            Color ink = f >= Painter.CautionPct / 100f ? CautionInk : Ink;
            for (int i = 0; i < n; i++)
                using (var p = new GraphicsPath())
                {
                    p.AddRectangle(new RectangleF(r.X + i * (cw + gap), r.Y, cw, r.Height));
                    Segment(g, p, i < lit ? 1 : 0, ink);
                }
        }
    }

    // ───────────────────────────── 레이스 공통 ─────────────────────────────
    // 레인 4줄(0 세션 · 1 주간 · 2 리셋까지(5시간 중 지난 만큼) · 3 페이블)에서 캐릭터가 결승선까지 간다. 오른쪽엔 % · 분.

    abstract class RaceLook : Look
    {
        public const float W = 760, PadX = 12, PadTop = 12, LaneH = 38, LabelW = 90, ValueW = 106, FooterH = 22;
        public static SizeF BodySize { get { return new SizeF(W, PadTop + LaneH * 4 + FooterH + 2); } }
        protected static readonly Color[] LaneColors = { Gfx.Hex("#e5493a"), Gfx.Hex("#2f7de1"), Gfx.Hex("#22a565"), Gfx.Hex("#9a55d6") };
        static readonly string[] LaneNames = { "세션", "주간", "리셋까지", "페이블" };
        protected static readonly Font ValueFont = new Font(Gfx.Condensed, 23f, FontStyle.Regular, GraphicsUnit.Pixel),
            SubFont = new Font("Malgun Gothic", 11.5f, FontStyle.Regular, GraphicsUnit.Pixel),
            NameFont = new Font("Malgun Gothic", 13.5f, FontStyle.Bold, GraphicsUnit.Pixel),
            NumFont = new Font(Gfx.Condensed, 12f, FontStyle.Regular, GraphicsUnit.Pixel),
            UnitFont = new Font("Malgun Gothic", 13f, FontStyle.Bold, GraphicsUnit.Pixel);
        protected Color AlarmInk = Gfx.Hex("#ff5a3c");

        protected RaceLook() { Corner = 16; Duration = .5f; Stagger = .1f; }
        public override bool IsRace { get { return true; } }
        protected virtual float StartInset { get { return 40; } }
        public virtual float StrideHz { get { return 2f; } }   // 팔다리 한 주기/초
        public override void DrawDigit(Graphics g, RectangleF cell, Slot s) { }
        public override void DrawColon(Graphics g, RectangleF cell, bool on) { }
        public override void DrawPercent(Graphics g, RectangleF cell) { }
        public override void DrawBar(Graphics g, RectangleF r, float frac) { }

        protected abstract void DrawTrack(Graphics g, RectangleF track, RectangleF[] lanes, float startX, float finishX);
        protected virtual void DrawRacer(Graphics g, RectangleF lane, int index, float noseX, float phase, bool moving) { }
        public virtual bool ShotMode { get { return false; } }         // 국궁처럼 한 발씩 쏘는 테마
        public virtual float ReshootSeconds { get { return 0f; } }

        // 레인 하나의 움직이는 부분. 기본 = 캐릭터가 값만큼 나아간 자리에서 계속 움직인다.
        protected virtual void DrawLane(Graphics g, RectangleF track, RectangleF lane, int i, ClockState st, float startX, float finishX)
        {
            bool active = st.LaneActive(i);
            float ph = st.LanePhase[i], drift = active ? (float)Math.Sin(ph * Math.PI * 2 / 5) * 1.8f : 0f;
            DrawRacer(g, lane, i, startX + (finishX - startX) * st.LanePos[i] + drift, ph, active);
        }

        void Layout(RectangleF body, out RectangleF track, out RectangleF[] lanes, out float startX, out float finishX)
        {
            track = new RectangleF(body.X + PadX + LabelW, body.Y + PadTop, body.Width - PadX * 2 - LabelW - ValueW, LaneH * 4);
            lanes = new RectangleF[4];
            for (int i = 0; i < 4; i++) lanes[i] = new RectangleF(track.X, track.Y + i * LaneH, track.Width, LaneH);
            startX = track.X + StartInset;
            finishX = track.Right - 16;
        }

        // 캐릭터 — 프레임마다 그린다. 값을 아는 레인은 제자리에서도 계속 헤엄치고 달린다(앞뒤로 살짝 밀고 당기며).
        public void PaintRacers(Graphics g, RectangleF body, ClockState st)
        {
            RectangleF track; RectangleF[] lanes; float startX, finishX;
            Layout(body, out track, out lanes, out startX, out finishX);
            var saved = g.Save();
            using (var clip = Gfx.Round(track, 6)) g.SetClip(clip, CombineMode.Intersect);
            for (int i = 0; i < 4; i++) DrawLane(g, track, lanes[i], i, st, startX, finishX);
            g.Restore(saved);
        }

        // 바탕을 다시 구워야 하는지 가르는 값: 숫자 · 보조 글 · 상태 · (90% 이상 깜빡일 때만) 깜빡임 박자
        public string StaticKey(ClockState st)
        {
            bool blink = st.AlarmEnabled && (st.SessionPct >= Painter.AlarmPct || st.WeeklyPct >= Painter.AlarmPct || st.FablePct >= Painter.AlarmPct);
            return string.Join("|", st.SessionPct, st.WeeklyPct, st.ResetLeftMin, st.FablePct, st.WeekShort, st.ResetClock, st.FableSub, st.Status, st.Stale, blink && !st.Blink);
        }

        // 움직이지 않는 부분(판 · 트랙 · 레인 이름 · 오른쪽 숫자) — Painter 가 한 장으로 구워 두고 StaticKey 가 바뀔 때만 다시 그린다
        public void PaintStatic(Graphics g, RectangleF body, ClockState st)
        {
            RectangleF track; RectangleF[] lanes; float startX, finishX;
            Layout(body, out track, out lanes, out startX, out finishX);
            DrawBody(g, body);
            var saved = g.Save();
            using (var clip = Gfx.Round(track, 6)) g.SetClip(clip, CombineMode.Intersect);
            DrawTrack(g, track, lanes, startX, finishX);
            g.Restore(saved);
            Gfx.StrokeRound(g, track, 6, Color.FromArgb(110, 0, 0, 0), 1f);
            string[] values = { Pct(st.SessionPct), Pct(st.WeeklyPct), "--", Pct(st.FablePct) };
            string[] subs = { "5시간 한도", st.WeekShort, st.ResetClock.Length > 0 ? st.ResetClock + " 리셋" : "", st.FableSub };
            int[] pcts = { st.SessionPct, st.WeeklyPct, -1, st.FablePct };
            for (int i = 0; i < 4; i++)
            {
                var l = lanes[i];
                var badge = new RectangleF(body.X + PadX + 2, l.Y + l.Height / 2 - 8, 16, 16);   // 레인 번호
                using (var br = Gfx.Grad(badge, 90, Gfx.Shade(LaneColors[i], 1.15f), Gfx.Shade(LaneColors[i], .8f))) g.FillEllipse(br, badge);
                Gfx.Text(g, (i + 1).ToString(CultureInfo.InvariantCulture), NumFont, Color.White, badge, StringAlignment.Center);
                DrawText(g, LaneNames[i], NameFont, LabelInk, new RectangleF(badge.Right + 5, l.Y, LabelW - 26, l.Height), StringAlignment.Near);
                var vr = new RectangleF(track.Right + 8, l.Y + 1, ValueW - 10, 25);   // 값(크게) + 보조(작게)
                if (i == 2 && st.ResetLeftMin >= 0)
                {   // 분 = 맑은 고딕으로 따로 붙인다
                    DrawText(g, "분", UnitFont, LabelInk, new RectangleF(vr.Right - 16, vr.Y + 4, 16, vr.Height - 2), StringAlignment.Far);
                    DrawText(g, st.ResetLeftMin.ToString(CultureInfo.InvariantCulture), ValueFont, LabelInk, new RectangleF(vr.X, vr.Y, vr.Width - 16, vr.Height), StringAlignment.Far);
                }
                else DrawText(g, values[i], ValueFont, ValueInk(pcts[i], st), vr, StringAlignment.Far);
                DrawText(g, subs[i], SubFont, SubInk, new RectangleF(vr.X - 8, l.Y + 23.5f, vr.Width + 8, 14), StringAlignment.Far);
            }
            DrawText(g, st.Status, Gfx.Small, st.Stale ? StaleInk : StatusInk, new RectangleF(track.X, track.Bottom + 3, track.Width, FooterH - 4), StringAlignment.Center);
        }

        static string Pct(int p) { return p < 0 ? "--" : Math.Min(999, p).ToString(CultureInfo.InvariantCulture) + "%"; }

        Color ValueInk(int pct, ClockState st)
        {   // 85% 이상 붉게 · 90% 이상 깜빡임(시계형 테마와 같은 규칙)
            if (pct < Painter.CautionPct) return LabelInk;
            if (pct >= Painter.AlarmPct && st.AlarmEnabled && !st.Blink) return Color.FromArgb(90, AlarmInk);
            return AlarmInk;
        }

        // 팔다리 끝점 — angle 0 = 아래, + = 앞(오른쪽)
        protected static PointF Limb(PointF from, float len, float deg)
        {
            double a = deg * Math.PI / 180;
            return new PointF(from.X + len * (float)Math.Sin(a), from.Y + len * (float)Math.Cos(a));
        }

        protected static Pen RoundPen(Color c, float w)
        {
            var p = new Pen(c, w);
            p.StartCap = p.EndCap = LineCap.Round;
            p.LineJoin = LineJoin.Round;
            return p;
        }
    }

    // ───────────────────────────── 수영 ─────────────────────────────

    sealed class SwimLook : RaceLook
    {
        public override string Key { get { return "swim"; } }
        public override string Name { get { return "수영"; } }
        protected override float StartInset { get { return 46; } }
        public override float StrideHz { get { return 1.5f; } }
        static readonly Color Skin = Gfx.Hex("#e9b48e"), SkinDark = Gfx.Hex("#c58b63");

        public SwimLook()
        {
            LabelInk = Gfx.Hex("#17324d"); SubInk = Gfx.Hex("#56728c"); StatusInk = Gfx.Hex("#56728c"); StaleInk = Gfx.Hex("#c2410c"); AlarmInk = Gfx.Hex("#d62f1f");
        }

        public override void DrawBody(Graphics g, RectangleF b)
        {   // 수영장 데크 — 흰 타일
            Gfx.FillRound(g, b, Corner, 90, Gfx.Hex("#f6f9fb"), Gfx.Hex("#dfe8ef"));
            var st = g.Save();
            using (var clip = Gfx.Round(b, Corner)) g.SetClip(clip, CombineMode.Intersect);
            using (var pen = new Pen(Color.FromArgb(36, 110, 140, 170), .8f))
            {
                for (float x = b.X + 10; x < b.Right; x += 15) g.DrawLine(pen, x, b.Y, x, b.Bottom);
                for (float y = b.Y + 10; y < b.Bottom; y += 15) g.DrawLine(pen, b.X, y, b.Right, y);
            }
            g.Restore(st);
            Gfx.StrokeRound(g, RectangleF.Inflate(b, -.5f, -.5f), Corner, Gfx.Hex("#9fb2c3"), 1f);
        }

        protected override void DrawTrack(Graphics g, RectangleF t, RectangleF[] lanes, float startX, float finishX)
        {
            using (var br = Gfx.Grad(t, 90, Gfx.Hex("#46bce6"), Gfx.Hex("#2196d0"), Gfx.Hex("#177cb8"))) g.FillRectangle(br, t);
            var rnd = new Random(3);   // 바닥에 일렁이는 빛
            using (var pen = new Pen(Color.FromArgb(38, 255, 255, 255), 1.1f))
                for (int i = 0; i < 30; i++)
                {
                    float x = t.X + (float)rnd.NextDouble() * t.Width, y = t.Y + (float)rnd.NextDouble() * t.Height, w = 16 + (float)rnd.NextDouble() * 26;
                    g.DrawBezier(pen, x, y, x + w * .3f, y - 3.5f, x + w * .7f, y + 3.5f, x + w, y);
                }
            using (var line = new SolidBrush(Color.FromArgb(80, 6, 36, 74)))   // 레인 바닥 T 라인
                foreach (var l in lanes)
                {
                    float cy = l.Y + l.Height / 2;
                    g.FillRectangle(line, startX + 6, cy - 1.6f, finishX - startX - 22, 3.2f);
                    g.FillRectangle(line, finishX - 18, cy - 7, 3.2f, 14);
                }
            for (int i = 0; i < 4; i++)
            {   // 출발대
                var block = new RectangleF(t.X + 3, lanes[i].Y + 8, 13, LaneH - 16);
                Gfx.FillRound(g, block, 2.5f, 90, Gfx.Hex("#ffffff"), Gfx.Hex("#c9d2da"));
                Gfx.Text(g, (i + 1).ToString(CultureInfo.InvariantCulture), NumFont, LaneColors[i], block, StringAlignment.Center);
            }
            var pad = new RectangleF(finishX + 3, t.Y, t.Right - finishX - 3, t.Height);   // 결승 터치패드
            using (var br = Gfx.Grad(pad, 0, Gfx.Hex("#fff07a"), Gfx.Hex("#f2c200"))) g.FillRectangle(br, pad);
            using (var pen = new Pen(Color.FromArgb(120, 120, 90, 0), 1f))
                for (int i = 1; i < 4; i++) g.DrawLine(pen, pad.X, lanes[i].Y, pad.Right, lanes[i].Y);
            for (int i = 1; i < 4; i++) Rope(g, t.X, finishX + 3, lanes[i].Y, startX, finishX);
        }

        static void Rope(Graphics g, float x0, float x1, float y, float startX, float finishX)
        {   // 레인 로프 — 양 끝은 빨강, 가운데는 흰색 · 파랑
            const float d = 5.4f;
            int k = 0;
            for (float x = x0 + 1; x < x1 - d; x += d + .4f, k++)
            {
                bool end = x < startX + 26 || x > finishX - 34;
                Color c = end ? Gfx.Hex("#e63946") : (k % 4 < 2 ? Gfx.Hex("#f8fafc") : Gfx.Hex("#1f6fd6"));
                var r = new RectangleF(x, y - d / 2, d, d);
                using (var br = Gfx.Grad(r, 90, Gfx.Shade(c, 1.2f), Gfx.Shade(c, .75f))) g.FillEllipse(br, r);
            }
        }

        protected override void DrawRacer(Graphics g, RectangleF l, int i, float nose, float phase, bool moving)
        {
            float cy = l.Y + l.Height / 2, ph = phase - (float)Math.Floor(phase);
            Color cap = LaneColors[i];
            var saved = g.Save();
            g.TranslateTransform(nose, cy);
            g.ScaleTransform(1.2f, 1.2f);
            g.TranslateTransform(-nose, -cy);
            if (moving)
                using (var pen = new Pen(Color.FromArgb(80, 255, 255, 255), 1.2f))
                {   // 물결 자국
                    g.DrawLine(pen, nose - 32, cy - 6, nose - 56, cy - 11);
                    g.DrawLine(pen, nose - 32, cy + 6, nose - 56, cy + 11);
                }
            float kick = moving ? (float)Math.Sin(phase * Math.PI * 8) * 2.4f : 0;
            using (var foam = new SolidBrush(Color.FromArgb(moving ? 190 : 80, 255, 255, 255)))
            {   // 발차기 거품
                g.FillEllipse(foam, nose - 42, cy - 5, 10, 10);
                if (moving) { g.FillEllipse(foam, nose - 49, cy - 3.5f, 7, 7); g.FillEllipse(foam, nose - 37, cy - 7 + kick, 5, 5); }
            }
            using (var leg = RoundPen(Skin, 3.4f))
            {
                g.DrawLine(leg, nose - 25, cy - 2.2f, nose - 36, cy - 2.6f + kick);
                g.DrawLine(leg, nose - 25, cy + 2.2f, nose - 36, cy + 2.6f - kick);
            }
            var torso = new RectangleF(nose - 28, cy - 5.8f, 21, 11.6f);
            using (var br = Gfx.Grad(torso, 90, Skin, SkinDark)) g.FillEllipse(br, torso);
            using (var br = new SolidBrush(Gfx.Shade(cap, .5f))) g.FillEllipse(br, nose - 28.5f, cy - 4.2f, 8, 8.4f);   // 수영복
            for (int side = -1; side <= 1; side += 2)
            {   // 팔 — 자유형: 한 팔이 앞으로 뻗을 때 다른 팔은 뒤로 당긴다
                float hx, hy, w;
                if (moving)
                {
                    double a = 2 * Math.PI * (ph + (side > 0 ? .5f : 0));
                    hx = nose - 8 + (float)Math.Cos(a) * 15;
                    bool recover = Math.Sin(a) > 0;   // 물 위로 되돌아오는 중
                    hy = cy + side * (recover ? 9.5f : 6.5f);
                    w = recover ? 3.6f : 3f;
                }
                else { hx = nose + 5; hy = cy + side * 2.2f; w = 3f; }   // 쉬는 중 = 두 팔을 앞으로 모은 자세
                using (var arm = RoundPen(Skin, w)) g.DrawLine(arm, nose - 12, cy + side * 5f, hx, hy);
                if (moving && hx > nose + 4)
                    using (var sp = new SolidBrush(Color.FromArgb(150, 255, 255, 255))) g.FillEllipse(sp, hx - 2, hy - 3, 6, 6);
            }
            var head = new RectangleF(nose - 9.5f, cy - 4.8f, 9.5f, 9.6f);
            using (var br = Gfx.Grad(head, 90, Gfx.Shade(cap, 1.25f), Gfx.Shade(cap, .8f))) g.FillEllipse(br, head);
            using (var pen = new Pen(Color.FromArgb(210, 255, 255, 255), 1f)) g.DrawLine(pen, nose - 8, cy, nose - 2, cy);
            using (var pen = new Pen(Color.FromArgb(moving ? 170 : 90, 255, 255, 255), 1.3f)) g.DrawArc(pen, nose - 4, cy - 6.5f, 7, 13, -70, 140);
            g.Restore(saved);
        }
    }

    // ───────────────────────────── 경마 ─────────────────────────────

    sealed class HorseLook : RaceLook
    {
        public override string Key { get { return "horse"; } }
        public override string Name { get { return "경마"; } }
        protected override float StartInset { get { return 54; } }
        public override float StrideHz { get { return 2.4f; } }
        static readonly Color Coat = Gfx.Hex("#94582c"), CoatDark = Gfx.Hex("#61381b"), Mane = Gfx.Hex("#24150c");

        public HorseLook()
        {
            LabelInk = Gfx.Hex("#f4ecd6"); SubInk = Gfx.Hex("#b8c9a6"); StatusInk = Gfx.Hex("#b8c9a6"); StaleInk = Gfx.Hex("#ffb347"); AlarmInk = Gfx.Hex("#ff6b4a");
        }

        public override void DrawBody(Graphics g, RectangleF b)
        {   // 짙은 초록 판 + 금색 테
            Gfx.FillRound(g, b, Corner, 90, Gfx.Hex("#25462f"), Gfx.Hex("#1a3423"), Gfx.Hex("#112418"));
            Gfx.StrokeRound(g, RectangleF.Inflate(b, -1, -1), Corner - 1, Gfx.Hex("#c9a35a"), 1.6f);
        }

        protected override void DrawTrack(Graphics g, RectangleF t, RectangleF[] lanes, float startX, float finishX)
        {
            foreach (var l in lanes)
            {
                using (var br = Gfx.Grad(l, 90, Gfx.Hex("#56a64a"), Gfx.Hex("#3f8a37"))) g.FillRectangle(br, l);
                using (var br = new SolidBrush(Color.FromArgb(20, 255, 255, 255)))   // 잔디 깎은 줄무늬
                    for (float x = l.X; x < l.Right; x += 36) g.FillRectangle(br, x, l.Y, 18, l.Height);
                using (var pen = new Pen(Color.FromArgb(150, 240, 240, 235), 1.1f))   // 난간 기둥
                    for (float x = l.X + 8; x < l.Right; x += 26) g.DrawLine(pen, x, l.Y + 3, x, l.Y + 9);
                using (var pen = new Pen(Color.FromArgb(240, 252, 252, 248), 1.8f)) g.DrawLine(pen, l.X, l.Y + 3.5f, l.Right, l.Y + 3.5f);   // 흰 난간
                using (var pen = new Pen(Color.FromArgb(60, 0, 0, 0), 1f)) g.DrawLine(pen, l.X, l.Bottom - .5f, l.Right, l.Bottom - .5f);
            }
            for (int i = 0; i < 4; i++)
            {   // 출발 게이트
                var gate = new RectangleF(t.X + 2, lanes[i].Y + 2, 12, LaneH - 4);
                Gfx.FillRound(g, gate, 2, 0, Gfx.Hex("#d9dde2"), Gfx.Hex("#9aa3ad"));
                Gfx.Text(g, (i + 1).ToString(CultureInfo.InvariantCulture), NumFont, Gfx.Hex("#2b2f35"), gate, StringAlignment.Center);
            }
            using (var pen = new Pen(Color.FromArgb(235, 255, 255, 255), 2.2f)) g.DrawLine(pen, finishX, t.Y, finishX, t.Bottom);   // 결승선
            for (float y = t.Y; y < t.Bottom; y += 8)
                using (var br = new SolidBrush(((int)((y - t.Y) / 8)) % 2 == 0 ? Gfx.Hex("#e63946") : Color.White))
                    g.FillRectangle(br, finishX + 5, y, 4, Math.Min(8, t.Bottom - y));   // 결승 기둥
        }

        protected override void DrawRacer(Graphics g, RectangleF l, int i, float nose, float phase, bool moving)
        {
            double a = 2 * Math.PI * phase;
            float s = moving ? (float)Math.Sin(a) : 0, sFar = moving ? (float)Math.Sin(a + .55) : 0;
            var st = g.Save();
            g.TranslateTransform(nose, l.Bottom - 3);
            g.ScaleTransform(.94f, .94f);
            using (var sh = new SolidBrush(Color.FromArgb(55, 0, 0, 0))) g.FillEllipse(sh, -40, -2, 34, 4);   // 그림자
            if (moving)
                using (var dust = new SolidBrush(Color.FromArgb(80, 222, 204, 158)))
                {   // 흙먼지
                    float d = 3 + 2.5f * Math.Abs(s);
                    g.FillEllipse(dust, -47 - d, -4 - d / 2, d * 2, d);
                    g.FillEllipse(dust, -41, -3.5f, 4, 3);
                }
            if (moving) g.TranslateTransform(0, -1.6f * Math.Abs(s));   // 뛰어오를 때 몸이 들린다
            FrontLeg(g, new PointF(-15.5f, -13), sFar, moving, CoatDark);   // 먼 쪽 다리(어둡게)
            HindLeg(g, new PointF(-31, -13.5f), sFar, moving, CoatDark);
            using (var tail = RoundPen(Mane, 2.6f))
            {
                if (moving) g.DrawBezier(tail, -37, -20, -42, -22, -46, -19, -50, -15 + s);
                else g.DrawBezier(tail, -37, -20, -42, -20, -43, -14, -42, -8);
            }
            using (var br = Gfx.Grad(new RectangleF(-40, -36, 41, 26), 90, Gfx.Shade(Coat, 1.14f), CoatDark))
            {
                g.FillEllipse(br, -37, -21.5f, 25, 11.5f);   // 몸통
                g.FillEllipse(br, -39.5f, -23.5f, 12.5f, 12.5f);   // 엉덩이
                g.FillEllipse(br, -23, -24.5f, 12, 12.5f);   // 가슴
                g.FillPolygon(br, new[] { new PointF(-20, -22.5f), new PointF(-12, -31), new PointF(-7, -29), new PointF(-13, -16.5f) });   // 목
                g.FillPolygon(br, new[] { new PointF(-11, -32), new PointF(-7, -33), new PointF(.5f, -27), new PointF(-1, -24.5f), new PointF(-9, -27.5f) });   // 머리
                g.FillPolygon(br, new[] { new PointF(-9.5f, -32), new PointF(-8.3f, -35.5f), new PointF(-7, -32.5f) });   // 귀
            }
            using (var pen = RoundPen(Mane, 2f)) g.DrawLine(pen, -18.5f, -23.5f, -10.5f, -31.5f);   // 갈기
            using (var eye = new SolidBrush(Mane)) g.FillEllipse(eye, -6.2f, -29.6f, 1.6f, 1.6f);
            FrontLeg(g, new PointF(-17.5f, -13), s, moving, Coat);   // 가까운 쪽 다리
            HindLeg(g, new PointF(-33, -13.5f), s, moving, Coat);
            Color silk = LaneColors[i];   // 기수
            var cloth = new RectangleF(-30, -21.5f, 9, 6.5f);
            using (var br = new SolidBrush(Color.FromArgb(245, 250, 250, 250))) g.FillRectangle(br, cloth);
            using (var pen = new Pen(silk, 1.2f)) g.DrawRectangle(pen, cloth.X, cloth.Y, cloth.Width, cloth.Height);
            using (var pen = RoundPen(Color.FromArgb(245, 245, 245, 240), 2.6f)) g.DrawLine(pen, -25, -24, -21.5f, -19.5f);   // 흰 바지
            using (var br = Gfx.Grad(new RectangleF(-28, -31, 13, 9), 90, Gfx.Shade(silk, 1.2f), Gfx.Shade(silk, .8f)))
                g.FillPolygon(br, new[] { new PointF(-28, -24.5f), new PointF(-19, -30), new PointF(-16.5f, -27.5f), new PointF(-25, -22) });   // 상체
            using (var pen = RoundPen(silk, 2.2f)) g.DrawLine(pen, -19.5f, -28.5f, -12.5f, -25.5f);   // 팔
            using (var pen = new Pen(Color.FromArgb(200, 30, 20, 12), .8f)) g.DrawLine(pen, -12.5f, -25.5f, -1.5f, -26);   // 고삐
            var helmet = new RectangleF(-18.5f, -34.5f, 6.5f, 6.5f);
            using (var br = Gfx.Grad(helmet, 90, Gfx.Shade(silk, 1.3f), Gfx.Shade(silk, .7f))) g.FillEllipse(br, helmet);
            using (var pen = new Pen(Color.FromArgb(230, 255, 255, 255), 1f)) g.DrawLine(pen, -13, -31, -10.5f, -30.5f);   // 챙
            g.Restore(st);
        }

        // 앞다리: 뻗을 때(s>0) 앞으로 곧게, 모을 때(s<0) 무릎 아래가 뒤로 접힌다
        static void FrontLeg(Graphics g, PointF top, float s, bool moving, Color c)
        {
            float up = moving ? 34 * s : 3, low = moving ? (s >= 0 ? up + 10 : up + 85 * s) : 3;
            Leg(g, top, up, low, c);
        }

        // 뒷다리: 뻗을 때(s>0) 뒤로 차고, 모을 때(s<0) 배 밑으로 들어온다
        static void HindLeg(Graphics g, PointF top, float s, bool moving, Color c)
        {
            float up = moving ? -32 * s : -3, low = moving ? (s >= 0 ? up - 28 * s : up + 22 * s) : -3;
            Leg(g, top, up, low, c);
        }

        static void Leg(Graphics g, PointF top, float upDeg, float lowDeg, Color c)
        {
            var knee = Limb(top, 7.2f, upDeg);
            var hoof = Limb(knee, 7.2f, lowDeg);
            using (var pen = RoundPen(c, 2.4f)) g.DrawLines(pen, new[] { top, knee, hoof });
            using (var br = new SolidBrush(Gfx.Hex("#1b120b"))) g.FillEllipse(br, hoof.X - 1.7f, hoof.Y - 1.3f, 3.4f, 2.6f);
        }
    }

    // ───────────────────────────── 육상 ─────────────────────────────

    sealed class TrackLook : RaceLook
    {
        public override string Key { get { return "track"; } }
        public override string Name { get { return "육상"; } }
        protected override float StartInset { get { return 36; } }
        public override float StrideHz { get { return 2.2f; } }
        static readonly Color Skin = Gfx.Hex("#d99c74"), SkinFar = Gfx.Hex("#ae7955"), Shorts = Gfx.Hex("#1d2433"), Hair = Gfx.Hex("#2a1a12");

        public TrackLook()
        {
            LabelInk = Gfx.Hex("#f1f4fa"); SubInk = Gfx.Hex("#9fb0cc"); StatusInk = Gfx.Hex("#9fb0cc"); StaleInk = Gfx.Hex("#ffb347"); AlarmInk = Gfx.Hex("#ff6b4f");
        }

        public override void DrawBody(Graphics g, RectangleF b)
        {   // 경기장 남색 판
            Gfx.FillRound(g, b, Corner, 90, Gfx.Hex("#1f2d4d"), Gfx.Hex("#172340"), Gfx.Hex("#101a31"));
            Gfx.StrokeRound(g, RectangleF.Inflate(b, -.5f, -.5f), Corner, Color.FromArgb(255, 8, 12, 24), 1f);
            Gfx.StrokeRound(g, RectangleF.Inflate(b, -1.5f, -1.5f), Corner - 1, Color.FromArgb(40, 255, 255, 255), 1f);
        }

        protected override void DrawTrack(Graphics g, RectangleF t, RectangleF[] lanes, float startX, float finishX)
        {
            using (var br = Gfx.Grad(t, 90, Gfx.Hex("#d25d3e"), Gfx.Hex("#b7462c"))) g.FillRectangle(br, t);
            var rnd = new Random(9);   // 우레탄 결
            using (var br = new SolidBrush(Color.FromArgb(26, 0, 0, 0)))
                for (int i = 0; i < 420; i++) g.FillRectangle(br, t.X + (float)rnd.NextDouble() * t.Width, t.Y + (float)rnd.NextDouble() * t.Height, 1.2f, 1.2f);
            using (var pen = new Pen(Color.FromArgb(235, 255, 255, 255), 1.6f))   // 레인 줄
                for (int i = 0; i <= 4; i++) { float y = t.Y + i * LaneH; g.DrawLine(pen, t.X, y, t.Right, y); }
            using (var pen = new Pen(Color.White, 2f)) g.DrawLine(pen, startX, t.Y, startX, t.Bottom);   // 출발선
            for (int i = 0; i < 4; i++)
                Gfx.Text(g, (i + 1).ToString(CultureInfo.InvariantCulture), ValueFont, Color.FromArgb(150, 255, 255, 255), new RectangleF(t.X + 2, lanes[i].Y + 1, startX - t.X - 6, LaneH), StringAlignment.Center);
            const float c = 4f;   // 결승선(체크 무늬)
            for (int r = 0; r * c < t.Height; r++)
                for (int k = 0; k < 2; k++)
                    using (var br = new SolidBrush((r + k) % 2 == 0 ? Color.White : Gfx.Hex("#151515")))
                        g.FillRectangle(br, finishX + k * c, t.Y + r * c, c, Math.Min(c, t.Bottom - (t.Y + r * c)));
        }

        protected override void DrawRacer(Graphics g, RectangleF l, int i, float nose, float phase, bool moving)
        {
            double a = 2 * Math.PI * phase;
            var st = g.Save();
            g.TranslateTransform(nose, l.Bottom - 4);
            using (var sh = new SolidBrush(Color.FromArgb(70, 60, 10, 0))) g.FillEllipse(sh, -15, -1.5f, 17, 3f);
            if (moving) g.TranslateTransform(0, -1.3f * Math.Abs((float)Math.Cos(a)));
            var hip = new PointF(-8, -12.5f);
            var neck = moving ? new PointF(-4, -22.5f) : new PointF(-7, -23.5f);   // 달릴 땐 앞으로 기운다
            var shoulder = new PointF(neck.X - .8f, neck.Y + 1.5f);
            Color shirt = LaneColors[i];
            Limbs(g, hip, shoulder, a + Math.PI, moving, SkinFar, Gfx.Shade(shirt, .7f));   // 먼 쪽 팔다리
            using (var pen = RoundPen(shirt, 5.5f)) g.DrawLine(pen, hip, neck);   // 상체(셔츠)
            using (var br = new SolidBrush(Color.FromArgb(240, 255, 255, 255)))
                g.FillRectangle(br, (hip.X + neck.X) / 2 - 1.5f, (hip.Y + neck.Y) / 2 - 1.8f, 3.4f, 3.6f);   // 번호표
            using (var br = new SolidBrush(Shorts)) g.FillEllipse(br, hip.X - 3.2f, hip.Y - 2.5f, 6.4f, 6f);   // 반바지
            Limbs(g, hip, shoulder, a, moving, Skin, shirt);   // 가까운 쪽 팔다리
            var head = new RectangleF(neck.X - 2.2f, neck.Y - 8.2f, 7, 7);
            using (var br = new SolidBrush(Skin)) g.FillEllipse(br, head);
            using (var pen = new Pen(Hair, 2.2f)) g.DrawArc(pen, head.X + .6f, head.Y + .4f, head.Width - 1.2f, head.Height - 1.2f, 160, 150);
            g.Restore(st);
        }

        static void Limbs(Graphics g, PointF hip, PointF shoulder, double p, bool moving, Color skin, Color sleeve)
        {
            float thigh = moving ? 40 * (float)Math.Sin(p) : 3;
            float shin = moving ? thigh - (18 + 62 * Math.Max(0f, (float)Math.Cos(p))) : 3;   // 앞으로 차올릴 땐 무릎이 접힌다
            var knee = Limb(hip, 6.8f, thigh);
            var foot = Limb(knee, 6.8f, shin);
            using (var pen = RoundPen(skin, 2.8f)) g.DrawLines(pen, new[] { hip, knee, foot });
            using (var pen = RoundPen(Color.White, 2.4f)) g.DrawLine(pen, foot, new PointF(foot.X + 2.6f, foot.Y + .3f));   // 신발
            float up = moving ? -38 * (float)Math.Sin(p) : 8, fore = up + (moving ? 85 : 25);
            var elbow = Limb(shoulder, 5f, up);
            var hand = Limb(elbow, 4.6f, fore);
            using (var pen = RoundPen(skin, 2.3f)) g.DrawLines(pen, new[] { shoulder, elbow, hand });
            using (var pen = RoundPen(sleeve, 2.9f)) g.DrawLine(pen, shoulder, Limb(shoulder, 2.2f, up));   // 소매
        }
    }

    // ───────────────────────────── 국궁 ─────────────────────────────
    // 궁사는 왼쪽 사대에 서 있고 오른쪽 끝에 과녁. 쏜 화살이 그 % 거리의 잔디에 꽂힌다(100% = 과녁 홍심).
    // 값이 바뀌면 새로 쏘고, 평소에도 레인마다 14초쯤마다 같은 자리로 다시 쏜다(이전 화살은 새 화살이 닿을 때 사라짐).

    sealed class ArcheryLook : RaceLook
    {
        public override string Key { get { return "archery"; } }
        public override string Name { get { return "국궁"; } }
        protected override float StartInset { get { return 46; } }
        public override float StrideHz { get { return .55f; } }   // 숨쉬기 · 깃발
        public override bool ShotMode { get { return true; } }
        public override float ReshootSeconds { get { return 14f; } }

        const float Ground = 6f, ArcherX = 18f, ArrowLen = 22f;
        const float DrawEnd = .30f, Release = .38f, Land = .90f;   // 한 발: 당기기 → 만작 → 날아감 → 꽂힘
        static readonly Color Robe = Gfx.Hex("#f5f1e6"), RobeShade = Gfx.Hex("#d3ccba"), Pants = Gfx.Hex("#2e3b58"), Skin = Gfx.Hex("#e2ac85"),
            Hair = Gfx.Hex("#1c1613"), BowWood = Gfx.Hex("#7a4422"), Horn = Gfx.Hex("#24170f"), StringInk = Gfx.Hex("#f1ebdc"),
            Shaft = Gfx.Hex("#7a4f27"), HeadInk = Gfx.Hex("#3a3a3a");

        public ArcheryLook()
        {
            LabelInk = Gfx.Hex("#f6ecd8"); SubInk = Gfx.Hex("#cdb79a"); StatusInk = Gfx.Hex("#cdb79a"); StaleInk = Gfx.Hex("#ffb347"); AlarmInk = Gfx.Hex("#ff6b4a");
        }

        public override void DrawBody(Graphics g, RectangleF b)
        {   // 정자 기둥 같은 짙은 나무 판 + 밝은 나무 테
            Gfx.FillRound(g, b, Corner, 90, Gfx.Hex("#5a3b23"), Gfx.Hex("#45301c"), Gfx.Hex("#2e1f12"));
            Gfx.StrokeRound(g, RectangleF.Inflate(b, -1, -1), Corner - 1, Gfx.Hex("#b78a50"), 1.4f);
        }

        static float GroundY(RectangleF l) { return l.Bottom - Ground; }
        static float LandX(float startX, float finishX, float pos) { return startX + (finishX - 3 - startX) * pos; }

        protected override void DrawTrack(Graphics g, RectangleF t, RectangleF[] lanes, float startX, float finishX)
        {
            var rnd = new Random(5);
            foreach (var l in lanes)
            {
                float gy = GroundY(l);
                using (var br = Gfx.Grad(l, 90, Gfx.Hex("#93d46a"), Gfx.Hex("#72bb50"), Gfx.Hex("#55993c"))) g.FillRectangle(br, l);
                using (var dark = new Pen(Color.FromArgb(80, 38, 92, 28), 1f))
                using (var light = new Pen(Color.FromArgb(70, 226, 255, 196), 1f))
                    for (int k = 0; k < 90; k++)
                    {   // 풀잎
                        float x = l.X + (float)rnd.NextDouble() * l.Width, y = l.Y + 5 + (float)rnd.NextDouble() * (l.Height - 6);
                        g.DrawLine(k % 3 == 0 ? light : dark, x, y, x + .9f, y - 2.6f);
                    }
                var stand = new RectangleF(l.X, gy - 2f, startX - l.X - 10, Ground + 2f);   // 사대(궁사가 서는 흙바닥)
                using (var br = Gfx.Grad(stand, 90, Gfx.Hex("#dcc59b"), Gfx.Hex("#b99c6b"))) g.FillRectangle(br, stand);
                using (var pen = new Pen(Color.FromArgb(90, 90, 60, 30), 1f)) g.DrawLine(pen, stand.Right, stand.Y, stand.Right, stand.Bottom);
                using (var pen = new Pen(Color.FromArgb(190, 255, 255, 255), 1.3f))   // 거리 말뚝 25 · 50 · 75%
                    for (int q = 1; q <= 3; q++) { float x = LandX(startX, finishX, q / 4f); g.DrawLine(pen, x, gy + 1.5f, x, gy - 2.5f); }
                using (var pen = new Pen(Color.FromArgb(80, 20, 50, 15), 1f)) g.DrawLine(pen, l.X, l.Bottom - .5f, l.Right, l.Bottom - .5f);   // 레인 경계
                Target(g, l, finishX);
            }
        }

        // 과녁 — 뒤로 살짝 누운 판 · 검은 테 · 가운데 홍심 · 나무 다리
        static void Target(Graphics g, RectangleF l, float finishX)
        {
            float gy = GroundY(l), x0 = finishX, w = 12f, top = l.Y + 4f, bottom = gy - 2.5f, lean = 2f;
            using (var sh = new SolidBrush(Color.FromArgb(55, 0, 0, 0))) g.FillEllipse(sh, x0 - 1, gy - 1.6f, w + 6, 3.6f);
            using (var leg = new Pen(Gfx.Hex("#4b3322"), 1.6f))
            {
                g.DrawLine(leg, x0 + 2.5f, bottom - 1, x0 + 2f, gy + 1);
                g.DrawLine(leg, x0 + w - 2.5f, bottom - 1, x0 + w - 2f, gy + 1);
            }
            var face = new[] { new PointF(x0 + lean, top), new PointF(x0 + w + lean, top), new PointF(x0 + w, bottom), new PointF(x0, bottom) };
            using (var br = new SolidBrush(Gfx.Hex("#d6e4ec"))) g.FillPolygon(br, face);
            using (var pen = new Pen(Gfx.Hex("#1d2125"), 1.6f)) g.DrawPolygon(pen, face);
            var c = Bullseye(l, finishX);
            using (var br = new SolidBrush(Gfx.Hex("#d63a2a"))) g.FillRectangle(br, c.X - 3.6f, c.Y - 4.2f, 7.2f, 8.4f);
        }

        // 홍심 가운데(100% = 화살이 여기 꽂힌다)
        static PointF Bullseye(RectangleF l, float finishX)
        {
            float top = l.Y + 4f, bottom = GroundY(l) - 2.5f, h = bottom - top, y = top + h * .42f;
            return new PointF(finishX + 6f + 2f * (1 - (y - top) / h), y);
        }

        // 과녁 앞 깃발(레인 색) — 늘 펄럭인다
        static void Flag(Graphics g, RectangleF l, float finishX, Color c, float phase)
        {
            float gy = GroundY(l), px = finishX - 18f, top = l.Y + 3.5f;   // 홍심에 꽂힌 화살(100%)과 겹치지 않는 자리
            using (var pen = new Pen(Gfx.Hex("#efe4c8"), 1.1f)) g.DrawLine(pen, px, gy + .5f, px, top);
            double w = phase * Math.PI * 2 * 1.8;
            float a = (float)Math.Sin(w) * 1.3f, b = (float)Math.Sin(w + 1.4) * 1.6f;
            var pts = new[] { new PointF(px, top), new PointF(px - 4f, top + .9f + a), new PointF(px - 8f, top + 2.6f + b), new PointF(px - 4f, top + 4.4f + a), new PointF(px, top + 5.4f) };
            using (var br = new SolidBrush(c)) g.FillPolygon(br, pts);
        }

        // 궁사 기준점: 줌손(활 잡은 손) · 만작 때 깍지손(귀 뒤) · 시위 제자리
        static void Hands(float fx, float gy, float breath, out PointF grip, out PointF anchor, out PointF rest)
        {
            grip = new PointF(fx + 10.5f, gy - 21.4f + breath * .6f);
            anchor = new PointF(fx - 4.6f, gy - 20.4f + breath);
            rest = new PointF(grip.X - 4.6f, grip.Y);
        }

        protected override void DrawLane(Graphics g, RectangleF track, RectangleF l, int i, ClockState st, float startX, float finishX)
        {
            float gy = GroundY(l), fx = track.X + ArcherX, ph = st.LanePhase[i];
            bool active = st.LaneActive(i);
            float to = st.LaneTo(i), from = st.LaneFrom(i), u = st.LaneT(i);
            bool shooting = active && to > 0f && u < 1f;
            Color c = LaneColors[i];
            Flag(g, l, finishX, c, ph);
            if (active && !shooting && to > 0f) Stuck(g, l, startX, finishX, to, c);
            if (shooting && from > 0f && u < Land) Stuck(g, l, startX, finishX, from, c);   // 이전 화살 — 새 화살이 닿으면 사라짐

            float armDraw = .08f, bowDraw = .08f, follow = 0f;
            bool nocked = active;
            if (shooting && u >= 0f)
            {
                if (u < DrawEnd) armDraw = bowDraw = .08f + .92f * Gfx.Ease(u / DrawEnd);   // 당기기
                else if (u < Release) armDraw = bowDraw = 1f;                             // 만작
                else
                {   // 놓음: 시위는 바로 제자리, 깍지손은 뒤로 빠졌다가 천천히 돌아오고, 끝날 무렵 새 화살을 건다
                    float k = (u - Release) / (1f - Release);
                    bowDraw = k > .88f ? .08f * (k - .88f) / .12f : 0f;
                    follow = (float)Math.Sin(Math.Min(1f, k * 2.5f) * Math.PI / 2) * (1f - Math.Max(0f, (k - .55f) / .45f));
                    armDraw = k < .55f ? 1f : 1f - .92f * Gfx.Ease((k - .55f) / .45f);
                    nocked = k > .88f;
                }
            }
            Archer(g, fx, gy, c, armDraw, bowDraw, follow, nocked, (float)Math.Sin(ph * Math.PI * 2) * .35f);

            if (shooting && u >= Release)
            {   // 날아가는 화살: 활에서 떠나 포물선으로 날아가 꽂힌다
                PointF grip, anchor, rest;
                Hands(fx, gy, 0f, out grip, out anchor, out rest);
                float ax = grip.X - anchor.X, ay = grip.Y - anchor.Y, alen = (float)Math.Sqrt(ax * ax + ay * ay);
                var from0 = new PointF(anchor.X + ax / alen * ArrowLen, anchor.Y + ay / alen * ArrowLen);
                bool hit = to >= .999f;
                var bull = Bullseye(l, finishX);
                var dest = hit ? new PointF(bull.X + 1.5f, bull.Y) : new PointF(LandX(startX, finishX, to), gy + 2.4f);
                float f = Math.Min(1f, (u - Release) / (Land - Release)), arc = 4f + 10f * to;
                float dx = dest.X - from0.X, dyLine = dest.Y - from0.Y;
                float x = from0.X + dx * f, y = from0.Y + dyLine * f - arc * 4f * f * (1f - f);
                float deg = Deg(dx, dyLine - arc * 4f * (1f - 2f * f));
                float endDeg = Deg(dx, dyLine + arc * 4f);
                if (!hit) endDeg = Math.Max(endDeg, StuckDeg(to));
                if (f > .8f) deg += (endDeg - deg) * (f - .8f) / .2f;   // 마지막에 꽂히는 각도로
                if (f < 1f)
                {
                    var saved = g.Save();
                    GroundClip(g, l);
                    ArrowAt(g, new PointF(x, y), deg, c);
                    g.Restore(saved);
                }
                else Stuck(g, l, startX, finishX, to, c);
                if (u >= Land) Puff(g, dest, (u - Land) / (1f - Land), hit);
            }
        }

        static float Deg(float dx, float dy) { return (float)(Math.Atan2(dy, dx) * 180 / Math.PI); }
        static float StuckDeg(float pos) { return 26f + 16f * (1f - pos); }   // 가까이 떨어질수록 더 서서 꽂힌다

        static void GroundClip(Graphics g, RectangleF l)
        {   // 땅속에 들어간 촉은 안 보이게
            float gy = GroundY(l);
            g.SetClip(new RectangleF(l.X - 4, l.Y - 24, l.Width + 8, gy + .6f - (l.Y - 24)), CombineMode.Intersect);
        }

        // 꽂힌 화살: 잔디에 비스듬히 · 100% 면 과녁 홍심
        static void Stuck(Graphics g, RectangleF l, float startX, float finishX, float pos, Color fletch)
        {
            if (pos >= .999f)
            {
                var b = Bullseye(l, finishX);
                ArrowAt(g, new PointF(b.X + 1.5f, b.Y), 7f, fletch);
                return;
            }
            float gy = GroundY(l), x = LandX(startX, finishX, pos);
            var saved = g.Save();
            GroundClip(g, l);
            ArrowAt(g, new PointF(x, gy + 2.4f), StuckDeg(pos), fletch);
            g.Restore(saved);
            using (var pen = new Pen(Gfx.Hex("#3d8a2c"), 1f))
            {   // 꽂힌 자리 풀잎
                g.DrawLine(pen, x - 1.6f, gy + .8f, x - 2.4f, gy - 1.7f);
                g.DrawLine(pen, x + .7f, gy + .8f, x + 1.5f, gy - 1.5f);
            }
        }

        // 화살 — tip = 촉 끝, deg = 가리키는 방향(0 = 오른쪽, + = 아래)
        static void ArrowAt(Graphics g, PointF tip, float deg, Color fletch)
        {
            double a = deg * Math.PI / 180;
            float cx = (float)Math.Cos(a), cy = (float)Math.Sin(a), nx = -cy, ny = cx;
            var nock = new PointF(tip.X - cx * ArrowLen, tip.Y - cy * ArrowLen);
            using (var pen = RoundPen(Shaft, 1.5f)) g.DrawLine(pen, nock, new PointF(tip.X - cx * 1.8f, tip.Y - cy * 1.8f));
            using (var pen = RoundPen(HeadInk, 1.5f)) g.DrawLine(pen, new PointF(tip.X - cx * 2.2f, tip.Y - cy * 2.2f), tip);   // 촉
            var f0 = new PointF(nock.X + cx * 1f, nock.Y + cy * 1f);
            var f1 = new PointF(nock.X + cx * 6.5f, nock.Y + cy * 6.5f);
            using (var br = new SolidBrush(fletch))
            {   // 깃(레인 색)
                g.FillPolygon(br, new[] { f0, new PointF(f0.X + nx * 2.3f, f0.Y + ny * 2.3f), new PointF(f0.X + cx * 2.4f + nx * 2.3f, f0.Y + cy * 2.4f + ny * 2.3f), f1 });
                g.FillPolygon(br, new[] { f0, new PointF(f0.X - nx * 2.3f, f0.Y - ny * 2.3f), new PointF(f0.X + cx * 2.4f - nx * 2.3f, f0.Y + cy * 2.4f - ny * 2.3f), f1 });
            }
        }

        // 꽂힐 때 튀는 흙(과녁이면 나무 부스러기)
        static void Puff(Graphics g, PointF p, float k, bool hit)
        {
            int alpha = (int)(210 * (1f - k));
            if (alpha <= 0) return;
            using (var br = new SolidBrush(hit ? Color.FromArgb(alpha, 255, 236, 200) : Color.FromArgb(alpha, 116, 92, 56)))
                for (int j = 0; j < 5; j++)
                {
                    double ang = Math.PI * (1.12 + j * .19);
                    float r = 2f + 5.5f * k;
                    g.FillEllipse(br, p.X - 1.5f + (float)Math.Cos(ang) * r - .9f, p.Y - 2f + (float)Math.Sin(ang) * r - .9f, 1.8f, 1.8f);
                }
        }

        // 궁사(오른쪽을 보고 섬, 흰 도포 · 레인 색 띠 · 상투). armDraw 0 = 시위에 손만 · 1 = 만작(손이 귀 뒤).
        // bowDraw = 활이 휜 정도(놓으면 0), follow = 놓은 뒤 깍지손이 뒤로 빠진 정도
        void Archer(Graphics g, float fx, float gy, Color sash, float armDraw, float bowDraw, float follow, bool nocked, float breath)
        {
            PointF grip, anchor, rest;
            Hands(fx, gy, breath, out grip, out anchor, out rest);
            var hip = new PointF(fx, gy - 12f);
            var sh = new PointF(fx + .4f, gy - 20.8f + breath);
            // 다리 · 신
            using (var pen = RoundPen(Pants, 3.3f)) { g.DrawLine(pen, hip, new PointF(fx - 3.6f, gy - .9f)); g.DrawLine(pen, hip, new PointF(fx + 3.9f, gy - .9f)); }
            using (var shoe = new SolidBrush(Gfx.Hex("#191919")))
            {
                g.FillEllipse(shoe, fx - 6f, gy - 1.8f, 4.4f, 2.3f);
                g.FillEllipse(shoe, fx + 2.3f, gy - 1.8f, 4.4f, 2.3f);
            }
            // 깍지손 팔(몸 뒤쪽): 팔꿈치가 높이 뒤로 빠지며 손이 귀 뒤까지
            var hand = new PointF(rest.X + (anchor.X - rest.X) * armDraw - 3.2f * follow, rest.Y + (anchor.Y - rest.Y) * armDraw + 1.4f * follow);
            var elbow = new PointF(sh.X + 3.5f + (-11f) * armDraw - 1.5f * follow, sh.Y + 3.8f - 5.6f * armDraw);
            using (var pen = RoundPen(RobeShade, 2.6f)) g.DrawLine(pen, sh, elbow);
            using (var pen = RoundPen(RobeShade, 1.9f)) g.DrawLine(pen, elbow, hand);
            using (var br = new SolidBrush(Skin)) g.FillEllipse(br, hand.X - 1.2f, hand.Y - 1.2f, 2.4f, 2.4f);
            // 도포 + 띠
            var robe = new[] { new PointF(sh.X - 2.8f, sh.Y - .3f), new PointF(sh.X + 3f, sh.Y - .3f), new PointF(hip.X + 4.4f, hip.Y + 4f), new PointF(hip.X - 4.8f, hip.Y + 4f) };
            using (var br = Gfx.Grad(new RectangleF(hip.X - 5, sh.Y - 1, 10, hip.Y + 5 - sh.Y), 0, Robe, RobeShade)) g.FillPolygon(br, robe);
            using (var pen = new Pen(sash, 1.9f)) g.DrawLine(pen, hip.X - 3.9f, hip.Y - 1.4f, hip.X + 3.7f, hip.Y - 1.4f);
            // 머리 · 상투
            var head = new RectangleF(sh.X - 2.4f, sh.Y - 7.8f, 6.2f, 6.2f);
            using (var br = new SolidBrush(Skin)) g.FillEllipse(br, head);
            using (var br = new SolidBrush(Hair))
            {
                g.FillPie(br, head.X - .3f, head.Y - .3f, head.Width + .6f, head.Height + .6f, 160, 220);
                g.FillEllipse(br, head.X + 1.4f, head.Y - 2.3f, 2.8f, 2.8f);
            }
            // 활(각궁): 손잡이에서 위 · 아래 끝까지 휘고 끝(고자)은 앞으로 젖혀진다. 당길수록 끝이 뒤로 온다.
            var tipTop = new PointF(grip.X - 2.2f - 3.2f * bowDraw, grip.Y - 8.4f + .6f * bowDraw);   // 레인 위로 넘치지 않는 길이
            var tipBot = new PointF(grip.X - 2.2f - 3.2f * bowDraw, grip.Y + 8.4f - .6f * bowDraw);
            var nock = new PointF(rest.X + (anchor.X - rest.X) * bowDraw, rest.Y + (anchor.Y - rest.Y) * bowDraw);
            using (var pen = new Pen(StringInk, .8f)) g.DrawLines(pen, new[] { tipTop, nock, tipBot });
            using (var pen = RoundPen(BowWood, 1.8f))
            {
                g.DrawBezier(pen, grip, new PointF(grip.X + 1.8f - .8f * bowDraw, grip.Y - 3.3f), new PointF(tipTop.X + 2.5f - .8f * bowDraw, tipTop.Y + 2.8f), tipTop);
                g.DrawBezier(pen, grip, new PointF(grip.X + 1.8f - .8f * bowDraw, grip.Y + 3.3f), new PointF(tipBot.X + 2.5f - .8f * bowDraw, tipBot.Y - 2.8f), tipBot);
            }
            using (var pen = RoundPen(Horn, 1.4f))
            {
                g.DrawLine(pen, tipTop, new PointF(tipTop.X + 1.6f * (1 - bowDraw * .6f), tipTop.Y - 1.2f));
                g.DrawLine(pen, tipBot, new PointF(tipBot.X + 1.6f * (1 - bowDraw * .6f), tipBot.Y + 1.2f));
            }
            if (nocked)
            {   // 시위에 건 화살
                float dx = grip.X - nock.X, dy = grip.Y - nock.Y, len = (float)Math.Sqrt(dx * dx + dy * dy);
                if (len < .1f) { dx = 1f; dy = 0f; len = 1f; }
                ArrowAt(g, new PointF(nock.X + dx / len * ArrowLen, nock.Y + dy / len * ArrowLen), Deg(dx, dy), sash);
            }
            // 줌손 팔(앞쪽): 어깨에서 손잡이까지 쭉 뻗음
            var mid = new PointF(sh.X + (grip.X - sh.X) * .52f, sh.Y + (grip.Y - sh.Y) * .52f);
            using (var pen = RoundPen(Robe, 2.7f)) g.DrawLine(pen, sh, mid);
            using (var pen = RoundPen(Robe, 2f)) g.DrawLine(pen, mid, grip);
            using (var br = new SolidBrush(Skin)) g.FillEllipse(br, grip.X - 1.3f, grip.Y - 1.3f, 2.6f, 2.6f);
        }
    }

    // ───────────────────────────── 배치 ─────────────────────────────

    static class Painter
    {
        public const float M = 14f;   // 그림자 여백
        public const int CautionPct = 85, AlarmPct = 90;   // 85% 이상 막대 붉게 · 90% 이상 숫자 깜빡임
        const float PadX = 30f, LabelTop = 12f, DigitTop = 40f, GroupGap = 40f;

        static float PctW(Look k) { return k.CellW * 3 + k.Gap * 3 + k.PctW; }
        static float CdW(Look k) { return k.CellW * 3 + k.ColonW + k.Gap * 3; }
        public static SizeF Body(Look k) { if (k.IsRace) return RaceLook.BodySize; return new SizeF(PadX * 2 + PctW(k) * 2 + CdW(k) + GroupGap * 2, DigitTop + k.CellH + 36f); }
        public static Size Canvas(Look k, float s)
        {
            var b = Body(k);
            return new Size((int)Math.Ceiling((b.Width + M * 2) * s), (int)Math.Ceiling((b.Height + M * 2) * s));
        }
        public static RectangleF BodyRect(Look k) { var b = Body(k); return new RectangleF(M, M, b.Width, b.Height); }
        public static RectangleF CloseRect(Look k)
        {
            var b = BodyRect(k);
            return k.IsRace ? new RectangleF(b.Right - 15, b.Y - 8, 21, 21) : new RectangleF(b.Right - 27, b.Y + 6, 21, 21);
        }
        public static RectangleF GripRect(Look k) { var b = BodyRect(k); return new RectangleF(b.Right - 24, b.Bottom - 24, 22, 22); }

        public static void Paint(Graphics g, Look k, ClockState st, float s, bool hover, string overlay)
        {
            Quality(g);
            var body = BodyRect(k);
            var race = k as RaceLook;
            if (race != null)
            {   // 레이스: 움직이지 않는 부분은 구워 둔 한 장을 깔고 캐릭터만 새로 그린다(계속 움직여도 가볍게)
                CopyBase(g, RaceBase(race, st, s));
                g.ScaleTransform(s, s);
                race.PaintRacers(g, body, st);
            }
            else
            {
                g.ScaleTransform(s, s);
                Shadow(g, body, k.Corner);
                k.DrawBody(g, body);
                float x = body.X + PadX, top = body.Y;
                PctGroup(g, k, st.Session, x, top, "세션", st.SessionSub, st.SessionPct, AlarmLevel(st, st.SessionPct));
                x += PctW(k) + GroupGap;
                CdGroup(g, k, st, x, top);
                x += CdW(k) + GroupGap;
                PctGroup(g, k, st.Weekly, x, top, "주간", st.WeeklySub, st.WeeklyPct, AlarmLevel(st, st.WeeklyPct));
            }
            if (hover) Chrome(g, k);
            if (overlay != null) Pill(g, body, overlay);
        }

        static void Quality(Graphics g)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.CompositingQuality = CompositingQuality.HighQuality;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.TextRenderingHint = TextRenderingHint.AntiAlias;
        }

        // 레이스 바탕 캐시 — 숫자 · 깜빡임 박자 · 크기가 바뀔 때만 다시 굽는다. 깜빡임 두 박자를 같이 두려고 2장까지.
        static readonly Dictionary<string, Bitmap> raceBases = new Dictionary<string, Bitmap>();

        static Bitmap RaceBase(RaceLook k, ClockState st, float s)
        {
            string key = k.Key + "|" + s.ToString("R", CultureInfo.InvariantCulture) + "|" + k.StaticKey(st);
            Bitmap b;
            if (raceBases.TryGetValue(key, out b)) return b;
            if (raceBases.Count >= 2) { foreach (var old in raceBases.Values) old.Dispose(); raceBases.Clear(); }
            var size = Canvas(k, s);
            b = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(b))
            {
                Quality(g);
                g.Clear(Color.Transparent);
                g.ScaleTransform(s, s);
                var body = BodyRect(k);
                Shadow(g, body, k.Corner);
                k.PaintStatic(g, body, st);
            }
            raceBases[key] = b;
            return b;
        }

        static void CopyBase(Graphics g, Bitmap b)
        {   // 1:1 그대로 복사(보간 없이)
            var saved = g.Save();
            g.ResetTransform();
            g.CompositingMode = CompositingMode.SourceCopy;
            g.InterpolationMode = InterpolationMode.NearestNeighbor;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            g.DrawImage(b, new Rectangle(0, 0, b.Width, b.Height), 0, 0, b.Width, b.Height, GraphicsUnit.Pixel);
            g.Restore(saved);
        }

        static RectangleF Cell(Look k, float x, float top, int i)
        {
            return new RectangleF(x + i * (k.CellW + k.Gap), top + DigitTop, k.CellW, k.CellH);
        }

        static int AlarmLevel(ClockState st, int pct) { return st.AlarmEnabled && pct >= AlarmPct ? (st.Blink ? 2 : 1) : 0; }

        static void PctGroup(Graphics g, Look k, Slot[] slots, float x, float top, string label, string sub, int pct, int alarm)
        {
            float w = PctW(k);
            k.DrawText(g, label, Gfx.Label, k.LabelInk, new RectangleF(x, top + LabelTop, w, 22), StringAlignment.Near);
            k.DrawText(g, sub, Gfx.Small, k.SubInk, new RectangleF(x, top + LabelTop + 1, w, 22), StringAlignment.Far);
            var pctCell = new RectangleF(x + 3 * (k.CellW + k.Gap), top + DigitTop, k.PctW, k.CellH);
            var win = RectangleF.Union(Cell(k, x, top, 0), Cell(k, x, top, 2));
            if (k.PercentInWindow) win = RectangleF.Union(win, pctCell);
            k.DrawWindow(g, win);
            k.Alarm = alarm;
            for (int i = 0; i < 3; i++) k.DrawDigit(g, Cell(k, x, top, i), slots[i]);
            k.Alarm = 0;
            if (k.PercentInWindow) k.DrawPercent(g, pctCell);
            k.DrawWindowFront(g, win);
            if (!k.PercentInWindow) k.DrawPercent(g, pctCell);
            k.DrawBar(g, new RectangleF(x, top + DigitTop + k.CellH + 13, w, 6), pct < 0 ? -1f : pct / 100f);
        }

        static void CdGroup(Graphics g, Look k, ClockState st, float x, float top)
        {
            float w = CdW(k);
            k.DrawText(g, "세션 리셋까지", Gfx.Label, k.LabelInk, new RectangleF(x, top + LabelTop, w, 22), StringAlignment.Center);
            var h = new RectangleF(x, top + DigitTop, k.CellW, k.CellH);
            var colon = new RectangleF(h.Right + k.Gap, h.Y, k.ColonW, k.CellH);
            var m1 = new RectangleF(colon.Right + k.Gap, h.Y, k.CellW, k.CellH);
            var m2 = new RectangleF(m1.Right + k.Gap, h.Y, k.CellW, k.CellH);
            k.DrawWindow(g, h);
            k.DrawDigit(g, h, st.Countdown[0]);
            k.DrawWindowFront(g, h);
            k.DrawColon(g, colon, st.ColonOn);
            var mw = RectangleF.Union(m1, m2);
            k.DrawWindow(g, mw);
            k.DrawDigit(g, m1, st.Countdown[2]);
            k.DrawDigit(g, m2, st.Countdown[3]);
            k.DrawWindowFront(g, mw);
            k.DrawText(g, st.Status, Gfx.Small, st.Stale ? k.StaleInk : k.StatusInk, new RectangleF(x - 14, top + DigitTop + k.CellH + 6, w + 28, 20), StringAlignment.Center);
        }

        static void Shadow(Graphics g, RectangleF body, float corner)
        {
            for (int i = 10; i >= 1; i--)
            {
                var r = RectangleF.Inflate(body, i * .9f, i * .9f);
                r.Offset(0, 3f);
                using (var p = Gfx.Round(r, corner + i))
                using (var b = new SolidBrush(Color.FromArgb(9, 0, 0, 0))) g.FillPath(b, p);
            }
        }

        static void Chrome(Graphics g, Look k)
        {
            var c = CloseRect(k);
            using (var b = new SolidBrush(Color.FromArgb(160, 0, 0, 0))) g.FillEllipse(b, c);
            using (var pen = Gfx.Wire(Color.FromArgb(235, 255, 255, 255), 1.8f))
            {
                float d = 5f, mx = c.X + c.Width / 2, my = c.Y + c.Height / 2;
                g.DrawLine(pen, mx - d, my - d, mx + d, my + d);
                g.DrawLine(pen, mx + d, my - d, mx - d, my + d);
            }
            var gr = GripRect(k);
            using (var pen = Gfx.Wire(Color.FromArgb(170, 128, 128, 128), 1.4f))
                for (int i = 0; i < 3; i++)
                {
                    float o = 5 + i * 4.5f;
                    g.DrawLine(pen, gr.Right - o, gr.Bottom - 3, gr.Right - 3, gr.Bottom - o);
                }
        }

        static void Pill(Graphics g, RectangleF body, string text)
        {
            var size = g.MeasureString(text, Gfx.SmallBold);
            var r = new RectangleF(body.X + (body.Width - size.Width - 22) / 2, body.Y + 6, size.Width + 22, 22);
            Gfx.FillRound(g, r, 11, 90, Color.FromArgb(225, 20, 22, 26), Color.FromArgb(225, 10, 11, 13));
            Gfx.Text(g, text, Gfx.SmallBold, Color.White, r, StringAlignment.Center);
        }
    }

    // ───────────────────────────── 창 ─────────────────────────────

    static class Native
    {
        public const int GWL_EXSTYLE = -20, WS_EX_TRANSPARENT = 0x20, WS_EX_TOOLWINDOW = 0x80, WS_EX_LAYERED = 0x80000, WS_EX_NOACTIVATE = 0x08000000;
        public const int SW_HIDE = 0, SW_SHOWNOACTIVATE = 4;
        public const uint SWP_KEEP = 0x0001 | 0x0002 | 0x0010;   // NOSIZE | NOMOVE | NOACTIVATE
        public static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);

        [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; public POINT(int x, int y) { X = x; Y = y; } }
        [StructLayout(LayoutKind.Sequential)] struct SIZE { public int W, H; public SIZE(int w, int h) { W = w; H = h; } }
        [StructLayout(LayoutKind.Sequential, Pack = 1)] struct BLEND { public byte Op, Flags, Alpha, Format; }

        [DllImport("user32.dll", SetLastError = true)]
        static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref POINT pptDst, ref SIZE psize, IntPtr hdcSrc, ref POINT pprSrc, int crKey, ref BLEND pblend, int dwFlags);
        [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr h);
        [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr h, IntPtr dc);
        [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
        [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
        [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);
        [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
        [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
        [DllImport("user32.dll")] public static extern int GetWindowLong(IntPtr h, int index);
        [DllImport("user32.dll")] public static extern int SetWindowLong(IntPtr h, int index, int value);
        [DllImport("user32.dll")] public static extern bool DestroyIcon(IntPtr h);

        // memDc = LayerSurface 의 DC(미리 곱한 알파 32비트 DIB 가 골라져 있음)
        public static void Push(IntPtr hwnd, IntPtr memDc, Size sz, int x, int y, byte alpha)
        {
            var size = new SIZE(sz.Width, sz.Height);
            var src = new POINT(0, 0);
            var dst = new POINT(x, y);
            var blend = new BLEND { Op = 0, Flags = 0, Alpha = alpha, Format = 1 };
            UpdateLayeredWindow(hwnd, IntPtr.Zero, ref dst, ref size, memDc, ref src, 0, ref blend, 2);
        }
    }

    // 위젯 그림판: 32비트 DIB 섹션을 GDI+ 비트맵으로 감싸 두고 그대로 UpdateLayeredWindow 에 넘긴다.
    // 프레임마다 비트맵 할당 · HBITMAP 변환이 없어서 레이스 캐릭터가 계속 움직여도 가볍다. 크기가 바뀔 때만 다시 만든다.
    sealed class LayerSurface : IDisposable
    {
        [StructLayout(LayoutKind.Sequential)]
        struct BITMAPINFOHEADER { public int Size, Width, Height; public short Planes, BitCount; public int Compression, SizeImage, XPels, YPels, ClrUsed, ClrImportant; }
        [DllImport("gdi32.dll")] static extern IntPtr CreateDIBSection(IntPtr dc, ref BITMAPINFOHEADER bmi, uint usage, out IntPtr bits, IntPtr section, uint offset);
        [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
        [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);
        [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);

        IntPtr dc, dib, old;
        public Bitmap Image { get; private set; }
        public IntPtr Dc { get { return dc; } }

        public void Ensure(Size size)
        {
            if (Image != null && Image.Width == size.Width && Image.Height == size.Height) return;
            Free();
            var bmi = new BITMAPINFOHEADER { Size = 40, Width = size.Width, Height = -size.Height, Planes = 1, BitCount = 32 };   // 위 → 아래 순서
            IntPtr bits;
            dib = CreateDIBSection(IntPtr.Zero, ref bmi, 0, out bits, IntPtr.Zero, 0);
            if (dib == IntPtr.Zero || bits == IntPtr.Zero) throw new OutOfMemoryException("CreateDIBSection");
            dc = CreateCompatibleDC(IntPtr.Zero);
            old = SelectObject(dc, dib);
            Image = new Bitmap(size.Width, size.Height, size.Width * 4, PixelFormat.Format32bppPArgb, bits);
        }

        void Free()
        {
            if (Image != null) { Image.Dispose(); Image = null; }
            if (dc != IntPtr.Zero) { SelectObject(dc, old); DeleteDC(dc); dc = IntPtr.Zero; }
            if (dib != IntPtr.Zero) { DeleteObject(dib); dib = IntPtr.Zero; }
        }

        public void Dispose() { Free(); }
    }

    // 앞에 있는 창이 위젯이 있는 모니터를 통째로 덮으면(발표 · 영상 · 게임 · 브라우저 F11 · 터미널 전체 화면) 전체 화면으로 본다.
    // 제목 표시줄이 있는 보통 최대화 창 · 바탕 화면 · 작업 표시줄 · 이 프로그램 자신은 제외.
    // 최대화해 둔 크롬 · 터미널을 전체 화면으로 바꾸면 '최대화' 표시는 남고 제목 표시줄만 빠지므로, 최대화 여부만으로 빼면 안 된다.
    static class Fullscreen
    {
        static readonly uint Self = (uint)Process.GetCurrentProcess().Id;
        [StructLayout(LayoutKind.Sequential)] struct RECT { public int L, T, R, B; }
        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] static extern bool IsZoomed(IntPtr h);
        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder s, int n);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);

        public static bool Covers(Rectangle monitor)
        {
            const int WS_CAPTION = 0x00C00000;
            var h = GetForegroundWindow();
            if (h == IntPtr.Zero) return false;
            if (IsZoomed(h) && (Native.GetWindowLong(h, -16) & WS_CAPTION) == WS_CAPTION) return false;   // 보통 최대화 창
            uint pid;
            GetWindowThreadProcessId(h, out pid);
            if (pid == Self) return false;
            var cls = new StringBuilder(64);
            GetClassName(h, cls, cls.Capacity);
            switch (cls.ToString())
            {
                case "Progman": case "WorkerW": case "Shell_TrayWnd": case "Shell_SecondaryTrayWnd": return false;
            }
            RECT r;
            if (!GetWindowRect(h, out r)) return false;
            return r.L <= monitor.Left && r.T <= monitor.Top && r.R >= monitor.Right && r.B >= monitor.Bottom;
        }
    }

    // 윈도우 시작 시 실행 — HKCU Run 값 하나(메뉴에서 켤 때만 쓴다)
    static class AutoStart
    {
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run", Name = "ClaudeUsageClock";

        public static bool Enabled
        {
            get
            {
                try
                {
                    using (var k = Registry.CurrentUser.OpenSubKey(RunKey))
                    {
                        var v = k == null ? null : k.GetValue(Name) as string;
                        return v != null && string.Equals(v.Trim().Trim('"'), Application.ExecutablePath, StringComparison.OrdinalIgnoreCase);
                    }
                }
                catch { return false; }
            }
        }

        public static bool Set(bool on)
        {
            try
            {
                using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
                {
                    if (on) k.SetValue(Name, "\"" + Application.ExecutablePath + "\"");
                    else k.DeleteValue(Name, false);
                }
                return true;
            }
            catch { return false; }
        }
    }

    // 작업 표시줄 아이콘 — 넘김 카드 두 장과 가운데 주황 콜론(플립 시계)
    static class TrayArt
    {
        public static Icon Make(int size, out IntPtr handle)
        {
            using (var bmp = Draw(size))
            {
                handle = bmp.GetHicon();
                return Icon.FromHandle(handle);
            }
        }

        public static Bitmap Draw(int s)
        {
            var bmp = new Bitmap(s, s, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.Transparent);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                float k = s / 16f, cw = 6.4f * k, ch = 13f * k, y = (s - ch) / 2f;
                var cards = new[] { new RectangleF(.4f * k, y, cw, ch), new RectangleF(s - .4f * k - cw, y, cw, ch) };
                char[] digits = { '1', '2' };
                for (int i = 0; i < 2; i++)
                {
                    var r = cards[i];
                    Gfx.FillRound(g, r, 1.5f * k, 90, Gfx.Hex("#55585e"), Gfx.Hex("#2c2e32"), Gfx.Hex("#18191b"));
                    using (var glyph = Gfx.Glyph(digits[i], r, ch * 1.02f))
                    using (var ink = new SolidBrush(Color.FromArgb(250, 248, 240))) g.FillPath(ink, glyph);
                    using (var seam = new Pen(Color.FromArgb(230, 0, 0, 0), Math.Max(1f, .9f * k))) g.DrawLine(seam, r.X, r.Y + r.Height / 2, r.Right, r.Y + r.Height / 2);
                    Gfx.StrokeRound(g, r, 1.5f * k, Color.FromArgb(150, 150, 156, 164), Math.Max(.8f, .6f * k));
                }
                float d = 1.9f * k, cx = s / 2f - d / 2;
                using (var amber = new SolidBrush(Gfx.Hex("#ffb52e")))
                {
                    g.FillEllipse(amber, cx, s * .34f - d / 2, d, d);
                    g.FillEllipse(amber, cx, s * .66f - d / 2, d, d);
                }
            }
            return bmp;
        }
    }

    sealed class ClockForm : Form
    {
        readonly bool firstRun = !Settings.Exists;
        readonly Settings cfg = Settings.Load();
        readonly ClockState state = new ClockState();
        readonly System.Windows.Forms.Timer anim = new System.Windows.Forms.Timer(), tick = new System.Windows.Forms.Timer(),
            poll = new System.Windows.Forms.Timer(), debounce = new System.Windows.Forms.Timer(), saver = new System.Windows.Forms.Timer(),
            fullCheck = new System.Windows.Forms.Timer();
        readonly float dpi;
        readonly NotifyIcon tray;
        readonly IntPtr trayIconHandle;
        Look look;
        UsageSnapshot snap = new UsageSnapshot();
        FileSystemWatcher watcher, homeWatcher;
        System.Threading.Timer deskTimer;
        int deskBusy;
        DateTime trayCheckAt, deskNextAt;
        bool trayRunning;
        DateTime lastFrame = DateTime.UtcNow, hintUntil = DateTime.MinValue;
        string hint;
        bool hover, dragging, resizing, snapped, userHidden, fullHidden, shown = true;
        int px, py, topTick;
        Point grab, resizeMouse;
        double resizeScale;
        ContextMenuStrip menu;
        readonly LayerSurface surface = new LayerSurface();
        const int IdleFrameMs = 40;   // 레이스 캐릭터 평소 움직임 ≈ 20프레임(달려갈 때는 15ms)

        public ClockForm()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            Text = "Claude 사용량 시계";
            using (var g = Graphics.FromHwnd(IntPtr.Zero)) dpi = g.DpiX / 96f;
            look = Looks.Find(cfg.Theme) ?? Looks.All[1];
            var dots = Looks.Find("flipdot") as FlipDotLook;
            if (dots != null) dots.ColorKey = cfg.FlipDotColor;
            var size = Painter.Canvas(look, Zoom);
            var p = InitialLocation(size);
            px = p.X; py = p.Y;
            Bounds = new Rectangle(p, size);
            TopMost = cfg.TopMost;
            state.AlarmEnabled = cfg.Alarm;
            state.UseLook(look);
            BuildMenu();
            // 작업 표시줄 아이콘: 왼쪽 클릭 = 보이기/숨기기, 오른쪽 클릭 = 위젯과 같은 메뉴(클릭 통과 중에도 여기서 끈다)
            tray = new NotifyIcon();
            tray.Icon = TrayArt.Make(SystemInformation.SmallIconSize.Width, out trayIconHandle);
            tray.Text = "Claude 사용량 시계";
            tray.ContextMenuStrip = menu;
            tray.MouseClick += delegate(object s, MouseEventArgs e) { if (e.Button == MouseButtons.Left) SetHidden(!userHidden); };
            anim.Interval = 15; anim.Tick += delegate { Animate(); };
            tick.Interval = 1000; tick.Tick += delegate { OnSecond(); };
            poll.Interval = 15000; poll.Tick += delegate { Reload(true); };
            debounce.Interval = 600; debounce.Tick += delegate { debounce.Stop(); Reload(true); };
            saver.Interval = 800; saver.Tick += delegate { saver.Stop(); cfg.X = px; cfg.Y = py; cfg.Save(); };
            fullCheck.Interval = 500; fullCheck.Tick += delegate { CheckFullscreen(); };
            snap = UsageSource.Read() ?? new UsageSnapshot();
            state.Apply(snap, DateTime.UtcNow, false, look.Stagger);
        }

        float Zoom { get { return (float)cfg.Scale * dpi; } }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= Native.WS_EX_LAYERED | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE;
                if (cfg != null && cfg.ClickThrough) cp.ExStyle |= Native.WS_EX_TRANSPARENT;
                return cp;
            }
        }
        protected override bool ShowWithoutActivation { get { return true; } }
        protected override void OnPaint(PaintEventArgs e) { }
        protected override void OnPaintBackground(PaintEventArgs e) { }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            StartWatcher();
            StartDesktopReader();
            tick.Start();
            poll.Start();
            fullCheck.Start();
            tray.Visible = true;
            UpdateTray();
            if (firstRun) ShowHint("끌어서 이동 · 오른쪽 클릭 = 메뉴", 6);
            else if (cfg.ClickThrough) ShowHint("클릭 통과 중 · 끄기 = 작업 표시줄 아이콘 오른쪽 클릭", 4);
            CheckFullscreen();
            if (look.IsRace) { state.RaceFromStart(); StartAnim(); }   // 켤 때 출발선에서 한 번 달려 나간다
            Present();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            cfg.X = px; cfg.Y = py;
            cfg.Save();
            if (watcher != null) watcher.Dispose();
            if (homeWatcher != null) homeWatcher.Dispose();
            if (deskTimer != null) deskTimer.Dispose();
            tray.Visible = false;
            tray.Dispose();
            Native.DestroyIcon(trayIconHandle);
            anim.Stop(); tick.Stop(); poll.Stop(); fullCheck.Stop();
            surface.Dispose();
            base.OnFormClosing(e);
        }

        Point InitialLocation(Size size)
        {
            if (cfg.X != int.MinValue && cfg.Y != int.MinValue)
            {
                var r = Rectangle.Inflate(new Rectangle(cfg.X, cfg.Y, size.Width, size.Height), -40, -20);
                foreach (var s in Screen.AllScreens) if (s.WorkingArea.IntersectsWith(r)) return new Point(cfg.X, cfg.Y);
            }
            return DefaultLocation(size);
        }

        static Point DefaultLocation(Size size)
        {
            var wa = Screen.PrimaryScreen.WorkingArea;
            return new Point(wa.Right - size.Width - 10, wa.Bottom - size.Height - 10);
        }

        void Present()
        {
            if (!IsHandleCreated || !shown) return;
            float z = Zoom;
            var size = Painter.Canvas(look, z);
            string overlay = null;
            if (dragging)
            {
                var b = BodyOnScreen(px, py);
                overlay = "X " + b.X + " · Y " + b.Y + (snapped ? " · 가장자리" : "");
            }
            else if (resizing) overlay = "크기 " + (int)Math.Round(cfg.Scale * 100) + "%";
            else if (hint != null && DateTime.UtcNow < hintUntil) overlay = hint;
            surface.Ensure(size);
            using (var g = Graphics.FromImage(surface.Image))
            {
                g.Clear(Color.Transparent);
                Painter.Paint(g, look, state, z, hover && !dragging && !resizing, overlay);
            }
            Native.Push(Handle, surface.Dc, size, px, py, (byte)Math.Round(cfg.Opacity * 2.55));
        }

        Rectangle BodyOnScreen(int x, int y)
        {
            float z = Zoom;
            var b = Painter.BodyRect(look);
            return new Rectangle(x + (int)Math.Round(b.X * z), y + (int)Math.Round(b.Y * z), (int)Math.Round(b.Width * z), (int)Math.Round(b.Height * z));
        }

        void ShowHint(string text) { ShowHint(text, 1.3); }
        void ShowHint(string text, double seconds) { hint = text; hintUntil = DateTime.UtcNow.AddSeconds(seconds); }

        void Reload(bool animate)
        {
            var u = UsageSource.Read();
            if (u == null) { debounce.Stop(); debounce.Start(); return; }   // 쓰는 중 — 잠시 뒤 다시
            snap = u;
            state.Apply(snap, DateTime.UtcNow, animate, look.Stagger);
            UpdateTray();
            if (state.Animating) StartAnim();
            Present();
        }

        void UpdateTray()
        {
            string t = "Claude 사용량 시계";
            if (state.SessionPct >= 0)
                t += "\n세션 " + state.SessionPct + "% · 주간 " + (state.WeeklyPct < 0 ? "-" : state.WeeklyPct.ToString(CultureInfo.InvariantCulture)) + "%"
                    + (state.FablePct >= 0 ? " · 페이블 " + state.FablePct + "%" : "");
            if (cfg.ClickThrough) t += "\n클릭 통과 중";
            if (t.Length > 63) t = t.Substring(0, 63);
            try { tray.Text = t; } catch { }
        }

        void OnSecond()
        {
            state.Blink = !state.Blink;
            state.ColonOn = look.BlinkColon ? state.Blink : true;
            state.Apply(snap, DateTime.UtcNow, true, look.Stagger);
            if (state.Animating || LiveMotion) StartAnim();
            if (shown && cfg.TopMost && ++topTick % 5 == 0 && !dragging && !menu.Visible)
                Native.SetWindowPos(Handle, Native.HWND_TOPMOST, 0, 0, 0, 0, Native.SWP_KEEP);   // 다른 최상단 창에 가려지지 않게
            if (!anim.Enabled) Present();
        }

        // 레이스 캐릭터는 위젯이 보이는 동안 계속 헤엄치고 달린다(숨기면 멈춤)
        bool LiveMotion { get { return look.IsRace && shown && IsHandleCreated; } }

        void StartAnim()
        {
            int want = state.Animating ? 15 : IdleFrameMs;
            if (anim.Interval != want) anim.Interval = want;
            if (anim.Enabled) return;
            lastFrame = DateTime.UtcNow;
            anim.Start();
        }

        void Animate()
        {
            var now = DateTime.UtcNow;
            float dt = Math.Min(.1f, (float)(now - lastFrame).TotalSeconds);
            lastFrame = now;
            state.Step(Math.Min(.05f, dt) / look.Duration);
            var race = look as RaceLook;
            state.StepRace(dt, race != null ? race.StrideHz : 2f);
            Present();
            if (state.Animating) { if (anim.Interval != 15) anim.Interval = 15; }
            else if (LiveMotion) { if (anim.Interval != IdleFrameMs) anim.Interval = IdleFrameMs; }
            else anim.Stop();
        }

        void StartWatcher()
        {
            // ClaudeUsageTray 파일(_web-usage.json · _desktop-usage.json · _code-usage.tsv)과 시계가 직접 받은 값(code-usage.tsv · desktop-usage.tsv)
            try { Directory.CreateDirectory(ClockPaths.Home); } catch { }
            watcher = Watch(UsageSource.Dir, "*", delegate(string name)
            {
                return name.Equals(UsageSource.FileName, StringComparison.OrdinalIgnoreCase) || name.Equals(UsageSource.DesktopFileName, StringComparison.OrdinalIgnoreCase)
                    || name.Equals(UsageSource.CodeFileName, StringComparison.OrdinalIgnoreCase);
            });
            homeWatcher = Watch(ClockPaths.Home, "*usage.tsv", null);
        }

        FileSystemWatcher Watch(string dir, string filter, Func<string, bool> want)
        {
            try
            {
                if (!Directory.Exists(dir)) return null;
                var w = new FileSystemWatcher(dir, filter);
                w.NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size;
                FileSystemEventHandler changed = delegate(object o, FileSystemEventArgs e) { if (want == null || want(e.Name ?? "")) Kick(); };
                w.Changed += changed;
                w.Created += changed;
                w.Renamed += delegate(object o, RenamedEventArgs e) { if (want == null || want(e.Name ?? "")) Kick(); };
                w.EnableRaisingEvents = true;
                return w;
            }
            catch { return null; }
        }

        // Claude 앱 「설정 → 사용량」 화면 읽기: 3초마다 앱 창이 맨 앞인지 보고, 맞으면 화면의 막대를 읽는다(UI 스레드 밖에서)
        void StartDesktopReader()
        {
            deskTimer = new System.Threading.Timer(delegate { DesktopTick(); }, null, 4000, 3000);
        }

        void DesktopTick()
        {
            if (!cfg.ReadDesktopApp || DateTime.UtcNow < deskNextAt || Interlocked.Exchange(ref deskBusy, 1) == 1) return;
            var started = DateTime.UtcNow;
            try
            {
                if (TrayRunning) return;   // ClaudeUsageTray가 같은 화면을 읽어 _desktop-usage.json 에 남긴다
                var meters = DesktopReader.TryRead(DateTime.Now);
                if (meters != null && MeterStore.Merge(ClockPaths.Home, MeterStore.DesktopFile, meters, false)) Kick();
            }
            catch { }
            finally
            {
                // 한 번 읽는 데 오래 걸리면(대화가 아주 긴 창 등) 그만큼 드물게 본다 — 앱 쪽 부담을 10% 안쪽으로
                deskNextAt = DateTime.UtcNow.AddMilliseconds(Math.Min(60000, (DateTime.UtcNow - started).TotalMilliseconds * 9));
                Interlocked.Exchange(ref deskBusy, 0);
            }
        }

        bool TrayRunning
        {
            get
            {
                var now = DateTime.UtcNow;
                if (now < trayCheckAt) return trayRunning;
                trayCheckAt = now.AddSeconds(30);
                try
                {
                    var ps = Process.GetProcessesByName("ClaudeUsageTray");
                    trayRunning = ps.Length > 0;
                    foreach (var p in ps) p.Dispose();
                }
                catch { trayRunning = false; }
                return trayRunning;
            }
        }

        void Kick()
        {
            try { BeginInvoke((MethodInvoker)delegate { debounce.Stop(); debounce.Start(); }); } catch { }
        }

        void QueueSave() { saver.Stop(); saver.Start(); }

        // ── 보이기 · 숨기기: 사용자가 숨김(작업 표시줄 아이콘 · 메뉴) 또는 같은 모니터에 전체 화면 창
        void SetHidden(bool hidden)
        {
            userHidden = hidden;
            ApplyVisibility();
        }

        void ApplyVisibility()
        {
            bool want = !userHidden && !fullHidden;
            if (want == shown || !IsHandleCreated) return;
            shown = want;
            if (want)
            {
                Native.ShowWindow(Handle, Native.SW_SHOWNOACTIVATE);
                if (cfg.TopMost) Native.SetWindowPos(Handle, Native.HWND_TOPMOST, 0, 0, 0, 0, Native.SWP_KEEP);
                Present();
                if (look.IsRace) StartAnim();   // 숨어 있는 동안 멈췄던 캐릭터를 다시 움직인다
            }
            else
            {
                dragging = resizing = hover = false;
                Capture = false;
                Native.ShowWindow(Handle, Native.SW_HIDE);
            }
        }

        void CheckFullscreen()
        {
            bool full = cfg.HideOnFullscreen && Fullscreen.Covers(Screen.FromRectangle(BodyOnScreen(px, py)).Bounds);
            if (full == fullHidden) return;
            fullHidden = full;
            ApplyVisibility();
        }

        // ── 클릭 통과: 마우스가 위젯을 지나 아래 창으로 간다. 그동안 위젯은 못 만지므로 작업 표시줄 아이콘 메뉴로 끈다.
        void SetClickThrough(bool on)
        {
            cfg.ClickThrough = on;
            if (IsHandleCreated)
            {
                int ex = Native.GetWindowLong(Handle, Native.GWL_EXSTYLE);
                Native.SetWindowLong(Handle, Native.GWL_EXSTYLE, on ? ex | Native.WS_EX_TRANSPARENT : ex & ~Native.WS_EX_TRANSPARENT);
            }
            hover = dragging = resizing = false;
            Capture = false;
            ShowHint(on ? "클릭 통과 켜짐 · 끄기 = 작업 표시줄 아이콘 오른쪽 클릭" : "클릭 통과 꺼짐", on ? 3.5 : 1.5);
            UpdateTray();
            Present();
            QueueSave();
        }

        // 테마 · 크기가 바뀌어도 가까운 화면 모서리 쪽에 붙은 채로 있고, 작업 영역 밖으로 나가지 않게 한다.
        void Reshape(Action change)
        {
            var before = BodyOnScreen(px, py);
            var wa = Screen.FromRectangle(before).WorkingArea;
            bool right = before.X + before.Width / 2 > wa.X + wa.Width / 2;
            bool bottom = before.Y + before.Height / 2 > wa.Y + wa.Height / 2;
            change();
            var after = BodyOnScreen(px, py);
            int nx = px + (right ? before.Right - after.Right : 0), ny = py + (bottom ? before.Bottom - after.Bottom : 0);
            after = BodyOnScreen(nx, ny);
            if (after.Right > wa.Right) nx -= after.Right - wa.Right;
            if (after.Bottom > wa.Bottom) ny -= after.Bottom - wa.Bottom;
            after = BodyOnScreen(nx, ny);
            if (after.X < wa.X) nx += wa.X - after.X;
            if (after.Y < wa.Y) ny += wa.Y - after.Y;
            px = nx; py = ny;
        }

        void SetTheme(string key)
        {
            var l = Looks.Find(key);
            if (l == null) return;
            Reshape(delegate { look = l; cfg.Theme = key; });
            state.UseLook(look);
            state.Apply(snap, DateTime.UtcNow, false, look.Stagger);
            if (look.IsRace) { state.RaceFromStart(); StartAnim(); } else state.SnapRace();
            Present();
            QueueSave();
        }

        void SetZoom(double z, bool showHint)
        {
            Action apply = delegate { cfg.Scale = Math.Max(.4, Math.Min(2.0, Math.Round(z, 3))); };
            if (resizing) apply(); else Reshape(apply);   // 모서리를 끌 때는 왼쪽 위를 고정
            if (showHint) ShowHint("크기 " + (int)Math.Round(cfg.Scale * 100) + "%");
            Present();
            QueueSave();
        }

        void SetOpacity(int value)
        {
            cfg.Opacity = Math.Max(20, Math.Min(100, value));
            ShowHint("투명도 " + cfg.Opacity + "%");
            Present();
            QueueSave();
        }

        PointF Logical(Point client) { float z = Zoom; return new PointF(client.X / z, client.Y / z); }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (cfg.ClickThrough) return;
            if (e.Button == MouseButtons.Right)
            {   // 활성화되지 않는 창이라 먼저 앞으로 가져와야 바깥을 눌렀을 때 메뉴가 닫힌다
                Native.SetForegroundWindow(Handle);
                ShowMenu(Cursor.Position);
                return;
            }
            if (e.Button != MouseButtons.Left) return;
            var p = Logical(e.Location);
            if (hover && Painter.CloseRect(look).Contains(p)) { Close(); return; }
            if (Painter.GripRect(look).Contains(p))
            {
                resizing = true; resizeMouse = Cursor.Position; resizeScale = cfg.Scale; Capture = true;
                Present();
                return;
            }
            dragging = true;
            grab = new Point(Cursor.Position.X - px, Cursor.Position.Y - py);
            Capture = true;
            Present();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (cfg.ClickThrough) return;
            if (dragging)
            {
                int nx = Cursor.Position.X - grab.X, ny = Cursor.Position.Y - grab.Y;
                SnapToEdges(ref nx, ref ny);
                px = nx; py = ny;
                Present();
                return;
            }
            if (resizing)
            {
                double baseW = Painter.Body(look).Width * dpi;
                SetZoom((baseW * resizeScale + (Cursor.Position.X - resizeMouse.X)) / baseW, false);
                return;
            }
            var p = Logical(e.Location);
            if (Painter.GripRect(look).Contains(p)) Cursor = Cursors.SizeNWSE;
            else if (Painter.CloseRect(look).Contains(p)) Cursor = Cursors.Hand;
            else Cursor = Cursors.SizeAll;
            if (!hover) { hover = true; Present(); }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (!dragging && !resizing) return;
            dragging = resizing = snapped = false;
            Capture = false;
            QueueSave();
            Present();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (dragging || resizing || !hover) return;
            hover = false;
            Present();
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            if (cfg.ClickThrough) return;
            int dir = e.Delta > 0 ? 1 : -1;
            if ((ModifierKeys & Keys.Control) == Keys.Control) SetZoom(cfg.Scale + dir * .05, true);
            else if ((ModifierKeys & Keys.Shift) == Keys.Shift) SetOpacity(cfg.Opacity + dir * 5);
        }

        void SnapToEdges(ref int x, ref int y)
        {
            float z = Zoom;
            var b = Painter.BodyRect(look);
            int ox = (int)Math.Round(b.X * z), oy = (int)Math.Round(b.Y * z), w = (int)Math.Round(b.Width * z), h = (int)Math.Round(b.Height * z);
            var wa = Screen.FromPoint(Cursor.Position).WorkingArea;
            const int d = 14;
            snapped = false;
            int left = x + ox, top = y + oy;
            if (Math.Abs(left - wa.Left) < d) { x = wa.Left - ox; snapped = true; }
            else if (Math.Abs(left + w - wa.Right) < d) { x = wa.Right - w - ox; snapped = true; }
            if (Math.Abs(top - wa.Top) < d) { y = wa.Top - oy; snapped = true; }
            else if (Math.Abs(top + h - wa.Bottom) < d) { y = wa.Bottom - h - oy; snapped = true; }
        }

        void BuildMenu()
        {
            menu = new ContextMenuStrip();
            var theme = new ToolStripMenuItem("테마");
            bool raceSep = false;
            foreach (var l in Looks.All)
            {
                if (l.IsRace && !raceSep) { theme.DropDownItems.Add(new ToolStripSeparator()); raceSep = true; }   // 시계형 | 레이스
                string key = l.Key;
                var item = new ToolStripMenuItem(l.Name);
                item.Tag = key;
                item.Click += delegate { SetTheme(key); };
                theme.DropDownItems.Add(item);
            }
            theme.DropDownItems.Add(new ToolStripSeparator());
            var dotColor = new ToolStripMenuItem("플립닷 색상");   // 고르면 플립닷 테마로 바뀐다
            foreach (var c in DotColor.All)
            {
                string ck = c.Key;
                var item = new ToolStripMenuItem(c.Name, DotColor.Swatch(c));
                item.Tag = ck;
                item.Click += delegate { SetDotColor(ck); };
                dotColor.DropDownItems.Add(item);
            }
            theme.DropDownItems.Add(dotColor);
            var size = new ToolStripMenuItem("크기");
            foreach (int pct in new[] { 50, 60, 70, 80, 100, 120, 150 })
            {
                int v = pct;
                var item = new ToolStripMenuItem(v + "%");
                item.Tag = v;
                item.Click += delegate { SetZoom(v / 100.0, true); };
                size.DropDownItems.Add(item);
            }
            size.DropDownItems.Add(new ToolStripSeparator());
            size.DropDownItems.Add(new ToolStripMenuItem("Ctrl+휠 · 오른쪽 아래 모서리 끌기") { Enabled = false });
            var opacity = new ToolStripMenuItem("투명도");
            foreach (int pct in new[] { 100, 90, 80, 70, 60, 50, 40, 30 })
            {
                int v = pct;
                var item = new ToolStripMenuItem(v + "%");
                item.Tag = v;
                item.Click += delegate { SetOpacity(v); };
                opacity.DropDownItems.Add(item);
            }
            opacity.DropDownItems.Add(new ToolStripSeparator());
            opacity.DropDownItems.Add(new ToolStripMenuItem("Shift+휠") { Enabled = false });
            var source = new ToolStripMenuItem("사용량 출처");
            var sourceInfo = new ToolStripMenuItem("-") { Enabled = false };
            var linkCode = new ToolStripMenuItem("Claude Code 상태줄 연결");
            linkCode.Click += delegate { ToggleClaudeCode(); };
            var readApp = new ToolStripMenuItem("Claude 앱 사용량 화면 읽기");
            readApp.Click += delegate
            {
                cfg.ReadDesktopApp = !cfg.ReadDesktopApp;
                QueueSave();
                ShowHint(cfg.ReadDesktopApp ? "Claude 앱에서 설정 → 사용량을 열면 값을 읽습니다" : "Claude 앱 화면 읽기 꺼짐", 2.5);
                Present();
            };
            source.DropDownItems.AddRange(new ToolStripItem[] { sourceInfo, new ToolStripSeparator(), linkCode, readApp });
            var top = new ToolStripMenuItem("항상 위");
            top.Click += delegate { cfg.TopMost = !cfg.TopMost; TopMost = cfg.TopMost; QueueSave(); };
            var through = new ToolStripMenuItem("클릭 통과 (위젯 아래 창 클릭)");
            through.Click += delegate { SetClickThrough(!cfg.ClickThrough); };
            var full = new ToolStripMenuItem("전체 화면일 때 숨기기");
            full.Click += delegate { cfg.HideOnFullscreen = !cfg.HideOnFullscreen; CheckFullscreen(); QueueSave(); };
            var alarm = new ToolStripMenuItem("90% 이상이면 숫자 깜빡임");
            alarm.Click += delegate { cfg.Alarm = state.AlarmEnabled = !cfg.Alarm; Present(); QueueSave(); };
            var auto = new ToolStripMenuItem("윈도우 시작 시 실행");
            auto.Click += delegate
            {
                bool on = !AutoStart.Enabled;
                if (!AutoStart.Set(on)) ShowHint("자동 실행 설정 실패", 2);
                else ShowHint(on ? "윈도우 시작 시 실행 켜짐" : "윈도우 시작 시 실행 꺼짐", 1.5);
                Present();
            };
            var hide = new ToolStripMenuItem("숨기기");
            hide.Click += delegate { SetHidden(!userHidden); };
            var reset = new ToolStripMenuItem("위치 초기화");
            reset.Click += delegate { var p = DefaultLocation(Painter.Canvas(look, Zoom)); px = p.X; py = p.Y; SetHidden(false); Present(); QueueSave(); };
            var refresh = new ToolStripMenuItem("지금 새로고침");
            refresh.Click += delegate { Reload(true); };
            var exit = new ToolStripMenuItem("종료");
            exit.Click += delegate { Close(); };
            menu.Items.AddRange(new ToolStripItem[] { theme, size, opacity, source, new ToolStripSeparator(), top, through, full, alarm, auto,
                new ToolStripSeparator(), hide, reset, refresh, new ToolStripSeparator(), exit });
            menu.Opening += delegate
            {
                foreach (ToolStripItem i in theme.DropDownItems) { var m = i as ToolStripMenuItem; if (m != null) m.Checked = (string)m.Tag == cfg.Theme; }
                foreach (ToolStripItem i in dotColor.DropDownItems) { var m = i as ToolStripMenuItem; if (m != null) m.Checked = (string)m.Tag == cfg.FlipDotColor; }
                foreach (ToolStripItem i in size.DropDownItems) { var m = i as ToolStripMenuItem; if (m != null && m.Tag is int) m.Checked = Math.Abs((int)m.Tag / 100.0 - cfg.Scale) < .001; }
                foreach (ToolStripItem i in opacity.DropDownItems) { var m = i as ToolStripMenuItem; if (m != null && m.Tag is int) m.Checked = (int)m.Tag == cfg.Opacity; }
                top.Checked = cfg.TopMost;
                through.Checked = cfg.ClickThrough;
                full.Checked = cfg.HideOnFullscreen;
                alarm.Checked = cfg.Alarm;
                auto.Checked = AutoStart.Enabled;
                hide.Text = userHidden ? "보이기" : "숨기기";
                sourceInfo.Text = SourceText();
                var link = ClaudeCodeLink.Current();
                linkCode.Checked = link == ClaudeCodeLink.State.Ours || link == ClaudeCodeLink.State.Tray;
                linkCode.Enabled = link == ClaudeCodeLink.State.None || link == ClaudeCodeLink.State.Ours || link == ClaudeCodeLink.State.Other;
                linkCode.Text = "Claude Code 상태줄 연결" + (link == ClaudeCodeLink.State.Tray ? " (트레이가 연결함)"
                    : link == ClaudeCodeLink.State.Unsupported || link == ClaudeCodeLink.State.Broken ? " (Claude Code 설정 확인 필요)" : "");
                readApp.Checked = cfg.ReadDesktopApp;
                readApp.Text = "Claude 앱 사용량 화면 읽기" + (cfg.ReadDesktopApp && TrayRunning ? " (지금은 트레이가 읽음)" : "");
            };
            FitSubmenus(menu.Items);
        }

        void ToggleClaudeCode()
        {
            var link = ClaudeCodeLink.Current();
            bool connect = link != ClaudeCodeLink.State.Ours;
            string q = connect
                ? "Claude Code 설정 파일의 상태줄에 이 시계를 연결합니다.\n" + ClaudeCodeLink.SettingsFile + "\n\n"
                  + (link == ClaudeCodeLink.State.Other
                      ? "지금 쓰는 상태줄 표시는 그대로 두고, 값만 같이 받습니다.\n"
                      : "Claude Code 화면 아래에 「5h 12%  7d 64%」처럼 사용량이 보이고, 시계가 같은 값을 받습니다.\n")
                  + "로그인 정보는 쓰지 않습니다. 원래 설정 파일은 백업해 둡니다.\n\n연결할까요?"
                : "Claude Code 상태줄 연결을 해제하고 원래 설정으로 되돌릴까요?";
            if (Ask(q, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            string msg;
            if (ClaudeCodeLink.Configure(connect, out msg)) ShowHint(connect ? "Claude Code 연결됨 · 다음 답변부터 값이 들어옵니다" : "Claude Code 연결 해제됨", 3);
            else Ask(msg, MessageBoxButtons.OK, MessageBoxIcon.Information);
            Present();
        }

        // 위젯은 포커스를 받지 않는 창이라, 맨 위에 보이는 임시 주인 창을 두고 대화상자를 띄운다
        DialogResult Ask(string text, MessageBoxButtons buttons, MessageBoxIcon icon)
        {
            using (var owner = new Form())
            {
                owner.TopMost = true;
                owner.ShowInTaskbar = false;
                owner.FormBorderStyle = FormBorderStyle.None;
                owner.StartPosition = FormStartPosition.Manual;
                owner.Size = new Size(1, 1);
                owner.Location = Cursor.Position;
                owner.Opacity = 0;
                owner.Show();
                owner.Activate();
                return MessageBox.Show(owner, text, "Claude 사용량 시계", buttons, icon);
            }
        }

        // 메뉴 「사용량 출처」 맨 위 줄: 칸마다 어디서 언제 받은 값인지
        string SourceText()
        {
            if (!snap.Ok) return "받은 값 없음";
            var parts = new List<string>();
            string a = snap.SessionFrom + " " + Hm(snap.SessionAt), b = snap.WeeklyFrom + " " + Hm(snap.WeeklyAt);
            if (snap.Session >= 0 && snap.Weekly >= 0 && a == b) parts.Add("세션 · 주간: " + a);
            else
            {
                if (snap.Session >= 0) parts.Add("세션: " + a);
                if (snap.Weekly >= 0) parts.Add("주간: " + b);
            }
            if (snap.Fable >= 0) parts.Add("페이블: " + snap.FableFrom + " " + Hm(snap.FableAt));
            return string.Join("  ·  ", parts.ToArray());
        }

        static string Hm(DateTime? utc) { return utc.HasValue ? utc.Value.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture) : "--:--"; }

        // 메뉴는 커서가 있는 모니터 안에서 연다: 오른쪽 · 아래 공간이 모자라면 왼쪽 · 위로.
        void ShowMenu(Point pt)
        {
            var wa = Screen.FromPoint(pt).WorkingArea;
            var sz = menu.GetPreferredSize(Size.Empty);
            bool left = pt.X + sz.Width > wa.Right && pt.X - sz.Width >= wa.Left;
            bool up = pt.Y + sz.Height > wa.Bottom && pt.Y - sz.Height >= wa.Top;
            menu.Show(pt, up ? (left ? ToolStripDropDownDirection.AboveLeft : ToolStripDropDownDirection.AboveRight)
                             : (left ? ToolStripDropDownDirection.BelowLeft : ToolStripDropDownDirection.BelowRight));
        }

        // 하위 메뉴도 그 모니터 작업 영역 안에서: 오른쪽에 자리가 없으면 왼쪽으로 연다(옆 모니터로 넘어가지 않게).
        // 위젯 메뉴 · 작업 표시줄 아이콘 메뉴(같은 메뉴) 모두 해당.
        static void FitSubmenus(ToolStripItemCollection items)
        {
            foreach (ToolStripItem it in items)
            {
                var m = it as ToolStripMenuItem;
                if (m == null || !m.HasDropDownItems) continue;
                m.DropDownOpening += delegate { m.DropDownDirection = SubmenuSide(m); };
                FitSubmenus(m.DropDownItems);
            }
        }

        static ToolStripDropDownDirection SubmenuSide(ToolStripMenuItem m)
        {
            var owner = m.Owner;
            if (owner == null) return ToolStripDropDownDirection.Right;
            var r = owner.RectangleToScreen(m.Bounds);
            var wa = Screen.FromRectangle(owner.RectangleToScreen(owner.ClientRectangle)).WorkingArea;
            int w = m.DropDown.GetPreferredSize(Size.Empty).Width;
            var parent = owner as ToolStripDropDown;   // 윗단이 왼쪽으로 열렸으면 그 방향을 이어 간다(부모 메뉴를 덮지 않게)
            var parentItem = parent != null ? parent.OwnerItem as ToolStripDropDownItem : null;
            if (parentItem != null && parentItem.DropDownDirection == ToolStripDropDownDirection.Left && r.Left - w >= wa.Left)
                return ToolStripDropDownDirection.Left;
            if (r.Right + w <= wa.Right) return ToolStripDropDownDirection.Right;
            if (r.Left - w >= wa.Left) return ToolStripDropDownDirection.Left;
            return wa.Right - r.Right >= r.Left - wa.Left ? ToolStripDropDownDirection.Right : ToolStripDropDownDirection.Left;
        }

        void SetDotColor(string key)
        {
            var dots = Looks.Find("flipdot") as FlipDotLook;
            if (dots == null) return;
            dots.ColorKey = key;
            cfg.FlipDotColor = dots.ColorKey;
            if (cfg.Theme != "flipdot") SetTheme("flipdot");
            else { Present(); QueueSave(); }
        }
    }

    // ───────────────────────────── 미리보기(개발용) ─────────────────────────────

    static class Preview
    {
        public static int Run(Options o)
        {
            if (o.IconOut != null) return Icons(o.IconOut);
            var keys = new List<string>();
            foreach (var l in Looks.All)
                if (o.Theme == "all" || (o.Theme == "clock" && !l.IsRace) || (o.Theme == "race" && l.IsRace)) keys.Add(l.Key);
            if (keys.Count == 0) keys.Add(o.Theme);
            var jobs = new List<KeyValuePair<string, string>>();   // (테마, 플립닷 색)
            foreach (var key in keys)
            {
                if (key == "flipdot" && o.Dots == "all") foreach (var c in DotColor.All) jobs.Add(new KeyValuePair<string, string>(key, c.Key));
                else jobs.Add(new KeyValuePair<string, string>(key, o.Dots == "all" ? "yellow" : o.Dots));
            }
            var frames = new List<Bitmap>();
            try
            {
                foreach (var job in jobs)
                {
                    var look = Looks.Find(job.Key);
                    if (look == null) return 2;
                    var dotLook = look as FlipDotLook;
                    if (dotLook != null) dotLook.ColorKey = job.Value;
                    var now = DateTime.UtcNow;
                    var parts = o.Countdown.Split(':');
                    var u = new UsageSnapshot
                    {
                        Found = true, Ok = true, Session = o.Session, Weekly = o.Weekly,
                        FetchedAt = now.AddMinutes(o.Stale ? -45 : -1),
                        SessionReset = now.AddHours(int.Parse(parts[0], CultureInfo.InvariantCulture)).AddMinutes(int.Parse(parts[1], CultureInfo.InvariantCulture) + .5),
                        WeeklyReset = now.AddDays(1).Date.AddHours(21),
                        Fable = o.Fable, FableReset = now.AddDays(1).Date.AddHours(21), FableAt = now.AddMinutes(o.Stale ? -45 : -1)
                    };
                    var st = new ClockState();
                    st.UseLook(look);
                    st.Apply(u, now, false, look.Stagger);
                    st.Blink = !o.Dim;
                    if (o.Anim >= 0)
                        foreach (var s in st.AllSlots())
                            if (char.IsDigit(s.Cur)) { s.Prev = (char)('0' + (s.Cur - '0' + 9) % 10); s.T = o.Anim; }
                    if (o.Anim >= 0 && look.IsRace) st.PreviewRace(o.Anim);
                    var size = Painter.Canvas(look, o.Scale);
                    var bmp = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppPArgb);
                    using (var g = Graphics.FromImage(bmp))
                    {
                        g.Clear(Color.Transparent);
                        Painter.Paint(g, look, st, o.Scale, o.Hover, o.Drag ? "X 1520 · Y 860 · 가장자리" : null);
                    }
                    frames.Add(bmp);
                }
                int pad = 24, w = 0, h = pad;
                foreach (var f in frames) { w = Math.Max(w, f.Width); h += f.Height + pad; }
                using (var sheet = new Bitmap(w + pad * 2, h, PixelFormat.Format32bppArgb))
                {
                    using (var g = Graphics.FromImage(sheet))
                    {
                        using (var bg = new LinearGradientBrush(new Rectangle(0, 0, sheet.Width, sheet.Height), Color.FromArgb(76, 92, 112), Color.FromArgb(30, 36, 48), 90f))
                            g.FillRectangle(bg, 0, 0, sheet.Width, sheet.Height);
                        int y = pad;
                        foreach (var f in frames) { g.DrawImage(f, pad, y, f.Width, f.Height); y += f.Height + pad; }
                    }
                    sheet.Save(o.Render, ImageFormat.Png);
                }
            }
            finally
            {
                foreach (var f in frames) f.Dispose();
            }
            return 0;
        }

        // 작업 표시줄 아이콘을 크기별로 8배 확대해 어두운 · 밝은 작업 표시줄 위에 그린다.
        static int Icons(string path)
        {
            int[] sizes = { 16, 20, 24, 32 };
            const int zoom = 8, pad = 16;
            int w = pad, h = 0;
            foreach (int s in sizes) { w += s * zoom + pad; h = Math.Max(h, s * zoom); }
            int band = h + pad * 2;
            using (var sheet = new Bitmap(w, band * 2, PixelFormat.Format32bppArgb))
            {
                using (var g = Graphics.FromImage(sheet))
                using (var dark = new SolidBrush(Color.FromArgb(32, 32, 32)))
                using (var light = new SolidBrush(Color.FromArgb(238, 238, 238)))
                {
                    g.FillRectangle(dark, 0, 0, w, band);
                    g.FillRectangle(light, 0, band, w, band);
                    g.InterpolationMode = InterpolationMode.NearestNeighbor;
                    g.PixelOffsetMode = PixelOffsetMode.Half;
                    int x = pad;
                    foreach (int s in sizes)
                    {
                        using (var icon = TrayArt.Draw(s))
                        {
                            g.DrawImage(icon, new Rectangle(x, pad, s * zoom, s * zoom));
                            g.DrawImage(icon, new Rectangle(x, band + pad, s * zoom, s * zoom));
                        }
                        x += s * zoom + pad;
                    }
                }
                sheet.Save(path, ImageFormat.Png);
            }
            return 0;
        }
    }
}

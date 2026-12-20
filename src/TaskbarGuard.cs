// Taskbar Guard - hides the auto-hide Windows taskbar while a game has focus, so touching
// the bottom screen edge can't pop it up. The Windows key still opens Start (and the taskbar).
//
// Build (no SDK needed, uses the C# compiler that ships with Windows): see build.ps1
// Command line:  TaskbarGuard.exe              run in the tray
//                TaskbarGuard.exe --restore    just show the taskbar again and exit
//                TaskbarGuard.exe --diagnose <file>   write detection results for all windows

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: System.Reflection.AssemblyTitle("Taskbar Guard")]
[assembly: System.Reflection.AssemblyProduct("Taskbar Guard")]
[assembly: System.Reflection.AssemblyVersion("1.0.0.0")]

namespace TaskbarGuard
{
    static class Native
    {
        [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential)] public struct MONITORINFO { public int cbSize; public RECT rcMonitor; public RECT rcWork; public uint dwFlags; }
        public delegate void WinEventProc(IntPtr hook, uint evt, IntPtr hwnd, int idObject, int idChild, uint thread, uint time);
        public delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindow(string cls, string title);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string title);
        [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
        [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr h);
        [DllImport("user32.dll")] public static extern bool IsZoomed(IntPtr h);
        [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] public static extern IntPtr GetAncestor(IntPtr h, uint flags);
        [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
        [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
        [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] public static extern int GetWindowLong(IntPtr h, int index);
        [DllImport("user32.dll")] public static extern IntPtr MonitorFromWindow(IntPtr h, uint flags);
        [DllImport("user32.dll")] public static extern bool GetMonitorInfo(IntPtr mon, ref MONITORINFO mi);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassName(IntPtr h, StringBuilder sb, int max);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowText(IntPtr h, StringBuilder sb, int max);
        [DllImport("user32.dll")] public static extern bool EnumWindows(EnumWindowsProc proc, IntPtr lParam);
        [DllImport("user32.dll")] public static extern bool RegisterHotKey(IntPtr h, int id, uint mods, uint vk);
        [DllImport("user32.dll")] public static extern bool UnregisterHotKey(IntPtr h, int id);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern uint RegisterWindowMessage(string s);
        [DllImport("user32.dll")] public static extern IntPtr SetWinEventHook(uint evMin, uint evMax, IntPtr hmod, WinEventProc proc, uint pid, uint tid, uint flags);
        [DllImport("user32.dll")] public static extern bool UnhookWinEvent(IntPtr hook);
        [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
        [DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(IntPtr ctx);
        [DllImport("kernel32.dll")] public static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern bool QueryFullProcessImageName(IntPtr h, int flags, StringBuilder sb, ref int size);
        [DllImport("kernel32.dll")] public static extern bool CloseHandle(IntPtr h);

        public const int SW_HIDE = 0;
        public const int SW_SHOWNA = 8;
        public const int GWL_STYLE = -16;
        public const int WS_CAPTION = 0x00C00000;
        public const int WS_THICKFRAME = 0x00040000;
        public const uint GA_ROOT = 2;
        public const uint MONITOR_DEFAULTTONEAREST = 2;
        public const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
        public const uint EVENT_OBJECT_SHOW = 0x8002;
        public const uint WINEVENT_OUTOFCONTEXT = 0x0000;
        public const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
        public const uint MOD_ALT = 0x1, MOD_CONTROL = 0x2, MOD_NOREPEAT = 0x4000;
        public const int WM_HOTKEY = 0x0312;

        public static string ClassName(IntPtr h)
        {
            var sb = new StringBuilder(256);
            GetClassName(h, sb, sb.Capacity);
            return sb.ToString();
        }

        public static string Title(IntPtr h)
        {
            var sb = new StringBuilder(256);
            GetWindowText(h, sb, sb.Capacity);
            return sb.ToString();
        }
    }

    static class Taskbar
    {
        public static List<IntPtr> FindAll()
        {
            var list = new List<IntPtr>();
            IntPtr main = Native.FindWindow("Shell_TrayWnd", null);
            if (main != IntPtr.Zero) list.Add(main);
            IntPtr prev = IntPtr.Zero;
            while (true)
            {
                prev = Native.FindWindowEx(IntPtr.Zero, prev, "Shell_SecondaryTrayWnd", null);
                if (prev == IntPtr.Zero) break;
                list.Add(prev);
            }
            return list;
        }

        public static bool IsTaskbar(IntPtr h)
        {
            string cls = Native.ClassName(h);
            return cls == "Shell_TrayWnd" || cls == "Shell_SecondaryTrayWnd";
        }

        public static void ShowAll()
        {
            foreach (var h in FindAll()) Native.ShowWindow(h, Native.SW_SHOWNA);
        }
    }

    class Settings
    {
        public bool Enabled = true;
        public bool DetectBorderless = true;
        public bool DetectKnownGames = true;
        public HashSet<string> Always = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Never = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public bool FirstRun;

        public static string Dir
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TaskbarGuard"); }
        }
        public static string FilePath { get { return Path.Combine(Dir, "settings.ini"); } }

        public static Settings Load()
        {
            var s = new Settings();
            try
            {
                if (!File.Exists(FilePath)) { s.FirstRun = true; return s; }
                foreach (var raw in File.ReadAllLines(FilePath))
                {
                    string line = raw.Trim();
                    if (line.StartsWith("#")) continue;
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string k = line.Substring(0, eq).Trim().ToLowerInvariant();
                    string v = line.Substring(eq + 1).Trim();
                    switch (k)
                    {
                        case "enabled": s.Enabled = v != "false"; break;
                        case "detect_borderless": s.DetectBorderless = v != "false"; break;
                        case "detect_known_games": s.DetectKnownGames = v != "false"; break;
                        case "always": AddList(s.Always, v); break;
                        case "never": AddList(s.Never, v); break;
                    }
                }
            }
            catch { }
            return s;
        }

        static void AddList(HashSet<string> set, string v)
        {
            foreach (var p in v.Split(','))
            {
                string t = p.Trim();
                if (t.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) t = t.Substring(0, t.Length - 4);
                if (t.Length > 0) set.Add(t);
            }
        }

        public void Save()
        {
            try
            {
                Directory.CreateDirectory(Dir);
                var sb = new StringBuilder();
                sb.AppendLine("# Taskbar Guard settings. Lists are process names without .exe, comma separated.");
                sb.AppendLine("enabled=" + (Enabled ? "true" : "false"));
                sb.AppendLine("detect_borderless=" + (DetectBorderless ? "true" : "false"));
                sb.AppendLine("detect_known_games=" + (DetectKnownGames ? "true" : "false"));
                sb.AppendLine("always=" + string.Join(",", Always));
                sb.AppendLine("never=" + string.Join(",", Never));
                File.WriteAllText(FilePath, sb.ToString());
            }
            catch { }
        }
    }

    class Decision
    {
        public bool Hide;
        public bool Ignore;      // our own windows / no window: keep the current state
        public bool Shell;       // Start, Search, desktop...: show the taskbar
        public string Proc = "";
        public string Path = "";
        public string Reason = "";
    }

    static class Detector
    {
        static readonly HashSet<string> desktopClasses = new HashSet<string>(StringComparer.Ordinal)
            { "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd" };

        public static readonly HashSet<string> ShellProcs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "explorer", "StartMenuExperienceHost", "SearchHost", "SearchApp", "ShellExperienceHost",
              "ShellHost", "LockApp", "TextInputHost" };

        // Folders that only contain installed games (launchers' own folders are excluded below).
        static readonly string[] gameDirs =
        {
            @"\steamapps\common\", @"\epic games\", @"\gog galaxy\games\", @"\gog games\", @"\xboxgames\",
            @"\riot games\", @"\ea games\", @"\ubisoft game launcher\games\"
        };
        static readonly string[] launcherDirs = { @"\epic games\launcher\", @"\riot games\riot client\" };

        static HashSet<string> knownExe = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        static readonly Dictionary<uint, string> pathCache = new Dictionary<uint, string>();
        static readonly uint selfPid = (uint)Process.GetCurrentProcess().Id;

        public static int KnownCount { get { return knownExe.Count; } }

        // Windows' own list of detected games (used by Game Bar / Game Mode).
        public static void RefreshKnownGames()
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                using (var root = Registry.CurrentUser.OpenSubKey(@"System\GameConfigStore\Children"))
                {
                    if (root != null)
                    {
                        foreach (var name in root.GetSubKeyNames())
                        {
                            using (var k = root.OpenSubKey(name))
                            {
                                if (k == null) continue;
                                string p = k.GetValue("MatchedExeFullPath") as string;
                                if (!string.IsNullOrEmpty(p)) set.Add(p);
                            }
                        }
                    }
                }
            }
            catch { }
            knownExe = set;
        }

        public static bool IsKnownGame(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            if (knownExe.Contains(path)) return true;
            string lower = path.ToLowerInvariant();
            foreach (var l in launcherDirs) if (lower.Contains(l)) return false;
            foreach (var d in gameDirs) if (lower.Contains(d)) return true;
            return false;
        }

        public static string ExePath(uint pid)
        {
            string p;
            if (pathCache.TryGetValue(pid, out p)) return p;
            p = "";
            IntPtr h = Native.OpenProcess(Native.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (h != IntPtr.Zero)
            {
                var sb = new StringBuilder(1024);
                int size = sb.Capacity;
                if (Native.QueryFullProcessImageName(h, 0, sb, ref size)) p = sb.ToString();
                Native.CloseHandle(h);
            }
            if (p.Length == 0)
            {
                try { using (var pr = Process.GetProcessById((int)pid)) p = pr.ProcessName + ".exe"; }
                catch { }
            }
            if (pathCache.Count > 500) pathCache.Clear();
            pathCache[pid] = p;
            return p;
        }

        static string ProcName(string path)
        {
            try { return System.IO.Path.GetFileNameWithoutExtension(path); } catch { return path; }
        }

        public static Decision Decide(IntPtr hwnd, Settings s)
        {
            var d = new Decision();
            if (hwnd == IntPtr.Zero) { d.Ignore = true; d.Reason = "no window"; return d; }
            IntPtr root = Native.GetAncestor(hwnd, Native.GA_ROOT);
            if (root != IntPtr.Zero) hwnd = root;

            uint pid;
            Native.GetWindowThreadProcessId(hwnd, out pid);
            if (pid == selfPid) { d.Ignore = true; d.Reason = "Taskbar Guard"; return d; }

            d.Path = ExePath(pid);
            d.Proc = ProcName(d.Path);

            if (desktopClasses.Contains(Native.ClassName(hwnd)) || ShellProcs.Contains(d.Proc))
            {
                d.Shell = true; d.Reason = "Windows shell"; return d;
            }
            if (s.Never.Contains(d.Proc)) { d.Reason = "on your never list"; return d; }
            if (s.Always.Contains(d.Proc)) { d.Hide = true; d.Reason = "on your always list"; return d; }
            if (Native.IsIconic(hwnd) || !Native.IsWindowVisible(hwnd)) { d.Reason = "minimized"; return d; }

            // The taskbar only pops up when the cursor can reach the bottom edge, so the
            // window must fill the monitor's height down to the bottom.
            Native.RECT r;
            Native.GetWindowRect(hwnd, out r);
            var mi = new Native.MONITORINFO();
            mi.cbSize = Marshal.SizeOf(typeof(Native.MONITORINFO));
            Native.GetMonitorInfo(Native.MonitorFromWindow(hwnd, Native.MONITOR_DEFAULTTONEAREST), ref mi);
            int monH = mi.rcMonitor.Bottom - mi.rcMonitor.Top;
            int visible = Math.Min(r.Bottom, mi.rcMonitor.Bottom) - Math.Max(r.Top, mi.rcMonitor.Top);
            bool reachesBottom = r.Bottom >= mi.rcMonitor.Bottom - 2;
            if (!reachesBottom || visible < monH * 0.9)
            {
                d.Reason = "doesn't fill the screen height"; return d;
            }

            int style = Native.GetWindowLong(hwnd, Native.GWL_STYLE);
            bool hasCaption = (style & Native.WS_CAPTION) == Native.WS_CAPTION;
            bool hasFrame = (style & Native.WS_THICKFRAME) != 0;
            bool borderless = !hasCaption && !hasFrame;
            bool zoomed = Native.IsZoomed(hwnd);

            if (s.DetectBorderless && borderless && !zoomed)
            {
                d.Hide = true; d.Reason = "borderless full-height window"; return d;
            }
            if (s.DetectKnownGames && IsKnownGame(d.Path))
            {
                d.Hide = true; d.Reason = "known game"; return d;
            }
            d.Reason = zoomed ? "regular maximized window" : "regular window with a frame";
            return d;
        }
    }

    static class Startup
    {
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string ValueName = "TaskbarGuard";

        public static bool IsEnabled()
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(RunKey))
                {
                    string v = k == null ? null : k.GetValue(ValueName) as string;
                    return v != null && v.IndexOf(Application.ExecutablePath, StringComparison.OrdinalIgnoreCase) >= 0;
                }
            }
            catch { return false; }
        }

        public static void Set(bool on)
        {
            try
            {
                using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
                {
                    if (on) k.SetValue(ValueName, "\"" + Application.ExecutablePath + "\"");
                    else k.DeleteValue(ValueName, false);
                }
            }
            catch (Exception ex) { App.Log("Start with Windows failed: " + ex.Message); }
        }
    }

    class HotkeyWindow : NativeWindow
    {
        readonly App app;
        public HotkeyWindow(App a) { app = a; CreateHandle(new CreateParams()); }
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == Native.WM_HOTKEY) app.OnHotkey(m.WParam.ToInt32());
            else if (app.TaskbarCreatedMsg != 0 && m.Msg == (int)app.TaskbarCreatedMsg) app.OnTaskbarCreated();
            base.WndProc(ref m);
        }
    }

    class App : ApplicationContext
    {
        const int HK_TOGGLE = 1, HK_OVERRIDE = 2, HK_QUIT = 3;

        public uint TaskbarCreatedMsg;
        readonly Settings settings;
        readonly NotifyIcon tray;
        readonly HotkeyWindow hk;
        readonly System.Windows.Forms.Timer timer;
        readonly Native.WinEventProc fgProc, showProc;   // fields keep the callbacks alive
        IntPtr fgHook, showHook;
        readonly Icon iconIdle, iconActive, iconPaused;
        bool hiding;
        string lastApp = "";
        Decision lastAppDecision;
        string lastLogged = "";
        int ticks;

        public static string LogPath { get { return Path.Combine(Settings.Dir, "log.txt"); } }

        public static void Log(string msg)
        {
            try
            {
                Directory.CreateDirectory(Settings.Dir);
                var fi = new FileInfo(LogPath);
                if (fi.Exists && fi.Length > 512 * 1024) fi.Delete();
                File.AppendAllText(LogPath, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + "  " + msg + Environment.NewLine);
            }
            catch { }
        }

        public App()
        {
            settings = Settings.Load();
            Log("Started (" + Application.ExecutablePath + ")");
            Taskbar.ShowAll(); // recover if a previous run was killed while hiding
            Detector.RefreshKnownGames();
            Log("Known games from Windows' game list: " + Detector.KnownCount);

            iconIdle = MakeIcon(Color.FromArgb(0x9A, 0xA0, 0xA6), false);
            iconActive = MakeIcon(Color.FromArgb(0x3D, 0xDC, 0x84), true);
            iconPaused = MakeIcon(Color.FromArgb(0xE0, 0x8A, 0x3C), false);

            tray = new NotifyIcon();
            tray.Icon = iconIdle;
            tray.Text = "Taskbar Guard";
            tray.ContextMenuStrip = new ContextMenuStrip();
            tray.ContextMenuStrip.Items.Add("Taskbar Guard");
            tray.ContextMenuStrip.Opening += delegate { BuildMenu(); };
            tray.Visible = true;

            TaskbarCreatedMsg = Native.RegisterWindowMessage("TaskbarCreated");
            hk = new HotkeyWindow(this);
            uint mods = Native.MOD_CONTROL | Native.MOD_ALT | Native.MOD_NOREPEAT;
            var failed = new List<string>();
            if (!Native.RegisterHotKey(hk.Handle, HK_TOGGLE, mods, (uint)Keys.T)) failed.Add("Ctrl+Alt+T");
            if (!Native.RegisterHotKey(hk.Handle, HK_OVERRIDE, mods, (uint)Keys.G)) failed.Add("Ctrl+Alt+G");
            if (!Native.RegisterHotKey(hk.Handle, HK_QUIT, mods, (uint)Keys.Q)) failed.Add("Ctrl+Alt+Q");
            if (failed.Count > 0)
            {
                Log("Hotkeys already in use by another app: " + string.Join(", ", failed));
                tray.ShowBalloonTip(4000, "Taskbar Guard", "These hotkeys are taken by another app: " + string.Join(", ", failed) + ". Use the tray menu instead.", ToolTipIcon.Warning);
            }

            fgProc = OnForeground;
            showProc = OnTaskbarShown;
            fgHook = Native.SetWinEventHook(Native.EVENT_SYSTEM_FOREGROUND, Native.EVENT_SYSTEM_FOREGROUND, IntPtr.Zero, fgProc, 0, 0, Native.WINEVENT_OUTOFCONTEXT);
            InstallShowHook();

            timer = new System.Windows.Forms.Timer();
            timer.Interval = 250;
            timer.Tick += delegate
            {
                ticks++;
                if (ticks % 1200 == 0) Detector.RefreshKnownGames(); // every 5 minutes
                Evaluate();
            };
            timer.Start();

            SystemEvents.SessionEnding += delegate { Taskbar.ShowAll(); };

            Evaluate();
            if (settings.FirstRun)
            {
                settings.Save();
                tray.ShowBalloonTip(6000, "Taskbar Guard is running",
                    "The taskbar is hidden automatically while a game has focus. Ctrl+Alt+T pauses; Ctrl+Alt+G sets always/never for the current app.",
                    ToolTipIcon.None);
            }
        }

        void OnForeground(IntPtr hook, uint evt, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
        {
            Evaluate();
        }

        // Explorer re-shows the taskbar in some cases (e.g. after Start closes): hide it again at once.
        void OnTaskbarShown(IntPtr hook, uint evt, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
        {
            if (!hiding || idObject != 0 || hwnd == IntPtr.Zero) return;
            if (Taskbar.IsTaskbar(hwnd)) Native.ShowWindow(hwnd, Native.SW_HIDE);
        }

        void InstallShowHook()
        {
            if (showHook != IntPtr.Zero) { Native.UnhookWinEvent(showHook); showHook = IntPtr.Zero; }
            IntPtr trayWnd = Native.FindWindow("Shell_TrayWnd", null);
            if (trayWnd == IntPtr.Zero) return;
            uint pid;
            Native.GetWindowThreadProcessId(trayWnd, out pid);
            showHook = Native.SetWinEventHook(Native.EVENT_OBJECT_SHOW, Native.EVENT_OBJECT_SHOW, IntPtr.Zero, showProc, pid, 0, Native.WINEVENT_OUTOFCONTEXT);
        }

        public void OnTaskbarCreated()
        {
            Log("Explorer restarted; re-attaching to the new taskbar");
            InstallShowHook();
            Evaluate();
        }

        public void OnHotkey(int id)
        {
            if (id == HK_TOGGLE) ToggleEnabled();
            else if (id == HK_OVERRIDE) CycleOverride();
            else if (id == HK_QUIT) ExitThread();
        }

        void Evaluate()
        {
            Decision d = Detector.Decide(Native.GetForegroundWindow(), settings);
            if (!d.Ignore && !d.Shell)
            {
                lastApp = d.Proc;
                lastAppDecision = d;
            }

            string line = d.Ignore ? null : (d.Proc + (d.Hide ? " -> HIDE" : " -> show") + " (" + d.Reason + ")");
            if (line != null && line != lastLogged)
            {
                Log("Focus: " + line + (d.Path.Length > 0 && d.Hide ? "  [" + d.Path + "]" : ""));
                lastLogged = line;
            }

            bool want = settings.Enabled && (d.Ignore ? hiding : d.Hide);
            foreach (var h in Taskbar.FindAll())
            {
                if (want) { if (Native.IsWindowVisible(h)) Native.ShowWindow(h, Native.SW_HIDE); }
                else if (hiding) Native.ShowWindow(h, Native.SW_SHOWNA);
            }
            hiding = want;
            UpdateTray();
        }

        void UpdateTray()
        {
            Icon icon = !settings.Enabled ? iconPaused : (hiding ? iconActive : iconIdle);
            string text = !settings.Enabled ? "Taskbar Guard: paused"
                : hiding ? "Taskbar Guard: hiding taskbar (" + lastApp + ")"
                : "Taskbar Guard: watching for games";
            if (text.Length > 63) text = text.Substring(0, 60) + "...";
            if (tray.Icon != icon) tray.Icon = icon;
            if (tray.Text != text) tray.Text = text;
        }

        void ToggleEnabled()
        {
            settings.Enabled = !settings.Enabled;
            settings.Save();
            Log(settings.Enabled ? "Resumed" : "Paused");
            Evaluate();
            tray.ShowBalloonTip(1500, "Taskbar Guard", settings.Enabled ? "Resumed" : "Paused - taskbar behaves normally", ToolTipIcon.None);
        }

        // Ctrl+Alt+G on the current app: auto -> (never if it was hiding, always if not) -> back to auto.
        void CycleOverride()
        {
            if (lastApp.Length == 0) return;
            int mode;
            if (settings.Always.Contains(lastApp) || settings.Never.Contains(lastApp)) mode = 0;
            else mode = (lastAppDecision != null && lastAppDecision.Hide) ? -1 : 1;
            SetOverride(lastApp, mode);
        }

        void SetOverride(string app, int mode)
        {
            settings.Always.Remove(app);
            settings.Never.Remove(app);
            if (mode > 0) settings.Always.Add(app);
            if (mode < 0) settings.Never.Add(app);
            settings.Save();
            string msg = app + ": " + (mode > 0 ? "always hide the taskbar" : mode < 0 ? "never hide the taskbar" : "automatic detection");
            Log("Override " + msg);
            lastLogged = "";
            Evaluate();
            tray.ShowBalloonTip(2000, "Taskbar Guard", msg, ToolTipIcon.None);
        }

        void BuildMenu()
        {
            var m = tray.ContextMenuStrip;
            m.Items.Clear();

            var head = new ToolStripMenuItem(!settings.Enabled ? "Paused" : hiding ? "Hiding the taskbar" : "Watching for games");
            head.Enabled = false;
            m.Items.Add(head);

            if (lastApp.Length > 0 && lastAppDecision != null)
            {
                string app = lastApp;
                var info = new ToolStripMenuItem("Last app: " + app + " - " + (lastAppDecision.Hide ? "hides" : "doesn't hide") + " (" + lastAppDecision.Reason + ")");
                info.Enabled = false;
                m.Items.Add(info);
                bool isAlways = settings.Always.Contains(app), isNever = settings.Never.Contains(app);
                var a = new ToolStripMenuItem("Always hide for " + app);
                a.Checked = isAlways;
                a.Click += delegate { SetOverride(app, isAlways ? 0 : 1); };
                var n = new ToolStripMenuItem("Never hide for " + app);
                n.Checked = isNever;
                n.Click += delegate { SetOverride(app, isNever ? 0 : -1); };
                m.Items.Add(a);
                m.Items.Add(n);
            }

            m.Items.Add(new ToolStripSeparator());
            AddCheck(m, "Enabled", "Ctrl+Alt+T", settings.Enabled, delegate { ToggleEnabled(); });
            AddCheck(m, "Detect borderless full-height windows", null, settings.DetectBorderless, delegate
            {
                settings.DetectBorderless = !settings.DetectBorderless; settings.Save(); lastLogged = ""; Evaluate();
            });
            AddCheck(m, "Detect known games (Windows game list + launcher folders)", null, settings.DetectKnownGames, delegate
            {
                settings.DetectKnownGames = !settings.DetectKnownGames; settings.Save(); lastLogged = ""; Evaluate();
            });
            bool startup = Startup.IsEnabled();
            AddCheck(m, "Start with Windows", null, startup, delegate { Startup.Set(!startup); });

            m.Items.Add(new ToolStripSeparator());
            m.Items.Add("Open log", null, delegate { OpenFile(LogPath); });
            m.Items.Add("Open settings file", null, delegate { settings.Save(); OpenFile(Settings.FilePath); });
            var exit = new ToolStripMenuItem("Exit (restores the taskbar)");
            exit.ShortcutKeyDisplayString = "Ctrl+Alt+Q";
            exit.Click += delegate { ExitThread(); };
            m.Items.Add(exit);
        }

        static void AddCheck(ContextMenuStrip m, string text, string shortcut, bool check, EventHandler click)
        {
            var item = new ToolStripMenuItem(text);
            item.Checked = check;
            if (shortcut != null) item.ShortcutKeyDisplayString = shortcut;
            item.Click += click;
            m.Items.Add(item);
        }

        static void OpenFile(string path)
        {
            try { Process.Start("notepad.exe", "\"" + path + "\""); }
            catch (Exception ex) { Log("Could not open " + path + ": " + ex.Message); }
        }

        static Icon MakeIcon(Color strip, bool crossed)
        {
            var bmp = new Bitmap(32, 32);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                using (var body = new SolidBrush(Color.FromArgb(0x2B, 0x2E, 0x33)))
                    g.FillRectangle(body, 2, 4, 28, 20);
                using (var edge = new Pen(Color.FromArgb(0xE6, 0xE8, 0xEB), 2f))
                    g.DrawRectangle(edge, 2, 4, 28, 20);
                using (var b = new SolidBrush(strip))
                    g.FillRectangle(b, 5, 17, 22, 4);
                if (crossed)
                    using (var pen = new Pen(Color.FromArgb(0x3D, 0xDC, 0x84), 2.5f))
                    {
                        g.DrawLine(pen, 9, 8, 23, 14);
                        g.DrawLine(pen, 23, 8, 9, 14);
                    }
                using (var stand = new SolidBrush(Color.FromArgb(0xE6, 0xE8, 0xEB)))
                    g.FillRectangle(stand, 11, 26, 10, 3);
            }
            return Icon.FromHandle(bmp.GetHicon());
        }

        protected override void ExitThreadCore()
        {
            try
            {
                timer.Stop();
                if (fgHook != IntPtr.Zero) Native.UnhookWinEvent(fgHook);
                if (showHook != IntPtr.Zero) Native.UnhookWinEvent(showHook);
                Native.UnregisterHotKey(hk.Handle, HK_TOGGLE);
                Native.UnregisterHotKey(hk.Handle, HK_OVERRIDE);
                Native.UnregisterHotKey(hk.Handle, HK_QUIT);
                hk.DestroyHandle();
                hiding = false;
                Taskbar.ShowAll();
                tray.Visible = false;
                tray.Dispose();
                Log("Exited, taskbar restored");
            }
            catch { Taskbar.ShowAll(); }
            base.ExitThreadCore();
        }
    }

    static class Program
    {
        [STAThread]
        static int Main(string[] args)
        {
            try { Native.SetProcessDpiAwarenessContext(new IntPtr(-4)); } // per-monitor v2
            catch { try { Native.SetProcessDPIAware(); } catch { } }

            if (args.Length > 0 && args[0].Equals("--restore", StringComparison.OrdinalIgnoreCase))
            {
                Taskbar.ShowAll();
                return 0;
            }
            if (args.Length > 1 && args[0].Equals("--diagnose", StringComparison.OrdinalIgnoreCase))
            {
                Diagnose(args[1]);
                return 0;
            }

            bool created;
            using (var mutex = new Mutex(true, @"Local\TaskbarGuard.SingleInstance", out created))
            {
                if (!created)
                {
                    MessageBox.Show("Taskbar Guard is already running. Look for its icon in the tray.", "Taskbar Guard");
                    return 1;
                }
                Application.EnableVisualStyles();
                Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
                Application.ThreadException += delegate(object s, ThreadExceptionEventArgs e) { App.Log("Error: " + e.Exception); };
                AppDomain.CurrentDomain.UnhandledException += delegate { Taskbar.ShowAll(); };
                AppDomain.CurrentDomain.ProcessExit += delegate { Taskbar.ShowAll(); };
                try { Application.Run(new App()); }
                finally { Taskbar.ShowAll(); }
            }
            return 0;
        }

        // Writes what the detector thinks of every visible top-level window. Changes nothing.
        static void Diagnose(string outFile)
        {
            var settings = Settings.Load();
            Detector.RefreshKnownGames();
            var sb = new StringBuilder();
            sb.AppendLine("Known games from Windows' game list: " + Detector.KnownCount);
            sb.AppendLine("Taskbar windows: " + Taskbar.FindAll().Count);
            Native.EnumWindows(delegate(IntPtr h, IntPtr l)
            {
                if (!Native.IsWindowVisible(h)) return true;
                string title = Native.Title(h);
                if (title.Length == 0) return true;
                Decision d = Detector.Decide(h, settings);
                Native.RECT r;
                Native.GetWindowRect(h, out r);
                sb.AppendLine(string.Format("{0,-6} {1,-28} {2,-34} [{3},{4} {5}x{6}]  {7}",
                    d.Ignore ? "skip" : d.Hide ? "HIDE" : "show", d.Proc, d.Reason,
                    r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top,
                    title.Length > 40 ? title.Substring(0, 40) : title));
                return true;
            }, IntPtr.Zero);
            File.WriteAllText(outFile, sb.ToString());
        }
    }
}

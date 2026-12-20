<#
.SYNOPSIS
  Taskbar Guard prototype: hides the auto-hide taskbar while a game has focus,
  so touching the bottom screen edge can't pop it up. The Windows key still opens Start.

.EXAMPLES
  # Manual mode: Ctrl+Alt+T hides/shows the taskbar.
  powershell -ExecutionPolicy Bypass -File .\TaskbarGuard.ps1

  # Auto mode: taskbar is hidden only while one of these processes is focused.
  powershell -ExecutionPolicy Bypass -File .\TaskbarGuard.ps1 -Games "eldenring,sc2,cyberpunk2077"

  # Emergency: bring the taskbar back (if the script was killed while hidden).
  powershell -ExecutionPolicy Bypass -File .\TaskbarGuard.ps1 -Restore

  Hotkeys while running:  Ctrl+Alt+T = toggle guard   Ctrl+Alt+Q = quit and restore taskbar
  The console window logs every focus change (with the process name to put in -Games).
#>
param(
    [string[]]$Games = @(),
    [switch]$Restore
)

$src = @'
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

public static class TaskbarGuard
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindow(string cls, string title);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string title);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr h, int id, uint mods, uint vk);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr h, int id);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern uint RegisterWindowMessage(string s);
    delegate void WinEventProc(IntPtr hook, uint evt, IntPtr hwnd, int idObject, int idChild, uint thread, uint time);
    [DllImport("user32.dll")] static extern IntPtr SetWinEventHook(uint evMin, uint evMax, IntPtr hmod, WinEventProc proc, uint pid, uint tid, uint flags);
    [DllImport("user32.dll")] static extern bool UnhookWinEvent(IntPtr hook);
    const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
    const uint WINEVENT_OUTOFCONTEXT = 0x0000;
    static WinEventProc fgProc; // kept in a field so the GC doesn't collect the callback

    const int SW_HIDE = 0;
    const int SW_SHOWNA = 8;          // show without stealing focus
    const int WM_HOTKEY = 0x0312;
    const uint MOD_ALT = 0x1, MOD_CONTROL = 0x2, MOD_NOREPEAT = 0x4000;
    const int HK_TOGGLE = 1, HK_QUIT = 2;

    static readonly HashSet<string> games = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    // While these shell UIs are focused (Start, Search), leave the taskbar as it is.
    static readonly HashSet<string> shellHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "StartMenuExperienceHost", "SearchHost", "SearchApp", "ShellExperienceHost" };

    static bool enabled;
    static bool weHid;
    static string lastFg = null;
    static NotifyIcon tray;
    static ToolStripMenuItem enabledItem;
    static uint taskbarCreatedMsg;

    public static List<IntPtr> FindTaskbars()
    {
        var list = new List<IntPtr>();
        IntPtr main = FindWindow("Shell_TrayWnd", null);
        if (main != IntPtr.Zero) list.Add(main);
        IntPtr prev = IntPtr.Zero;
        while (true)
        {
            prev = FindWindowEx(IntPtr.Zero, prev, "Shell_SecondaryTrayWnd", null);
            if (prev == IntPtr.Zero) break;
            list.Add(prev);
        }
        return list;
    }

    public static int CountTaskbars() { return FindTaskbars().Count; }

    public static void ShowAll()
    {
        foreach (var h in FindTaskbars()) ShowWindow(h, SW_SHOWNA);
    }

    static void Log(string msg)
    {
        Console.WriteLine(DateTime.Now.ToString("HH:mm:ss.fff") + "  " + msg);
    }

    static string ForegroundProcessName()
    {
        IntPtr fg = GetForegroundWindow();
        if (fg == IntPtr.Zero) return "";
        uint pid;
        GetWindowThreadProcessId(fg, out pid);
        try { using (var p = Process.GetProcessById((int)pid)) return p.ProcessName; }
        catch { return ""; }
    }

    static void Tick()
    {
        string fg = ForegroundProcessName();
        if (fg != lastFg)
        {
            Log("Focus: " + (fg == "" ? "(none)" : fg) + (games.Contains(fg) ? "   [game]" : ""));
            lastFg = fg;
        }
        // Start/Search open (Win key) -> show the taskbar along with it.
        bool shellOpen = shellHosts.Contains(fg);
        bool want = enabled && !shellOpen && (games.Count == 0 || games.Contains(fg));
        var bars = FindTaskbars();
        if (want)
        {
            foreach (var h in bars)
            {
                if (IsWindowVisible(h))
                {
                    ShowWindow(h, SW_HIDE);
                    Log(weHid ? "Taskbar came back on its own -> hid it again" : "Taskbar hidden");
                }
            }
            weHid = true;
        }
        else if (weHid)
        {
            foreach (var h in bars) ShowWindow(h, SW_SHOWNA);
            weHid = false;
            Log(shellOpen ? "Start/Search open -> taskbar shown" : "Taskbar restored");
        }
    }

    static void SetEnabled(bool on)
    {
        enabled = on;
        if (enabledItem != null) enabledItem.Checked = on;
        if (tray != null) tray.Text = on ? "Taskbar Guard: ON" : "Taskbar Guard: off";
        Log(on ? "Guard ON" : "Guard OFF");
        Tick();
    }

    class MsgWindow : NativeWindow
    {
        public MsgWindow() { CreateHandle(new CreateParams()); }
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_HOTKEY)
            {
                int id = m.WParam.ToInt32();
                if (id == HK_TOGGLE) SetEnabled(!enabled);
                else if (id == HK_QUIT) Application.Exit();
            }
            else if (taskbarCreatedMsg != 0 && m.Msg == (int)taskbarCreatedMsg)
            {
                Log("Explorer restarted (new taskbar created)");
            }
            base.WndProc(ref m);
        }
    }

    public static void Run(string[] gameList)
    {
        foreach (var entry in gameList)
        {
            if (entry == null) continue;
            foreach (var part in entry.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string n = part.Trim();
                if (n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) n = n.Substring(0, n.Length - 4);
                if (n.Length > 0) games.Add(n);
            }
        }

        ShowAll(); // recover in case an earlier run was killed while the taskbar was hidden
        Log("Found " + CountTaskbars() + " taskbar window(s)");

        taskbarCreatedMsg = RegisterWindowMessage("TaskbarCreated");
        var win = new MsgWindow();
        if (!RegisterHotKey(win.Handle, HK_TOGGLE, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, 0x54))
            Log("WARNING: Ctrl+Alt+T is taken by another app; use the tray icon instead");
        if (!RegisterHotKey(win.Handle, HK_QUIT, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, 0x51))
            Log("WARNING: Ctrl+Alt+Q is taken by another app; use the tray icon to exit");

        var menu = new ContextMenuStrip();
        enabledItem = new ToolStripMenuItem("Guard enabled (Ctrl+Alt+T)");
        enabledItem.Click += delegate { SetEnabled(!enabled); };
        menu.Items.Add(enabledItem);
        menu.Items.Add(new ToolStripMenuItem("Exit and restore taskbar (Ctrl+Alt+Q)", null, delegate { Application.Exit(); }));
        tray = new NotifyIcon();
        tray.Icon = SystemIcons.Shield;
        tray.ContextMenuStrip = menu;
        tray.Visible = true;

        // Safety nets: restore the taskbar however the process ends.
        Console.CancelKeyPress += delegate { ShowAll(); };
        AppDomain.CurrentDomain.ProcessExit += delegate { ShowAll(); };

        if (games.Count == 0)
            Log("MANUAL mode: press Ctrl+Alt+T to hide/show the taskbar");
        else
            Log("AUTO mode: hides the taskbar while one of these is focused: " + string.Join(", ", games));
        Log("Ctrl+Alt+Q (or tray icon > Exit) quits and restores the taskbar");

        var timer = new System.Windows.Forms.Timer();
        timer.Interval = 200;
        timer.Tick += delegate { Tick(); };
        SetEnabled(games.Count > 0);
        timer.Start();  // watchdog: catches Explorer re-showing the taskbar

        // React instantly to focus changes (e.g. Win key opening Start).
        fgProc = delegate { Tick(); };
        IntPtr fgHook = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, IntPtr.Zero, fgProc, 0, 0, WINEVENT_OUTOFCONTEXT);

        try { Application.Run(); }
        finally
        {
            if (fgHook != IntPtr.Zero) UnhookWinEvent(fgHook);
            timer.Stop();
            ShowAll();
            tray.Visible = false;
            tray.Dispose();
            UnregisterHotKey(win.Handle, HK_TOGGLE);
            UnregisterHotKey(win.Handle, HK_QUIT);
            win.DestroyHandle();
            Log("Taskbar restored. Bye.");
        }
    }
}
'@

Add-Type -TypeDefinition $src -ReferencedAssemblies System.Windows.Forms, System.Drawing

if ($Restore) {
    [TaskbarGuard]::ShowAll()
    Write-Host "Taskbar restored ($([TaskbarGuard]::CountTaskbars()) taskbar window(s))."
    return
}

[TaskbarGuard]::Run($Games)

# Taskbar Guard

A tiny Windows tray app that stops the **auto-hide taskbar from popping up while you're gaming**.

If you keep the taskbar on auto-hide and play games in a borderless window (for example with
Windowed Borderless Gaming on an ultrawide monitor), touching the bottom edge of the screen slides the
taskbar up. In a shooter you look down too far, in an RTS you click near the bottom, and suddenly
you've clicked the taskbar and the game loses focus.

Taskbar Guard hides the taskbar completely while a game has focus, so the screen edge does nothing.
The **Windows key still opens Start**, and the taskbar comes back with it. Alt-tab out of the game and
the taskbar behaves normally again.

## Automatic game detection

There is no list of games to maintain. When the focused window changes, Taskbar Guard checks, in order:

1. **Your overrides**: per-app "always hide" / "never hide" lists.
2. **Borderless full-height windows**: no title bar or frame, covers at least 90% of the monitor's height
   down to the bottom edge, and isn't a normal maximized app. This is what borderless-windowed games look like.
3. **Known games**: Windows' own list of detected games (the one Game Bar uses), plus anything installed under
   a Steam, Epic, GOG, Xbox, Riot, EA or Ubisoft games folder, when it fills the screen height.

When Start, Search or the desktop has focus, the taskbar is shown. If Explorer re-shows the taskbar on its
own while a game has focus, it is hidden again immediately.

## Usage

Run `TaskbarGuard.exe`. It lives in the system tray:

| Tray icon | Meaning |
|---|---|
| Gray | Watching for games |
| Green | Hiding the taskbar |
| Orange | Paused |

| Hotkey | Action |
|---|---|
| `Ctrl+Alt+T` | Pause / resume |
| `Ctrl+Alt+G` | Override the current app: flips it to "never" or "always"; press again for automatic |
| `Ctrl+Alt+Q` | Quit (restores the taskbar) |

Right-click the tray icon to see what it decided about the last app and why, set always/never for that app,
toggle either detection rule, open the log, or turn on **Start with Windows**.

Settings and the log are stored in `%APPDATA%\TaskbarGuard`.

If the app is ever killed while the taskbar is hidden, run `TaskbarGuard.exe --restore`
(starting the app again also restores it).

`TaskbarGuard.exe --diagnose out.txt` writes what the detector thinks of every open window, without changing anything.

## Building

No SDK needed. It builds with the C# compiler that ships with Windows (.NET Framework 4.x):

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

This produces `TaskbarGuard.exe` next to the script.

## Notes and limitations

- Assumes the taskbar is at the bottom of the screen.
- Taskbar Guard never touches the game process; it only shows and hides Explorer's taskbar windows.
- `prototype/TaskbarGuard.ps1` is the original PowerShell proof of concept (manual hotkey or a `-Games` list).

## License

MIT

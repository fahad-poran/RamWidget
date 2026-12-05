# RAM Widget

A tiny desktop widget for Windows 10/11 that lists the apps using the most RAM, with their icons, and lets you end any of them with one click. It uses only about **4–10 MB of RAM** itself.

![screenshot](screenshot.png)

### Mini view

Click the **compress button** (next to the pin) to fold the widget into a small 5-row view. Click it again to get the full widget back. The widget remembers which view you left it in.

![mini view](screenshot-compact.png)

The mini view shows the top 5 apps as icons, with their CPU and RAM. Point at a row to see the app's name in the header. The search box, column headings and Clean Cache are hidden; open the full view to use them.

## Install

Open **PowerShell** and run:

```powershell
irm https://raw.githubusercontent.com/fahad-poran/RamWidget/main/install.ps1 | iex
```

This installs it to `%LOCALAPPDATA%\RamWidget`, adds it to the Start Menu, sets it to start with Windows and launches it. No admin rights are needed. Run the same command again to update.

Or download `RamWidget.exe` from [Releases](https://github.com/fahad-poran/RamWidget/releases/latest) and double-click it.

> The exe is not code-signed, so Windows SmartScreen may say "Windows protected your PC". Click **More info → Run anyway**.

## Use

- **CPU usage** → overall CPU % next to the RAM figures, and a CPU column for every app (same per-app % as Task Manager). Click the **CPU** or **RAM** column heading to sort by it; the choice is remembered.
- **System tray icon** (blue memory icon) → left-click to show / hide the widget; hover to see RAM usage; right-click for Show/Hide, Always on top and Exit. If you hide the widget, it starts hidden in the tray next time too. On Windows 11 new tray icons go under the **^** arrow; drag it onto the taskbar to keep it visible.
- **Search box** → type part of an app's name to find any running app (not just the top ones). **Enter** opens the first match, **Esc** clears.
- **Pin icon** (top-right) → keeps the widget on top of all other windows; click again to unpin.
- **Compress button** (next to the pin) → switches to the small [mini view](#mini-view) and back. Also in the right-click and tray menus.
- **Double-click** an app's icon or name → brings its window to the front (restores it if minimized). If it has no window (e.g. hidden in the tray) it is launched again, which shows most tray apps. Console programs are never re-launched.
- **×** next to an app → turns into **End?** → click again within 3 s to end the app (all of its processes).
- **Clean Cache** → **Sure? Click** → click again to:
  - ask every running app to hand back RAM it is not actively using, and
  - delete temp files older than 24 hours from `%TEMP%`, `C:\Windows\Temp`, `CrashDumps` and the Windows web cache. Files that are in use, read-only or newer than 24 hours are left alone.
- Drag the widget anywhere; it remembers where you put it.
- Right-click for options: Always on top, number of apps (8/10/12/15), refresh rate, Start with Windows, Open Task Manager, Close.

Windows' own core processes (csrss, svchost, dwm, ...) are hidden so they can't be ended by mistake. Apps running as administrator can only be ended if the widget also runs as administrator.

Known limit: modern Store apps (Calculator, Settings) draw their windows from a separate host process, so double-clicking them shows "No window to open".

## Uninstall

```powershell
irm https://raw.githubusercontent.com/fahad-poran/RamWidget/main/uninstall.ps1 | iex
```

## Build from source

Needs nothing but Windows (it uses the C# compiler that ships with .NET Framework 4):

```powershell
.\build.ps1
```

## Why it is so light

- reads every process's memory with one `NtQuerySystemInformation` call into a reused buffer (no WMI, no perf counters)
- shows *private working set*, the same number as Task Manager
- one self-drawn window with no child controls; the right-click menu only exists while it is open
- icons and names are looked up once per app and cached

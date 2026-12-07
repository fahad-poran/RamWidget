# RAM Widget

A tiny desktop widget for Windows 10/11 that lists the apps using the most RAM, with their icons, and lets you end any of them with one click. It uses only about **3–7 MB of RAM** itself ([details](#how-much-ram-it-uses)).

![screenshot](screenshot.png)

### Mini view

Click the **compress button** (next to the pin) to fold the widget into a small view. Click it again to get the full widget back. The mini view matches the tab you are on, and the widget remembers the view and the tab you left it in.

![mini view](screenshot-compact.png)

- **RAM tab → mini app list**: the top apps as icons, with their CPU and RAM (10 by default). To choose how many, right-click the widget and pick **Apps to show in mini**: 5, 10, 15 or 20. Point at a row to see the app's name in the header.
- **Closed tab → mini closed list**: closed apps as icons with "how long ago" and a reopen button.
- **Network tab → mini speed meter**: just the download ↓ and upload ↑ speed, a Wi-Fi or LAN icon with the adapter name, and a dot:
  - green = internet works
  - yellow = connected to LAN / Wi-Fi, but no internet
  - red = not connected

  The dot uses Windows' own check (the same as the taskbar network icon), so the widget sends nothing to check it.

  ![mini speed meter](screenshot-mini-network.png)

The search box, column headings, tabs and Clean Cache are hidden in the mini view; open the full view to use them.

### Tabs: RAM, Closed, Network

The tabs are at the bottom of the full widget, left of the Clean Cache button:

- **RAM**: the app list. It lists up to 50 apps; scroll with the mouse wheel, or drag the thin scrollbar on the right, to see more than fit on screen.
- **Closed**: the last 20 apps you closed (or ended from the widget), with how long ago. Click the reopen button, or double-click the row, to start the app again. **Clear list** empties it. The list starts empty each time the widget starts.
- **Network**: whether the internet works (same dot as above), your LAN / Wi-Fi adapters with their IP address and link speed, plus live download and upload speed. Click an IP to copy it. **Public IP: click to check** looks up your internet IP once, only when you click it (it asks `api.ipify.org`). Nothing is sent anywhere otherwise. The network info is only read while this tab is open, every second by default. To change that, right-click the widget and pick **Network refresh**: 1, 2 or 3 seconds.

![Network tab](screenshot-network.png)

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
- **Mouse wheel** over the list scrolls through up to 50 apps.
- Short messages (an app was ended, an IP was copied, Clean Cache results) show for a few seconds in the header.
- Right-click for options and info: how much RAM the widget uses, Always on top, rows to show (8/10/12/15), apps to show in mini (5/10/15/20), refresh rate, network refresh (1/2/3 s), Start with Windows, Open Task Manager, Close.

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

## How much RAM it uses

Measured on Windows 11 with Task Manager's number (private working set), v1.6.0:

| View | RAM |
|---|---|
| Mini view, RAM tab | 2.6 – 3.2 MB |
| Closed tab | 3 – 4 MB |
| RAM tab (full) | 3.5 – 5 MB |
| Network tab, full or mini, 1 s refresh | 3 – 4.6 MB |
| Just after a **Public IP** check | about 6.6 MB |

It goes up and down a little as Windows hands memory back; once a minute the widget returns what it doesn't need. The right-click menu shows the current number at the top.

## Why it is so light

- reads every process's memory with one `NtQuerySystemInformation` call into a reused buffer (no WMI, no perf counters)
- shows *private working set*, the same number as Task Manager
- one self-drawn window with no child controls; the right-click menu only exists while it is open
- icons and names are looked up once per app and cached
- the network is only read while the Network tab is open; the internet dot asks Windows instead of sending anything

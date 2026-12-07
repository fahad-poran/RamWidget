// RamWidget - a tiny desktop widget that lists the apps using the most RAM
// and lets you end them with one click (click X, then "End?" to confirm).
//
// Designed to be as light as possible:
//  * reads all process memory with ONE kernel call (NtQuerySystemInformation)
//    into a reused buffer - no Process objects, no WMI, no perf counters
//  * shows "private working set" - the same number Task Manager shows
//  * one owner-drawn window, no child controls; menu is created only on right-click
//  * icons / names are looked up once per app and cached
//
// Build: run build.ps1 (uses the C# compiler that ships with Windows).

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

static class Native
{
    [DllImport("ntdll.dll")] public static extern int NtQuerySystemInformation(int cls, IntPtr buf, int len, out int retLen);
    [DllImport("kernel32.dll", SetLastError = true)] public static extern IntPtr OpenProcess(int access, bool inherit, int pid);
    [DllImport("kernel32.dll")] public static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool QueryFullProcessImageName(IntPtr h, int flags, StringBuilder sb, ref int size);
    [DllImport("kernel32.dll")] public static extern bool SetProcessWorkingSetSize(IntPtr h, IntPtr min, IntPtr max);
    [DllImport("kernel32.dll")] public static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll")] public static extern int GetCurrentProcessId();
    [DllImport("kernel32.dll")] public static extern bool ProcessIdToSessionId(int pid, out int session);
    [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
    [DllImport("user32.dll")] public static extern bool ReleaseCapture();
    [DllImport("user32.dll")] public static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, string l);
    [DllImport("user32.dll")] public static extern bool DestroyIcon(IntPtr h);
    [DllImport("kernel32.dll")] public static extern bool K32EmptyWorkingSet(IntPtr h);
    [DllImport("kernel32.dll")] public static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
    public delegate bool EnumWindowsProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumWindowsProc cb, IntPtr l);
    [DllImport("user32.dll")] public static extern int GetWindowThreadProcessId(IntPtr h, out int pid);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] public static extern IntPtr GetWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] public static extern int GetWindowTextLength(IntPtr h);
    [DllImport("user32.dll")] public static extern int GetWindowLong(IntPtr h, int idx);
    [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(IntPtr h, int attr, out int val, int size);
    [DllImport("dwmapi.dll")] public static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int val, int size);

    [StructLayout(LayoutKind.Sequential)]
    public struct MEMSTAT
    {
        public uint dwLength, dwMemoryLoad;
        public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile,
                     ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
    }
    [DllImport("kernel32.dll")] public static extern bool GlobalMemoryStatusEx(ref MEMSTAT m);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct SHFILEINFO
    {
        public IntPtr hIcon; public int iIcon; public uint attr;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string name;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string type;
    }
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr SHGetFileInfo(string path, uint attr, ref SHFILEINFO sfi, uint size, uint flags);
}

class Entry
{
    public string Key;        // e.g. "chrome.exe"
    public string Display;    // e.g. "Google Chrome"
    public Bitmap Icon;
    public string ExePath;    // full path of the exe, if readable
    public long Bytes;        // summed private working set of all its processes
    public double Cpu;        // summed CPU % of all its processes
    public int Count;         // number of processes
    public int Pid;           // one pid, used to find the exe path
    public bool Resolved;
    public bool Console;      // console program (never re-launched)
    public bool HadWindow;    // showed a normal window at some point (or was ended from the widget)
    public int Idle;          // ticks since last seen
}

// an app that was running and has closed (Closed tab)
class Closed
{
    public string Key, Display, ExePath;
    public Bitmap Icon;       // own copy, so it outlives the Entry
    public DateTime When;
}

// one network adapter (Network tab)
class NetRow
{
    public string Name, Ip;
    public long Speed;        // link speed, bits per second
    public bool Wifi, Wired;
}

class Widget : Form
{
    // ---- look ----
    static readonly Color Bg = Color.FromArgb(28, 29, 35);
    static readonly Color Fg = Color.FromArgb(235, 236, 240);
    static readonly Color Dim = Color.FromArgb(140, 144, 156);
    static readonly Color Faint = Color.FromArgb(85, 88, 98);
    static readonly Color SearchBg = Color.FromArgb(44, 46, 55);
    static readonly SolidBrush BSearch = new SolidBrush(Color.FromArgb(44, 46, 55));
    static readonly Color Hot = Color.FromArgb(255, 122, 122);
    static readonly Color Warm = Color.FromArgb(255, 193, 77);
    static readonly SolidBrush BHover = new SolidBrush(Color.FromArgb(40, 42, 50));
    static readonly SolidBrush BTrack = new SolidBrush(Color.FromArgb(50, 52, 62));
    static readonly SolidBrush BBlue = new SolidBrush(Color.FromArgb(76, 141, 246));
    static readonly SolidBrush BAmber = new SolidBrush(Color.FromArgb(245, 166, 35));
    static readonly SolidBrush BRed = new SolidBrush(Color.FromArgb(229, 72, 77));
    static readonly SolidBrush BRowBar = new SolidBrush(Color.FromArgb(110, 76, 141, 246));
    static readonly SolidBrush BBtn = new SolidBrush(Color.FromArgb(58, 60, 70));
    static readonly Pen PLine = new Pen(Color.FromArgb(45, 47, 56));

    // processes that are part of Windows itself - never shown
    static readonly HashSet<string> Hidden = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
        "System", "Idle", "Registry", "Memory Compression", "Secure System", "smss.exe", "csrss.exe",
        "wininit.exe", "winlogon.exe", "services.exe", "lsass.exe", "LsaIso.exe", "svchost.exe",
        "dwm.exe", "fontdrvhost.exe", "sihost.exe", "conhost.exe"
    };

    const string RegPath = @"Software\RamWidget";
    const string RunPath = @"Software\Microsoft\Windows\CurrentVersion\Run";

    float s;
    int pad, rowH, headH, footH, iconSz, btnSz;
    Font fName, fSmall, fHead, fBtn, fIcon;
    TextBox search;
    int W;                    // widget width in pixels
    bool sortCpu;
    int ticks;
    double sysCpu;
    long lastStamp, sysIdle, sysTotal;
    Dictionary<int, long> prevCpu = new Dictionary<int, long>(), curCpu = new Dictionary<int, long>();
    NotifyIcon tray; Icon trayIcon; bool startHidden;
    bool hoverPin;
    bool compact, hoverCompress;   // compressed: narrow, icons only, no search / tabs / footer
    int miniRows = 10;             // apps shown in the compressed widget (5 / 10 / 15 / 20)
    const int ListCap = 50;        // apps listed in the full widget (scroll to see them)
    const int ClosedCap = 20;      // apps kept in the Closed tab

    // scrolling (full widget)
    int scroll;                    // first visible row
    bool dragThumb; int dragOffY;

    // tabs: 0 = RAM, 1 = Closed, 2 = Network (always starts on RAM)
    int tab, hoverTab = -1;
    static readonly string[] TabNames = { "RAM", "Closed", "Network" };

    // Closed tab
    readonly List<Closed> closed = new List<Closed>();
    readonly HashSet<int> winPids = new HashSet<int>();
    Native.EnumWindowsProc winCb;
    static readonly string WinDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd('\\') + "\\";

    // Network tab (only sampled while it is open)
    readonly List<NetRow> nets = new List<NetRow>(4);
    long netRx, netTx, netStamp;
    double netDown = -1, netUp = -1;
    string publicIp; bool ipChecking;
    int netState;                  // 0 = not connected, 1 = connected without internet, 2 = internet
    object nlm; bool nlmFailed;    // Windows Network List Manager (same check as the taskbar icon)
    int hoverNet = -1;             // adapter row, -2 = public IP row
    bool hoverIpBtn;

    int maxRows = 12, interval = 3000;
    int netInterval = 1000;        // Network tab refresh (1 / 2 / 3 s), its own timer
    System.Windows.Forms.Timer netTimer;
    bool onTop;

    readonly Dictionary<string, Entry> map = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
    readonly List<Entry> top = new List<Entry>(16);
    readonly List<string> stale = new List<string>();
    IntPtr buf; int bufLen = 1 << 19;
    int myPid, mySession; long selfBytes;
    Native.MEMSTAT mem;
    System.Windows.Forms.Timer timer;
    Bitmap defIcon;

    int hover = -1; bool hoverBtn;
    string armedKey; DateTime armedUntil;
    string status; DateTime statusUntil;
    bool hoverClean, cleanArmed, cleaning; DateTime cleanUntil;
    Point pressAt; bool pressed;

    int S(int v) { return (int)Math.Round(v * s); }

    public Widget()
    {
        Text = "RAM Widget";
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        MaximizeBox = false;
        StartPosition = FormStartPosition.Manual;
        BackColor = Bg;
        Opacity = 0.95;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);

        using (Graphics g = CreateGraphics()) s = g.DpiX / 96f;
        pad = S(12); rowH = S(26); headH = S(108); W = S(310); footH = S(32); iconSz = S(16); btnSz = S(20);
        fName = new Font("Segoe UI", 9f);
        fSmall = new Font("Segoe UI", 8f);
        fHead = new Font("Segoe UI Semibold", 10f);
        fBtn = new Font("Segoe UI", 10f);
        fIcon = new Font("Segoe Fluent Icons", 10f);
        if (fIcon.Name != "Segoe Fluent Icons") { fIcon.Dispose(); fIcon = new Font("Segoe MDL2 Assets", 10f); }

        // search box (the only child control)
        search = new TextBox();
        search.BorderStyle = BorderStyle.None;
        search.BackColor = SearchBg;
        search.ForeColor = Fg;
        search.Font = fName;
        Rectangle sr = SearchRect();
        int sx = sr.X + S(28);
        search.SetBounds(sx, sr.Y + (sr.Height - search.PreferredHeight) / 2, sr.Right - S(8) - sx, search.PreferredHeight);
        search.TextChanged += delegate { hover = -1; scroll = 0; Sample(); FitHeight(); Invalidate(); BeginInvoke((MethodInvoker)Trim); };
        search.KeyDown += delegate (object o, KeyEventArgs ke)
        {
            if (ke.KeyCode == Keys.Enter) { ke.SuppressKeyPress = true; if (top.Count > 0) OpenApp(top[0]); }
            else if (ke.KeyCode == Keys.Escape) { ke.SuppressKeyPress = true; search.Text = ""; ActiveControl = null; }
        };
        Controls.Add(search);

        using (Icon ic = new Icon(SystemIcons.Application, iconSz, iconSz))
            defIcon = new Bitmap(ic.ToBitmap(), iconSz, iconSz);

        winCb = WinCallback;
        myPid = Native.GetCurrentProcessId();
        Native.ProcessIdToSessionId(myPid, out mySession);
        buf = Marshal.AllocHGlobal(bufLen);
        mem.dwLength = (uint)Marshal.SizeOf(typeof(Native.MEMSTAT));

        LoadSettings();
        search.Visible = !compact && tab == 0;
        if (tab == 2) SampleNet();
        TopMost = onTop;
        Sample();
        FitHeight();

        timer = new System.Windows.Forms.Timer();
        timer.Interval = interval;
        timer.Tick += delegate
        {
            if (Visible) { Sample(); FitHeight(); Invalidate(); }
            else { Native.GlobalMemoryStatusEx(ref mem); SampleSysCpu(); } // hidden: only keep the tray tooltip fresh
            UpdateTrayText();
            // every ~minute: clear short-lived garbage and give the pages back to Windows
            if (++ticks * interval >= 60000) { ticks = 0; Trim(); }
        };
        CreateTray();
        timer.Start();

        // network speed has its own, faster timer; it only runs while the Network tab is shown
        netTimer = new System.Windows.Forms.Timer();
        netTimer.Interval = netInterval;
        netTimer.Tick += delegate { if (Visible && tab == 2) { SampleNet(); Invalidate(); } else netTimer.Stop(); };
        UpdateNetTimer();
    }

    protected override CreateParams CreateParams
    {
        get { CreateParams cp = base.CreateParams; cp.ExStyle |= 0x80; /* WS_EX_TOOLWINDOW: no Alt+Tab */ return cp; }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        int round = 2; // Windows 11 rounded corners
        try { Native.DwmSetWindowAttribute(Handle, 33, ref round, 4); } catch { }
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        ActiveControl = null;
        Native.SendMessage(search.Handle, 0x1501 /* EM_SETCUEBANNER */, (IntPtr)1, "Search running apps");
        BeginInvoke((MethodInvoker)Trim);
    }

    // Give back start-up memory to Windows (loading WinForms touches a lot of pages once).
    static void Trim()
    {
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        Native.SetProcessWorkingSetSize(Native.GetCurrentProcess(), (IntPtr)(-1), (IntPtr)(-1));
    }

    // ------------------------------------------------------------------ data
    void Sample()
    {
        Native.GlobalMemoryStatusEx(ref mem);
        SampleSysCpu();

        // elapsed time since the last CPU sample, in 100 ns units
        long now = Stopwatch.GetTimestamp();
        double elapsed = lastStamp == 0 ? 0 : (now - lastStamp) * 1e7 / Stopwatch.Frequency;
        // extra refreshes (search, end task) come too soon to measure CPU well: keep the last values
        bool cpuFresh = lastStamp == 0 || elapsed >= 8e6;
        if (cpuFresh) { lastStamp = now; curCpu.Clear(); }
        double cpuScale = elapsed > 0 ? 100.0 / (elapsed * Environment.ProcessorCount) : 0;

        int ret, st;
        while ((st = Native.NtQuerySystemInformation(5, buf, bufLen, out ret)) == unchecked((int)0xC0000004))
        {
            Marshal.FreeHGlobal(buf);
            bufLen = Math.Max(ret + 65536, bufLen * 2);
            buf = Marshal.AllocHGlobal(bufLen);
        }
        if (st != 0) return;

        foreach (Entry en in map.Values) { en.Bytes = 0; en.Count = 0; if (cpuFresh) en.Cpu = 0; }

        // which processes show a normal window (used to tell real apps from background helpers)
        if (cpuFresh) { winPids.Clear(); Native.EnumWindows(winCb, IntPtr.Zero); }

        // SYSTEM_PROCESS_INFORMATION (x64 layout)
        long off = 0;
        while (true)
        {
            IntPtr p = new IntPtr(buf.ToInt64() + off);
            long priv = Marshal.ReadInt64(p, 8);           // WorkingSetPrivateSize
            int nameLen = (ushort)Marshal.ReadInt16(p, 56); // ImageName.Length (bytes)
            IntPtr nameBuf = Marshal.ReadIntPtr(p, 64);     // ImageName.Buffer
            int pid = (int)Marshal.ReadInt64(p, 80);        // UniqueProcessId
            int sess = Marshal.ReadInt32(p, 100);           // SessionId
            long cpuT = 0, prevT;
            if (cpuFresh)
            {
                cpuT = Marshal.ReadInt64(p, 40) + Marshal.ReadInt64(p, 48); // UserTime + KernelTime
                curCpu[pid] = cpuT;
            }

            if (pid == myPid) selfBytes = priv;
            else if (nameLen > 0 && sess == mySession)
            {
                string name = Marshal.PtrToStringUni(nameBuf, nameLen / 2);
                Entry en;
                bool back = false;
                if (!map.TryGetValue(name, out en)) { en = new Entry(); en.Key = name; map[name] = en; back = true; }
                else if (en.Idle > 0) back = true;
                if (back && closed.Count > 0) RemoveClosed(name); // running again
                en.Bytes += priv; en.Count++; en.Pid = pid; en.Idle = 0;
                if (winPids.Contains(pid)) en.HadWindow = true;
                if (cpuFresh && cpuScale > 0 && prevCpu.TryGetValue(pid, out prevT) && cpuT >= prevT)
                    en.Cpu += (cpuT - prevT) * cpuScale;
            }

            int next = Marshal.ReadInt32(p, 0);
            if (next == 0) break;
            off += next;
        }
        if (cpuFresh) { Dictionary<int, long> t = prevCpu; prevCpu = curCpu; curCpu = t; }

        top.Clear();
        string q = search == null ? "" : search.Text.Trim();
        stale.Clear();
        foreach (Entry en in map.Values)
        {
            if (en.Count == 0)
            {
                if (en.Idle == 0) NoteClosed(en); // just closed
                if (++en.Idle > 20) stale.Add(en.Key);
                continue;
            }
            if (Hidden.Contains(en.Key)) continue;
            if (en.HadWindow && !en.Resolved) Resolve(en); // so it can be reopened from the Closed tab
            if (q.Length == 0) { top.Add(en); continue; }
            if (!en.Resolved) Resolve(en); // names/icons are cached, so this happens once per app
            if (en.Key.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0 ||
                en.Display.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0) top.Add(en);
        }
        foreach (string k in stale) { Entry en = map[k]; if (en.Icon != null) en.Icon.Dispose(); map.Remove(k); }

        if (sortCpu)
            top.Sort(delegate (Entry a, Entry b) { int c = b.Cpu.CompareTo(a.Cpu); return c != 0 ? c : b.Bytes.CompareTo(a.Bytes); });
        else
            top.Sort(delegate (Entry a, Entry b) { return b.Bytes.CompareTo(a.Bytes); });
        int cap = compact ? miniRows : ListCap;
        if (top.Count > cap) top.RemoveRange(cap, top.Count - cap);
        foreach (Entry en in top) if (!en.Resolved) Resolve(en);
        ClampScroll();

        if (armedKey != null && DateTime.Now > armedUntil) armedKey = null;
        if (status != null && DateTime.Now > statusUntil) status = null;
        if (cleanArmed && DateTime.Now > cleanUntil) cleanArmed = false;
    }

    // overall CPU %: busy share of (kernel + user) time since the last call
    void SampleSysCpu()
    {
        long idle, kernel, user;
        if (!Native.GetSystemTimes(out idle, out kernel, out user)) return;
        long total = kernel + user; // kernel time includes idle time
        long dIdle = idle - sysIdle, dTotal = total - sysTotal;
        if (sysTotal != 0 && dTotal > 0) sysCpu = Math.Max(0, Math.Min(100, 100.0 * (dTotal - dIdle) / dTotal));
        sysIdle = idle; sysTotal = total;
    }

    static string FmtCpu(double c) { return c < 9.95 ? c.ToString("0.0") + "%" : c.ToString("0") + "%"; }

    // EnumWindows callback: remember processes that own a normal, visible, titled window
    bool WinCallback(IntPtr h, IntPtr l)
    {
        if (!Native.IsWindowVisible(h)) return true;
        if (Native.GetWindow(h, 4 /* GW_OWNER */) != IntPtr.Zero) return true;
        if ((Native.GetWindowLong(h, -20 /* GWL_EXSTYLE */) & 0x80 /* TOOLWINDOW */) != 0) return true;
        if (Native.GetWindowTextLength(h) == 0) return true;
        int pid; Native.GetWindowThreadProcessId(h, out pid);
        winPids.Add(pid);
        return true;
    }

    // ------------------------------------------------------------------ closed apps
    void NoteClosed(Entry en)
    {
        if (!en.Resolved || en.ExePath == null || en.Console || !en.HadWindow) return;
        if (Hidden.Contains(en.Key) || string.Equals(en.Key, "explorer.exe", StringComparison.OrdinalIgnoreCase)) return;
        if (en.ExePath.StartsWith(WinDir + "System32\\", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(en.Key, "notepad.exe", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(en.Key, "mspaint.exe", StringComparison.OrdinalIgnoreCase)) return; // Windows helpers
        RemoveClosed(en.Key);
        Closed c = new Closed();
        c.Key = en.Key; c.Display = en.Display; c.ExePath = en.ExePath; c.When = DateTime.Now;
        if (en.Icon != null) c.Icon = new Bitmap(en.Icon);
        closed.Insert(0, c);
        while (closed.Count > ClosedCap)
        {
            Closed old = closed[closed.Count - 1];
            if (old.Icon != null) old.Icon.Dispose();
            closed.RemoveAt(closed.Count - 1);
        }
    }

    void RemoveClosed(string key)
    {
        for (int i = closed.Count - 1; i >= 0; i--)
            if (string.Equals(closed[i].Key, key, StringComparison.OrdinalIgnoreCase))
            {
                if (closed[i].Icon != null) closed[i].Icon.Dispose();
                closed.RemoveAt(i);
            }
    }

    void ClearClosed()
    {
        foreach (Closed c in closed) if (c.Icon != null) c.Icon.Dispose();
        closed.Clear();
        scroll = 0;
    }

    void Reopen(Closed c)
    {
        bool ok = false;
        try { Process.Start(new ProcessStartInfo(c.ExePath) { UseShellExecute = true }); ok = true; }
        catch
        {
            // Store apps can't be started from their folder; their name (e.g. notepad.exe) usually works
            try { Process.Start(new ProcessStartInfo(c.Key) { UseShellExecute = true }); ok = true; } catch { }
        }
        status = (ok ? "Opened " : "Can't open ") + c.Display;
        if (ok) RemoveClosed(c.Key);
        statusUntil = DateTime.Now.AddSeconds(4);
        hover = -1; ClampScroll(); FitHeight(); Invalidate();
        BeginInvoke((MethodInvoker)Trim);
    }

    static string Ago(DateTime t)
    {
        TimeSpan d = DateTime.Now - t;
        if (d.TotalMinutes < 1) return "just now";
        if (d.TotalHours < 1) return (int)d.TotalMinutes + " min ago";
        if (d.TotalDays < 1) return (int)d.TotalHours + " h ago";
        return (int)d.TotalDays + " d ago";
    }

    // ------------------------------------------------------------------ list / scroll
    int ListCount() { return tab == 0 ? top.Count : tab == 1 ? closed.Count : 0; }
    int VisibleRows() { return tab == 2 ? 0 : Math.Min(ListCount(), compact ? miniRows : maxRows); }
    int BodyH() { return tab == 2 ? (compact ? 0 : NetBodyH()) : Math.Max(VisibleRows(), 1) * rowH; }

    void ClampScroll()
    {
        if (compact) { scroll = 0; return; }
        int max = Math.Max(0, ListCount() - VisibleRows());
        if (scroll > max) scroll = max;
        if (scroll < 0) scroll = 0;
    }

    Rectangle ScrollTrackRect()
    {
        if (compact || tab == 2 || ListCount() <= VisibleRows()) return Rectangle.Empty;
        return new Rectangle(W - S(6), headH, S(3), VisibleRows() * rowH);
    }

    Rectangle ScrollThumbRect()
    {
        Rectangle tr = ScrollTrackRect();
        if (tr.IsEmpty) return tr;
        int n = ListCount(), v = VisibleRows();
        int h = Math.Max(S(16), tr.Height * v / n);
        int y = tr.Y + (tr.Height - h) * scroll / Math.Max(1, n - v);
        return new Rectangle(tr.X, y, tr.Width, h);
    }

    void ScrollTo(int s0)
    {
        int old = scroll;
        scroll = s0; ClampScroll();
        if (scroll != old)
        {
            hover = RowAt(PointToClient(Cursor.Position));
            armedKey = null;
            Invalidate();
        }
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        if (compact) return;
        ScrollTo(scroll - e.Delta / 120);
    }

    // ------------------------------------------------------------------ network
    void SampleNet()
    {
        nets.Clear();
        long rx = 0, tx = 0;
        NetworkInterface[] all;
        try { all = NetworkInterface.GetAllNetworkInterfaces(); } catch { return; }
        List<NetRow> others = null;
        foreach (NetworkInterface ni in all)
        {
            try
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                NetworkInterfaceType t = ni.NetworkInterfaceType;
                if (t == NetworkInterfaceType.Loopback || t == NetworkInterfaceType.Tunnel) continue;
                IPInterfaceProperties ip = ni.GetIPProperties();
                string v4 = null;
                foreach (UnicastIPAddressInformation u in ip.UnicastAddresses)
                {
                    if (u.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    string a = u.Address.ToString();
                    if (a.StartsWith("169.254.")) continue; // link-local: no real connection
                    v4 = a; break;
                }
                if (v4 == null) continue;
                bool gw = false;
                foreach (GatewayIPAddressInformation g in ip.GatewayAddresses)
                    if (g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any)) { gw = true; break; }
                NetRow r = new NetRow(); r.Name = ni.Name; r.Ip = v4; r.Speed = ni.Speed;
                r.Wifi = t == NetworkInterfaceType.Wireless80211;
                r.Wired = t == NetworkInterfaceType.Ethernet || t == NetworkInterfaceType.GigabitEthernet || t == NetworkInterfaceType.FastEthernetT;
                if (gw)
                {
                    // adapters with a gateway carry the internet traffic
                    IPInterfaceStatistics st = ni.GetIPStatistics();
                    rx += st.BytesReceived; tx += st.BytesSent;
                    nets.Add(r);
                }
                else { if (others == null) others = new List<NetRow>(); others.Add(r); }
            }
            catch { }
        }
        bool anyGateway = nets.Count > 0;
        if (others != null) nets.AddRange(others);
        if (nets.Count > 3) nets.RemoveRange(3, nets.Count - 3);
        netState = InternetState(anyGateway);

        long now = Stopwatch.GetTimestamp();
        if (netStamp != 0)
        {
            double sec = (now - netStamp) / (double)Stopwatch.Frequency;
            if (sec > 0.2)
            {
                netDown = Math.Max(0, (rx - netRx) / sec);
                netUp = Math.Max(0, (tx - netTx) / sec);
            }
        }
        netStamp = now; netRx = rx; netTx = tx;
    }

    // asks Windows whether there is internet (no traffic from the widget); falls back to "has a gateway"
    int InternetState(bool anyGateway)
    {
        if (!nlmFailed)
        {
            try
            {
                if (nlm == null) nlm = Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("DCB00C01-570F-4A9B-8D69-199FDBA5723B")));
                int c = (int)nlm.GetType().InvokeMember("GetConnectivity", System.Reflection.BindingFlags.InvokeMethod, null, nlm, null);
                if ((c & 0x440) != 0) return 2;                       // IPv4 / IPv6 internet
                if ((c & 0x333) != 0 || anyGateway) return 1;         // local network / subnet / no traffic
                return 0;
            }
            catch { nlmFailed = true; }
        }
        return anyGateway ? 1 : 0;
    }

    // status line + adapters + speed block + public IP row
    int NetBodyH() { return (1 + Math.Max(nets.Count, 1)) * rowH + S(50) + rowH; }
    int NetSpeedY() { return headH + (1 + Math.Max(nets.Count, 1)) * rowH; }
    Rectangle NetIpRowRect() { return !compact && tab == 2 ? new Rectangle(0, NetSpeedY() + S(50), W, rowH) : Rectangle.Empty; }
    Rectangle IpBtnRect()
    {
        Rectangle r = NetIpRowRect();
        if (r.IsEmpty || publicIp == null || ipChecking) return Rectangle.Empty;
        return new Rectangle(W - pad - btnSz, r.Y + (rowH - btnSz) / 2, btnSz, btnSz);
    }

    // adapter row index, -2 = public IP row, -1 = none
    int NetAt(Point p)
    {
        if (compact || tab != 2 || p.Y < headH) return -1;
        if (NetIpRowRect().Contains(p)) return -2;
        int i = (p.Y - headH) / rowH - 1; // first line is the internet status
        return i >= 0 && i < nets.Count && p.Y < NetSpeedY() ? i : -1;
    }

    void CheckPublicIp()
    {
        if (ipChecking) return;
        ipChecking = true; Invalidate();
        Thread t = new Thread(delegate ()
        {
            string ip = null;
            try
            {
                ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072; // TLS 1.2
                HttpWebRequest rq = (HttpWebRequest)WebRequest.Create("https://api.ipify.org");
                rq.Timeout = 8000; rq.ReadWriteTimeout = 8000; rq.UserAgent = "RamWidget";
                using (WebResponse rs = rq.GetResponse())
                using (StreamReader sr = new StreamReader(rs.GetResponseStream()))
                    ip = sr.ReadToEnd().Trim();
                IPAddress parsed;
                if (!IPAddress.TryParse(ip, out parsed)) ip = null;
            }
            catch { ip = null; }
            try
            {
                BeginInvoke((MethodInvoker)delegate
                {
                    ipChecking = false;
                    if (ip != null) publicIp = ip;
                    else { status = "Public IP: no internet"; statusUntil = DateTime.Now.AddSeconds(5); }
                    Invalidate(); Trim();
                });
            }
            catch { }
        });
        t.IsBackground = true;
        t.Start();
    }

    void CopyText(string txt)
    {
        try { Clipboard.SetText(txt); status = "Copied " + txt; }
        catch { status = "Couldn't copy"; }
        statusUntil = DateTime.Now.AddSeconds(3);
        Invalidate();
    }

    static string FmtRate(double bps)
    {
        if (bps < 0) return "\u2026";
        double kb = bps / 1024;
        return kb >= 1024 ? (kb / 1024).ToString("0.0") + " MB/s" : kb.ToString("0") + " KB/s";
    }

    static string FmtLink(long bits)
    {
        if (bits <= 0) return "";
        return bits >= 1000000000L ? (bits / 1e9).ToString("0.#") + " Gbps" : (bits / 1e6).ToString("0") + " Mbps";
    }

    // ------------------------------------------------------------------ layout
    // column positions (for a row whose End button is not armed)
    int MemRight0() { return W - pad - btnSz - S(8); }
    Rectangle RamHeadRect() { return compact || tab != 0 ? Rectangle.Empty : new Rectangle(MemRight0() - S(62), S(86), S(62), S(18)); }
    Rectangle CpuHeadRect() { return compact || tab != 0 ? Rectangle.Empty : new Rectangle(MemRight0() - S(62) - S(4) - S(44), S(86), S(44), S(18)); }

    // tabs live in the footer, left of the Clean Cache / Clear list button
    Rectangle TabRect(int t)
    {
        if (compact) return Rectangle.Empty;
        int[] ws = { S(38), S(52), S(62) };
        int x = pad - S(6);
        for (int i = 0; i < t; i++) x += ws[i] + S(2);
        int fy = headH + BodyH();
        return new Rectangle(x, fy + (footH - S(24)) / 2, ws[t], S(24));
    }

    int TabAt(Point p)
    {
        for (int t = 0; t < 3; t++) if (TabRect(t).Contains(p)) return t;
        return -1;
    }

    void UpdateNetTimer()
    {
        if (netTimer == null) return;
        netTimer.Interval = netInterval;
        if (Visible && tab == 2) netTimer.Start(); else netTimer.Stop();
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        UpdateNetTimer();
    }

    void SetTab(int t)
    {
        if (t == tab || compact) return;
        tab = t;
        ActiveControl = null;
        hover = -1; hoverNet = -1; armedKey = null; cleanArmed = false; scroll = 0;
        if (tab == 2) { netStamp = 0; netDown = netUp = -1; SampleNet(); }
        else nets.Clear();
        SetDims();
        search.Visible = tab == 0;
        Sample(); FitHeight(); SaveSettings(); Invalidate();
        UpdateNetTimer();
        BeginInvoke((MethodInvoker)Trim);
    }

    // sizes for the full and the compressed widget
    void SetDims()
    {
        W = compact ? S(196) : S(310);
        if (compact) headH = tab == 2 ? S(66) : S(48);  // mini Network is only the speed meter
        else headH = tab == 0 ? S(108) : S(48);
        footH = compact ? 0 : S(32);
    }

    // the compress button: tap = small widget, tap again = full widget
    void ToggleCompress()
    {
        int right = Left + Width;
        compact = !compact;   // the tab stays: RAM, Closed and Network each have a mini view
        SetDims();
        if (compact)
        {
            ActiveControl = null;
            if (search.Text.Length > 0) search.Text = ""; // a hidden filter would only confuse
        }
        search.Visible = !compact && tab == 0;
        if (tab == 2 && nets.Count == 0) SampleNet();
        hover = -1; hoverNet = -1; armedKey = null; cleanArmed = false; scroll = 0;
        Sample(); FitHeight();
        Left = right - Width; // keep the right edge where it was
        SaveSettings();
        Invalidate();
        BeginInvoke((MethodInvoker)Trim);
    }

    void Resolve(Entry en)
    {
        en.Resolved = true;
        en.Display = en.Key.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? en.Key.Substring(0, en.Key.Length - 4) : en.Key;
        if (en.Display.Length > 0) en.Display = char.ToUpper(en.Display[0]) + en.Display.Substring(1);

        string path = null;
        IntPtr h = Native.OpenProcess(0x1000 /* QUERY_LIMITED_INFORMATION */, false, en.Pid);
        if (h != IntPtr.Zero)
        {
            StringBuilder sb = new StringBuilder(1024); int size = sb.Capacity;
            if (Native.QueryFullProcessImageName(h, 0, sb, ref size)) path = sb.ToString();
            Native.CloseHandle(h);
        }
        if (path == null) return;
        en.ExePath = path;
        en.Console = IsConsoleExe(path);

        try
        {
            string d = FileVersionInfo.GetVersionInfo(path).FileDescription;
            if (!string.IsNullOrEmpty(d) && d.Trim().Length > 1) en.Display = d.Trim();
        }
        catch { }

        Native.SHFILEINFO fi = new Native.SHFILEINFO();
        if (Native.SHGetFileInfo(path, 0, ref fi, (uint)Marshal.SizeOf(fi), 0x100 | 0x1) != IntPtr.Zero && fi.hIcon != IntPtr.Zero)
        {
            using (Icon ic = Icon.FromHandle(fi.hIcon)) en.Icon = ic.ToBitmap();
            Native.DestroyIcon(fi.hIcon);
        }
    }

    void FitHeight()
    {
        int h = headH + BodyH() + footH;
        if (ClientSize.Height != h || ClientSize.Width != W) ClientSize = new Size(W, h);
    }

    // ------------------------------------------------------------------ paint
    static string Fmt(long b)
    {
        double mb = b / 1048576.0;
        return mb >= 1024 ? (mb / 1024).ToString("0.0") + " GB" : mb.ToString("0") + " MB";
    }

    Rectangle BtnRect(int i)
    {
        bool armed = tab == 0 && armedKey != null && i < top.Count && top[i].Key == armedKey;
        int bw = armed ? S(46) : btnSz;
        int y = headH + (i - scroll) * rowH;
        return new Rectangle(ClientSize.Width - pad - bw, y + (rowH - btnSz) / 2, bw, btnSz);
    }

    static void RoundFill(Graphics g, Brush b, Rectangle r, int rad)
    {
        if (r.Width <= 0) return;
        rad = Math.Min(rad, Math.Min(r.Width, r.Height) / 2);
        if (rad < 1) { g.FillRectangle(b, r); return; }
        using (GraphicsPath gp = new GraphicsPath())
        {
            int d = rad * 2;
            gp.AddArc(r.X, r.Y, d, d, 180, 90);
            gp.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            gp.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            gp.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            gp.CloseFigure();
            g.FillPath(b, gp);
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        int w = ClientSize.Width;
        g.Clear(Bg);

        TextFormatFlags lf = TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis;
        TextFormatFlags rf = TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding;
        TextFormatFlags cf = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding;

        // header: total RAM (or a short message, or the mini speed meter)
        double total = mem.ullTotalPhys / 1073741824.0, used = (mem.ullTotalPhys - mem.ullAvailPhys) / 1073741824.0;
        Rectangle tr = new Rectangle(pad, S(8), CompressRect().Left - S(6) - pad, S(22));
        if (compact && tab == 2) PaintMiniNet(g, w, lf, cf);
        else
        {
            if (status != null)
                TextRenderer.DrawText(g, status, fSmall, tr, Warm, lf);
            else if (compact)
            {
                // one short line; while pointing at a row it names that app (names aren't drawn in rows)
                string ht;
                if (tab == 1) ht = hover >= 0 && hover < closed.Count ? closed[hover].Display : "Closed apps (" + closed.Count + ")";
                else ht = hover >= 0 && hover < top.Count ? top[hover].Display : string.Format("RAM {0}%   CPU {1:0}%", mem.dwMemoryLoad, sysCpu);
                TextRenderer.DrawText(g, ht, fName, tr, Fg, lf);
            }
            else
            {
                TextRenderer.DrawText(g, "RAM", fHead, tr, Fg, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
                TextRenderer.DrawText(g, string.Format("{0:0.0} / {1:0.0} GB  {2}%    CPU {3:0}%", used, total, mem.dwMemoryLoad, sysCpu), fSmall,
                    new Rectangle(pad, S(8), CompressRect().Left - S(8) - pad, S(22)), Dim, rf);
            }
            Rectangle bar = new Rectangle(pad, S(34), w - 2 * pad, S(6));
            RoundFill(g, BTrack, bar, S(3));
            Brush lb = mem.dwMemoryLoad >= 85 ? BRed : mem.dwMemoryLoad >= 70 ? BAmber : BBlue;
            RoundFill(g, lb, new Rectangle(bar.X, bar.Y, (int)(bar.Width * mem.dwMemoryLoad / 100.0), bar.Height), S(3));
        }

        // pin (always on top) toggle
        Rectangle pr = PinRect();
        if (onTop || hoverPin) RoundFill(g, onTop ? BBlue : BBtn, pr, S(4));
        TextRenderer.DrawText(g, onTop ? "\uE840" : "\uE718", fIcon, pr, onTop || hoverPin ? Color.White : Dim, cf);

        // compress / expand toggle, beside the pin
        Rectangle cpr = CompressRect();
        if (hoverCompress) RoundFill(g, BBtn, cpr, S(4));
        TextRenderer.DrawText(g, compact ? "\uE740" : "\uE73F", fIcon, cpr, hoverCompress ? Color.White : Dim, cf);

        if (compact && tab == 2) return; // the mini speed meter is just the header

        if (!compact && tab == 0)
        {
            // search box background + magnifier
            Rectangle sr = SearchRect();
            RoundFill(g, BSearch, sr, S(5));
            TextRenderer.DrawText(g, "\uE721", fIcon, new Rectangle(sr.X + S(6), sr.Y, S(18), sr.Height), Dim, cf);

            // column headings (click CPU / RAM to sort)
            TextFormatFlags hf = TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding;
            TextRenderer.DrawText(g, "App", fSmall, new Rectangle(pad, S(86), S(60), S(18)), Faint, hf | TextFormatFlags.Left);
            TextRenderer.DrawText(g, sortCpu ? "CPU \u25BC" : "CPU", fSmall, CpuHeadRect(), sortCpu ? Fg : Faint, hf | TextFormatFlags.Right);
            TextRenderer.DrawText(g, sortCpu ? "RAM" : "RAM \u25BC", fSmall, RamHeadRect(), sortCpu ? Faint : Fg, hf | TextFormatFlags.Right);
        }

        g.SmoothingMode = SmoothingMode.None;
        g.DrawLine(PLine, 0, headH - S(4), w, headH - S(4));
        g.SmoothingMode = SmoothingMode.AntiAlias;

        if (tab == 0) PaintRam(g, w);
        else if (tab == 1) PaintClosed(g, w, lf, rf, cf);
        else PaintNetwork(g, w, lf, rf, cf);

        // scrollbar
        Rectangle track = ScrollTrackRect();
        if (!track.IsEmpty)
        {
            g.FillRectangle(BTrack, track);
            RoundFill(g, dragThumb ? BBlue : BBtn, ScrollThumbRect(), S(1));
        }

        // footer (not in the compressed widget): tabs on the left, the action button on the right
        if (compact) return;
        int fy = headH + BodyH();
        g.SmoothingMode = SmoothingMode.None;
        g.DrawLine(PLine, 0, fy, w, fy);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        for (int t = 0; t < 3; t++)
        {
            Rectangle tb = TabRect(t);
            bool on = t == tab;
            TextRenderer.DrawText(g, TabNames[t], fSmall, tb, on || t == hoverTab ? Fg : Dim, cf);
            if (on) g.FillRectangle(BBlue, tb.X + S(6), tb.Bottom - S(2), tb.Width - S(12), S(2));
        }
        Rectangle cr = CleanRect();
        if (tab == 1)
        {
            RoundFill(g, hoverClean && closed.Count > 0 ? BBlue : BBtn, cr, S(4));
            TextRenderer.DrawText(g, "Clear list", fSmall, cr, closed.Count > 0 ? Color.White : Dim, cf);
            return;
        }
        Brush cb = cleaning ? BBtn : cleanArmed ? BRed : hoverClean ? BBlue : BBtn;
        RoundFill(g, cb, cr, S(4));
        string ct = cleaning ? "Cleaning..." : cleanArmed ? "Sure? Click" : "Clean Cache";
        TextRenderer.DrawText(g, ct, fSmall, cr, cleaning ? Dim : Color.White, cf);
    }

    void PaintRam(Graphics g, int w)
    {
        if (top.Count == 0 && search.Text.Trim().Length > 0)
            TextRenderer.DrawText(g, "No running app matches", fName, new Rectangle(pad, headH, w - 2 * pad, rowH), Dim,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);

        long maxB = top.Count > 0 ? Math.Max(1, top[0].Bytes) : 1;
        double maxC = top.Count > 0 ? Math.Max(0.1, top[0].Cpu) : 1;
        int nameX = pad + iconSz + S(8);
        int last = Math.Min(top.Count, scroll + VisibleRows());
        for (int i = scroll; i < last; i++)
        {
            Entry en = top[i];
            int y = headH + (i - scroll) * rowH;
            if (i == hover) g.FillRectangle(BHover, 0, y, w, rowH);

            g.DrawImage(en.Icon ?? defIcon, new Rectangle(pad, y + (rowH - iconSz) / 2, iconSz, iconSz));

            Rectangle br = BtnRect(i);
            bool armed = armedKey != null && en.Key == armedKey;
            int memRight = br.Left - S(8);
            int memW = S(62);
            Color mc = en.Bytes >= 1073741824L ? Hot : en.Bytes >= 524288000L ? Warm : Fg;
            TextRenderer.DrawText(g, Fmt(en.Bytes), fName, new Rectangle(memRight - memW, y, memW, rowH), mc,
                TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);

            int cpuW = S(44), cpuRight = memRight - memW - S(4);
            Color cc = en.Cpu >= 50 ? Hot : en.Cpu >= 20 ? Warm : sortCpu ? Fg : Dim;
            TextRenderer.DrawText(g, FmtCpu(en.Cpu), fName, new Rectangle(cpuRight - cpuW, y, cpuW, rowH), cc,
                TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);

            if (!compact)
            {
                string nm = en.Count > 1 ? en.Display + "  (" + en.Count + ")" : en.Display;
                TextRenderer.DrawText(g, nm, fName, new Rectangle(nameX, y, cpuRight - cpuW - S(6) - nameX, rowH), Fg,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis);
            }

            // usage bar relative to the biggest app
            int bw = (int)((memRight - nameX) * (sortCpu ? Math.Min(1.0, en.Cpu / maxC) : (double)en.Bytes / maxB));
            g.FillRectangle(BRowBar, nameX, y + rowH - S(3), Math.Max(bw, 1), Math.Max(S(2), 1));

            // end-task button
            if (armed)
            {
                RoundFill(g, BRed, br, S(4));
                TextRenderer.DrawText(g, "End?", fSmall, br, Color.White, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            }
            else
            {
                if (i == hover) RoundFill(g, hoverBtn ? BRed : BBtn, br, S(4));
                TextRenderer.DrawText(g, "\u00D7", fBtn, br, i == hover ? Color.White : Faint,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            }
        }
    }

    // the Closed list; in the mini view icons only (the header names the app you point at)
    void PaintClosed(Graphics g, int w, TextFormatFlags lf, TextFormatFlags rf, TextFormatFlags cf)
    {
        if (closed.Count == 0)
        {
            TextRenderer.DrawText(g, compact ? "None closed yet" : "No apps closed yet", fName, new Rectangle(pad, headH, w - 2 * pad, rowH), Dim, lf);
            return;
        }
        int nameX = pad + iconSz + S(8);
        int last = Math.Min(closed.Count, scroll + VisibleRows());
        for (int i = scroll; i < last; i++)
        {
            Closed c = closed[i];
            int y = headH + (i - scroll) * rowH;
            if (i == hover) g.FillRectangle(BHover, 0, y, w, rowH);
            g.DrawImage(c.Icon ?? defIcon, new Rectangle(pad, y + (rowH - iconSz) / 2, iconSz, iconSz));

            Rectangle br = BtnRect(i);
            int agoW = S(70), agoRight = br.Left - S(8);
            TextRenderer.DrawText(g, Ago(c.When), fSmall, new Rectangle(agoRight - agoW, y, agoW, rowH), Dim, rf);
            if (!compact)
                TextRenderer.DrawText(g, c.Display, fName, new Rectangle(nameX, y, agoRight - agoW - S(6) - nameX, rowH), Fg, lf);

            // reopen button
            if (i == hover) RoundFill(g, hoverBtn ? BBlue : BBtn, br, S(4));
            TextRenderer.DrawText(g, "\uE72C", fIcon, br, i == hover ? Color.White : Faint, cf);
        }
    }

    static readonly SolidBrush BGreen = new SolidBrush(Color.FromArgb(46, 204, 113));
    Brush StateBrush() { return netState == 2 ? BGreen : netState == 1 ? (Brush)BAmber : BRed; }
    string StateText() { return netState == 2 ? "Internet connected" : netState == 1 ? "Connected, no internet" : "Not connected"; }

    // Wi-Fi, Ethernet or a globe for anything else
    static string NetGlyph(NetRow n)
    {
        if (n == null) return "\uE774";
        return n.Wifi ? "\uE701" : n.Wired ? "\uE839" : "\uE774";
    }

    void PaintNetwork(Graphics g, int w, TextFormatFlags lf, TextFormatFlags rf, TextFormatFlags cf)
    {
        // first line: internet status
        int d = S(8);
        g.FillEllipse(StateBrush(), pad, headH + (rowH - d) / 2, d, d);
        TextRenderer.DrawText(g, StateText(), fName, new Rectangle(pad + S(16), headH, w - 2 * pad - S(16), rowH), Fg, lf);

        // one line per adapter: icon + name, IPv4 (click to copy), link speed
        int ay = headH + rowH;
        if (nets.Count == 0)
            TextRenderer.DrawText(g, "No network adapter", fName, new Rectangle(pad, ay, w - 2 * pad, rowH), Dim, lf);
        for (int i = 0; i < nets.Count; i++)
        {
            NetRow n = nets[i];
            int y = ay + i * rowH;
            if (i == hoverNet) g.FillRectangle(BHover, 0, y, w, rowH);
            TextRenderer.DrawText(g, NetGlyph(n), fIcon, new Rectangle(pad, y, S(16), rowH), Dim, cf);
            TextRenderer.DrawText(g, n.Name, fSmall, new Rectangle(pad + S(20), y, S(66), rowH), Dim, lf);
            TextRenderer.DrawText(g, n.Ip, fName, new Rectangle(pad + S(88), y, S(118), rowH), Fg, lf);
            TextRenderer.DrawText(g, FmtLink(n.Speed), fSmall, new Rectangle(w - pad - S(70), y, S(70), rowH), Dim, rf);
        }

        // live speed
        int sy = NetSpeedY();
        int half = (w - 2 * pad) / 2;
        TextRenderer.DrawText(g, "\u2193 Download", fSmall, new Rectangle(pad, sy + S(4), half, S(16)), Dim, lf);
        TextRenderer.DrawText(g, FmtRate(netDown), fHead, new Rectangle(pad, sy + S(20), half, S(24)), Fg, lf);
        TextRenderer.DrawText(g, "\u2191 Upload", fSmall, new Rectangle(pad + half, sy + S(4), half, S(16)), Dim, lf);
        TextRenderer.DrawText(g, FmtRate(netUp), fHead, new Rectangle(pad + half, sy + S(20), half, S(24)), Fg, lf);

        // public IP: checked only when clicked
        Rectangle ir = NetIpRowRect();
        g.SmoothingMode = SmoothingMode.None;
        g.DrawLine(PLine, 0, ir.Y, w, ir.Y);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        if (hoverNet == -2 && !hoverIpBtn) g.FillRectangle(BHover, ir);
        TextRenderer.DrawText(g, "Public IP", fSmall, new Rectangle(pad, ir.Y, S(84), rowH), Dim, lf);
        string pv = ipChecking ? "checking\u2026" : publicIp ?? "click to check";
        TextRenderer.DrawText(g, pv, fName, new Rectangle(pad + S(88), ir.Y, S(150), rowH),
            publicIp != null && !ipChecking ? Fg : Color.FromArgb(120, 170, 250), lf);
        Rectangle ib = IpBtnRect();
        if (!ib.IsEmpty)
        {
            if (hoverIpBtn) RoundFill(g, BBtn, ib, S(4));
            TextRenderer.DrawText(g, "\uE72C", fIcon, ib, hoverIpBtn ? Color.White : Faint, cf);
        }
    }

    // mini speed meter: status dot + connection icon + adapter name, then download / upload
    void PaintMiniNet(Graphics g, int w, TextFormatFlags lf, TextFormatFlags cf)
    {
        NetRow n = nets.Count > 0 ? nets[0] : null;
        int d = S(8);
        g.FillEllipse(StateBrush(), pad, S(8) + (S(22) - d) / 2, d, d);
        TextRenderer.DrawText(g, NetGlyph(n), fIcon, new Rectangle(pad + S(14), S(8), S(18), S(22)), Fg, cf);
        string name = status ?? (n != null ? n.Name : "Not connected");
        TextRenderer.DrawText(g, name, fSmall, new Rectangle(pad + S(36), S(8), CompressRect().Left - S(6) - pad - S(36), S(22)),
            status != null ? Warm : Dim, lf);
        int half = (w - 2 * pad) / 2;
        TextRenderer.DrawText(g, "\u2193 " + FmtRate(netDown), fHead, new Rectangle(pad, S(34), half, S(26)), Fg, lf);
        TextRenderer.DrawText(g, "\u2191 " + FmtRate(netUp), fHead, new Rectangle(pad + half, S(34), half, S(26)), Fg, lf);
    }

    Rectangle PinRect() { return new Rectangle(W - pad - S(22), S(8), S(22), S(22)); }
    Rectangle CompressRect() { return new Rectangle(PinRect().Left - S(4) - S(22), S(8), S(22), S(22)); }
    Rectangle SearchRect() { return compact || tab != 0 ? Rectangle.Empty : new Rectangle(pad, S(50), W - 2 * pad, S(28)); }

    void TogglePin() { onTop = !onTop; TopMost = onTop; SaveSettings(); Invalidate(); }

    // ------------------------------------------------------------------ system tray
    void CreateTray()
    {
        int sz = SystemInformation.SmallIconSize.Width;
        using (Bitmap b = new Bitmap(sz, sz))
        {
            using (Graphics g = Graphics.FromImage(b))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                RoundFill(g, BBlue, new Rectangle(0, 0, sz - 1, sz - 1), sz / 4);
                // three white "memory bars" of different heights
                int bw = Math.Max(2, sz / 6), gap = Math.Max(1, sz / 10), x = (sz - (3 * bw + 2 * gap)) / 2;
                int[] hs = { sz * 4 / 10, sz * 6 / 10, sz * 3 / 10 };
                for (int i = 0; i < 3; i++)
                    g.FillRectangle(Brushes.White, x + i * (bw + gap), sz - sz / 5 - hs[i], bw, hs[i]);
            }
            trayIcon = Icon.FromHandle(b.GetHicon());
        }
        tray = new NotifyIcon();
        tray.Icon = trayIcon;
        tray.MouseClick += delegate (object o, MouseEventArgs me) { if (me.Button == MouseButtons.Left) ToggleVisible(); };
        // build the menu only when it is needed
        tray.MouseDown += delegate (object o, MouseEventArgs me) { if (me.Button == MouseButtons.Right) tray.ContextMenuStrip = BuildTrayMenu(); };
        UpdateTrayText();
        tray.Visible = true;
    }

    ContextMenuStrip BuildTrayMenu()
    {
        ContextMenuStrip m = new ContextMenuStrip();
        ToolStripMenuItem show = new ToolStripMenuItem(Visible ? "Hide widget" : "Show widget");
        show.Font = new Font(show.Font, FontStyle.Bold);
        show.Click += delegate { ToggleVisible(); };
        m.Items.Add(show);
        ToolStripMenuItem pin = new ToolStripMenuItem("Always on top");
        pin.Checked = onTop;
        pin.Click += delegate { TogglePin(); };
        m.Items.Add(pin);
        ToolStripMenuItem cmp = new ToolStripMenuItem("Compress");
        cmp.Checked = compact;
        cmp.Click += delegate { ToggleCompress(); };
        m.Items.Add(cmp);
        m.Items.Add(new ToolStripSeparator());
        ToolStripMenuItem exit = new ToolStripMenuItem("Exit");
        exit.Click += delegate { Close(); };
        m.Items.Add(exit);
        m.Closed += delegate
        {
            BeginInvoke((MethodInvoker)delegate { if (tray != null) tray.ContextMenuStrip = null; m.Dispose(); Trim(); });
        };
        return m;
    }

    void UpdateTrayText()
    {
        if (tray == null) return;
        double total = mem.ullTotalPhys / 1073741824.0, used = (mem.ullTotalPhys - mem.ullAvailPhys) / 1073741824.0;
        tray.Text = string.Format("RAM {0}%  ({1:0.0} / {2:0.0} GB)   CPU {3:0}%", mem.dwMemoryLoad, used, total, sysCpu);
    }

    void ToggleVisible()
    {
        if (Visible) Hide();
        else
        {
            Sample(); FitHeight();
            Show(); TopMost = onTop; Activate();
            Invalidate();
        }
        SaveSettings();
        BeginInvoke((MethodInvoker)Trim);
    }

    // start hidden in the tray if it was hidden when last closed
    protected override void SetVisibleCore(bool value)
    {
        if (startHidden && !IsHandleCreated) { startHidden = false; CreateHandle(); value = false; }
        base.SetVisibleCore(value);
    }

    Rectangle CleanRect()
    {
        if (compact) return Rectangle.Empty;
        int fy = headH + BodyH();
        int bw = S(92), bh = S(20);
        return new Rectangle(ClientSize.Width - pad - bw, fy + (footH - bh) / 2, bw, bh);
    }

    // ------------------------------------------------------------------ mouse
    // index into the current list (top or closed), or -1
    int RowAt(Point p)
    {
        if (p.Y < headH || tab == 2) return -1;
        int k = (p.Y - headH) / rowH;
        if (k >= VisibleRows()) return -1;
        int i = scroll + k;
        return i < ListCount() ? i : -1;
    }

    // a little wider than the drawn bar, so it is easy to grab
    Rectangle ScrollHitRect()
    {
        Rectangle tr = ScrollTrackRect();
        return tr.IsEmpty ? tr : new Rectangle(W - S(10), tr.Y, S(10), tr.Height);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (dragThumb)
        {
            Rectangle tr = ScrollTrackRect(), th = ScrollThumbRect();
            int room = tr.Height - th.Height, n = ListCount() - VisibleRows();
            if (room > 0 && n > 0)
                ScrollTo((int)Math.Round((double)(e.Y - dragOffY - tr.Y) * n / room));
            return;
        }
        bool overBar = ScrollHitRect().Contains(e.Location);
        int r = overBar ? -1 : RowAt(e.Location);
        bool hb = r >= 0 && BtnRect(r).Contains(e.Location);
        bool hc = CleanRect().Contains(e.Location);
        bool hp = PinRect().Contains(e.Location);
        bool hk = CompressRect().Contains(e.Location);
        int ht = TabAt(e.Location);
        int hn = NetAt(e.Location);
        bool hib = IpBtnRect().Contains(e.Location);
        if (hk != hoverCompress || ht != hoverTab || hn != hoverNet || hib != hoverIpBtn)
        { hoverCompress = hk; hoverTab = ht; hoverNet = hn; hoverIpBtn = hib; Invalidate(); }
        if (pressed && e.Button == MouseButtons.Left &&
            (Math.Abs(e.X - pressAt.X) > SystemInformation.DragSize.Width || Math.Abs(e.Y - pressAt.Y) > SystemInformation.DragSize.Height))
        {
            pressed = false;
            Native.ReleaseCapture();
            Native.SendMessage(Handle, 0xA1 /* WM_NCLBUTTONDOWN */, (IntPtr)2 /* HTCAPTION */, IntPtr.Zero);
            return;
        }
        if (r != hover || hb != hoverBtn || hc != hoverClean || hp != hoverPin) { hover = r; hoverBtn = hb; hoverClean = hc; hoverPin = hp; Invalidate(); }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (dragThumb) return;
        if (hover != -1 || hoverClean || hoverPin || hoverCompress || hoverTab != -1 || hoverNet != -1 || hoverIpBtn)
        {
            hover = -1; hoverBtn = false; hoverClean = false; hoverPin = false; hoverCompress = false;
            hoverTab = -1; hoverNet = -1; hoverIpBtn = false;
            Invalidate();
        }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button == MouseButtons.Right) { ShowMenu(e.Location); return; }
        if (e.Button != MouseButtons.Left) return;

        if (PinRect().Contains(e.Location)) { TogglePin(); return; }
        if (CompressRect().Contains(e.Location)) { ToggleCompress(); return; }
        int t = TabAt(e.Location);
        if (t >= 0) { SetTab(t); return; }
        if (ScrollHitRect().Contains(e.Location))
        {
            Rectangle th = ScrollThumbRect();
            if (e.Y < th.Y || e.Y >= th.Bottom)
            {
                // click on the track: jump so the thumb is centred under the mouse
                Rectangle tr = ScrollTrackRect();
                int room = tr.Height - th.Height, n = ListCount() - VisibleRows();
                if (room > 0) ScrollTo((int)Math.Round((double)(e.Y - th.Height / 2 - tr.Y) * n / room));
                th = ScrollThumbRect();
            }
            dragThumb = true; dragOffY = e.Y - th.Y;
            Invalidate();
            return;
        }
        if (CpuHeadRect().Contains(e.Location) || RamHeadRect().Contains(e.Location))
        {
            bool cpu = CpuHeadRect().Contains(e.Location);
            if (cpu != sortCpu) { sortCpu = cpu; scroll = 0; SaveSettings(); Sample(); FitHeight(); Invalidate(); }
            return;
        }
        if (SearchRect().Contains(e.Location)) { search.Focus(); return; }
        if (CleanRect().Contains(e.Location))
        {
            if (tab == 1)
            {
                if (closed.Count > 0) { ClearClosed(); hover = -1; FitHeight(); Invalidate(); BeginInvoke((MethodInvoker)Trim); }
                return;
            }
            if (cleaning) return;
            if (cleanArmed) StartClean();
            else { cleanArmed = true; cleanUntil = DateTime.Now.AddSeconds(3); }
            Invalidate();
            return;
        }
        cleanArmed = false;

        if (tab == 2)
        {
            int n = NetAt(e.Location);
            if (n >= 0) { CopyText(nets[n].Ip); return; }
            if (n == -2)
            {
                if (IpBtnRect().Contains(e.Location) || publicIp == null) CheckPublicIp();
                else CopyText(publicIp);
                return;
            }
            pressed = true; pressAt = e.Location;
            return;
        }

        int r = RowAt(e.Location);
        if (tab == 1)
        {
            if (r >= 0 && (BtnRect(r).Contains(e.Location) || e.Clicks == 2)) { pressed = false; Reopen(closed[r]); return; }
            pressed = true; pressAt = e.Location;
            return;
        }

        if (r >= 0 && BtnRect(r).Contains(e.Location))
        {
            Entry en = top[r];
            if (armedKey == en.Key) { armedKey = null; EndApp(en); }
            else { armedKey = en.Key; armedUntil = DateTime.Now.AddSeconds(3); }
            Invalidate();
            return;
        }
        if (armedKey != null) { armedKey = null; Invalidate(); }
        if (r >= 0 && e.Clicks == 2) { pressed = false; OpenApp(top[r]); BeginInvoke((MethodInvoker)Trim); return; }
        // otherwise: drag the widget once the mouse moves a few pixels
        pressed = true; pressAt = e.Location;
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        pressed = false;
        if (dragThumb) { dragThumb = false; Invalidate(); }
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0xA3 /* WM_NCLBUTTONDBLCLK: never maximize */) return;
        base.WndProc(ref m);
    }

    // ------------------------------------------------------------------ open app
    void OpenApp(Entry en)
    {
        string name = en.Key.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? en.Key.Substring(0, en.Key.Length - 4) : en.Key;
        HashSet<int> pids = new HashSet<int>();
        foreach (Process p in Process.GetProcessesByName(name))
        {
            try { if (p.SessionId == mySession) pids.Add(p.Id); } catch { }
            finally { p.Dispose(); }
        }

        IntPtr found = IntPtr.Zero;
        Native.EnumWindows(delegate (IntPtr h, IntPtr l)
        {
            int pid;
            Native.GetWindowThreadProcessId(h, out pid);
            if (!pids.Contains(pid) || !Native.IsWindowVisible(h)) return true;
            if (Native.GetWindow(h, 4 /* GW_OWNER */) != IntPtr.Zero) return true;
            if (Native.GetWindowTextLength(h) == 0) return true;
            if ((Native.GetWindowLong(h, -20 /* GWL_EXSTYLE */) & 0x80 /* TOOLWINDOW */) != 0) return true;
            int cloaked = 0;
            try { Native.DwmGetWindowAttribute(h, 14 /* DWMWA_CLOAKED */, out cloaked, 4); } catch { }
            if (cloaked != 0) return true;
            found = h;
            return false; // EnumWindows goes front-to-back, so this is the most recent window
        }, IntPtr.Zero);

        if (found != IntPtr.Zero)
        {
            if (Native.IsIconic(found)) Native.ShowWindow(found, 9 /* SW_RESTORE */);
            Native.SetForegroundWindow(found);
            return;
        }

        // no window (e.g. hidden in the tray): launching it again shows most such apps
        if (en.ExePath != null && !IsConsoleExe(en.ExePath))
        {
            try { Process.Start(new ProcessStartInfo(en.ExePath) { UseShellExecute = true }); return; }
            catch { }
        }
        status = "No window to open for " + en.Display;
        statusUntil = DateTime.Now.AddSeconds(4);
        Invalidate();
    }

    // reads the PE header: subsystem 3 = console program (never re-launched)
    static bool IsConsoleExe(string path)
    {
        try
        {
            using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (BinaryReader br = new BinaryReader(fs))
            {
                fs.Position = 0x3C;
                int pe = br.ReadInt32();
                fs.Position = pe + 0x5C;
                return br.ReadUInt16() == 3;
            }
        }
        catch { return true; } // unsure -> don't launch
    }

    protected override void OnResizeEnd(EventArgs e) { base.OnResizeEnd(e); SaveSettings(); }

    void EndApp(Entry en)
    {
        string name = en.Key.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? en.Key.Substring(0, en.Key.Length - 4) : en.Key;
        int ok = 0, fail = 0;
        en.HadWindow = true; // ended from here: show it in the Closed tab so it can be reopened
        foreach (Process p in Process.GetProcessesByName(name))
        {
            try { if (p.SessionId == mySession) { p.Kill(); ok++; } }
            catch { fail++; }
            finally { p.Dispose(); }
        }
        status = fail == 0 ? "Ended " + en.Display : ok + " ended, " + fail + " denied (needs admin)";
        statusUntil = DateTime.Now.AddSeconds(5);
        Thread.Sleep(150);
        Sample(); FitHeight(); Invalidate();
        BeginInvoke((MethodInvoker)Trim);
    }

    // ------------------------------------------------------------------ clean cache
    void StartClean()
    {
        cleanArmed = false; cleaning = true; Invalidate();
        Thread t = new Thread(delegate ()
        {
            string msg;
            try { msg = DoClean(); } catch (Exception ex) { msg = "Clean failed: " + ex.Message; }
            try
            {
                BeginInvoke((MethodInvoker)delegate
                {
                    cleaning = false; status = msg; statusUntil = DateTime.Now.AddSeconds(10);
                    Sample(); FitHeight(); Invalidate(); Trim();
                });
            }
            catch { }
        });
        t.IsBackground = true;
        t.Priority = ThreadPriority.BelowNormal;
        t.Start();
    }

    // 1) asks every app to hand back RAM it is not actively using (EmptyWorkingSet)
    // 2) deletes temp / crash-dump / web-cache files older than 24 hours that no app has open
    static string DoClean()
    {
        Native.MEMSTAT m = new Native.MEMSTAT();
        m.dwLength = (uint)Marshal.SizeOf(typeof(Native.MEMSTAT));
        Native.GlobalMemoryStatusEx(ref m);
        long before = (long)m.ullAvailPhys;

        foreach (Process p in Process.GetProcesses())
        {
            try
            {
                IntPtr h = Native.OpenProcess(0x1000 | 0x0100 /* QUERY_LIMITED | SET_QUOTA */, false, p.Id);
                if (h != IntPtr.Zero) { Native.K32EmptyWorkingSet(h); Native.CloseHandle(h); }
            }
            catch { }
            finally { p.Dispose(); }
        }

        long bytes = 0; int files = 0;
        DateTime cutoff = DateTime.Now.AddHours(-24);
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string[] dirs = {
            Path.GetTempPath(),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Temp"),
            Path.Combine(local, "CrashDumps"),
            Path.Combine(local, @"Microsoft\Windows\INetCache"),
        };
        HashSet<string> done = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string d in dirs)
        {
            string full;
            try { full = Path.GetFullPath(d).TrimEnd('\\'); } catch { continue; }
            if (full.Length <= 3 || !done.Add(full)) continue; // never touch a drive root
            CleanDir(new DirectoryInfo(full), cutoff, false, ref bytes, ref files);
        }

        Thread.Sleep(600);
        Native.GlobalMemoryStatusEx(ref m);
        long freed = Math.Max(0, (long)m.ullAvailPhys - before);
        return "RAM +" + Fmt(freed) + "  \u00B7  " + files + " temp files, " + Fmt(bytes);
    }

    static void CleanDir(DirectoryInfo dir, DateTime cutoff, bool removeIfEmpty, ref long bytes, ref int files)
    {
        try
        {
            if (!dir.Exists) return;
            foreach (FileInfo f in dir.GetFiles())
            {
                try
                {
                    if ((f.Attributes & (FileAttributes.ReadOnly | FileAttributes.System)) != 0) continue;
                    if (f.LastWriteTime > cutoff || f.CreationTime > cutoff) continue;
                    long len = f.Length;
                    f.Delete();               // fails (and is skipped) if an app has it open
                    bytes += len; files++;
                }
                catch { }
            }
            foreach (DirectoryInfo sub in dir.GetDirectories())
            {
                if ((sub.Attributes & FileAttributes.ReparsePoint) != 0) continue; // never follow links
                CleanDir(sub, cutoff, true, ref bytes, ref files);
            }
            if (removeIfEmpty && dir.CreationTime < cutoff && dir.GetFileSystemInfos().Length == 0) dir.Delete(false);
        }
        catch { }
    }

    // ------------------------------------------------------------------ menu & settings
    void ShowMenu(Point at)
    {
        ContextMenuStrip m = new ContextMenuStrip();

        ToolStripMenuItem itUse = new ToolStripMenuItem("Widget uses " + Fmt(selfBytes));
        itUse.Enabled = false;
        m.Items.Add(itUse);
        m.Items.Add(new ToolStripSeparator());

        ToolStripMenuItem itTop = new ToolStripMenuItem("Always on top");
        itTop.Checked = onTop;
        itTop.Click += delegate { TogglePin(); };
        m.Items.Add(itTop);

        ToolStripMenuItem itCmp = new ToolStripMenuItem("Compress");
        itCmp.Checked = compact;
        itCmp.Click += delegate { ToggleCompress(); };
        m.Items.Add(itCmp);

        ToolStripMenuItem itRows = new ToolStripMenuItem("Apps to show");
        foreach (int n in new int[] { 8, 10, 12, 15 })
        {
            int v = n;
            ToolStripMenuItem it = new ToolStripMenuItem(v.ToString());
            it.Checked = maxRows == v;
            it.Click += delegate { maxRows = v; SaveSettings(); Sample(); FitHeight(); Invalidate(); };
            itRows.DropDownItems.Add(it);
        }
        m.Items.Add(itRows);

        ToolStripMenuItem itMini = new ToolStripMenuItem("Apps to show in mini");
        foreach (int n in new int[] { 5, 10, 15, 20 })
        {
            int v = n;
            ToolStripMenuItem it = new ToolStripMenuItem(v.ToString());
            it.Checked = miniRows == v;
            it.Click += delegate { miniRows = v; SaveSettings(); Sample(); FitHeight(); Invalidate(); BeginInvoke((MethodInvoker)Trim); };
            itMini.DropDownItems.Add(it);
        }
        m.Items.Add(itMini);

        ToolStripMenuItem itInt = new ToolStripMenuItem("Refresh every");
        foreach (int n in new int[] { 2, 3, 5, 10 })
        {
            int v = n * 1000;
            ToolStripMenuItem it = new ToolStripMenuItem(n + " seconds");
            it.Checked = interval == v;
            it.Click += delegate { interval = v; timer.Interval = v; SaveSettings(); };
            itInt.DropDownItems.Add(it);
        }
        m.Items.Add(itInt);

        ToolStripMenuItem itNet = new ToolStripMenuItem("Network refresh");
        foreach (int n in new int[] { 1, 2, 3 })
        {
            int v = n * 1000;
            ToolStripMenuItem it = new ToolStripMenuItem(n == 1 ? "1 second" : n + " seconds");
            it.Checked = netInterval == v;
            it.Click += delegate { netInterval = v; UpdateNetTimer(); SaveSettings(); };
            itNet.DropDownItems.Add(it);
        }
        m.Items.Add(itNet);

        ToolStripMenuItem itRun = new ToolStripMenuItem("Start with Windows");
        itRun.Checked = IsAutoStart();
        itRun.Click += delegate { SetAutoStart(!IsAutoStart()); };
        m.Items.Add(itRun);

        ToolStripMenuItem itTm = new ToolStripMenuItem("Open Task Manager");
        itTm.Click += delegate { try { Process.Start("taskmgr.exe"); } catch { } };
        m.Items.Add(itTm);

        m.Items.Add(new ToolStripSeparator());
        ToolStripMenuItem itHide = new ToolStripMenuItem("Hide to tray");
        itHide.Click += delegate { ToggleVisible(); };
        m.Items.Add(itHide);
        ToolStripMenuItem itExit = new ToolStripMenuItem("Exit");
        itExit.Click += delegate { Close(); };
        m.Items.Add(itExit);

        // free the menu as soon as it closes, so it costs no RAM while idle
        m.Closed += delegate { BeginInvoke((MethodInvoker)delegate { m.Dispose(); Trim(); }); };
        m.Show(this, at);
    }

    bool IsAutoStart()
    {
        using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunPath))
            return k != null && k.GetValue("RamWidget") != null;
    }

    void SetAutoStart(bool on)
    {
        using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RunPath))
        {
            if (on) k.SetValue("RamWidget", "\"" + Application.ExecutablePath + "\"");
            else k.DeleteValue("RamWidget", false);
        }
    }

    void LoadSettings()
    {
        int x = int.MinValue, y = int.MinValue;
        using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RegPath))
        {
            if (k != null)
            {
                x = (int)k.GetValue("X", int.MinValue);
                y = (int)k.GetValue("Y", int.MinValue);
                onTop = (int)k.GetValue("OnTop", 0) == 1;
                startHidden = (int)k.GetValue("Hidden", 0) == 1;
                sortCpu = (int)k.GetValue("SortCpu", 0) == 1;
                maxRows = Math.Max(5, Math.Min(15, (int)k.GetValue("Rows", 12)));
                interval = Math.Max(1000, (int)k.GetValue("Interval", 3000));
                compact = (int)k.GetValue("Compact", 0) == 1;
                miniRows = Math.Max(5, Math.Min(20, (int)k.GetValue("MiniRows", 10)));
                tab = Math.Max(0, Math.Min(2, (int)k.GetValue("Tab", 0)));
                netInterval = Math.Max(1, Math.Min(3, (int)k.GetValue("NetRefresh", 1))) * 1000;
            }
        }
        SetDims();
        bool visible = false;
        foreach (Screen sc in Screen.AllScreens)
            if (sc.WorkingArea.Contains(x + S(40), y + S(20)))
            {
                visible = true;
                // keep the whole width on that screen (the widget may have grown since last run)
                if (x + W > sc.WorkingArea.Right) x = sc.WorkingArea.Right - W;
            }
        if (!visible)
        {
            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            x = wa.Right - W - S(24); y = wa.Top + S(24);
        }
        Location = new Point(x, y);
    }

    void SaveSettings()
    {
        using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RegPath))
        {
            k.SetValue("X", Left); k.SetValue("Y", Top);
            k.SetValue("OnTop", onTop ? 1 : 0);
            k.SetValue("Hidden", Visible ? 0 : 1);
            k.SetValue("SortCpu", sortCpu ? 1 : 0);
            k.SetValue("Rows", maxRows); k.SetValue("Interval", interval);
            k.SetValue("Compact", compact ? 1 : 0);
            k.SetValue("MiniRows", miniRows);
            k.SetValue("Tab", tab);
            k.SetValue("NetRefresh", netInterval / 1000);
        }
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        SaveSettings();
        timer.Stop(); netTimer.Stop();
        if (tray != null) { tray.Visible = false; tray.Dispose(); tray = null; }
        if (trayIcon != null) { Native.DestroyIcon(trayIcon.Handle); trayIcon = null; }
        Marshal.FreeHGlobal(buf); buf = IntPtr.Zero;
        base.OnFormClosed(e);
    }
}

static class Program
{
    [STAThread]
    static void Main()
    {
        bool first;
        using (Mutex mx = new Mutex(true, "RamWidget_SingleInstance", out first))
        {
            if (!first) return;
            Native.SetProcessDPIAware();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new Widget());
        }
    }
}

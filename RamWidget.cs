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
    public int Idle;          // ticks since last seen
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
    bool compact, hoverCompress;   // compressed: narrow, 5 rows, icons only, no search / footer
    const int CompactRows = 5;

    int maxRows = 12, interval = 3000;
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
        search.TextChanged += delegate { hover = -1; Sample(); FitHeight(); Invalidate(); BeginInvoke((MethodInvoker)Trim); };
        search.KeyDown += delegate (object o, KeyEventArgs ke)
        {
            if (ke.KeyCode == Keys.Enter) { ke.SuppressKeyPress = true; if (top.Count > 0) OpenApp(top[0]); }
            else if (ke.KeyCode == Keys.Escape) { ke.SuppressKeyPress = true; search.Text = ""; ActiveControl = null; }
        };
        Controls.Add(search);

        using (Icon ic = new Icon(SystemIcons.Application, iconSz, iconSz))
            defIcon = new Bitmap(ic.ToBitmap(), iconSz, iconSz);

        myPid = Native.GetCurrentProcessId();
        Native.ProcessIdToSessionId(myPid, out mySession);
        buf = Marshal.AllocHGlobal(bufLen);
        mem.dwLength = (uint)Marshal.SizeOf(typeof(Native.MEMSTAT));

        LoadSettings();
        search.Visible = !compact;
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
                if (!map.TryGetValue(name, out en)) { en = new Entry(); en.Key = name; map[name] = en; }
                en.Bytes += priv; en.Count++; en.Pid = pid; en.Idle = 0;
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
            if (en.Count == 0) { if (++en.Idle > 20) stale.Add(en.Key); continue; }
            if (Hidden.Contains(en.Key)) continue;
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
        int cap = compact ? CompactRows : maxRows;
        if (top.Count > cap) top.RemoveRange(cap, top.Count - cap);
        foreach (Entry en in top) if (!en.Resolved) Resolve(en);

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

    // column positions (for a row whose End button is not armed)
    int MemRight0() { return W - pad - btnSz - S(8); }
    Rectangle RamHeadRect() { return compact ? Rectangle.Empty : new Rectangle(MemRight0() - S(62), S(86), S(62), S(18)); }
    Rectangle CpuHeadRect() { return compact ? Rectangle.Empty : new Rectangle(MemRight0() - S(62) - S(4) - S(44), S(86), S(44), S(18)); }

    // sizes for the full and the compressed widget
    void SetDims()
    {
        W = compact ? S(196) : S(310);
        headH = compact ? S(48) : S(108);
        footH = compact ? 0 : S(32);
    }

    // the compress button: tap = small widget, tap again = full widget
    void ToggleCompress()
    {
        int right = Left + Width;
        compact = !compact;
        SetDims();
        if (compact)
        {
            ActiveControl = null;
            if (search.Text.Length > 0) search.Text = ""; // a hidden filter would only confuse
        }
        search.Visible = !compact;
        hover = -1; armedKey = null; cleanArmed = false;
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
        int h = headH + Math.Max(top.Count, 1) * rowH + footH;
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
        bool armed = armedKey != null && top[i].Key == armedKey;
        int bw = armed ? S(46) : btnSz;
        int y = headH + i * rowH;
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

        // header: total RAM
        double total = mem.ullTotalPhys / 1073741824.0, used = (mem.ullTotalPhys - mem.ullAvailPhys) / 1073741824.0;
        Rectangle hr = new Rectangle(pad, S(8), w - 2 * pad, S(22));
        if (compact)
        {
            // one short line; while pointing at a row it names that app (names aren't drawn in rows)
            Rectangle tr = new Rectangle(pad, S(8), CompressRect().Left - S(6) - pad, S(22));
            if (hover >= 0 && hover < top.Count)
                TextRenderer.DrawText(g, top[hover].Display, fName, tr, Fg,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis);
            else
                TextRenderer.DrawText(g, string.Format("RAM {0}%   CPU {1:0}%", mem.dwMemoryLoad, sysCpu), fName, tr, Fg,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis);
        }
        else
        {
            TextRenderer.DrawText(g, "RAM", fHead, hr, Fg, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            TextRenderer.DrawText(g, string.Format("{0:0.0} / {1:0.0} GB  {2}%    CPU {3:0}%", used, total, mem.dwMemoryLoad, sysCpu), fSmall,
                new Rectangle(pad, S(8), CompressRect().Left - S(8) - pad, S(22)), Dim, TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        }
        Rectangle bar = new Rectangle(pad, S(34), w - 2 * pad, S(6));
        RoundFill(g, BTrack, bar, S(3));
        Brush lb = mem.dwMemoryLoad >= 85 ? BRed : mem.dwMemoryLoad >= 70 ? BAmber : BBlue;
        RoundFill(g, lb, new Rectangle(bar.X, bar.Y, (int)(bar.Width * mem.dwMemoryLoad / 100.0), bar.Height), S(3));

        // pin (always on top) toggle
        Rectangle pr = PinRect();
        if (onTop || hoverPin) RoundFill(g, onTop ? BBlue : BBtn, pr, S(4));
        TextRenderer.DrawText(g, onTop ? "\uE840" : "\uE718", fIcon, pr, onTop || hoverPin ? Color.White : Dim,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);

        // compress / expand toggle, beside the pin
        Rectangle cpr = CompressRect();
        if (hoverCompress) RoundFill(g, BBtn, cpr, S(4));
        TextRenderer.DrawText(g, compact ? "\uE740" : "\uE73F", fIcon, cpr, hoverCompress ? Color.White : Dim,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);

        if (!compact)
        {
            // search box background + magnifier
            Rectangle sr = SearchRect();
            RoundFill(g, BSearch, sr, S(5));
            TextRenderer.DrawText(g, "\uE721", fIcon, new Rectangle(sr.X + S(6), sr.Y, S(18), sr.Height), Dim,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);

            // column headings (click CPU / RAM to sort)
            TextFormatFlags hf = TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding;
            TextRenderer.DrawText(g, "App", fSmall, new Rectangle(pad, S(86), S(60), S(18)), Faint, hf | TextFormatFlags.Left);
            TextRenderer.DrawText(g, sortCpu ? "CPU \u25BC" : "CPU", fSmall, CpuHeadRect(), sortCpu ? Fg : Faint, hf | TextFormatFlags.Right);
            TextRenderer.DrawText(g, sortCpu ? "RAM" : "RAM \u25BC", fSmall, RamHeadRect(), sortCpu ? Faint : Fg, hf | TextFormatFlags.Right);
        }

        if (top.Count == 0 && search.Text.Trim().Length > 0)
            TextRenderer.DrawText(g, "No running app matches", fName, new Rectangle(pad, headH, w - 2 * pad, rowH), Dim,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);

        g.SmoothingMode = SmoothingMode.None;
        g.DrawLine(PLine, 0, headH - S(4), w, headH - S(4));
        g.SmoothingMode = SmoothingMode.AntiAlias;

        // rows
        long maxB = top.Count > 0 ? Math.Max(1, top[0].Bytes) : 1;
        double maxC = top.Count > 0 ? Math.Max(0.1, top[0].Cpu) : 1;
        int nameX = pad + iconSz + S(8);
        for (int i = 0; i < top.Count; i++)
        {
            Entry en = top[i];
            int y = headH + i * rowH;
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

        // footer (not in the compressed widget)
        if (compact) return;
        int fy = headH + Math.Max(top.Count, 1) * rowH;
        g.SmoothingMode = SmoothingMode.None;
        g.DrawLine(PLine, 0, fy, w, fy);
        Rectangle cr = CleanRect();
        Rectangle fr = new Rectangle(pad, fy, cr.Left - S(8) - pad, footH);
        string left = status ?? ("widget uses " + Fmt(selfBytes));
        TextRenderer.DrawText(g, left, fSmall, fr, status != null ? Warm : Faint,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        Brush cb = cleaning ? BBtn : cleanArmed ? BRed : hoverClean ? BBlue : BBtn;
        RoundFill(g, cb, cr, S(4));
        string ct = cleaning ? "Cleaning..." : cleanArmed ? "Sure? Click" : "Clean Cache";
        TextRenderer.DrawText(g, ct, fSmall, cr, cleaning ? Dim : Color.White,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
    }

    Rectangle PinRect() { return new Rectangle(W - pad - S(22), S(8), S(22), S(22)); }
    Rectangle CompressRect() { return new Rectangle(PinRect().Left - S(4) - S(22), S(8), S(22), S(22)); }
    Rectangle SearchRect() { return compact ? Rectangle.Empty : new Rectangle(pad, S(50), W - 2 * pad, S(28)); }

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
        int fy = headH + Math.Max(top.Count, 1) * rowH;
        int bw = S(92), bh = S(20);
        return new Rectangle(ClientSize.Width - pad - bw, fy + (footH - bh) / 2, bw, bh);
    }

    // ------------------------------------------------------------------ mouse
    int RowAt(Point p)
    {
        if (p.Y < headH) return -1;
        int i = (p.Y - headH) / rowH;
        return i < top.Count ? i : -1;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        int r = RowAt(e.Location);
        bool hb = r >= 0 && BtnRect(r).Contains(e.Location);
        bool hc = CleanRect().Contains(e.Location);
        bool hp = PinRect().Contains(e.Location);
        bool hk = CompressRect().Contains(e.Location);
        if (hk != hoverCompress) { hoverCompress = hk; Invalidate(); }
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
        if (hover != -1 || hoverClean || hoverPin || hoverCompress) { hover = -1; hoverBtn = false; hoverClean = false; hoverPin = false; hoverCompress = false; Invalidate(); }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button == MouseButtons.Right) { ShowMenu(e.Location); return; }
        if (e.Button != MouseButtons.Left) return;

        if (PinRect().Contains(e.Location)) { TogglePin(); return; }
        if (CompressRect().Contains(e.Location)) { ToggleCompress(); return; }
        if (CpuHeadRect().Contains(e.Location) || RamHeadRect().Contains(e.Location))
        {
            bool cpu = CpuHeadRect().Contains(e.Location);
            if (cpu != sortCpu) { sortCpu = cpu; SaveSettings(); Sample(); FitHeight(); Invalidate(); }
            return;
        }
        if (SearchRect().Contains(e.Location)) { search.Focus(); return; }
        if (CleanRect().Contains(e.Location))
        {
            if (cleaning) return;
            if (cleanArmed) StartClean();
            else { cleanArmed = true; cleanUntil = DateTime.Now.AddSeconds(3); }
            Invalidate();
            return;
        }
        cleanArmed = false;
        int r = RowAt(e.Location);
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

    protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); pressed = false; }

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
        }
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        SaveSettings();
        timer.Stop();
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

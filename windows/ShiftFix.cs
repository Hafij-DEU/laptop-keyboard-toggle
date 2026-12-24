// ShiftFix: Windows port of the stuck-Shift watchdog from laptop-keyboard-toggle.
//
// Some laptop keyboards lose the "Shift released" signal, so Windows keeps
// acting as if Shift is held. Twice a second this checks whether Windows still
// reports Left or Right Shift as down while no physical key event has arrived.
// A Shift you really hold auto-repeats, so it never looks silent. If both stay
// true for 4 seconds, a Shift key-up is sent to release it.
using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("ShiftFix")]
[assembly: AssemblyProduct("ShiftFix")]
[assembly: AssemblyDescription("Releases a stuck Shift key")]
[assembly: AssemblyCompany("Hafij-BGE")]
[assembly: AssemblyVersion(ShiftFix.Version + ".0")]
[assembly: AssemblyFileVersion(ShiftFix.Version + ".0")]

static class ShiftFix
{
    public const string Version = "1.4.0";
    const double StuckAfter = 4.0;      // seconds Shift down and keyboard silent
    const double RepeatWindow = 60.0;   // stuck again within this -> warn
    const int VK_LSHIFT = 0xA0, VK_RSHIFT = 0xA1;
    const string AppName = "ShiftFix";
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string SettingsKey = @"Software\ShiftFix";

    static readonly Stopwatch Clock = Stopwatch.StartNew();
    static double lastPhysicalKey = 0;   // seconds on Clock
    static double downSince = -1;
    static double lastReset = -1;
    static int fixCount = 0;
    static bool enabled = true;

    static IntPtr hook = IntPtr.Zero;
    static LowLevelKeyboardProc hookProc = HookCallback;  // kept alive for the GC
    static NotifyIcon tray;
    static ToolStripMenuItem statusItem, enabledItem, startupItem;
    static string logPath;

    [STAThread]
    static void Main(string[] args)
    {
        bool created;
        using (var mutex = new Mutex(true, @"Local\ShiftFix-single-instance", out created))
        {
            if (!created) return;

            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppName);
            Directory.CreateDirectory(dir);
            logPath = Path.Combine(dir, "log.txt");

            Application.EnableVisualStyles();
            FirstRunStartup();
            hook =SetWindowsHookEx(13 /* WH_KEYBOARD_LL */, hookProc, GetModuleHandle(null), 0);
            if (hook == IntPtr.Zero)
                Log("could not install keyboard hook: error " + Marshal.GetLastWin32Error());

            BuildTray();
            Log("started");
            DeviceCount.Start();
            if (WhatsNew.Due()) WhatsNew.Open();

            var timer = new System.Windows.Forms.Timer { Interval = 500 };
            timer.Tick += (s, e) => Check();
            timer.Start();

            Application.Run();

            timer.Stop();
            if (hook != IntPtr.Zero) UnhookWindowsHookEx(hook);
            tray.Visible = false;
        }
    }

    // Any key event that came from real hardware (not injected) counts as activity.
    static IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var info = (KBDLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(KBDLLHOOKSTRUCT));
            if ((info.flags & 0x10 /* LLKHF_INJECTED */) == 0)
                lastPhysicalKey = Clock.Elapsed.TotalSeconds;
        }
        return CallNextHookEx(hook, nCode, wParam, lParam);
    }

    static bool IsDown(int vk) { return (GetAsyncKeyState(vk) & 0x8000) != 0; }

    static void Check()
    {
        double now = Clock.Elapsed.TotalSeconds;
        bool left = IsDown(VK_LSHIFT), right = IsDown(VK_RSHIFT);

        if (!enabled || !(left || right))
        {
            downSince = -1;
            return;
        }
        if (downSince < 0)
        {
            downSince = now;
            return;
        }
        if (now - downSince < StuckAfter || now - lastPhysicalKey < StuckAfter)
            return;

        string names = left && right ? "Left Shift, Right Shift" : left ? "Left Shift" : "Right Shift";
        Release(left, right);
        fixCount++;
        UpdateStatus();

        if (lastReset >= 0 && now - lastReset < RepeatWindow)
        {
            Log(names + " stuck again within " + RepeatWindow + "s: released");
            Notify(names + " keeps getting stuck. It was released again; the key may be faulty.", ToolTipIcon.Warning);
        }
        else
        {
            Log(names + " stuck: released");
            Notify(names + " was stuck. It has been released.", ToolTipIcon.Info);
        }
        lastReset = now;
        downSince = -1;
    }

    static void Release(bool left, bool right)
    {
        var inputs = new System.Collections.Generic.List<INPUT>();
        if (left) inputs.Add(KeyUp(VK_LSHIFT, 0x2A));
        if (right) inputs.Add(KeyUp(VK_RSHIFT, 0x36));
        // Plain VK_SHIFT as well, so apps that only track the generic key see it go up.
        inputs.Add(KeyUp(0x10, 0x2A));
        SendInput((uint)inputs.Count, inputs.ToArray(), Marshal.SizeOf(typeof(INPUT)));
    }

    static INPUT KeyUp(int vk, ushort scan)
    {
        var i = new INPUT { type = 1 /* INPUT_KEYBOARD */ };
        i.ki.wVk = (ushort)vk;
        i.ki.wScan = scan;
        i.ki.dwFlags = 0x0002; // KEYEVENTF_KEYUP
        return i;
    }

    // ---- tray ----

    static void BuildTray()
    {
        var menu = new ContextMenuStrip();
        statusItem = new ToolStripMenuItem { Enabled = false };
        enabledItem = new ToolStripMenuItem("Auto-fix stuck Shift") { Checked = true, CheckOnClick = true };
        enabledItem.CheckedChanged += (s, e) =>
        {
            enabled = enabledItem.Checked;
            Log("auto-fix " + (enabled ? "on" : "off"));
            UpdateStatus();
        };
        var releaseItem = new ToolStripMenuItem("Release Shift now");
        releaseItem.Click += (s, e) => { Release(true, true); Log("released by hand"); };
        startupItem = new ToolStripMenuItem("Start with Windows") { Checked = IsStartup(), CheckOnClick = true };
        startupItem.CheckedChanged += (s, e) => SetStartup(startupItem.Checked);
        var countItem = new ToolStripMenuItem("Count this device") { Checked = DeviceCount.Enabled, CheckOnClick = true };
        countItem.ToolTipText = DeviceCount.Hint;
        countItem.CheckedChanged += (s, e) => DeviceCount.Enabled = countItem.Checked;
        var newsItem = new ToolStripMenuItem("What's new");
        newsItem.Click += (s, e) => WhatsNew.Open();
        var logItem = new ToolStripMenuItem("Open log");
        logItem.Click += (s, e) => { if (File.Exists(logPath)) Process.Start("notepad.exe", "\"" + logPath + "\""); };
        var exitItem = new ToolStripMenuItem("Exit");
        exitItem.Click += (s, e) => Application.Exit();

        menu.Items.AddRange(new ToolStripItem[] {
            statusItem, new ToolStripSeparator(), enabledItem, releaseItem, startupItem, countItem,
            new ToolStripSeparator(), newsItem, logItem, exitItem });

        tray = new NotifyIcon { Icon = MakeIcon(), ContextMenuStrip = menu, Visible = true };
        tray.DoubleClick += (s, e) => enabledItem.Checked = !enabledItem.Checked;
        UpdateStatus();
    }

    static void UpdateStatus()
    {
        string state = enabled ? "watching" : "paused";
        statusItem.Text = "ShiftFix " + Version + ": " + state + " (" + fixCount + " fixed)";
        tray.Text = "ShiftFix: " + state;
    }

    static void Notify(string text, ToolTipIcon icon)
    {
        tray.ShowBalloonTip(4000, "ShiftFix", text, icon);
    }

    public static Icon MakeIcon()
    {
        var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            using (var bg = new SolidBrush(Color.FromArgb(53, 132, 228)))
                g.FillEllipse(bg, 1, 1, 30, 30);
            // Shift arrow
            var arrow = new[] {
                new Point(16, 5), new Point(27, 17), new Point(21, 17), new Point(21, 26),
                new Point(11, 26), new Point(11, 17), new Point(5, 17) };
            g.FillPolygon(Brushes.White, arrow);
        }
        return Icon.FromHandle(bmp.GetHicon());
    }

    // ---- start with Windows ----

    // Start with Windows is on by default: turned on at the first run, and kept
    // pointing at this exe if the app has moved since (e.g. reinstalled elsewhere).
    static void FirstRunStartup()
    {
        using (var k = Registry.CurrentUser.CreateSubKey(SettingsKey))
        {
            if (k.GetValue("Configured") == null)
            {
                k.SetValue("Configured", 1);
                SetStartup(true);
            }
            else if (IsStartup())
                SetStartup(true);
        }
    }

    static bool IsStartup()
    {
        using (var k = Registry.CurrentUser.OpenSubKey(RunKey))
            return k != null && k.GetValue(AppName) != null;
    }

    static void SetStartup(bool on)
    {
        using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
        {
            if (on) k.SetValue(AppName, "\"" + Application.ExecutablePath + "\"");
            else k.DeleteValue(AppName, false);
        }
        Log("start with Windows " + (on ? "on" : "off"));
    }

    static void Log(string msg)
    {
        try { File.AppendAllText(logPath, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + msg + Environment.NewLine); }
        catch (IOException) { }
    }

    // ---- Win32 ----

    delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    struct KBDLLHOOKSTRUCT { public uint vkCode, scanCode, flags, time; public IntPtr dwExtraInfo; }

    [StructLayout(LayoutKind.Sequential)]
    struct KEYBDINPUT { public ushort wVk, wScan; public uint dwFlags, time; public IntPtr dwExtraInfo; }

    // Padding makes the union as large as MOUSEINPUT, which SendInput expects.
    [StructLayout(LayoutKind.Sequential)]
    struct INPUT { public uint type; public KEYBDINPUT ki; public long pad1; }

    [DllImport("user32.dll", SetLastError = true)]
    static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc fn, IntPtr hMod, uint threadId);
    [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(IntPtr hhk);
    [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vKey);
    [DllImport("user32.dll", SetLastError = true)] static extern uint SendInput(uint n, INPUT[] inputs, int size);
    [DllImport("kernel32.dll")] static extern IntPtr GetModuleHandle(string name);
}

// Counts this device once a day, so the developer knows how many devices use the app. It sends the app's
// name, its version, the system and a code. The code is a hash of the app, the month and the device's own
// machine number: the same all month and another one next month. The machine number never leaves the device.
static class DeviceCount
{
    public const string Hint = "Once a day, tells the developer that one more device uses this app. It sends the version,\n"
        + "the system and a code that changes every month, no name and no files.";
    const string App = "keyboard-toggle";
    const string Server = "https://app-counter.hafijbd.workers.dev/v1/count";
    const long FirstWait = 24 * 3600;    // a new device waits, so that it can be turned off before anything is sent
    static System.Threading.Timer timer; // kept alive for the GC

    static string Get(string name)
    {
        using (var k = Registry.CurrentUser.CreateSubKey(ShiftFix.SettingsKey))
            return Convert.ToString(k.GetValue(name)) ?? "";
    }

    static void Set(string name, string value)
    {
        using (var k = Registry.CurrentUser.CreateSubKey(ShiftFix.SettingsKey))
            k.SetValue(name, value);
    }

    public static bool Enabled
    {
        get { return Get("CountDevice") != "off"; }
        set { Set("CountDevice", value ? "on" : "off"); }
    }

    // Looks a few seconds from now and then every hour.
    public static void Start()
    {
        timer = new System.Threading.Timer(s =>
        {
            try { Tick(); }
            catch (Exception) { } // offline: the next look tries again
        }, null, 10000, 3600 * 1000);
    }

    static void Tick()
    {
        if (!Enabled) return;
        DateTime utc = DateTime.UtcNow;
        long now = (long)(utc - new DateTime(1970, 1, 1)).TotalSeconds, since;
        if (!long.TryParse(Get("CountSince"), out since))
        {
            Set("CountSince", now.ToString());
            return;
        }
        if (now >= since && now - since < FirstWait) return;
        string day = utc.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        if (Get("CountDay") == day) return;
        string machine = null;
        using (var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
        using (var k = hklm.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography"))
            if (k != null) machine = k.GetValue("MachineGuid") as string;
        if (string.IsNullOrEmpty(machine)) return;
        string code;
        using (var sha = SHA256.Create())
            code = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(App + "|" + day.Substring(0, 7) + "|" + machine)))
                .Replace("-", "").ToLowerInvariant();
        byte[] body = Encoding.UTF8.GetBytes("{\"app\":\"" + App + "\",\"version\":\"" + ShiftFix.Version
            + "\",\"os\":\"windows\",\"code\":\"" + code + "\"}");
        ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072; // TLS 1.2
        var request = (HttpWebRequest)WebRequest.Create(Server);
        request.Method = "POST";
        request.ContentType = "application/json";
        request.UserAgent = "device-count";
        request.Timeout = 20000;
        using (var stream = request.GetRequestStream()) stream.Write(body, 0, body.Length);
        using (var answer = (HttpWebResponse)request.GetResponse())
            if (answer.StatusCode == HttpStatusCode.NoContent) Set("CountDay", day);
    }
}

// "What's new": one card per release from changelog.txt, which is built into the exe. It opens once after an
// update and any time from the tray menu. The newest release's changes carry a red NEW tag for three days.
class WhatsNew : Form
{
    static WhatsNew open;
    static readonly Color Accent = Color.FromArgb(53, 132, 228);
    readonly Color back, card, text;

    // True once for every version.
    public static bool Due()
    {
        using (var k = Registry.CurrentUser.CreateSubKey(ShiftFix.SettingsKey))
        {
            if ((k.GetValue("LastSeenVersion") as string) == ShiftFix.Version) return false;
            k.SetValue("LastSeenVersion", ShiftFix.Version);
            k.SetValue("VersionSeenAt", DateTime.UtcNow.Ticks.ToString());
            return true;
        }
    }

    static bool Tagged()
    {
        long ticks;
        using (var k = Registry.CurrentUser.CreateSubKey(ShiftFix.SettingsKey))
            if (!long.TryParse(k.GetValue("VersionSeenAt") as string, out ticks)) return false;
        double days = TimeSpan.FromTicks(DateTime.UtcNow.Ticks - ticks).TotalDays;
        return days >= 0 && days < 3;
    }

    public static void Open()
    {
        if (open == null)
        {
            open = new WhatsNew();
            open.FormClosed += (s, e) => open = null;
            open.Show();
        }
        open.Activate();
    }

    static bool DarkWindows()
    {
        using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
            return k != null && Convert.ToInt32(k.GetValue("AppsUseLightTheme", 1)) == 0;
    }

    WhatsNew()
    {
        bool dark = DarkWindows();
        back = dark ? Color.FromArgb(32, 32, 36) : Color.FromArgb(246, 247, 250);
        card = dark ? Color.FromArgb(46, 46, 52) : Color.White;
        text = dark ? Color.White : Color.FromArgb(28, 28, 32);
        Text = "What's new in ShiftFix";
        Icon = ShiftFix.MakeIcon();
        Font = new Font("Segoe UI", 9.75f);
        AutoScaleMode = AutoScaleMode.Dpi;
        BackColor = back;
        ForeColor = text;
        ClientSize = new Size(480, 460);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;

        var list = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true,
            Padding = new Padding(14)
        };
        Controls.Add(list);
        bool latest = true, tags = Tagged();
        FlowLayoutPanel rows = null;
        int shown = 0;
        foreach (string line in ReadLines())
        {
            if (line.StartsWith("# "))
            {
                if (++shown > 4) break;
                latest = shown == 1;
                rows = AddCard(list, line.Substring(2).Split(' '), latest);
            }
            else if (rows != null && line.Contains(": "))
                AddChange(rows, line.Substring(0, line.IndexOf(": ")), line.Substring(line.IndexOf(": ") + 2), latest && tags);
        }
    }

    static string[] ReadLines()
    {
        using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("changelog.txt"))
        using (var reader = new StreamReader(stream, Encoding.UTF8))
            return reader.ReadToEnd().Replace("\r", "").Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries);
    }

    FlowLayoutPanel Column(Color color, Padding padding)
    {
        return new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, BackColor = color, Padding = padding,
            AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = new Padding(0, 0, 0, 10), MinimumSize = new Size(425, 0)
        };
    }

    FlowLayoutPanel AddCard(FlowLayoutPanel list, string[] head, bool expanded)
    {
        var panel = Column(card, new Padding(14, 12, 14, 12));
        var rows = Column(card, new Padding(0));
        rows.MinimumSize = Size.Empty;
        rows.Margin = new Padding(0);
        rows.Visible = expanded;
        var title = new Label { AutoSize = true, Cursor = Cursors.Hand, Font = new Font(Font.FontFamily, 11.5f, FontStyle.Bold) };
        string name = "Version " + head[0] + "   " + head[1];
        title.Text = (expanded ? "\u25BE  " : "\u25B8  ") + name;
        title.Click += (s, e) =>
        {
            rows.Visible = !rows.Visible;
            title.Text = (rows.Visible ? "\u25BE  " : "\u25B8  ") + name;
        };
        panel.Controls.Add(title);
        panel.Controls.Add(rows);
        list.Controls.Add(panel);
        return rows;
    }

    void AddChange(FlowLayoutPanel rows, string kind, string change, bool tagged)
    {
        var labels = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 10, 0, 2) };
        if (tagged) labels.Controls.Add(Badge("NEW", Color.FromArgb(229, 57, 53)));
        labels.Controls.Add(Badge(kind, kind == "New" ? Color.FromArgb(46, 125, 50) : kind == "Fixed" ? Color.FromArgb(180, 95, 6)
            : kind == "Removed" ? Color.FromArgb(110, 110, 120) : Accent));
        rows.Controls.Add(labels);
        rows.Controls.Add(new Label { Text = change, AutoSize = true, MaximumSize = new Size(390, 0), ForeColor = text });
    }

    Label Badge(string label, Color color)
    {
        return new Label
        {
            Text = label, AutoSize = true, BackColor = color, ForeColor = Color.White, Padding = new Padding(4, 2, 4, 2),
            Margin = new Padding(0, 0, 6, 0), Font = new Font(Font.FontFamily, 7.5f, FontStyle.Bold)
        };
    }
}

// VR Monitor: a tiny always-available dashboard for VR testing over Quest Link.
// Shows power mode, GPU temp/power/throttling/VRAM, Unity's GPU memory (incl. spill to shared RAM),
// CPU/RAM/board temperature, and Link connection stats. Lets you switch power mode and toggle
// Meta's in-headset Performance HUD (which shows the real frame rate).
//
// Build:  C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe /nologo /target:winexe /optimize+
//         /r:System.Windows.Forms.dll /r:System.Drawing.dll /out:VRMonitor.exe VRMonitor.cs
//
// Cost: polls cheap APIs (NVML, perf counters) once a second; slower things every 3-15 s.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows.Forms;

static class Program
{
    [STAThread]
    static void Main()
    {
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new MonitorForm());
    }
}

// ---------------------------------------------------------------- NVIDIA (NVML)
static class Nvml
{
    [StructLayout(LayoutKind.Sequential)] public struct Memory { public ulong Total, Free, Used; }
    [StructLayout(LayoutKind.Sequential)] public struct Utilization { public uint Gpu, Mem; }

    [DllImport("nvml.dll", EntryPoint = "nvmlInit_v2")] public static extern int Init();
    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetHandleByIndex_v2")] public static extern int GetHandle(uint index, out IntPtr device);
    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetTemperature")] public static extern int GetTemperature(IntPtr device, int sensor, out uint celsius);
    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetPowerUsage")] public static extern int GetPowerUsage(IntPtr device, out uint milliwatts);
    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetEnforcedPowerLimit")] public static extern int GetPowerLimit(IntPtr device, out uint milliwatts);
    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetUtilizationRates")] public static extern int GetUtilization(IntPtr device, out Utilization util);
    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetMemoryInfo")] public static extern int GetMemory(IntPtr device, out Memory mem);
    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetPerformanceState")] public static extern int GetPState(IntPtr device, out int pstate);
    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetClockInfo")] public static extern int GetClock(IntPtr device, int clockType, out uint mhz);
    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetCurrentClocksThrottleReasons")] public static extern int GetThrottleReasons(IntPtr device, out ulong reasons);

    public const ulong SwPowerCap = 0x4, HwSlowdown = 0x8, SwThermal = 0x20, HwThermal = 0x40, HwPowerBrake = 0x80;
}

// ---------------------------------------------------------------- Windows power plan + power mode
static class Power
{
    [DllImport("powrprof.dll")] static extern uint PowerGetActiveScheme(IntPtr root, out IntPtr guid);
    [DllImport("powrprof.dll")] static extern uint PowerSetActiveScheme(IntPtr root, ref Guid guid);
    [DllImport("powrprof.dll")] static extern uint PowerGetEffectiveOverlayScheme(out Guid guid);
    [DllImport("powrprof.dll")] static extern uint PowerSetActiveOverlayScheme(ref Guid guid);
    [DllImport("kernel32.dll")] static extern IntPtr LocalFree(IntPtr mem);

    public static readonly Guid Balanced = new Guid("381b4222-f694-41f0-9685-ff5bb260df2e");
    public static readonly Guid HighPerformance = new Guid("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c");
    public static readonly Guid PowerSaver = new Guid("a1841308-3541-4fab-bc81-f71556f20b4a");
    public static readonly Guid ModeBestPerformance = new Guid("ded574b5-45a0-4f42-8737-46345c09c238");
    public static readonly Guid ModeBestEfficiency = new Guid("961cc777-2547-4f9d-8174-7d86181b8a7a");
    public static readonly Guid ModeBalanced = Guid.Empty;

    public static Guid ActivePlan()
    {
        IntPtr p;
        if (PowerGetActiveScheme(IntPtr.Zero, out p) != 0) return Guid.Empty;
        var g = (Guid)Marshal.PtrToStructure(p, typeof(Guid));
        LocalFree(p);
        return g;
    }

    public static Guid ActiveMode()
    {
        Guid g;
        return PowerGetEffectiveOverlayScheme(out g) == 0 ? g : Guid.Empty;
    }

    public static void Set(Guid plan, Guid mode)
    {
        PowerSetActiveScheme(IntPtr.Zero, ref plan);
        PowerSetActiveOverlayScheme(ref mode);
    }

    public static string PlanName(Guid g)
    {
        if (g == Balanced) return "Balanced";
        if (g == HighPerformance) return "High performance (old plan)";
        if (g == PowerSaver) return "Power saver";
        return "Custom";
    }

    public static string ModeName(Guid g)
    {
        if (g == ModeBestPerformance) return "Best performance";
        if (g == ModeBestEfficiency) return "Best power efficiency";
        return "Balanced";
    }
}

// ---------------------------------------------------------------- System memory
static class SysMem
{
    [StructLayout(LayoutKind.Sequential)]
    class MemoryStatusEx
    {
        public uint Length = (uint)Marshal.SizeOf(typeof(MemoryStatusEx));
        public uint MemoryLoad;
        public ulong TotalPhys, AvailPhys, TotalPageFile, AvailPageFile, TotalVirtual, AvailVirtual, AvailExtendedVirtual;
    }
    [DllImport("kernel32.dll")] static extern bool GlobalMemoryStatusEx([In, Out] MemoryStatusEx status);

    public static void Read(out double usedGb, out double totalGb)
    {
        var s = new MemoryStatusEx();
        GlobalMemoryStatusEx(s);
        totalGb = s.TotalPhys / 1073741824.0;
        usedGb = (s.TotalPhys - s.AvailPhys) / 1073741824.0;
    }
}

// ---------------------------------------------------------------- The window
class MonitorForm : Form
{
    struct Row { public string Label, Value; public Color Color; public bool Header; }

    static readonly Color Good = Color.FromArgb(110, 200, 120);
    static readonly Color Warn = Color.FromArgb(235, 190, 80);
    static readonly Color Bad = Color.FromArgb(240, 95, 90);
    static readonly Color Fg = Color.FromArgb(225, 225, 225);
    static readonly Color Dim = Color.FromArgb(140, 140, 140);
    static readonly Color Back = Color.FromArgb(28, 28, 30);

    readonly string settingsPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "VRMonitor.settings");
    readonly string debugToolCli = @"C:\Program Files\Meta Horizon\Support\oculus-diagnostics\OculusDebugToolCLI.exe";
    readonly string oculusLogDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Oculus");

    readonly Panel canvas = new DoubleBufferedPanel();
    readonly CheckBox keepBest = new CheckBox();
    readonly CheckBox onTop = new CheckBox();
    readonly Button hudButton = new Button();
    readonly Timer timer = new Timer();
    readonly Font font = new Font("Consolas", 9.5f);
    readonly Font headerFont = new Font("Segoe UI Semibold", 9f);

    List<Row> rows = new List<Row>();
    int tick;
    bool hudOn;

    // NVIDIA
    IntPtr gpu;
    bool nvmlOk;

    // Windows counters
    PerformanceCounter cpuCounter, boardTempCounter;

    // Unity process GPU memory (refreshed every 3 s)
    int unityPid;
    readonly List<PerformanceCounter> unityDedicated = new List<PerformanceCounter>();
    readonly List<PerformanceCounter> unityShared = new List<PerformanceCounter>();
    double unityRamGb, unityDedicatedGb, unitySharedGb;
    string powerPlan = "?", powerMode = "?";
    bool powerOk;

    // Link (refreshed every 15 s)
    string linkUsb = "?", linkLost = "?";
    Color linkUsbColor = Dim, linkLostColor = Dim;

    public MonitorForm()
    {
        Text = "VR Monitor";
        BackColor = Back;
        ForeColor = Fg;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        ClientSize = new Size(380, 545);
        StartPosition = FormStartPosition.Manual;
        Location = new Point(Screen.PrimaryScreen.WorkingArea.Right - Width - 20, Screen.PrimaryScreen.WorkingArea.Top + 40);
        Icon = MakeIcon();

        canvas.Dock = DockStyle.Fill;
        canvas.BackColor = Back;
        canvas.Paint += PaintRows;

        var bar = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 72, BackColor = Color.FromArgb(38, 38, 42), Padding = new Padding(6, 6, 6, 0) };
        bar.Controls.Add(MakeButton("Best performance", (s, e) => { Power.Set(Power.Balanced, Power.ModeBestPerformance); RefreshSlow(); }));
        bar.Controls.Add(MakeButton("Balanced", (s, e) => { keepBest.Checked = false; Power.Set(Power.Balanced, Power.ModeBalanced); RefreshSlow(); }));
        hudButton.Text = "Headset FPS HUD: off";
        StyleButton(hudButton);
        hudButton.Width = 160;
        hudButton.Click += (s, e) => ToggleHud();
        bar.Controls.Add(hudButton);
        keepBest.Text = "Keep Best performance";
        keepBest.ForeColor = Fg;
        keepBest.AutoSize = true;
        keepBest.Margin = new Padding(3, 8, 10, 0);
        keepBest.CheckedChanged += (s, e) => SaveSettings();
        bar.Controls.Add(keepBest);
        onTop.Text = "Always on top";
        onTop.ForeColor = Fg;
        onTop.AutoSize = true;
        onTop.Margin = new Padding(3, 8, 3, 0);
        onTop.CheckedChanged += (s, e) => { TopMost = onTop.Checked; SaveSettings(); };
        bar.Controls.Add(onTop);

        Controls.Add(canvas);
        Controls.Add(bar);

        LoadSettings();
        InitSources();
        RefreshSlow();
        RefreshLink();
        RefreshFast();

        timer.Interval = 1000;
        timer.Tick += (s, e) =>
        {
            tick++;
            if (tick % 3 == 0) RefreshSlow();
            if (tick % 15 == 0) RefreshLink();
            RefreshFast();
        };
        timer.Start();
    }

    // ------------------------------------------------------------ setup
    void InitSources()
    {
        try { nvmlOk = Nvml.Init() == 0 && Nvml.GetHandle(0, out gpu) == 0; } catch { nvmlOk = false; }
        try { cpuCounter = new PerformanceCounter("Processor", "% Processor Time", "_Total"); cpuCounter.NextValue(); } catch { }
        try
        {
            var zone = new PerformanceCounterCategory("Thermal Zone Information").GetInstanceNames().OrderBy(n => n).FirstOrDefault();
            if (zone != null) boardTempCounter = new PerformanceCounter("Thermal Zone Information", "Temperature", zone);
        }
        catch { }
    }

    // ------------------------------------------------------------ every 1 s: GPU, CPU, RAM, board temp
    void RefreshFast()
    {
        var r = new List<Row>();

        Header(r, "POWER");
        r.Add(new Row { Label = "Plan", Value = powerPlan, Color = powerPlan == "Balanced" ? Good : Bad });
        r.Add(new Row { Label = "Power mode", Value = powerMode, Color = powerOk ? Good : Warn });
        if (!powerOk) r.Add(new Row { Label = "", Value = "-> press \"Best performance\"", Color = Warn });

        Header(r, "GRAPHICS CARD");
        if (nvmlOk)
        {
            uint temp, mw, limit, clock; int pstate; ulong reasons; Nvml.Utilization util; Nvml.Memory mem;
            Nvml.GetTemperature(gpu, 0, out temp);
            Nvml.GetPowerUsage(gpu, out mw);
            Nvml.GetPowerLimit(gpu, out limit);
            Nvml.GetUtilization(gpu, out util);
            Nvml.GetMemory(gpu, out mem);
            Nvml.GetPState(gpu, out pstate);
            Nvml.GetClock(gpu, 0, out clock);
            Nvml.GetThrottleReasons(gpu, out reasons);

            r.Add(new Row { Label = "Temperature", Value = temp + " °C", Color = temp >= 85 ? Bad : temp >= 78 ? Warn : Good });
            r.Add(new Row { Label = "Busy", Value = util.Gpu + " %  (" + clock + " MHz, P" + pstate + ")", Color = util.Gpu >= 95 ? Warn : Fg });
            double w = mw / 1000.0, lim = limit / 1000.0;
            r.Add(new Row { Label = "Power", Value = w.ToString("0") + " W of " + lim.ToString("0") + " W allowed", Color = lim < 70 ? Warn : Fg });

            string throttle = "none";
            Color tc = Good;
            if ((reasons & (Nvml.SwThermal | Nvml.HwThermal)) != 0) { throttle = "HEAT (laptop slowing it down)"; tc = Bad; }
            else if ((reasons & (Nvml.SwPowerCap | Nvml.HwPowerBrake | Nvml.HwSlowdown)) != 0) { throttle = "POWER limit"; tc = util.Gpu >= 90 ? Bad : Warn; }
            r.Add(new Row { Label = "Throttling", Value = throttle, Color = tc });

            double usedGb = mem.Used / 1073741824.0, totalGb = mem.Total / 1073741824.0;
            r.Add(new Row { Label = "VRAM", Value = usedGb.ToString("0.0") + " / " + totalGb.ToString("0.0") + " GB", Color = usedGb / totalGb > 0.92 ? Bad : usedGb / totalGb > 0.8 ? Warn : Good });
        }
        else r.Add(new Row { Label = "NVIDIA", Value = "not available", Color = Dim });

        Header(r, "UNITY EDITOR");
        if (unityPid != 0)
        {
            r.Add(new Row { Label = "RAM", Value = unityRamGb.ToString("0.0") + " GB", Color = Fg });
            r.Add(new Row { Label = "On graphics card", Value = unityDedicatedGb.ToString("0.0") + " GB", Color = Fg });
            r.Add(new Row
            {
                Label = "Spilled to RAM",
                Value = unitySharedGb.ToString("0.0") + " GB" + (unitySharedGb > 1.0 ? "  (VRAM full = lag)" : ""),
                Color = unitySharedGb > 1.0 ? Bad : unitySharedGb > 0.5 ? Warn : Good
            });
        }
        else r.Add(new Row { Label = "Unity", Value = "not running", Color = Dim });

        Header(r, "LAPTOP");
        if (cpuCounter != null)
        {
            float cpu = cpuCounter.NextValue();
            r.Add(new Row { Label = "CPU busy", Value = cpu.ToString("0") + " %", Color = cpu > 90 ? Warn : Fg });
        }
        double ramUsed, ramTotal;
        SysMem.Read(out ramUsed, out ramTotal);
        r.Add(new Row { Label = "RAM", Value = ramUsed.ToString("0.0") + " / " + ramTotal.ToString("0") + " GB", Color = ramUsed / ramTotal > 0.9 ? Bad : Fg });
        if (boardTempCounter != null)
        {
            double c = boardTempCounter.NextValue() - 273.15;
            r.Add(new Row { Label = "Board temperature", Value = c.ToString("0") + " °C", Color = c >= 95 ? Bad : c >= 88 ? Warn : Good });
        }

        Header(r, "QUEST LINK  (updates every minute)");
        r.Add(new Row { Label = "Cable speed", Value = linkUsb, Color = linkUsbColor });
        r.Add(new Row { Label = "Frames lost", Value = linkLost, Color = linkLostColor });

        rows = r;
        canvas.Invalidate();
    }

    // ------------------------------------------------------------ every 3 s: power plan, Unity memory
    void RefreshSlow()
    {
        try
        {
            Guid plan = Power.ActivePlan(), mode = Power.ActiveMode();
            powerOk = plan == Power.Balanced && mode == Power.ModeBestPerformance;
            if (!powerOk && keepBest.Checked)
            {
                Power.Set(Power.Balanced, Power.ModeBestPerformance);
                plan = Power.ActivePlan(); mode = Power.ActiveMode();
                powerOk = plan == Power.Balanced && mode == Power.ModeBestPerformance;
            }
            powerPlan = Power.PlanName(plan);
            powerMode = Power.ModeName(mode);
        }
        catch { powerPlan = "?"; }

        try
        {
            var unity = Process.GetProcessesByName("Unity").OrderByDescending(p => p.WorkingSet64).FirstOrDefault();
            if (unity == null) { unityPid = 0; return; }
            unityRamGb = unity.WorkingSet64 / 1073741824.0;
            if (unity.Id != unityPid || tick % 30 == 0) BindUnityCounters(unity.Id);
            unityDedicatedGb = unityDedicated.Sum(c => SafeRead(c)) / 1073741824.0;
            unitySharedGb = unityShared.Sum(c => SafeRead(c)) / 1073741824.0;
        }
        catch { }
    }

    void BindUnityCounters(int pid)
    {
        unityPid = pid;
        foreach (var c in unityDedicated.Concat(unityShared)) c.Dispose();
        unityDedicated.Clear();
        unityShared.Clear();
        try
        {
            string prefix = "pid_" + pid + "_";
            foreach (var inst in new PerformanceCounterCategory("GPU Process Memory").GetInstanceNames().Where(n => n.StartsWith(prefix)))
            {
                unityDedicated.Add(new PerformanceCounter("GPU Process Memory", "Dedicated Usage", inst));
                unityShared.Add(new PerformanceCounter("GPU Process Memory", "Shared Usage", inst));
            }
        }
        catch { }
    }

    static float SafeRead(PerformanceCounter c)
    {
        try { return c.NextValue(); } catch { return 0; }
    }

    // ------------------------------------------------------------ every 15 s: Link logs (reads only the end of each file)
    void RefreshLink()
    {
        try
        {
            var dir = new DirectoryInfo(oculusLogDir);
            var perf = dir.GetFiles("PerfLog_*.json").OrderByDescending(f => f.LastWriteTime).FirstOrDefault();
            if (perf != null)
            {
                string tail = ReadTail(perf.FullName, 256 * 1024);
                int i = tail.LastIndexOf("\"lost_pc_presented_frames\"", StringComparison.Ordinal);
                if (i >= 0)
                {
                    int start = tail.LastIndexOf('{', i), end = tail.IndexOf('}', i);
                    string ev = tail.Substring(start, (end < 0 ? tail.Length : end) - start);
                    double lost = Num(ev, "lost_pc_presented_frames"), total = Num(ev, "num_pc_presented_frames"), epoch = Num(ev, "timestamp_epoch");
                    double pct = total > 0 ? 100 * lost / total : 0;
                    double ageMin = epoch > 0 ? (DateTimeOffset.UtcNow.ToUnixTimeSeconds() - epoch) / 60.0 : 0;
                    linkLost = pct.ToString("0") + " %" + (ageMin > 2 ? "  (" + ageMin.ToString("0") + " min ago)" : "");
                    linkLostColor = ageMin > 2 ? Dim : pct > 10 ? Bad : pct > 3 ? Warn : Good;

                    var usb = Regex.Match(ev, "\"transmission_type\"\\s*:\\s*\"USB(\\d)");
                    if (usb.Success)
                    {
                        string v = usb.Groups[1].Value;
                        linkUsb = "USB " + v + (v == "2" ? "  (too slow - check cable)" : "");
                        linkUsbColor = ageMin > 2 ? Dim : v == "2" ? Bad : Good;
                    }
                }
            }
        }
        catch { }
    }

    static double Num(string json, string key)
    {
        var m = Regex.Match(json, "\"" + key + "\"\\s*:\\s*\"?([0-9.]+)");
        double v;
        return m.Success && double.TryParse(m.Groups[1].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out v) ? v : 0;
    }

    static string ReadTail(string path, int bytes)
    {
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            long start = Math.Max(0, fs.Length - bytes);
            fs.Seek(start, SeekOrigin.Begin);
            var buf = new byte[fs.Length - start];
            int read = fs.Read(buf, 0, buf.Length);
            return System.Text.Encoding.UTF8.GetString(buf, 0, read);
        }
    }

    // ------------------------------------------------------------ Meta Performance HUD in the headset
    void ToggleHud()
    {
        if (!File.Exists(debugToolCli)) { MessageBox.Show("Meta's Debug Tool wasn't found at:\n" + debugToolCli, "VR Monitor"); return; }
        hudOn = !hudOn;
        string script = Path.Combine(Path.GetTempPath(), "vrmonitor_hud.txt");
        File.WriteAllText(script, "perfhud set-mode " + (hudOn ? "performance" : "off") + "\nexit\n");
        var psi = new ProcessStartInfo(debugToolCli, "-f \"" + script + "\"") { CreateNoWindow = true, UseShellExecute = false };
        try { Process.Start(psi); } catch { }
        hudButton.Text = "Headset FPS HUD: " + (hudOn ? "on" : "off");
    }

    // ------------------------------------------------------------ drawing
    void PaintRows(object sender, PaintEventArgs e)
    {
        var g = e.Graphics;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
        int y = 8;
        foreach (var row in rows)
        {
            if (row.Header)
            {
                y += 4;
                TextRenderer.DrawText(g, row.Label, headerFont, new Point(10, y), Dim);
                y += 19;
                continue;
            }
            TextRenderer.DrawText(g, row.Label, font, new Point(16, y), Fg);
            TextRenderer.DrawText(g, row.Value, font, new Point(160, y), row.Color);
            y += 18;
        }
    }

    static void Header(List<Row> r, string title)
    {
        r.Add(new Row { Label = title, Header = true });
    }

    Button MakeButton(string text, EventHandler click)
    {
        var b = new Button { Text = text };
        StyleButton(b);
        b.Click += click;
        return b;
    }

    static void StyleButton(Button b)
    {
        b.FlatStyle = FlatStyle.Flat;
        b.FlatAppearance.BorderColor = Color.FromArgb(80, 80, 85);
        b.BackColor = Color.FromArgb(52, 52, 58);
        b.ForeColor = Color.FromArgb(225, 225, 225);
        b.AutoSize = true;
        b.Height = 26;
    }

    // ------------------------------------------------------------ settings
    void LoadSettings()
    {
        try
        {
            if (!File.Exists(settingsPath)) return;
            var s = File.ReadAllText(settingsPath);
            keepBest.Checked = s.Contains("keepBest=1");
            onTop.Checked = s.Contains("onTop=1");
            TopMost = onTop.Checked;
        }
        catch { }
    }

    void SaveSettings()
    {
        try { File.WriteAllText(settingsPath, "keepBest=" + (keepBest.Checked ? 1 : 0) + "\nonTop=" + (onTop.Checked ? 1 : 0) + "\n"); } catch { }
    }

    static Icon MakeIcon()
    {
        using (var bmp = new Bitmap(32, 32))
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            g.FillEllipse(new SolidBrush(Color.FromArgb(40, 150, 90)), 1, 1, 30, 30);
            using (var pen = new Pen(Color.White, 3))
                g.DrawLines(pen, new[] { new Point(6, 18), new Point(12, 18), new Point(15, 9), new Point(19, 24), new Point(22, 15), new Point(26, 15) });
            return Icon.FromHandle(bmp.GetHicon());
        }
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        timer.Stop();
        base.OnFormClosed(e);
    }
}

class DoubleBufferedPanel : Panel
{
    public DoubleBufferedPanel()
    {
        DoubleBuffered = true;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
    }
}

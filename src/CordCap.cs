// CordCap.exe - keeps Discord under a hard CPU cap, on chosen cores and on the chosen GPU, however
// Discord is started. Started at sign-in by the scheduled task "Discord (CPU capped)".
// Auto mode: a low cap while Discord is quiet, raised instantly when it's in front, under the mouse,
// playing sound, in a call or decoding video. Handles both the classic client (app-*) and the new one (phoenix-*,
// with its separate discord_media.exe), starting Discord through its own launcher so Discord picks the version.
//
// Usage: CordCap.exe [capPercent=10] [coresMaskHex=0 (all)] [extraDiscordArgs (used only if Discord's launcher is missing)]
// Choices made in the window are saved in settings.ini and win over the arguments.
// Build: see build.cmd next to this file.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

static class Program {
    public const string Version = "6.1";
    public static string TaskName { get { return Installer.TaskName; } }

    [STAThread]
    static void Main(string[] args) {
        // "CordCap.exe --toggle-gpu" (the desktop shortcut), --gpu-igpu, --gpu-main, --free-ram: hand the command to
        // the running CordCap (or start it through its task, which then picks the command up) and exit.
        if (args.Length > 0 && (args[0] == "--nv-apply" || args[0] == "--nv-reset" || args[0] == "--nv-read")) {
            // Run by CordCap itself in a separate process, so a crash inside NVIDIA's driver library can't stop the cap.
            string res;
            try {
                res = args[0] == "--nv-reset" ? Nv.Reset() : args[0] == "--nv-read" ? Nv.Current()
                    : Nv.Apply(args.Length > 1 ? int.Parse(args[1], CultureInfo.InvariantCulture) : 0);
            } catch (Exception ex) { res = "error: " + ex.Message; }
            try { File.WriteAllText(Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "nv-result.txt"), res); } catch { }
            return;
        }
        if (args.Length > 0 && args[0] == "--selftest") { Guard.SelfTest(args.Length > 1 ? args[1] : null, args.Length > 2 && args[2] == "live"); return; }
        // Double-clicked with no arguments: install if CordCap isn't installed, else open the running one's window.
        if (args.Length == 0 || args[0] == "--install") { Installer.Launch(args.Length > 0); return; }
        if (args[0] == "--uninstall") { Installer.UninstallFromOutside(); return; }
        if (Installer.TestMode) return;                        // test installs never run the watcher next to a real one
        if (args.Length > 0 && args[0].StartsWith("--")) {
            string here = Path.GetDirectoryName(Application.ExecutablePath);
            try { File.WriteAllText(Path.Combine(here, "command.txt"), args[0].Substring(2)); } catch { }
            Mutex running;
            if (!Mutex.TryOpenExisting(@"Local\CordCapWatcher", out running))
                try { Process.Start(new ProcessStartInfo("schtasks.exe", "/Run /TN \"" + TaskName + "\"") { CreateNoWindow = true, UseShellExecute = false }); } catch { }
            return;
        }
        bool created;
        var mutex = new Mutex(true, @"Local\CordCapWatcher", out created);
        if (!created) return;                                  // already running

        double pct = 10; ulong cores = 0; string extra = "--disable-renderer-accessibility";
        if (args.Length > 0) pct = double.Parse(args[0], CultureInfo.InvariantCulture);
        if (args.Length > 1) cores = Convert.ToUInt64(args[1].ToLowerInvariant().Replace("0x", ""), 16);
        if (args.Length > 2) extra = args[2];

        string dir = Path.GetDirectoryName(Application.ExecutablePath);
        if (!Guard.Init(pct, cores, extra, dir)) return;
        var t = new Thread(Guard.Loop); t.IsBackground = true; t.Priority = ThreadPriority.AboveNormal;
        t.SetApartmentState(ApartmentState.MTA); t.Start();

        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new Tray());
        GC.KeepAlive(mutex);
    }

    public static Image LoadLogo() {
        using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("logo.png"))
            return new Bitmap(Image.FromStream(s));
    }

    public static Icon LoadIcon(int size) {
        using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("logo.ico"))
            return new Icon(s, size, size);
    }
}

// ---------------------------------------------------------------- tray icon + window
class Tray : ApplicationContext {
    public static readonly int[] Presets = { 5, 8, 10, 12, 15, 20, 25 };
    readonly NotifyIcon icon; readonly ToolStripMenuItem capMenu, autoItem, gpuMenu, gpuToggle, ramItem, gameItem, encMenu, fpsMenu; StatusForm form;

    delegate void WinEventProc(IntPtr hook, uint ev, IntPtr hwnd, int obj, int child, uint thread, uint time);
    [DllImport("user32.dll")] static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr mod, WinEventProc proc, uint pid, uint tid, uint flags);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    readonly WinEventProc fgProc;   // kept alive for the hook's lifetime

    public Tray() {
        var menu = new ContextMenuStrip();
        menu.Items.Add("Open CordCap", null, delegate { ShowForm(); });
        gpuToggle = new ToolStripMenuItem("", null, delegate { Guard.SetGpu(Guard.Gpu == 2 ? 1 : 2); });   // one click, either way
        menu.Items.Add(gpuToggle);
        capMenu = new ToolStripMenuItem("CPU cap when active");
        foreach (int p in Presets) {
            int v = p;
            capMenu.DropDownItems.Add(new ToolStripMenuItem(v + "%" + (v < 10 ? "   (videos may pause)" : ""), null,
                                                            delegate { Guard.SetCap(v); }) { Tag = v });
        }
        menu.Items.Add(capMenu);
        autoItem = new ToolStripMenuItem("Auto: drop low when Discord is quiet", null, delegate { Guard.SetAuto(!Guard.Auto); });
        menu.Items.Add(autoItem);
        gpuMenu = new ToolStripMenuItem("GPU");
        foreach (var g in new[] { new KeyValuePair<int, string>(1, "AMD iGPU (power saving)"), new KeyValuePair<int, string>(2, "Main GPU (high performance)"),
                                  new KeyValuePair<int, string>(0, "Let Windows decide") }) {
            int v = g.Key;
            gpuMenu.DropDownItems.Add(new ToolStripMenuItem(g.Value, null, delegate { Guard.SetGpu(v); }) { Tag = v });
        }
        menu.Items.Add(gpuMenu);
        encMenu = new ToolStripMenuItem("Voice & video encoding GPU");
        foreach (var g in new[] { new KeyValuePair<int, string>(2, "Main GPU (best stream quality)"), new KeyValuePair<int, string>(0, "Same as Discord"),
                                  new KeyValuePair<int, string>(1, "AMD iGPU (power saving)") }) {
            int v = g.Key; encMenu.DropDownItems.Add(new ToolStripMenuItem(g.Value, null, delegate { Guard.SetEnc(v); }) { Tag = v });
        }
        fpsMenu = new ToolStripMenuItem("Frame cap when Discord draws on an NVIDIA GPU");
        foreach (int f in new[] { 30, 60, 0 }) {
            int v = f; fpsMenu.DropDownItems.Add(new ToolStripMenuItem(v == 0 ? "No cap" : v + " fps", null, delegate { Guard.SetRtxFps(v); }) { Tag = v });
        }
        menu.Items.Add(encMenu); menu.Items.Add(fpsMenu);
        menu.Items.Add("Free Discord's RAM now", null, delegate { Guard.RequestTrim(); });
        ramItem = new ToolStripMenuItem("RAM saver: free Discord's RAM when it's quiet", null, delegate { Guard.SetRamSaver(!Guard.RamSaver); });
        gameItem = new ToolStripMenuItem("Game mode: Discord steps back for full-screen games", null, delegate { Guard.SetGameMode(!Guard.GameMode); });
        menu.Items.Add(ramItem); menu.Items.Add(gameItem);
        menu.Items.Add("Restart Discord (capped)", null, delegate { Guard.RequestRestart(); });
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Remove CordCap...", null, delegate { Remove(null); });
        menu.Opening += delegate {
            foreach (ToolStripMenuItem it in capMenu.DropDownItems) it.Checked = (int)it.Tag == (int)Math.Round(Guard.Cap);
            foreach (ToolStripMenuItem it in gpuMenu.DropDownItems) it.Checked = (int)it.Tag == Guard.Gpu;
            foreach (ToolStripMenuItem it in encMenu.DropDownItems) it.Checked = (int)it.Tag == Guard.Enc;
            foreach (ToolStripMenuItem it in fpsMenu.DropDownItems) it.Checked = (int)it.Tag == Guard.RtxFps;
            autoItem.Checked = Guard.Auto; ramItem.Checked = Guard.RamSaver; gameItem.Checked = Guard.GameMode;
            gpuToggle.Text = "Switch Discord to the " + Guard.GpuLabel(Guard.Gpu == 2 ? 1 : 2);
            foreach (ToolStripMenuItem it in gpuMenu.DropDownItems)
                it.Text = (int)it.Tag == 1 ? Guard.GpuLabel(1) + " (power saving)" : (int)it.Tag == 2 ? Guard.GpuLabel(2) + " (high performance)" : "Let Windows decide";
            foreach (ToolStripMenuItem it in encMenu.DropDownItems)
                it.Text = (int)it.Tag == 2 ? Guard.GpuLabel(2) + " (best stream quality)" : (int)it.Tag == 1 ? Guard.GpuLabel(1) + " (power saving)" : "Same as Discord";
            autoItem.Text = "Auto: drop to " + Guard.QuietCap + "% when Discord is quiet";
        };

        icon = new NotifyIcon { Icon = Program.LoadIcon(SystemInformation.SmallIconSize.Width), ContextMenuStrip = menu,
                                Visible = true, Text = "CordCap" };
        icon.MouseClick += delegate(object s, MouseEventArgs e) { if (e.Button == MouseButtons.Left) ShowForm(); };

        var timer = new System.Windows.Forms.Timer { Interval = 1000 };
        string shown = "";
        timer.Tick += delegate {
            if (Guard.ShowRequested) { Guard.ShowRequested = false; ShowForm(); }
            if (Guard.UninstallRequested) { Guard.UninstallRequested = false; Remove(form); }
        };
        timer.Tick += delegate {
            string s = Guard.StatusShort; icon.Text = s.Length > 63 ? s.Substring(0, 63) : s;
            string sw = Guard.SwitchText;                           // say when a GPU switch has finished (or is waiting)
            if (sw != shown) { shown = sw; if (sw != "" && !sw.EndsWith("...")) icon.ShowBalloonTip(4000, "Discord GPU", sw, ToolTipIcon.Info); }
        };
        timer.Start();

        // Instant boost when Discord comes to the front (an OS event, nothing is injected into Discord).
        fgProc = delegate(IntPtr hook, uint ev, IntPtr hwnd, int obj, int child, uint thread, uint time) {
            uint pid; GetWindowThreadProcessId(hwnd, out pid); Guard.OnForeground(pid);
        };
        SetWinEventHook(3, 3, IntPtr.Zero, fgProc, 0, 0, 0x0000 | 0x0002);   // EVENT_SYSTEM_FOREGROUND, out of context, skip own
    }

    void ShowForm() {
        if (form == null || form.IsDisposed) {                 // built on demand, freed on close
            form = new StatusForm(this);
            form.FormClosed += delegate { form = null; Guard.WindowOpen = false; GC.Collect(); };
        }
        Guard.WindowOpen = true;
        form.Show(); form.Activate();
    }

    public void Remove(Form owner) {
        var r = MessageBox.Show(owner,
            "This removes CordCap completely:\r\n\r\n" +
            "  - Stops capping Discord and deletes the sign-in task\r\n" +
            "  - Clears Discord's forced GPU setting (back to \"Let Windows decide\")\r\n" +
            "  - Restarts Discord normally\r\n" +
            (Installer.IsInstalledCopy ? "  - Deletes CordCap's files and shortcuts\r\n\r\nRemove it now?"
             : "\r\nThe CordCap folder (" + Path.GetDirectoryName(Application.ExecutablePath) + ") is left in place; delete it whenever you like.\r\n\r\nRemove it now?"),
            "Remove CordCap", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
        if (r != DialogResult.Yes) return;
        string err = Guard.Uninstall();
        Installer.RemoveArtifacts();
        if (err != null) MessageBox.Show(owner, err, "Remove CordCap", MessageBoxButtons.OK, MessageBoxIcon.Error);
        icon.Visible = false;
        ExitThread();
    }
}

class StatusForm : Form {
    static readonly Color Bg = Color.FromArgb(24, 24, 28), Panel2 = Color.FromArgb(36, 36, 42),
        Fg = Color.FromArgb(235, 235, 240), Dim = Color.FromArgb(150, 150, 160),
        Lime = Color.FromArgb(140, 255, 0), Red = Color.FromArgb(230, 20, 40), Violet = Color.FromArgb(150, 0, 220),
        Amber = Color.FromArgb(255, 180, 0);
    static readonly Color SoftRed = Color.FromArgb(255, 105, 120), Body = Color.FromArgb(205, 205, 215);
    readonly Label big, sub, capValue, quietValue, mode, gpuStatus, gpuLive, profile, info, ramLive; readonly CheckBox auto, ramBox, gameBox;
    readonly Button gIgpu, gMain, gWin, qMinus, qPlus; readonly TextBox events; readonly Graph graph;
    readonly List<Button> presets = new List<Button>(); readonly ToolTip tips = new ToolTip();
    readonly System.Windows.Forms.Timer timer; bool refreshing;

    public StatusForm(Tray tray) {
        Text = "CordCap"; Icon = Program.LoadIcon(32);
        FormBorderStyle = FormBorderStyle.FixedSingle; MaximizeBox = false; StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(440, 844); BackColor = Bg; ForeColor = Fg; Font = new Font("Segoe UI", 9.5f);
        KeyPreview = true; KeyDown += delegate(object o, KeyEventArgs e) { if (e.KeyCode == Keys.Escape) Close(); };
        var ctl = new List<Control>();

        var logo = new PictureBox { Image = Program.LoadLogo(), SizeMode = PictureBoxSizeMode.Zoom,
                                    Bounds = new Rectangle(18, 16, 56, 56) };
        var title = L("CordCap", 84, 16); title.Font = new Font("Segoe UI", 16f, FontStyle.Bold);
        var tag = L("Watching Discord so it stays small.", 87, 50); tag.ForeColor = Dim;
        big = L("", 14, 80); big.Font = new Font("Segoe UI", 30f, FontStyle.Bold); big.ForeColor = Lime;
        sub = L("", 20, 134); sub.ForeColor = Dim; sub.AutoSize = false; sub.Size = new Size(404, 54);
        ctl.AddRange(new Control[] { logo, title, tag, big, sub });

        // active cap: - [10%] +  and presets
        var capLabel = L("Active cap", 18, 200); capLabel.ForeColor = Dim; ctl.Add(capLabel);
        var minus = SmallButton("−", 96, 196, 28, Panel2); minus.Click += delegate { Guard.SetCap(Guard.Cap - 1); Refresh2(); };
        capValue = ValueLabel(126, 196);
        var plus = SmallButton("+", 180, 196, 28, Panel2); plus.Click += delegate { Guard.SetCap(Guard.Cap + 1); Refresh2(); };
        ctl.AddRange(new Control[] { minus, capValue, plus });
        int x = 220;
        foreach (int p in new[] { 5, 8, 10, 15, 20 }) {
            int v = p; var b = SmallButton(v + "%", x, 196, 38, Panel2); b.Tag = v;
            b.Click += delegate { Guard.SetCap(v); Refresh2(); }; ctl.Add(b); presets.Add(b); x += 40;
        }

        // auto quiet cap
        auto = new CheckBox { Text = "Auto, quiet cap", Location = new Point(18, 232), AutoSize = true, ForeColor = Fg, UseMnemonic = false };
        auto.CheckedChanged += delegate { if (!refreshing) { Guard.SetAuto(auto.Checked); Refresh2(); } };
        qMinus = SmallButton("−", 140, 230, 28, Panel2); qMinus.Click += delegate { Guard.SetQuiet(Guard.QuietCap - 1); Refresh2(); };
        quietValue = ValueLabel(170, 230);
        qPlus = SmallButton("+", 224, 230, 28, Panel2); qPlus.Click += delegate { Guard.SetQuiet(Guard.QuietCap + 1); Refresh2(); };
        var qHint = L("when Discord is quiet", 258, 234); qHint.ForeColor = Dim;
        mode = L("", 18, 264); mode.AutoSize = false; mode.Size = new Size(404, 20); mode.AutoEllipsis = true;
        ctl.AddRange(new Control[] { auto, qMinus, quietValue, qPlus, qHint, mode });
        tips.SetToolTip(capValue, "Under 10%, videos in Discord may pause.");

        graph = new Graph { Bounds = new Rectangle(18, 290, 404, 96), BackColor = Panel2 }; ctl.Add(graph);

        // GPU choice
        var gpuLabel = L("GPU", 18, 402); gpuLabel.ForeColor = Dim; ctl.Add(gpuLabel);
        gIgpu = SmallButton(Guard.GpuLabel(1), 96, 398, 86, Panel2); gIgpu.AutoEllipsis = true; gIgpu.Click += delegate { PickGpu(1); };
        gMain = SmallButton(Guard.GpuLabel(2), 186, 398, 86, Panel2); gMain.AutoEllipsis = true; gMain.Click += delegate { PickGpu(2); };
        gWin = SmallButton("Windows decides", 276, 398, 146, Panel2); gWin.Click += delegate { PickGpu(0); };
        gpuStatus = L("", 18, 430); gpuStatus.AutoSize = false; gpuStatus.Size = new Size(404, 20); gpuStatus.AutoEllipsis = true;
        gpuLive = L("", 18, 430); gpuLive.AutoSize = false; gpuLive.Size = new Size(404, 36); gpuLive.ForeColor = Dim;
        profile = L("", 18, 470); profile.AutoSize = false; profile.Size = new Size(404, 54); profile.ForeColor = Body;
        ctl.AddRange(new Control[] { gIgpu, gMain, gWin, gpuStatus, gpuLive, profile });

        // RAM saver and game mode
        var ramLabel = L("RAM", 18, 560); ramLabel.ForeColor = Dim; ctl.Add(ramLabel);
        ramBox = new CheckBox { Text = "Free it when Discord is quiet", Location = new Point(96, 558), AutoSize = true, ForeColor = Fg, UseMnemonic = false };
        ramBox.CheckedChanged += delegate { if (!refreshing) { Guard.SetRamSaver(ramBox.Checked); Refresh2(); } };
        var bFree = SmallButton("Free now", 336, 556, 86, Panel2); bFree.Click += delegate { Guard.RequestTrim(); };
        ramLive = L("", 18, 588); ramLive.AutoSize = false; ramLive.Size = new Size(404, 20); ramLive.ForeColor = Dim;
        gameBox = new CheckBox { Text = "Game mode: Discord steps back during full-screen games", Location = new Point(18, 610),
                                 AutoSize = true, ForeColor = Fg, UseMnemonic = false };
        gameBox.CheckedChanged += delegate { if (!refreshing) { Guard.SetGameMode(gameBox.Checked); Refresh2(); } };
        ctl.AddRange(new Control[] { ramBox, bFree, ramLive, gameBox });

        info = L("", 18, 640); info.AutoSize = false; info.Size = new Size(404, 54); ctl.Add(info);
        var evLabel = L("Recent events", 18, 704); evLabel.ForeColor = Dim; ctl.Add(evLabel);
        events = new TextBox { Multiline = true, ReadOnly = true, BorderStyle = BorderStyle.None, BackColor = Panel2, ForeColor = Dim,
                               Font = new Font("Consolas", 8.5f), Bounds = new Rectangle(18, 724, 404, 64), ScrollBars = ScrollBars.None };
        ctl.Add(events);

        var bRestart = MakeButton("Restart Discord", 18, Violet); bRestart.Click += delegate { Guard.RequestRestart(); };
        var bLog = MakeButton("Open log", 158, Panel2);
        bLog.Click += delegate { try { Process.Start("notepad.exe", "\"" + Guard.LogPath + "\""); } catch { } };
        var bRemove = MakeButton("Remove...", 298, Panel2); bRemove.ForeColor = SoftRed; bRemove.Click += delegate { tray.Remove(this); };
        ctl.AddRange(new Control[] { bRestart, bLog, bRemove });
        Controls.AddRange(ctl.ToArray());

        timer = new System.Windows.Forms.Timer { Interval = 1000 };
        timer.Tick += delegate { Refresh2(); };
        timer.Start(); Refresh2();
        FormClosed += delegate { timer.Dispose(); };
    }

    void PickGpu(int v) {
        if (v == Guard.Gpu) return;
        Guard.SetGpu(v); Refresh2();
    }

    static Label L(string text, int x, int y) {
        return new Label { Text = text, AutoSize = true, Location = new Point(x, y), UseMnemonic = false };
    }

    static Label ValueLabel(int x, int y) {
        return new Label { AutoSize = false, Bounds = new Rectangle(x, y, 52, 26), TextAlign = ContentAlignment.MiddleCenter,
                           Font = new Font("Segoe UI", 11f, FontStyle.Bold), UseMnemonic = false };
    }

    static Color Shade(Color c, int d) {
        return Color.FromArgb(Math.Max(0, Math.Min(255, c.R + d)), Math.Max(0, Math.Min(255, c.G + d)), Math.Max(0, Math.Min(255, c.B + d)));
    }
    static void Tint(Button b, Color back) {          // background plus matching hover and pressed shades
        if (b.BackColor == back && b.FlatAppearance.MouseOverBackColor != Color.Empty) return;
        b.BackColor = back; b.FlatAppearance.MouseOverBackColor = Shade(back, 16); b.FlatAppearance.MouseDownBackColor = Shade(back, -10);
    }

    Button SmallButton(string text, int x, int y, int w, Color back) {
        var b = new Button { Text = text, Bounds = new Rectangle(x, y, w, 26), FlatStyle = FlatStyle.Flat,
                             ForeColor = Fg, Cursor = Cursors.Hand, UseMnemonic = false, Font = new Font("Segoe UI", 9f) };
        b.FlatAppearance.BorderSize = 0; Tint(b, back);
        return b;
    }

    Button MakeButton(string text, int x, Color back) {
        var b = new Button { Text = text, Bounds = new Rectangle(x, 802, 124, 30), FlatStyle = FlatStyle.Flat,
                             ForeColor = Color.White, Cursor = Cursors.Hand, UseMnemonic = false };
        b.FlatAppearance.BorderSize = 0; Tint(b, back);
        return b;
    }

    static string F(double v) { return v.ToString("F1", CultureInfo.InvariantCulture) + "%"; }

    void Refresh2() {
        refreshing = true;
        Guard.Snapshot s = Guard.Current; double rate = Guard.Applied;
        big.Text = s.Running ? F(s.Cpu) : "idle";
        big.ForeColor = s.Running && s.Cpu >= rate * 0.9 ? Red : Lime;
        sub.Text = s.Running
            ? "Discord's share of all CPU time, last 2 seconds. The cap holds this number. Task Manager reads about 10% higher (it counts boost clock)."
            : "Discord isn't running. It will be capped when it starts.";
        capValue.Text = Guard.Cap.ToString("0", CultureInfo.InvariantCulture) + "%";
        quietValue.Text = Guard.QuietCap.ToString("0", CultureInfo.InvariantCulture) + "%";
        auto.Checked = Guard.Auto;
        quietValue.ForeColor = Guard.Auto ? Fg : Dim;
        qMinus.Enabled = qPlus.Enabled = Guard.Auto;
        capValue.ForeColor = Guard.Cap < 10 ? Amber : Fg;          // the tooltip on it says why
        foreach (var b in presets) Tint(b, (int)b.Tag == (int)Math.Round(Guard.Cap) ? Violet : Panel2);
        mode.Text = "Now capped at " + rate.ToString("0", CultureInfo.InvariantCulture) + "%:  " + Guard.Reason;
        mode.ForeColor = Lime;

        Tint(gIgpu, Guard.Gpu == 1 ? Violet : Panel2);
        Tint(gMain, Guard.Gpu == 2 ? Violet : Panel2);
        Tint(gWin, Guard.Gpu == 0 ? Violet : Panel2);
        string sw = Guard.SwitchText;                               // result of the last switch, colored by outcome
        gpuStatus.Visible = sw != "";
        gpuStatus.Text = sw;
        gpuStatus.ForeColor = sw.StartsWith("Now on") ? Lime : sw.EndsWith("...") ? Fg : Amber;
        gpuLive.Top = sw != "" ? 450 : 430;
        gpuLive.Text = Guard.GpuText;
        profile.Top = gpuLive.Top + 40;
        profile.Text = Guard.ProfileText;
        ramBox.Checked = Guard.RamSaver; gameBox.Checked = Guard.GameMode; ramLive.Text = Guard.RamText;

        string cover = s.Total == 0 ? "-" : (s.Processes >= s.Total ? s.Processes + " of " + s.Total + "  (all)"
                                                                     : s.Processes + " of " + s.Total + "  (some started outside the cap)");
        info.Text = (s.Running ? "Last 30 s:  average " + F(s.Avg30) + ",  busiest second " + F(s.Peak30) + "\r\n" : "") +
                    "Processes capped:  " + cover + "\r\n" +
                    "Cores:  " + s.Cores;
        info.ForeColor = s.Total > 0 && s.Processes < s.Total ? Amber : Fg;
        events.Text = Guard.RecentEvents(4);
        graph.Values = Guard.History(); graph.Caps = Guard.CapHistory(); graph.Invalidate();
        refreshing = false;
    }

    class Graph : Control {
        public double[] Values = new double[0], Caps = new double[0];
        public Graph() { DoubleBuffered = true; }
        protected override void OnPaint(PaintEventArgs e) {
            var g = e.Graphics; g.SmoothingMode = SmoothingMode.AntiAlias;
            float w = Width, h = Height; double top = Math.Max(Guard.Cap, 1) * 1.5;
            float step = w / (Guard.HistoryLength - 1);
            // Readings never pass the cap and the scale tops out at 1.5x the cap, so the top band stays clear for the legend.
            string capNow = Caps.Length > 0 ? Caps[Caps.Length - 1].ToString("0", CultureInfo.InvariantCulture) + "%" : "";
            using (var f = new Font("Segoe UI", 7.5f)) using (var br = new SolidBrush(Dim)) {
                string legend = "last 2 minutes;  red = cap" + (capNow != "" ? " (" + capNow + ")" : "");
                g.DrawString(legend, f, br, w - g.MeasureString(legend, f).Width - 4, 3);
                if (Values.Length < 2) {
                    string wait = "Collecting readings...";
                    var sz = g.MeasureString(wait, f); g.DrawString(wait, f, br, (w - sz.Width) / 2, (h - sz.Height) / 2);
                }
            }
            if (Caps.Length >= 2) {
                var cp = new List<PointF>();
                for (int i = 0; i < Caps.Length; i++) {
                    float px = w - (Caps.Length - 1 - i) * step, py = (float)(h - Math.Min(Caps[i], top) / top * h);
                    if (i > 0) cp.Add(new PointF(px, cp[cp.Count - 1].Y));
                    cp.Add(new PointF(px, py));
                }
                using (var pen = new Pen(Red, 1) { DashStyle = DashStyle.Dash }) g.DrawLines(pen, cp.ToArray());
            }
            if (Values.Length < 2) return;
            var pts = new PointF[Values.Length];
            for (int i = 0; i < Values.Length; i++)
                pts[i] = new PointF(w - (Values.Length - 1 - i) * step, (float)(h - Math.Min(Values[i], top) / top * h));
            using (var pen = new Pen(Lime, 2)) g.DrawLines(pen, pts);
        }
    }
}

// ---------------------------------------------------------------- audio: is any Discord process playing or recording?
[ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")] class MMDeviceEnumeratorCo { }
[ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IMMDeviceEnumerator { [PreserveSig] int EnumAudioEndpoints(int flow, int mask, out IMMDeviceCollection c); }
[ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IMMDeviceCollection { [PreserveSig] int GetCount(out uint n); [PreserveSig] int Item(uint i, out IMMDevice d); }
[ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IMMDevice { [PreserveSig] int Activate(ref Guid iid, int ctx, IntPtr p, [MarshalAs(UnmanagedType.IUnknown)] out object o); }
[ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IAudioSessionManager2 {
    [PreserveSig] int GetAudioSessionControl(IntPtr a, int b, out IntPtr c);
    [PreserveSig] int GetSimpleAudioVolume(IntPtr a, int b, out IntPtr c);
    [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator e); }
[ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IAudioSessionEnumerator { [PreserveSig] int GetCount(out int n); [PreserveSig] int GetSession(int i, [MarshalAs(UnmanagedType.IUnknown)] out object s); }
[ComImport, Guid("bfb7ff88-7239-4fc9-8fa2-07c950be9c6d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IAudioSessionControl2 {
    [PreserveSig] int GetState(out int state);
    [PreserveSig] int GetDisplayName(out IntPtr a); [PreserveSig] int SetDisplayName(IntPtr a, IntPtr b);
    [PreserveSig] int GetIconPath(out IntPtr a); [PreserveSig] int SetIconPath(IntPtr a, IntPtr b);
    [PreserveSig] int GetGroupingParam(out Guid a); [PreserveSig] int SetGroupingParam(IntPtr a, IntPtr b);
    [PreserveSig] int RegisterAudioSessionNotification(IntPtr a); [PreserveSig] int UnregisterAudioSessionNotification(IntPtr a);
    [PreserveSig] int GetSessionIdentifier(out IntPtr a); [PreserveSig] int GetSessionInstanceIdentifier(out IntPtr a);
    [PreserveSig] int GetProcessId(out uint pid); }

[ComImport, Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IAudioMeterInformation { [PreserveSig] int GetPeakValue(out float v); }

// Discord opens the microphone only while it's in a voice call, so an open mic stream means "in a call" (even when
// everyone is silent). A speaker stream can sit open and silent, so for output only real sound counts.
static class AudioWatch {
    const float OutputAudible = 0.001f;
    static readonly List<IAudioSessionManager2> managers = new List<IAudioSessionManager2>();
    static readonly List<bool> isMic = new List<bool>();
    static DateTime builtAt = DateTime.MinValue;

    static void Build() {
        foreach (var m in managers) Marshal.ReleaseComObject(m);
        managers.Clear(); isMic.Clear();
        var en = (IMMDeviceEnumerator)new MMDeviceEnumeratorCo();
        foreach (int flow in new[] { 0, 1 }) {                 // render (speakers/headset) and capture (microphones)
            IMMDeviceCollection col;
            if (en.EnumAudioEndpoints(flow, 1, out col) != 0) continue;
            uint n; col.GetCount(out n);
            for (uint i = 0; i < n; i++) {
                IMMDevice d; if (col.Item(i, out d) != 0) continue;
                Guid iid = typeof(IAudioSessionManager2).GUID; object o;
                if (d.Activate(ref iid, 23, IntPtr.Zero, out o) == 0) { managers.Add((IAudioSessionManager2)o); isMic.Add(flow == 1); }
                Marshal.ReleaseComObject(d);
            }
            Marshal.ReleaseComObject(col);
        }
        Marshal.ReleaseComObject(en);
        builtAt = DateTime.Now;
    }

    // True if one of these processes is making sound, or its microphone stream hears speech.
    public static bool Audible(HashSet<uint> pids) {
        if ((DateTime.Now - builtAt).TotalSeconds > 15) Build();   // picks up new or unplugged devices
        bool active = false;
        for (int mi = 0; mi < managers.Count && !active; mi++) {
            var m = managers[mi]; bool mic = isMic[mi];
            IAudioSessionEnumerator e;
            try { if (m.GetSessionEnumerator(out e) != 0) continue; } catch { builtAt = DateTime.MinValue; continue; }
            int n; e.GetCount(out n);
            for (int i = 0; i < n && !active; i++) {
                object o; if (e.GetSession(i, out o) != 0) continue;
                var c = o as IAudioSessionControl2;
                if (c != null) {
                    uint pid; int st;
                    if (c.GetProcessId(out pid) >= 0 && pids.Contains(pid) && c.GetState(out st) == 0 && st == 1) {
                        var meter = o as IAudioMeterInformation; float peak;
                        if (mic || (meter != null && meter.GetPeakValue(out peak) == 0 && peak >= OutputAudible)) active = true;
                    }
                }
                Marshal.ReleaseComObject(o);
            }
            Marshal.ReleaseComObject(e);
        }
        return active;
    }
}

// ---------------------------------------------------------------- GPU: which adapter Discord draws on, and video decoding
[ComImport, Guid("770aae78-f26f-4dba-a829-253c83d1b387"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IDXGIFactory1 {
    void SetPrivateData(); void SetPrivateDataInterface(); void GetPrivateData(); void GetParent();
    void EnumAdapters(); void MakeWindowAssociation(); void GetWindowAssociation(); void CreateSwapChain(); void CreateSoftwareAdapter();
    [PreserveSig] int EnumAdapters1(uint i, out IDXGIAdapter1 a); }
[ComImport, Guid("29038f61-3839-4626-91fd-086879011a05"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IDXGIAdapter1 {
    void SetPrivateData(); void SetPrivateDataInterface(); void GetPrivateData(); void GetParent();
    [PreserveSig] int EnumOutputs(uint i, out IntPtr output); void GetDesc(); void CheckInterfaceSupport();
    [PreserveSig] int GetDesc1(out DXGI_ADAPTER_DESC1 d); }
[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
struct DXGI_ADAPTER_DESC1 {
    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
    public uint VendorId, DeviceId, SubSysId, Revision;
    public UIntPtr DedicatedVideoMemory, DedicatedSystemMemory, SharedSystemMemory;
    public uint LuidLow; public int LuidHigh; public uint Flags; }

static class GpuWatch {
    [DllImport("dxgi.dll")] static extern int CreateDXGIFactory1(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object f);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] static extern int PdhOpenQuery(string src, IntPtr user, out IntPtr q);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] static extern int PdhAddEnglishCounter(IntPtr q, string path, IntPtr user, out IntPtr c);
    [DllImport("pdh.dll")] static extern int PdhCollectQueryData(IntPtr q);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    static extern int PdhGetFormattedCounterArray(IntPtr c, uint fmt, ref uint size, out uint count, IntPtr items);

    static readonly Dictionary<string, string> names = new Dictionary<string, string>();   // "0x00000000_0x00014ee4" -> adapter name
    static IntPtr query, counter;

    public static void Init() {
        try {
            Guid iid = typeof(IDXGIFactory1).GUID; object o;
            if (CreateDXGIFactory1(ref iid, out o) == 0) {
                var f = (IDXGIFactory1)o; IDXGIAdapter1 a;
                for (uint i = 0; f.EnumAdapters1(i, out a) == 0; i++) {
                    DXGI_ADAPTER_DESC1 d;
                    if (a.GetDesc1(out d) == 0 && (d.Flags & 2) == 0)          // skip the software adapter
                    { string key = "0x" + d.LuidHigh.ToString("x8") + "_0x" + d.LuidLow.ToString("x8");
                      names[key] = d.Description.Trim(); vram[key] = d.DedicatedVideoMemory.ToUInt64();
                      int mon = 0; IntPtr op; while (a.EnumOutputs((uint)mon, out op) == 0) { Marshal.Release(op); mon++; }
                      ulong mem = d.DedicatedVideoMemory.ToUInt64();
                      adapters[key] = new Adapter { Luid = key, Name = d.Description.Trim(), Vendor = d.VendorId, Vram = mem, Monitors = mon,
                          Integrated = d.VendorId == 0x8086 ? mem < (2UL << 30) : d.VendorId == 0x1002 && mem < (2UL << 30),
                          Driver = DriverVersion(d.Description.Trim()) }; }
                    Marshal.ReleaseComObject(a);
                }
                Marshal.ReleaseComObject(f);
            }
        } catch { }
        if (PdhOpenQuery(null, IntPtr.Zero, out query) == 0)
            PdhAddEnglishCounter(query, @"\GPU Engine(*)\Utilization Percentage", IntPtr.Zero, out counter);
        if (PdhOpenQuery(null, IntPtr.Zero, out memQuery) == 0) {
            PdhAddEnglishCounter(memQuery, @"\GPU Process Memory(*)\Dedicated Usage", IntPtr.Zero, out memDed);
            PdhAddEnglishCounter(memQuery, @"\GPU Process Memory(*)\Shared Usage", IntPtr.Zero, out memShared);
        }
    }

    // ---- v6: what each GPU is, so the profile can be tailored to it
    public class Adapter {
        public string Luid, Name, Driver; public uint Vendor; public ulong Vram; public int Monitors; public bool Integrated;
        public string Brand { get { return Vendor == 0x10DE ? "NVIDIA" : Vendor == 0x1002 ? "AMD" : Vendor == 0x8086 ? "Intel" : "other"; } }
        public string Short {      // "AMD Radeon(TM) Graphics (built-in, 512 MB, driver 32.0.x, no monitors)"
            get { return Name + " (" + (Integrated ? "built-in" : "graphics card") + ", " + (Vram >= (1UL << 30) ? (Vram >> 30) + " GB" : (Vram >> 20) + " MB") +
                         (Driver != null ? ", driver " + Driver : "") + ", " + (Monitors == 0 ? "no monitors" : Monitors + " monitor" + (Monitors > 1 ? "s" : "")) + ")"; } }
    }
    static readonly Dictionary<string, Adapter> adapters = new Dictionary<string, Adapter>();
    public static Adapter Get(string luid) { Adapter a; return luid != null && adapters.TryGetValue(luid, out a) ? a : null; }
    public static bool HasNvidia { get { foreach (var a in adapters.Values) if (a.Vendor == 0x10DE) return true; return false; } }
    public static Adapter MonitorGpu() { Adapter best = null; foreach (var a in adapters.Values) if (best == null || a.Monitors > best.Monitors) best = a; return best; }

    static string DriverVersion(string name) {       // from the display-adapter class key, matched by name
        try {
            using (var cls = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}"))
                foreach (var sub in cls.GetSubKeyNames()) {
                    if (sub.Length != 4) continue;
                    try { using (var k = cls.OpenSubKey(sub))
                        if (k != null && string.Equals(k.GetValue("DriverDesc") as string, name, StringComparison.OrdinalIgnoreCase)) return k.GetValue("DriverVersion") as string; }
                    catch { }
                }
        } catch { }
        return null;
    }

    // Which adapter a GPU choice means: the iGPU has the least dedicated memory, the main GPU the most
    // (what Windows' "power saving" / "high performance" pick comes down to). null for "Windows decides".
    static readonly Dictionary<string, ulong> vram = new Dictionary<string, ulong>();
    static IntPtr memQuery, memDed, memShared;
    public static string TargetLuid(int pref) {
        if (pref == 0 || vram.Count < 2) return null;
        string best = null;
        foreach (var kv in vram) if (best == null || (pref == 1 ? kv.Value < vram[best] : kv.Value > vram[best])) best = kv.Key;
        return best;
    }
    public static string ShortName(string n) {      // "NVIDIA GeForce RTX 5070 Ti" -> "RTX 5070 Ti", "AMD Radeon(TM) Graphics" -> "AMD Radeon"
        return n.Replace("NVIDIA GeForce ", "").Replace("(TM) Graphics", "").Replace("(TM)", "").Replace("(R)", "").Trim();
    }
    public static string Name(string luid) { string n; return luid != null && names.TryGetValue(luid, out n) ? n : "GPU " + luid; }

    static List<KeyValuePair<string, double>> ReadArray(IntPtr c) {
        var list = new List<KeyValuePair<string, double>>();
        uint size = 0, count;
        PdhGetFormattedCounterArray(c, 0x200 | 0x8000, ref size, out count, IntPtr.Zero);
        if (size == 0) return list;
        IntPtr buf = Marshal.AllocHGlobal((int)size);
        try {
            if (PdhGetFormattedCounterArray(c, 0x200 | 0x8000, ref size, out count, buf) != 0) return list;
            int stride = IntPtr.Size == 8 ? 24 : 16;
            for (int i = 0; i < count; i++) {
                IntPtr item = buf + i * stride;
                string name = Marshal.PtrToStringUni(Marshal.ReadIntPtr(item));
                if (name == null || (uint)Marshal.ReadInt32(item + IntPtr.Size) > 1) continue;
                list.Add(new KeyValuePair<string, double>(name.ToLowerInvariant(), BitConverter.Int64BitsToDouble(Marshal.ReadInt64(item + IntPtr.Size + 8))));
            }
        } finally { Marshal.FreeHGlobal(buf); }
        return list;
    }

    // GPU memory (MB, dedicated + shared) each of these processes holds on each adapter.
    public static Dictionary<uint, Dictionary<string, double>> MemoryByPid(HashSet<uint> pids) {
        var r = new Dictionary<uint, Dictionary<string, double>>();
        if (memQuery == IntPtr.Zero || PdhCollectQueryData(memQuery) != 0) return r;
        var all = ReadArray(memDed); all.AddRange(ReadArray(memShared));
        foreach (var kv in all) {
            uint pid = PidOf(kv.Key); int at = kv.Key.IndexOf("_luid_");
            if (!pids.Contains(pid) || at < 0 || kv.Key.Length < at + 6 + 21) continue;
            string luid = kv.Key.Substring(at + 6, 21);
            Dictionary<string, double> m; if (!r.TryGetValue(pid, out m)) r[pid] = m = new Dictionary<string, double>();
            double t; m.TryGetValue(luid, out t); m[luid] = t + kv.Value / (1024 * 1024);
        }
        return r;
    }

    // The adapter a process really uses: the one holding most of its GPU memory (null if it barely uses a GPU).
    // A process drawing on the iGPU still holds a little on the GPU the monitors are wired to, for showing its frames.
    public static string MainAdapter(Dictionary<string, double> m) {
        string best = null; double total = 0;
        foreach (var kv in m) { total += kv.Value; if (best == null || kv.Value > m[best]) best = kv.Key; }
        return total >= 20 ? best : null;
    }

    public class Reading { public bool Decoding; public string Text; }

    static uint PidOf(string lower) {          // "pid_1234_luid_..." -> 1234
        int end = lower.IndexOf('_', 4); uint p;
        return lower.StartsWith("pid_") && end > 4 && uint.TryParse(lower.Substring(4, end - 4), out p) ? p : 0;
    }

    // One PDH sample: the busiest adapter for 3D in Discord's GPU process, and whether any of Discord's
    // processes (the GPU process, or the new client's discord_media.exe) is using a video decoder.
    public static Reading Sample(uint gpuPid, HashSet<uint> pids) {
        var r = new Reading { Text = "" };
        if (query == IntPtr.Zero || pids.Count == 0) return r;
        if (PdhCollectQueryData(query) != 0) return r;
        uint size = 0, count;
        PdhGetFormattedCounterArray(counter, 0x200 | 0x8000, ref size, out count, IntPtr.Zero);
        if (size == 0) return r;
        IntPtr buf = Marshal.AllocHGlobal((int)size);
        try {
            if (PdhGetFormattedCounterArray(counter, 0x200 | 0x8000, ref size, out count, buf) != 0) return r;
            string tag = "pid_" + gpuPid + "_luid_"; var load = new Dictionary<string, double>();
            int stride = IntPtr.Size == 8 ? 24 : 16;
            for (int i = 0; i < count; i++) {
                IntPtr item = buf + i * stride;
                string name = Marshal.PtrToStringUni(Marshal.ReadIntPtr(item));
                if (name == null) continue;
                string lower = name.ToLowerInvariant();
                if (!pids.Contains(PidOf(lower))) continue;
                uint status = (uint)Marshal.ReadInt32(item + IntPtr.Size);
                if (status > 1) continue;
                double v = BitConverter.Int64BitsToDouble(Marshal.ReadInt64(item + IntPtr.Size + 8));
                if ((lower.Contains("decode") || lower.Contains("video codec")) && v > 0.5) r.Decoding = true;
                if (gpuPid == 0 || !lower.StartsWith(tag) || lower.Length < tag.Length + 21) continue;
                string luid = lower.Substring(tag.Length, 21);                  // 0x00000000_0x00014ee4
                if (lower.Contains("engtype_3d")) { double t; load.TryGetValue(luid, out t); load[luid] = t + v; }
            }
            var parts = new List<KeyValuePair<string, double>>(load);
            parts.Sort(delegate(KeyValuePair<string, double> a, KeyValuePair<string, double> b) { return b.Value.CompareTo(a.Value); });
            var sb = new StringBuilder();
            for (int i = 0; i < parts.Count; i++) {
                string n; if (!names.TryGetValue(parts[i].Key, out n)) n = "GPU " + parts[i].Key; n = ShortName(n);
                if (i == 0) sb.Append("Drawing on: " + n + " (" + parts[i].Value.ToString("F1", CultureInfo.InvariantCulture) + "% busy)");
                else if (parts[i].Value >= 0.05) sb.Append("\r\nAlso " + n + " " + parts[i].Value.ToString("F1", CultureInfo.InvariantCulture) +
                                                          "% (puts Discord on your monitors)");
            }
            r.Text = sb.ToString();
        } finally { Marshal.FreeHGlobal(buf); }
        return r;
    }
}

// ---------------------------------------------------------------- the watcher itself
static class Guard {
    [StructLayout(LayoutKind.Sequential)] struct CPU_RATE { public uint Flags; public uint Rate; }
    [StructLayout(LayoutKind.Sequential)] struct ACCOUNTING {
        public long TotalUserTime, TotalKernelTime, ThisPeriodUserTime, ThisPeriodKernelTime;
        public uint PageFaults, TotalProcesses, ActiveProcesses, TerminatedProcesses; }
    [StructLayout(LayoutKind.Sequential)] struct BASIC_LIMIT {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit; public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize; public uint ActiveProcessLimit;
        public UIntPtr Affinity; public uint PriorityClass, SchedulingClass; }
    [StructLayout(LayoutKind.Sequential)] struct EXTENDED_LIMIT {
        public BASIC_LIMIT Basic; public ulong Io1, Io2, Io3, Io4, Io5, Io6;
        public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct STARTUPINFO { public int cb; public string lpReserved, lpDesktop, lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2; public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError; }
    [StructLayout(LayoutKind.Sequential)] struct PROCESS_INFORMATION { public IntPtr hProcess, hThread; public int pid, tid; }
    [StructLayout(LayoutKind.Sequential)] struct PBI {
        public IntPtr ExitStatus, PebBaseAddress, AffinityMask, BasePriority, UniqueProcessId, InheritedFromUniqueProcessId; }
    [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] static extern IntPtr CreateJobObject(IntPtr a, string n);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] static extern IntPtr OpenJobObject(uint access, bool inherit, string n);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool DuplicateHandle(IntPtr srcProc, IntPtr src, IntPtr dstProc, out IntPtr dst, uint access, bool inherit, uint options);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool SetInformationJobObject(IntPtr j, int c, ref CPU_RATE i, uint l);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool QueryInformationJobObject(IntPtr j, int c, out CPU_RATE i, uint l, IntPtr r);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool QueryInformationJobObject(IntPtr j, int c, out ACCOUNTING i, uint l, IntPtr r);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool QueryInformationJobObject(IntPtr j, int c, out EXTENDED_LIMIT i, uint l, IntPtr r);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool AssignProcessToJobObject(IntPtr j, IntPtr p);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool IsProcessInJob(IntPtr p, IntPtr j, out bool r);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool CreateProcess(string app, StringBuilder cmd, IntPtr pa, IntPtr ta, bool inherit, uint flags,
                                     IntPtr env, string dir, ref STARTUPINFO si, out PROCESS_INFORMATION pi);
    [DllImport("kernel32.dll", SetLastError = true)] static extern uint ResumeThread(IntPtr t);
    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool TerminateProcess(IntPtr p, uint c);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool SetPriorityClass(IntPtr p, uint c);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool SetProcessAffinityMask(IntPtr p, UIntPtr m);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetProcessTimes(IntPtr p, out long c, out long e, out long k, out long u);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool QueryFullProcessImageName(IntPtr p, uint f, StringBuilder s, ref uint n);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll")] static extern uint GetProcessId(IntPtr p);
    [DllImport("psapi.dll")] static extern bool EnumProcesses([Out] uint[] ids, uint cb, out uint needed);
    [DllImport("psapi.dll")] static extern bool EmptyWorkingSet(IntPtr p);
    [DllImport("ntdll.dll")] static extern int NtQueryInformationProcess(IntPtr h, int cls, ref PBI pbi, int len, out int ret);
    [DllImport("ntdll.dll")] static extern int NtQueryInformationProcess(IntPtr h, int cls, IntPtr buf, int len, out int ret);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(POINT p);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);

    const uint NORMAL_PRIORITY = 0x20, CREATE_SUSPENDED = 0x4, BREAKAWAY = 0x01000000, QUERY = 0x1000;
    const uint ACCESS = 0x0001 | 0x0100 | 0x0200 | QUERY;   // terminate, set quota, set info, query limited
    const string GpuKey = @"Software\Microsoft\DirectX\UserGpuPreferences";
    const double SafeRestartAge = 20;                        // seconds: a Discord this young can't be in a call yet
    const double QuietHold = 10;                             // seconds of quiet before dropping to the quiet cap
    public const int HistoryLength = 120;                    // 120 one-second points = 2 minutes

    public class Snapshot { public bool Running; public double Cpu, Avg30, Peak30; public uint Processes; public int Total; public string Cores; }
    class Info { public string path; public uint ppid; public bool done, gpu, mainWin; }   // mainWin: Discord.exe with no --type (the app itself)

    // One job holds Discord. It is replaced with a fresh, empty one whenever Discord starts again, because Windows
    // only lets a process that is already in another job (Discord's launcher puts it in one) join an EMPTY job.
    static IntPtr job; static readonly object jobLock = new object();
    static string root, stubPath, extraArgs, coresText, settingsPath, jobNamePath; static ulong affinity;
    static volatile bool restartRequested, stopped, breakawayOk = true, boostNow;
    static double cap = 10, quiet = 5, applied; static bool auto = true; static int gpu = 1;
    static volatile HashSet<uint> discordPids = new HashSet<uint>();
    static DateTime discordStarted = DateTime.MinValue, quietSince = DateTime.MinValue; static int gpuRestarts;
    static readonly object histLock = new object();
    static readonly Queue<double> hist = new Queue<double>(), capHist = new Queue<double>();
    public static string LogPath;
    public static volatile Snapshot Current = new Snapshot { Cores = "" };
    public static volatile string StatusShort = "CordCap: starting", Reason = "starting", GpuText = "";
    public static volatile bool WindowOpen;

    public static double Cap { get { return cap; } }
    public static double QuietCap { get { return quiet; } }
    public static bool Auto { get { return auto; } }
    public static int Gpu { get { return gpu; } }
    public static double Applied { get { return applied; } }
    public static void RequestRestart() { restartRequested = true; }
    public static double[] History() { lock (histLock) return hist.ToArray(); }
    public static double[] CapHistory() { lock (histLock) return capHist.ToArray(); }

    static void Log(string m) {
        try {
            if (File.Exists(LogPath) && new FileInfo(LogPath).Length > 256 * 1024) File.Delete(LogPath);
            File.AppendAllText(LogPath, DateTime.Now.ToString("s") + "  " + m + Environment.NewLine);
        } catch { }
    }

    public static string RecentEvents(int n) {
        try {
            var lines = File.ReadAllLines(LogPath); int from = Math.Max(0, lines.Length - n);
            var sb = new StringBuilder();
            for (int i = from; i < lines.Length; i++) sb.Append(lines[i].Length > 11 ? lines[i].Substring(11) : lines[i]).Append("\r\n");
            return sb.ToString();
        } catch { return ""; }
    }

    static string DescribeCores(ulong mask) {
        if (mask == 0) return "all";
        var cpus = new List<string>(); var phys = new List<string>();
        for (int i = 0; i < 64; i++) if ((mask & (1UL << i)) != 0) { cpus.Add(i.ToString()); if (!phys.Contains((i / 2).ToString())) phys.Add((i / 2).ToString()); }
        var runs = new List<string>();                  // 12, 13, 14, 15 -> 12-15
        for (int i = 0; i < cpus.Count; ) {
            int a = int.Parse(cpus[i]), j = i;
            while (j + 1 < cpus.Count && int.Parse(cpus[j + 1]) == int.Parse(cpus[j]) + 1) j++;
            runs.Add(j > i ? a + "\u2013" + cpus[j] : cpus[i]); i = j + 1;
        }
        return "CPUs " + string.Join(", ", runs.ToArray()) + " (physical cores " + string.Join(" & ", phys.ToArray()) + ", the last two)";
    }

    // ---- settings
    static void Save() {
        try {
            File.WriteAllText(settingsPath, string.Format(CultureInfo.InvariantCulture,
                "cap={0}\r\nquiet={1}\r\nauto={2}\r\ngpu={3}\r\nram={4}\r\ngame={5}\r\nenc={6}\r\nrtxfps={7}\r\n", cap, quiet, auto ? 1 : 0, gpu, ramSaver ? 1 : 0, gameMode ? 1 : 0, enc, rtxFps));
        } catch { }
    }

    static void Load() {
        try {
            foreach (var line in File.ReadAllLines(settingsPath)) {
                int eq = line.IndexOf('='); if (eq < 0) continue;
                string k = line.Substring(0, eq).Trim(); double v;
                if (!double.TryParse(line.Substring(eq + 1), NumberStyles.Float, CultureInfo.InvariantCulture, out v)) continue;
                if (k == "cap") cap = Clamp(v); else if (k == "quiet") quiet = Clamp(v);
                else if (k == "ram") ramSaver = v != 0; else if (k == "game") gameMode = v != 0;
                else if (k == "enc" && (v == 0 || v == 1 || v == 2)) enc = (int)v; else if (k == "rtxfps" && v >= 0 && v <= 240) rtxFps = (int)v;
                else if (k == "auto") auto = v != 0; else if (k == "gpu" && (v == 0 || v == 1 || v == 2)) gpu = (int)v;
            }
        } catch { }
    }

    static double Clamp(double v) { return Math.Max(1, Math.Min(50, Math.Round(v))); }

    // ---- the cap
    static bool ApplyRate(IntPtr j, double pct) {
        var r = new CPU_RATE { Flags = 0x1 | 0x4, Rate = (uint)Math.Round(pct * 100) };   // ENABLE | HARD_CAP, hundredths of a %
        if (!SetInformationJobObject(j, 15, ref r, 8)) { Log("could not set the cap: error " + Marshal.GetLastWin32Error()); return false; }
        CPU_RATE back;
        if (!QueryInformationJobObject(j, 15, out back, 8, IntPtr.Zero) || back.Rate != r.Rate || (back.Flags & 0x5) != 0x5) {
            Log("cap did not stick (read back flags 0x" + back.Flags.ToString("X") + ", rate " + back.Rate + ")"); return false; }
        return true;
    }

    // Set the job to a rate (caller holds jobLock). Returns false and keeps the old rate if Windows refuses.
    static bool SetRate(double pct) {
        if (job == IntPtr.Zero) { applied = pct; return true; }
        if (!ApplyRate(job, pct)) return false;
        applied = pct; return true;
    }

    // Jobs are named, and the name is kept in job.txt, so a restarted or updated CordCap can take over the
    // running Discord's job instead of restarting Discord.
    static string pendingName;
    static IntPtr NewJob() {
        pendingName = @"Local\CordCapJob-" + DateTime.Now.Ticks.ToString(CultureInfo.InvariantCulture);
        IntPtr j = CreateJobObject(IntPtr.Zero, pendingName);
        if (j == IntPtr.Zero) { Log("could not create a job: error " + Marshal.GetLastWin32Error()); return IntPtr.Zero; }
        if (!ApplyRate(j, cap)) { CloseHandle(j); return IntPtr.Zero; }   // every new Discord starts at the active cap
        return j;
    }

    static void UseJob(IntPtr j) {          // caller holds jobLock
        if (job != IntPtr.Zero) CloseHandle(job);
        job = j; applied = cap; resetMeter = true; quietSince = DateTime.MinValue; Reason = "Discord is starting";
        try { File.WriteAllText(jobNamePath, pendingName); } catch { }
    }

    static uint Active(IntPtr j) {
        ACCOUNTING a;
        return QueryInformationJobObject(j, 1, out a, (uint)Marshal.SizeOf(typeof(ACCOUNTING)), IntPtr.Zero) ? a.ActiveProcesses : 0;
    }

    static void FreshJobIfEmpty() {
        lock (jobLock) {
            if (job != IntPtr.Zero && Active(job) > 0) return;
            IntPtr j = NewJob(); if (j != IntPtr.Zero) UseJob(j);
        }
    }

    public static void SetCap(double pct) {
        pct = Clamp(pct); if (pct == cap) return;
        lock (jobLock) {
            bool wasActive = applied == cap || !auto; cap = pct;
            if (wasActive) SetRate(cap);
        }
        Save(); Log("active cap set to " + pct + "%");
    }

    public static void SetQuiet(double pct) {
        pct = Clamp(pct); if (pct == quiet) return;
        lock (jobLock) { bool wasQuiet = auto && applied == quiet && applied != cap; quiet = pct; if (wasQuiet) SetRate(quiet); }
        Save(); Log("quiet cap set to " + pct + "%");
    }

    public static void SetAuto(bool on) {
        if (on == auto) return;
        auto = on;
        if (!on) lock (jobLock) { SetRate(cap); Reason = "auto mode is off"; }
        quietSince = DateTime.MinValue;
        Save(); Log("auto mode " + (on ? "on: " + quiet + "% when Discord is quiet, " + cap + "% when active" : "off: fixed " + cap + "%"));
    }

    // Called on the UI thread by the foreground event hook: boost before Discord starts handling the click.
    public static void OnForeground(uint pid) {
        if (!auto || !discordPids.Contains(pid)) return;
        lock (jobLock) { if (applied != cap && SetRate(cap)) Reason = "Discord is in front"; }
        quietSince = DateTime.MinValue; boostNow = true;
    }

    public static void SetGpu(int v) {
        if (v == gpu) return;
        gpu = v; Save();
        Log("GPU set to " + (v == 1 ? "AMD iGPU" : v == 2 ? "main GPU" : "Windows' choice"));
        profileDirty = true;                                   // profile and switch both run on the watcher thread
        switchStep = 1; SwitchText = "Switching...";
    }

    // ---- v6: a profile tailored to the GPUs involved, applied per Discord program
    public static volatile string ProfileText = "";
    static volatile bool profileDirty = true;
    static volatile string runningFolder;                    // version folder of the running Discord, if known
    public static int Enc { get { return enc; } }
    public static int RtxFps { get { return rtxFps; } }
    public static void SetEnc(int v) { if (v == enc) return; enc = v; Save(); Log("video-encoding GPU set to " + (v == 0 ? "same as Discord" : v == 1 ? "iGPU" : "main GPU")); profileDirty = true; }
    public static void SetRtxFps(int v) { if (v == rtxFps) return; rtxFps = v; Save(); Log("frame cap on NVIDIA set to " + (v == 0 ? "none" : v + " fps")); profileDirty = true; }

    // What the profile will be for the current choices, without changing anything (also used by the dry run).
    public static string PlanProfile() {
        var ui = GpuWatch.Get(GpuWatch.TargetLuid(gpu)); var media = GpuWatch.Get(GpuWatch.TargetLuid(PrefFor("media")));
        var mon = GpuWatch.MonitorGpu();
        var sb = new StringBuilder();
        sb.Append("Interface (Discord.exe): " + (ui != null ? ui.Short : "Windows' choice"));
        if (ui != null && mon != null && ui.Luid != mon.Luid && ui.Monitors == 0 && mon.Monitors > 0)
            sb.Append("; each frame is copied to the " + mon.Name + " that runs your monitors (a small, steady cost)");
        bool classic = runningFolder != null && !File.Exists(Path.Combine(runningFolder, "discord_media.exe"));
        sb.Append("\r\nVoice & video (discord_media.exe): " + (media != null ? media.Name : "Windows' choice") +
                  (media != null && media.Vendor == 0x10DE ? " preferred (NVENC)" : media != null && media.Vendor == 0x1002 ? " preferred (AMF)" :
                   media != null && media.Vendor == 0x8086 ? " preferred (Quick Sync)" : "") +
                  (media != null ? "; the engine may still pick its own encoder" : "") +
                  (classic ? "  (the classic client runs voice/video inside Discord.exe, so this applies once Discord moves to its new client)" : ""));
        if (GpuWatch.HasNvidia)
            sb.Append("\r\nNVIDIA profile for Discord.exe: power Normal" +
                      (ui != null && ui.Vendor == 0x10DE ? (rtxFps > 0 ? ", frame cap " + rtxFps + " fps" : ", no frame cap") : ", no frame cap (it isn't drawing on the RTX)"));
        return sb.ToString();
    }

    static string NvChild(string args) {
        string dir = Path.GetDirectoryName(LogPath), res = Path.Combine(dir, "nv-result.txt");
        try {
            if (File.Exists(res)) File.Delete(res);
            var p = Process.Start(new ProcessStartInfo(Application.ExecutablePath, args) { UseShellExecute = false, CreateNoWindow = true });
            if (!p.WaitForExit(15000)) { try { p.Kill(); } catch { } return "NVIDIA settings timed out (left as they were)"; }
            return File.Exists(res) ? File.ReadAllText(res) : "NVIDIA settings helper exited with code " + p.ExitCode;
        } catch (Exception ex) { return "NVIDIA settings helper failed: " + ex.Message; }
    }

    static string ShortName(GpuWatch.Adapter a) {
        return a == null ? "Windows' choice" : GpuWatch.ShortName(a.Name);
    }
    // Three short lines for the window; the full profile goes to the log.
    public static string ProfileShort() {
        var ui = GpuWatch.Get(GpuWatch.TargetLuid(gpu)); var media = GpuWatch.Get(GpuWatch.TargetLuid(PrefFor("media")));
        var mon = GpuWatch.MonitorGpu();
        bool copied = ui != null && mon != null && ui.Luid != mon.Luid && ui.Monitors == 0 && mon.Monitors > 0;
        bool classic = runningFolder != null && !File.Exists(Path.Combine(runningFolder, "discord_media.exe"));
        string s = "Interface: " + ShortName(ui) + (ui == null ? "" : ui.Integrated ? " (built-in" : " (graphics card") +
                   (ui == null ? "" : copied ? ", frames copied to " + ShortName(mon) + ")" : ")");
        s += "\r\nVoice & video: prefers " + ShortName(media) + (classic ? " (new client only)" : "");
        if (GpuWatch.HasNvidia)
            s += "\r\nNVIDIA, for Discord: power Normal, " + (ui != null && ui.Vendor == 0x10DE ? (rtxFps > 0 ? rtxFps + " fps cap" : "no frame cap") : "no frame cap");
        return s;
    }

    static void ApplyProfile() {
        profileDirty = false;
        EnsureAllPrefs();                                     // per-program GPU choices, in every version folder
        string plan = PlanProfile(), nv = "";
        if (GpuWatch.HasNvidia) {
            var ui = GpuWatch.Get(GpuWatch.TargetLuid(gpu));
            nv = NvChild("--nv-apply " + (ui != null && ui.Vendor == 0x10DE ? rtxFps : 0));
        }
        ProfileText = ProfileShort();
        Log("GPU profile applied: " + plan.Replace("\r\n", " | ") + (nv != "" ? " | NVIDIA driver now reads: " + nv : ""));
    }

    // One-click GPU switch, for the classic client and the new (Rust + Chromium) one:
    //  1. restart only Chromium's graphics process; Discord brings it back on the new GPU in about a second
    //  2. 6 s later, check with Windows' per-process GPU memory counters which GPU Discord really draws on
    //     (the graphics process, and the new client's main process, which can draw with its own Rust renderer)
    //  3. if it's still on the old GPU (or the graphics process can't be swapped), restart Discord once,
    //     but never during a call: it waits until the call is over
    //  4. 25 s after that restart, check again and say how it went
    // Discord's voice/video engine (in the window process, or discord_media.exe on the new client) picks its own
    // GPU for video encoding, so it is not checked: no Windows setting can move it.
    static volatile int switchStep; static DateTime switchAt;
    public static volatile string SwitchText = "";

    static string GpuName(int v) {
        string l = GpuWatch.TargetLuid(v);
        return l != null ? GpuWatch.Name(l) : v == 1 ? "the AMD iGPU" : v == 2 ? "the main GPU" : "Windows' choice";
    }

    static string WrongDrawer(Dictionary<uint, Info> seen) {     // null when Discord draws on the chosen GPU (or can't tell)
        string target = GpuWatch.TargetLuid(gpu);
        if (target == null) return null;
        var drawers = new HashSet<uint>();
        foreach (var kv in seen) if (kv.Value != null && IsAppDiscord(kv.Value.path) && (kv.Value.gpu || kv.Value.mainWin)) drawers.Add(kv.Key);
        var mem = GpuWatch.MemoryByPid(drawers);
        foreach (var kv in mem) {
            string on = GpuWatch.MainAdapter(kv.Value);
            if (on != null && on != target) {
                Info i; seen.TryGetValue(kv.Key, out i);
                return (i != null && i.gpu ? "Discord's graphics process" : "Discord's main process") + " is on " + GpuWatch.Name(on);
            }
        }
        return null;
    }

    static void GpuSwitch(Dictionary<uint, Info> seen) {
        DateTime now = DateTime.Now; string name = GpuName(gpu);
        uint gpid = 0; bool any = false;
        foreach (var kv in seen) if (kv.Value != null && IsAppDiscord(kv.Value.path)) { any = true; if (kv.Value.gpu) gpid = kv.Key; }
        if (!any && switchStep != 4) { Log("GPU set to " + name + "; Discord uses it when it starts"); SwitchText = ""; switchStep = 0; return; }

        if (switchStep == 1) {
            IntPtr h = gpid != 0 && gpuRestarts < 2 ? OpenProcess(0x0001, false, gpid) : IntPtr.Zero;   // Chromium gives up on
            bool killed = h != IntPtr.Zero && TerminateProcess(h, 0);                                  // hardware drawing after
            if (h != IntPtr.Zero) CloseHandle(h);                                                      // repeated GPU crashes
            if (killed) {
                gpuRestarts++; switchStep = 2; switchAt = now.AddSeconds(6); SwitchText = "Switching to " + name + "...";
                Log("switching to " + name + ": restarted only Discord's graphics process");
            } else switchStep = 3;
            return;
        }
        if (switchStep == 2) {
            if (now < switchAt) return;
            string wrong = gpid == 0 ? "Discord's graphics process didn't come back" : WrongDrawer(seen);
            if (wrong == null) {
                SwitchText = "Now on " + name + " (Discord stayed open)"; switchStep = 0;
                Log("Discord now draws on " + name + " (switched without closing Discord)");
            } else { Log(wrong + "; Discord will restart once to finish the switch"); switchStep = 3; }
            return;
        }
        if (switchStep == 3) {
            if (audioOn) { SwitchText = "Switches to " + name + " when your call ends"; return; }
            Log("restarting Discord to finish the switch to " + name + " (not in a call)");
            SwitchText = "Restarting Discord on " + name + "...";
            KillAllDiscord(); Thread.Sleep(1000); Launch(LaunchTarget());
            switchStep = 4; switchAt = now.AddSeconds(25);
            return;
        }
        if (switchStep == 4) {
            if (now < switchAt) return;
            string wrong = WrongDrawer(seen);
            SwitchText = wrong == null ? "Now on " + name : "Couldn't fully move: " + wrong.Replace("Discord's ", "");
            Log(wrong == null ? "Discord now draws on " + name + " (after one restart)" : "after a restart, " + wrong + "; Discord chose that GPU itself");
            switchStep = 0;
        }
    }

    static bool Assign(IntPtr h, out int err) {
        err = 0;
        lock (jobLock) {
            if (AssignProcessToJobObject(job, h)) return true;
            err = Marshal.GetLastWin32Error();
            if (Active(job) == 0) {                             // empty but already tied to an older tree: start over
                IntPtr j = NewJob();
                if (j != IntPtr.Zero && AssignProcessToJobObject(j, h)) { UseJob(j); err = 0; return true; }
                err = Marshal.GetLastWin32Error();
                if (j != IntPtr.Zero) CloseHandle(j);
            }
            return false;
        }
    }

    public static bool Init(double pct, ulong cores, string args, string dir) {
        cap = Clamp(pct); affinity = cores; extraArgs = args; coresText = DescribeCores(cores);
        root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Discord");
        stubPath = Path.Combine(root, "Discord.exe");
        LogPath = Path.Combine(dir, "watch.log");
        settingsPath = Path.Combine(dir, "settings.ini");
        jobNamePath = Path.Combine(dir, "job.txt");
        Load();
        bool adopted = false;
        try {
            string name = File.ReadAllText(jobNamePath).Trim();
            IntPtr old = name.Length > 0 ? OpenJobObject(0x1F001F, false, name) : IntPtr.Zero;   // JOB_OBJECT_ALL_ACCESS
            if (old != IntPtr.Zero && Active(old) > 0 && ApplyRate(old, cap)) { job = old; adopted = true; pendingName = name; nameKeptFor = old; }
            else if (old != IntPtr.Zero) CloseHandle(old);
        } catch { }
        if (!adopted) { job = NewJob(); if (job == IntPtr.Zero) return false; try { File.WriteAllText(jobNamePath, pendingName); } catch { } }
        applied = cap;
        if (adopted) { NewDiscordSession(); Log("took over the running Discord's cap from the previous CordCap (no Discord restart)"); }

        bool inJob; IsProcessInJob(GetCurrentProcess(), IntPtr.Zero, out inJob);
        string own = "not in a job";
        if (inJob) {
            EXTENDED_LIMIT e;
            own = QueryInformationJobObject(IntPtr.Zero, 9, out e, (uint)Marshal.SizeOf(typeof(EXTENDED_LIMIT)), IntPtr.Zero)
                ? "in its starter's job (limit flags 0x" + e.Basic.LimitFlags.ToString("X") + ")" : "in a job";
        }
        Log("CordCap " + Program.Version + " started: cap " + cap + "% active" + (auto ? ", " + quiet + "% quiet (auto)" : " (fixed)") +
            ", GPU " + (gpu == 1 ? "iGPU" : gpu == 2 ? "main" : "Windows decides") + ", cores " + coresText + "; CordCap itself is " + own);
        return true;
    }

    static string ImagePath(IntPtr h) {
        var sb = new StringBuilder(1024); uint n = 1024;
        return QueryFullProcessImageName(h, 0, sb, ref n) ? sb.ToString() : null;
    }

    static string CommandLine(IntPtr h) {
        int len = 8192;
        for (int tries = 0; tries < 2; tries++) {
            IntPtr buf = Marshal.AllocHGlobal(len);
            try {
                int ret; int st = NtQueryInformationProcess(h, 60, buf, len, out ret);
                if (st == 0) {
                    int bytes = (ushort)Marshal.ReadInt16(buf);
                    IntPtr text = Marshal.ReadIntPtr(buf + IntPtr.Size);
                    return text == IntPtr.Zero ? "" : Marshal.PtrToStringUni(text, bytes / 2);
                }
                if (ret <= len) return null;
                len = ret;
            } finally { Marshal.FreeHGlobal(buf); }
        }
        return null;
    }

    static double AgeSeconds(IntPtr h) {
        long c, e, k, u;
        return GetProcessTimes(h, out c, out e, out k, out u) ? (DateTime.Now - DateTime.FromFileTime(c)).TotalSeconds : 1e9;
    }

    static string PrefValue(int pref) { return "GpuPreference=" + pref + ";"; }

    static bool EnsurePref(string exe, int pref) {     // true if it had to be changed (takes effect for processes that start after)
        using (var k = Registry.CurrentUser.CreateSubKey(GpuKey)) {
            if ((k.GetValue(exe) as string) == PrefValue(pref)) return false;
            k.SetValue(exe, PrefValue(pref)); Log("GPU setting written for " + Path.GetFileName(Path.GetDirectoryName(exe)) + "\\" + Path.GetFileName(exe) +
                                                  ": " + (pref == 1 ? "iGPU" : pref == 2 ? "main GPU" : "Windows decides"));
            return true;
        }
    }

    // Discord's layout: launchers sit right in %LOCALAPPDATA%\Discord (Discord.exe, Update.exe, updater_bootstrap.exe);
    // each version has its own folder: app-1.0.x (the classic client) or phoenix-2.0.x (the new one, which runs
    // voice and video in a separate discord_media.exe). Folder names are never hard-coded below.
    // v6: each Discord program gets the GPU that suits its job ("down to the binaries"):
    //   Discord.exe            the interface (and, in the classic client, also voice/video): the GPU you pick
    //   discord_media.exe      the new client's voice & video engine: the video-encoding GPU (default: main GPU, NVENC)
    //   video-codec-probe.exe  checks which video codecs the hardware offers: same GPU as the encoder, so it reports
    //                          what the encoder will really have
    //   crash handler, system/hook helpers: no GPU work, left alone
    static readonly string[,] Roles = { { "Discord.exe", "ui" }, { "discord_media.exe", "media" }, { "video-codec-probe.exe", "media" } };
    static int enc = 2, rtxFps = 60;          // encoder GPU (0 = same as Discord, 1 iGPU, 2 main); frame cap on NVIDIA (0 = none)
    static int PrefFor(string role) { return role == "media" && enc != 0 ? enc : gpu; }

    static void EnsureAllPrefs() {
        try {
            foreach (var d in Directory.GetDirectories(root))
                for (int r = 0; r < Roles.GetLength(0); r++) { string exe = Path.Combine(d, Roles[r, 0]); if (File.Exists(exe)) EnsurePref(exe, PrefFor(Roles[r, 1])); }
            using (var k = Registry.CurrentUser.OpenSubKey(GpuKey, true))     // forget versions Discord has deleted
                if (k != null) foreach (var n in k.GetValueNames())
                    if (IsAppDiscord(n) && !File.Exists(n)) {
                        k.DeleteValue(n, false); Log("GPU setting removed for an old Discord version (" + Path.GetFileName(Path.GetDirectoryName(n)) + ")"); }
        }
        catch (Exception ex) { Log("GPU setting scan failed: " + ex.Message); }
    }

    static string NewestExe() {               // only if the launcher is missing
        string best = null; Version bv = null;
        try { foreach (var d in Directory.GetDirectories(root)) {
            string folder = Path.GetFileName(d); int dash = folder.IndexOf('-');
            Version v; if (dash < 0 || !Version.TryParse(folder.Substring(dash + 1), out v)) continue;
            string exe = Path.Combine(d, "Discord.exe");
            if (File.Exists(exe) && (bv == null || v > bv)) { bv = v; best = exe; } } } catch { }
        return best;
    }

    // Start Discord the way its own shortcut does, so Discord picks its version (classic or new client) itself.
    static string LaunchTarget() { return File.Exists(stubPath) ? stubPath : NewestExe(); }

    static bool UnderRoot(string path) {
        return path != null && path.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase)
            && path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
    }

    static bool IsLauncher(string path) {     // an exe right in Discord's folder
        return UnderRoot(path) && string.Equals(Path.GetDirectoryName(path), root, StringComparison.OrdinalIgnoreCase);
    }

    static bool IsAppDiscord(string path) {   // any exe inside a version folder: Discord itself and its helpers
        return UnderRoot(path) && !IsLauncher(path);
    }

    static bool IsMain(string path) {         // Discord.exe inside a version folder (main window or Chromium helper)
        return IsAppDiscord(path) && path.EndsWith("\\Discord.exe", StringComparison.OrdinalIgnoreCase);
    }

    static void Tune(IntPtr h) {
        SetPriorityClass(h, NORMAL_PRIORITY);
        if (affinity != 0) SetProcessAffinityMask(h, (UIntPtr)affinity);
    }

    static void NewDiscordSession() { discordStarted = DateTime.Now; gpuRestarts = 0; }

    // Windows forgets a job's name once no handle to it is open, even while Discord is inside it. Leaving one
    // read-only handle inside Discord's main process keeps the name alive exactly as long as Discord runs, so a
    // restarted CordCap can find the job again.
    static IntPtr nameKeptFor;
    static void KeepJobName(IntPtr hMain) {
        if (nameKeptFor == job) return;
        IntPtr p = OpenProcess(0x0040, false, GetProcessId(hMain));          // PROCESS_DUP_HANDLE
        if (p == IntPtr.Zero) return;
        IntPtr remote;
        if (DuplicateHandle(GetCurrentProcess(), job, p, out remote, 0x0004, false, 0)) nameKeptFor = job;   // JOB_OBJECT_QUERY only
        CloseHandle(p);
    }

    static void Launch(string exe) {
        if (exe == null) { Log("no Discord install found"); return; }
        bool viaLauncher = IsLauncher(exe);
        if (viaLauncher) EnsureAllPrefs(); else EnsurePref(exe, gpu);
        FreshJobIfEmpty();
        var si = new STARTUPINFO(); si.cb = Marshal.SizeOf(typeof(STARTUPINFO)); PROCESS_INFORMATION pi = new PROCESS_INFORMATION();
        string args = viaLauncher ? "" : extraArgs;             // the launcher gets nothing it might not understand
        var cmd = new StringBuilder("\"" + exe + "\" " + args);
        string dir = Path.GetDirectoryName(exe);
        // Break away from Task Scheduler's job so Discord isn't tied to the task; fall back if that job forbids it.
        bool ok = breakawayOk && CreateProcess(null, cmd, IntPtr.Zero, IntPtr.Zero, false, CREATE_SUSPENDED | NORMAL_PRIORITY | BREAKAWAY,
                                               IntPtr.Zero, dir, ref si, out pi);
        if (!ok) {
            if (breakawayOk) { breakawayOk = false; Log("Task Scheduler's job doesn't allow breakaway; starting Discord inside it (harmless)"); }
            cmd = new StringBuilder("\"" + exe + "\" " + args);
            if (!CreateProcess(null, cmd, IntPtr.Zero, IntPtr.Zero, false, CREATE_SUSPENDED | NORMAL_PRIORITY,
                               IntPtr.Zero, dir, ref si, out pi)) { Log("could not start Discord: error " + Marshal.GetLastWin32Error()); return; }
        }
        int err;
        if (!Assign(pi.hProcess, out err)) {
            Log("could not cap Discord (error " + err + "); not started");
            TerminateProcess(pi.hProcess, 1);
        } else {
            if (affinity != 0) SetProcessAffinityMask(pi.hProcess, (UIntPtr)affinity);
            ResumeThread(pi.hThread); NewDiscordSession();
            if (!viaLauncher) KeepJobName(pi.hProcess);         // the launcher exits; Discord's main process gets it instead
            Log(viaLauncher ? "started Discord capped (through its own launcher)" : "started Discord capped");
        }
        CloseHandle(pi.hThread); CloseHandle(pi.hProcess);
    }

    static uint[] Pids() {
        var buf = new uint[2048]; uint needed;
        while (true) {
            if (!EnumProcesses(buf, (uint)(buf.Length * 4), out needed)) return new uint[0];
            if (needed < buf.Length * 4) { var r = new uint[needed / 4]; Array.Copy(buf, r, r.Length); return r; }
            buf = new uint[buf.Length * 2];
        }
    }

    static void KillAllDiscord() {
        for (int round = 0; round < 50; round++) {
            bool any = false;
            foreach (var pid in Pids()) {
                IntPtr h = OpenProcess(0x0001 | QUERY, false, pid);
                if (h == IntPtr.Zero) continue;
                string path = ImagePath(h);
                if (path != null && path.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase)) { TerminateProcess(h, 0); any = true; }
                CloseHandle(h);
            }
            if (!any) return;
            Thread.Sleep(100);
        }
    }

    // Undo everything: sign-in task, forced GPU setting, the cap (by restarting Discord normally).
    public static string Uninstall() {
        stopped = true; Thread.Sleep(300);
        string err = null;
        try {
            var p = Process.Start(new ProcessStartInfo("schtasks.exe", "/Delete /TN \"" + Program.TaskName + "\" /F")
                                  { CreateNoWindow = true, UseShellExecute = false });
            p.WaitForExit(10000);
            if (p.ExitCode != 0) err = "Could not delete the sign-in task \"" + Program.TaskName + "\" (code " + p.ExitCode + ").";
        } catch (Exception ex) { err = "Could not delete the sign-in task: " + ex.Message; }
        try {
            using (var k = Registry.CurrentUser.OpenSubKey(GpuKey, true))
                if (k != null) foreach (var n in k.GetValueNames())
                    if (n.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase)) k.DeleteValue(n, false);
        } catch { }
        try { if (GpuWatch.HasNvidia) Log("NVIDIA profile restored: " + NvChild("--nv-reset")); } catch { }
        Log("CordCap removed: sign-in task deleted, GPU setting cleared, restarting Discord normally");
        KillAllDiscord(); Thread.Sleep(800);
        try { if (File.Exists(stubPath)) Process.Start(stubPath); } catch { }
        return err;
    }

    // ---- auto mode: decide between the active and the quiet cap
    static bool audioOn, decodeOn; static DateTime lastAudio = DateTime.MinValue, lastGpu = DateTime.MinValue, lastSound = DateTime.MinValue;
    const double SoundHold = 30;                             // a pause in a conversation shouldn't drop the cap
    static string lastLoggedReason = "";

    static uint PidAt(IntPtr hwnd) { uint p = 0; if (hwnd != IntPtr.Zero) GetWindowThreadProcessId(hwnd, out p); return p; }

    static void Control(Dictionary<uint, Info> seen) {
        var pids = new HashSet<uint>(); uint gpuPid = 0;
        foreach (var kv in seen) if (kv.Value != null && IsAppDiscord(kv.Value.path)) { pids.Add(kv.Key); if (kv.Value.gpu) gpuPid = kv.Key; }
        discordPids = pids;
        DateTime now = DateTime.Now;

        // GPU reading: every 2 s while the window is open or auto mode needs it, to spot muted videos.
        if ((now - lastGpu).TotalSeconds >= 2 && (WindowOpen || auto) && pids.Count > 0) {
            lastGpu = now;
            try { var r = GpuWatch.Sample(gpuPid, pids); decodeOn = r.Decoding; if (r.Text != "") GpuText = r.Text; } catch { }
        }
        if (pids.Count == 0) {
            GpuText = "Discord isn't running."; decodeOn = false; RamText = "";
            lock (jobLock) { if (applied != cap) SetRate(cap); }
            Reason = "Discord isn't running";
            return;
        }
        if ((now - lastAudio).TotalMilliseconds >= 300) {
            lastAudio = now;
            try { if (AudioWatch.Audible(pids)) lastSound = now; } catch { }
            audioOn = (now - lastSound).TotalSeconds < SoundHold;
        }
        POINT pt; bool pointer = GetCursorPos(out pt) && pids.Contains(PidAt(WindowFromPoint(pt)));
        bool front = pids.Contains(PidAt(GetForegroundWindow()));
        bool starting = (now - discordStarted).TotalSeconds < SafeRestartAge;

        string why = front ? "Discord is in front" : pointer ? "the mouse is over Discord" : audioOn ? "Discord is in a call or making sound"
                   : decodeOn ? "Discord is playing a video" : starting ? "Discord is starting" : null;
        Housekeeping(pids, gpuPid, why == null, audioOn, now);
        if (!auto) {
            lock (jobLock) { if (applied != cap) SetRate(cap); }
            Reason = "auto mode is off";
            return;
        }
        lock (jobLock) {
            if (why != null || boostNow) {
                boostNow = false; quietSince = DateTime.MinValue;
                if (applied != cap) SetRate(cap);
                if (why != null) {
                    Reason = why;
                    if (why != lastLoggedReason) { lastLoggedReason = why; Log("auto: " + cap + "% because " + (why.StartsWith("Discord") ? why : why.Substring(0, 1).ToLowerInvariant() + why.Substring(1))); }
                }
                return;
            }
            if (quietSince == DateTime.MinValue) quietSince = now;
            double waited = (now - quietSince).TotalSeconds;
            if (waited >= QuietHold) {
                if (applied != quiet) SetRate(quiet);
                Reason = "Discord is quiet (in the background, silent)";
                if (lastLoggedReason != "quiet") { lastLoggedReason = "quiet"; Log("auto: " + quiet + "% because Discord is quiet"); }
            } else if (applied == cap) Reason = "quiet for " + (int)waited + " s; drops to " + quiet + "% at " + QuietHold + " s";
        }
    }

    // ---- RAM saver and game mode. Both act only while Discord is quiet (not in front, not under the mouse, not in a
    // call, not playing sound or video), so nothing here can touch a call.
    //  RAM: while quiet, Discord's memory is marked low priority, so Windows hands it to games first, and only if
    //  they need it. After 90 s of quiet its working set is trimmed (the graphics process is left alone, so the window
    //  doesn't hitch when you open it). Trimmed pages stay in RAM's standby list and come back in microseconds.
    //  Trimmed again only if Discord has grown by 150 MB since, at most every 10 minutes.
    //  Game mode: while a full-screen game is in front, Discord's processes drop to below-normal priority.
    [DllImport("psapi.dll")] static extern bool GetProcessMemoryInfo(IntPtr p, out MEMCOUNTERS c, uint cb);
    [DllImport("kernel32.dll")] static extern bool SetProcessInformation(IntPtr p, int cls, ref uint info, uint size);
    [DllImport("kernel32.dll")] static extern uint GetPriorityClass(IntPtr p);
    [DllImport("shell32.dll")] static extern int SHQueryUserNotificationState(out int state);
    [StructLayout(LayoutKind.Sequential)] struct MEMCOUNTERS {
        public uint cb, PageFaultCount;
        public UIntPtr PeakWorkingSetSize, WorkingSetSize, QuotaPeakPagedPoolUsage, QuotaPagedPoolUsage,
                       QuotaPeakNonPagedPoolUsage, QuotaNonPagedPoolUsage, PagefileUsage, PeakPagefileUsage; }
    const uint BELOW_NORMAL = 0x4000, MEM_LOW = 2, MEM_NORMAL = 5;
    const double TrimAfterQuiet = 90, TrimEvery = 600, RegrowMB = 150;
    static bool ramSaver = true, gameMode = true;
    static volatile bool trimNow;
    public static volatile string RamText = "";
    static DateTime ramQuietSince = DateTime.MinValue, lastTrimAt = DateTime.MinValue, lastGameCheck = DateTime.MinValue, lastRamText = DateTime.MinValue;
    static long afterTrimMB = -1, lastFreedMB; static DateTime lastFreedAt;
    static int memState = -1, gameState = -1;                 // -1: not set yet by this run (a previous CordCap may have)
    static readonly HashSet<uint> memDone = new HashSet<uint>(), gameDone = new HashSet<uint>();
    static readonly Dictionary<uint, uint> savedPrio = new Dictionary<uint, uint>();

    public static bool RamSaver { get { return ramSaver; } }
    public static bool GameMode { get { return gameMode; } }
    public static void SetRamSaver(bool on) { if (on == ramSaver) return; ramSaver = on; Save(); Log("RAM saver " + (on ? "on" : "off")); }
    public static void SetGameMode(bool on) { if (on == gameMode) return; gameMode = on; Save(); Log("game mode " + (on ? "on" : "off")); }
    public static void RequestTrim() { trimNow = true; }

    static DateTime lastCmdCheck;
    public static volatile bool ShowRequested, UninstallRequested;

    // GPU button and menu names for this PC: "AMD iGPU", "Intel iGPU", "RTX 5070 Ti"...
    public static string GpuLabel(int v) {
        var a = GpuWatch.Get(GpuWatch.TargetLuid(v));
        if (a == null) return v == 1 ? "Power-saving GPU" : v == 2 ? "Main GPU" : "Windows decides";
        if (v == 1 && a.Integrated) return a.Brand == "other" ? "iGPU" : a.Brand + " iGPU";
        return GpuWatch.ShortName(a.Name);
    }

    // Just enough state to remove CordCap when it isn't running.
    public static void InitForRemoval(string dir) {
        root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Discord");
        stubPath = Path.Combine(root, "Discord.exe"); LogPath = Path.Combine(dir, "watch.log");
        try { GpuWatch.Init(); } catch { }
    }

    static void RunCommandFile() {
        if ((DateTime.Now - lastCmdCheck).TotalMilliseconds < 500) return;
        lastCmdCheck = DateTime.Now;
        string f = Path.Combine(Path.GetDirectoryName(LogPath), "command.txt");
        if (!File.Exists(f)) return;
        string c = ""; try { c = File.ReadAllText(f).Trim().ToLowerInvariant(); File.Delete(f); } catch { return; }
        Log("command from shortcut: " + c);
        if (c == "toggle-gpu") SetGpu(gpu == 2 ? 1 : 2);
        else if (c == "gpu-igpu") SetGpu(1);
        else if (c == "gpu-main") SetGpu(2);
        else if (c == "free-ram") trimNow = true;
        else if (c == "show") ShowRequested = true;
        else if (c == "uninstall") UninstallRequested = true;
        else Log("unknown command: " + c);
    }

    static long RamMB(HashSet<uint> pids) {
        long total = 0;
        foreach (var pid in pids) {
            IntPtr h = OpenProcess(QUERY, false, pid); if (h == IntPtr.Zero) continue;
            MEMCOUNTERS c; if (GetProcessMemoryInfo(h, out c, (uint)Marshal.SizeOf(typeof(MEMCOUNTERS)))) total += (long)c.WorkingSetSize.ToUInt64();
            CloseHandle(h);
        }
        return total / (1024 * 1024);
    }

    static void ForEachDiscord(HashSet<uint> pids, Action<uint, IntPtr> act) {
        foreach (var pid in pids) {
            IntPtr h = OpenProcess(ACCESS, false, pid); if (h == IntPtr.Zero) continue;
            try { act(pid, h); } finally { CloseHandle(h); }
        }
    }

    static void Housekeeping(HashSet<uint> pids, uint gpuPid, bool quietNow, bool inCall, DateTime now) {
        if (quietNow) { if (ramQuietSince == DateTime.MinValue) ramQuietSince = now; } else ramQuietSince = DateTime.MinValue;

        // memory priority: low while quiet (with the saver on), normal otherwise; new processes get the current state
        int wantMem = ramSaver && quietNow ? 1 : 0;
        if (wantMem != memState) { memDone.Clear(); memState = wantMem; }
        uint mp = wantMem == 1 ? MEM_LOW : MEM_NORMAL;
        foreach (var pid in pids) {
            if (memDone.Contains(pid)) continue; memDone.Add(pid);
            IntPtr h = OpenProcess(0x0200, false, pid);           // PROCESS_SET_INFORMATION
            if (h != IntPtr.Zero) { SetProcessInformation(h, 0, ref mp, 4); CloseHandle(h); }   // ProcessMemoryPriority
        }

        // working-set trim
        bool manual = trimNow;
        bool due = ramSaver && quietNow && (now - ramQuietSince).TotalSeconds >= TrimAfterQuiet && (now - lastTrimAt).TotalSeconds >= TrimEvery;
        if (manual || due) {
            long before = RamMB(pids);
            if (manual || afterTrimMB < 0 || before - afterTrimMB >= RegrowMB) {
                ForEachDiscord(pids, delegate(uint pid, IntPtr h) { if (pid != gpuPid) EmptyWorkingSet(h); });
                long after = RamMB(pids);
                afterTrimMB = after; lastFreedMB = Math.Max(0, before - after); lastFreedAt = now;
                Log((manual ? "freed " : "Discord quiet for " + (int)TrimAfterQuiet + " s: freed ") + lastFreedMB + " MB of Discord's RAM (" +
                    before + " -> " + after + " MB; graphics process left alone)");
            }
            trimNow = false; lastTrimAt = now;
        }
        if (WindowOpen && (now - lastRamText).TotalSeconds >= 2) {
            lastRamText = now;
            RamText = "Discord is using " + RamMB(pids) + " MB of RAM" +
                      (lastFreedMB > 0 ? ";  freed " + lastFreedMB + " MB at " + lastFreedAt.ToString("HH:mm") : "");
        }

        // game mode
        if ((now - lastGameCheck).TotalSeconds < 2) { if (gameState == 1) LowerNew(pids); return; }
        lastGameCheck = now;
        int st; bool fullscreen = SHQueryUserNotificationState(out st) == 0 && (st == 2 || st == 3);   // full-screen app / D3D
        int wantGame = gameMode && fullscreen && quietNow && !inCall ? 1 : 0;
        if (wantGame == gameState) { if (gameState == 1) LowerNew(pids); return; }
        if (wantGame == 1) { gameDone.Clear(); LowerNew(pids); Log("full-screen game in front: Discord's window process lowered to below normal while it's quiet (" + savedPrio.Count + ")"); }
        else {
            RestoreLowered(pids);
            if (gameState == 1) Log("Discord's priority restored");
        }
        gameState = wantGame;
    }

    // Game mode lowers only the processes that draw Discord's window (Chromium renderers), and only from Normal.
    // It leaves the main process, the GPU process (which Discord runs above normal), the audio and network
    // services, discord_media.exe and anything Chromium already put at Idle alone: lowering those could make
    // sound or drawing stutter, and "lowering" an Idle process to Below Normal would raise it.
    public static bool ShouldLower(uint priorityClass, string commandLine) {
        return priorityClass == NORMAL_PRIORITY && commandLine != null && commandLine.Contains("--type=renderer");
    }

    static void LowerNew(HashSet<uint> pids) {
        foreach (var pid in pids) {
            if (gameDone.Contains(pid)) continue; gameDone.Add(pid);
            IntPtr h = OpenProcess(ACCESS, false, pid); if (h == IntPtr.Zero) continue;
            try {
                if (ShouldLower(GetPriorityClass(h), CommandLine(h)) && SetPriorityClass(h, BELOW_NORMAL)) savedPrio[pid] = NORMAL_PRIORITY;
            } finally { CloseHandle(h); }
        }
    }

    // Puts back only what game mode lowered, and only if it's still Below Normal (if Discord changed it since, keep that).
    static void RestoreLowered(HashSet<uint> pids) {
        ForEachDiscord(pids, delegate(uint pid, IntPtr h) {
            uint p; if (!savedPrio.TryGetValue(pid, out p)) return;
            if (GetPriorityClass(h) == BELOW_NORMAL) SetPriorityClass(h, p);
        });
        savedPrio.Clear(); gameDone.Clear();
    }

    // --selftest [file] [live]: checks game mode's choice of processes, and with "live" lowers and restores the running
    // Discord's renderers once, checking every Discord process ends where it started. Writes a report; changes nothing else.
    public static void SelfTest(string outFile, bool live) {
        var sb = new StringBuilder(); int fails = 0;
        Action<bool, string> check = delegate(bool ok, string what) { sb.Append(ok ? "PASS  " : "FAIL  ").Append(what).Append("\r\n"); if (!ok) fails++; };
        const uint IDLE = 0x40, ABOVE = 0x8000;
        check(ShouldLower(NORMAL_PRIORITY, "Discord.exe --type=renderer --enable-blink"), "Normal renderer is lowered");
        check(!ShouldLower(IDLE, "Discord.exe --type=renderer"), "Idle renderer is left alone (not raised)");
        check(!ShouldLower(BELOW_NORMAL, "Discord.exe --type=renderer"), "Below Normal renderer is left alone");
        check(!ShouldLower(ABOVE, "Discord.exe --type=gpu-process"), "GPU process is left alone");
        check(!ShouldLower(NORMAL_PRIORITY, "Discord.exe --type=gpu-process"), "GPU process at Normal is left alone");
        check(!ShouldLower(NORMAL_PRIORITY, "Discord.exe --type=utility --utility-sub-type=audio.mojom.AudioService"), "audio service is left alone");
        check(!ShouldLower(NORMAL_PRIORITY, "Discord.exe --type=utility --utility-sub-type=network.mojom.NetworkService"), "network service is left alone");
        check(!ShouldLower(NORMAL_PRIORITY, "\"Discord.exe\""), "main process is left alone");
        check(!ShouldLower(NORMAL_PRIORITY, "discord_media.exe --foo"), "discord_media.exe is left alone");
        check(!ShouldLower(NORMAL_PRIORITY, null), "unreadable command line is left alone");
        if (live) {
            root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Discord");
            var pids = new HashSet<uint>(); var before = new Dictionary<uint, uint>(); var role = new Dictionary<uint, string>();
            foreach (var pid in Pids()) {
                IntPtr h = OpenProcess(QUERY, false, pid); if (h == IntPtr.Zero) continue;
                try {
                    string path = ImagePath(h); if (!IsAppDiscord(path)) continue;
                    string cl = CommandLine(h) ?? ""; int t = cl.IndexOf("--type=");
                    pids.Add(pid); before[pid] = GetPriorityClass(h);
                    role[pid] = Path.GetFileName(path) + " " + (t < 0 ? "(main)" : cl.Substring(t + 7).Split(' ')[0]);
                } finally { CloseHandle(h); }
            }
            check(pids.Count > 0, "found Discord running (" + pids.Count + " processes)");
            savedPrio.Clear(); gameDone.Clear();
            LowerNew(pids);
            var during = new Dictionary<uint, uint>();
            ForEachDiscord(pids, delegate(uint pid, IntPtr h) { during[pid] = GetPriorityClass(h); });
            int lowered = 0;
            foreach (var pid in pids) {
                uint d; if (!during.TryGetValue(pid, out d)) continue;
                bool isRenderer = role[pid].EndsWith(" renderer");
                bool want = isRenderer && before[pid] == NORMAL_PRIORITY;
                if (want) lowered++;
                check(want ? d == BELOW_NORMAL : d == before[pid],
                      "game on:  " + pid + " " + role[pid] + "  0x" + before[pid].ToString("X") + " -> 0x" + d.ToString("X") + (want ? " (lowered)" : " (untouched)"));
            }
            check(lowered > 0, "at least one renderer was lowered (" + lowered + ")");
            RestoreLowered(pids);
            ForEachDiscord(pids, delegate(uint pid, IntPtr h) {
                uint a = GetPriorityClass(h);
                check(a == before[pid], "game off: " + pid + " " + role[pid] + "  back to 0x" + a.ToString("X"));
            });
            check(savedPrio.Count == 0 && gameDone.Count == 0, "game mode state cleared");
        }
        sb.Append(fails == 0 ? "ALL PASSED\r\n" : fails + " FAILED\r\n");
        try { File.WriteAllText(outFile ?? Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "selftest.txt"), sb.ToString()); } catch { }
        Environment.ExitCode = fails == 0 ? 0 : 1;
    }

    // ---- meter: job CPU time sampled every 250 ms; 1-second points for the graph, 2 s "now", 30 s average and peak
    static volatile bool resetMeter;
    static readonly List<KeyValuePair<long, long>> samples = new List<KeyValuePair<long, long>>();  // (ms, cpu 100ns)
    static readonly Queue<double> seconds30 = new Queue<double>();
    static long lastPointAt; static readonly Stopwatch clock = Stopwatch.StartNew();

    static double Pct(long cpu, long ms) { return ms <= 0 ? 0 : cpu / 1e4 / ms / Environment.ProcessorCount * 100; }

    static double Over(long spanMs) {         // CPU % over the last spanMs, from the samples on hand
        if (samples.Count < 2) return 0;
        var last = samples[samples.Count - 1]; var first = samples[0];
        for (int i = samples.Count - 1; i >= 0; i--) { first = samples[i]; if (last.Key - samples[i].Key >= spanMs) break; }
        return Pct(last.Value - first.Value, last.Key - first.Key);
    }

    static void Meter(int discordCount) {
        long now = clock.ElapsedMilliseconds; ACCOUNTING a;
        IntPtr j; lock (jobLock) j = job;
        if (!QueryInformationJobObject(j, 1, out a, (uint)Marshal.SizeOf(typeof(ACCOUNTING)), IntPtr.Zero)) return;
        long cpu = a.TotalUserTime + a.TotalKernelTime;
        if (resetMeter || (samples.Count > 0 && (cpu < samples[samples.Count - 1].Value || now - samples[samples.Count - 1].Key > 3000))) {
            samples.Clear(); seconds30.Clear(); resetMeter = false;     // new job, counter went back, or a sleep gap
        }
        samples.Add(new KeyValuePair<long, long>(now, cpu));
        while (samples.Count > 0 && now - samples[0].Key > 31000) samples.RemoveAt(0);

        if (now - lastPointAt < 1000) return;
        lastPointAt = now;
        double one = Over(1000), two = Over(2000), thirty = Over(30000);
        seconds30.Enqueue(one); while (seconds30.Count > 30) seconds30.Dequeue();
        double peak = 0; foreach (var v in seconds30) peak = Math.Max(peak, v);
        bool running = a.ActiveProcesses > 0 || discordCount > 0;
        Current = new Snapshot { Running = running, Cpu = two, Avg30 = thirty, Peak30 = peak,
                                 Processes = a.ActiveProcesses, Total = Math.Max(discordCount, (int)a.ActiveProcesses), Cores = coresText };
        string partial = discordCount > a.ActiveProcesses ? ", partly uncapped" : "";
        StatusShort = running ? string.Format(CultureInfo.InvariantCulture, "CordCap: Discord {0:F1}% (cap {1}%{2})", two, applied, partial)
                              : "CordCap: Discord not running";
        lock (histLock) {
            hist.Enqueue(one); while (hist.Count > HistoryLength) hist.Dequeue();
            capHist.Enqueue(applied); while (capHist.Count > HistoryLength) capHist.Dequeue();
        }
    }

    // The new client may not have run on this PC yet: record each kind of process it starts, once per run,
    // so its first real start can be checked in watch.log (who started it, is it capped, is it the GPU process).
    static readonly HashSet<string> newClientSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    static void NoteNewClient(uint pid, Info info, IntPtr h, Dictionary<uint, Info> seen) {
        if (!IsAppDiscord(info.path)) return;
        string rel = info.path.Substring(root.Length + 1);
        if (rel.StartsWith("app-", StringComparison.OrdinalIgnoreCase)) return;
        string key = Path.GetFileName(info.path) + (info.gpu ? " (GPU process)" : "");
        if (!newClientSeen.Add(key)) return;
        Info parent; seen.TryGetValue(info.ppid, out parent);
        bool inJob; IsProcessInJob(h, job, out inJob);
        Log("new Discord client: " + rel + (info.gpu ? " (GPU process)" : "") + ", pid " + pid + ", started by " +
            (parent != null ? Path.GetFileName(parent.path) : "pid " + info.ppid) + ", " + (inJob ? "capped" : "not capped yet"));
    }

    public static void Loop() {
        var seen = new Dictionary<uint, Info>();   // every live pid; null = not Discord's
        bool first = true;
        DateTime lastPrefs = DateTime.MinValue, lastMeter = DateTime.MinValue, cooldown = DateTime.MinValue;
        DateTime lastTrim = DateTime.Now.AddMinutes(-5).AddSeconds(20);   // first memory trim 20 s after start
        try { GpuWatch.Init(); } catch (Exception ex) { Log("GPU readings unavailable: " + ex.Message); }

        while (!stopped) {
            try {
                var pids = Pids(); var alive = new HashSet<uint>(pids);
                var dead = new List<uint>(); foreach (var k in seen.Keys) if (!alive.Contains(k)) dead.Add(k);
                foreach (var k in dead) seen.Remove(k);

                foreach (var pid in pids) {                        // only new processes cost anything
                    if (seen.ContainsKey(pid)) continue;
                    Info info = null;
                    IntPtr h = OpenProcess(QUERY, false, pid);
                    if (h != IntPtr.Zero) {
                        string path = ImagePath(h);
                        if (UnderRoot(path)) {
                            var pbi = new PBI(); int ret;
                            NtQueryInformationProcess(h, 0, ref pbi, Marshal.SizeOf(typeof(PBI)), out ret);
                            info = new Info { path = path, ppid = (uint)pbi.InheritedFromUniqueProcessId.ToInt64() };
                            if (IsAppDiscord(path)) { string cl = CommandLine(h); info.gpu = cl != null && cl.Contains("--type=gpu-process"); info.mainWin = IsMain(path) && cl != null && !cl.Contains("--type="); }
                            NoteNewClient(pid, info, h, seen);
                        }
                        CloseHandle(h);
                    }
                    seen[pid] = info;
                }

                if (first) {                                       // sign-in: start Discord if nothing else did
                    first = false; bool anyApp = false;
                    foreach (var v in seen.Values) if (v != null && IsAppDiscord(v.path)) { anyApp = true; break; }
                    if (!anyApp) Launch(LaunchTarget());
                }

                if (restartRequested) {
                    restartRequested = false; Log("restart requested");
                    KillAllDiscord(); Thread.Sleep(1000); Launch(LaunchTarget()); cooldown = DateTime.Now.AddSeconds(10);
                    continue;
                }

                foreach (var kv in seen) {
                    Info inf = kv.Value; uint pid = kv.Key;
                    if (inf == null || inf.done) continue;
                    bool launcher = IsLauncher(inf.path);
                    Info parent; seen.TryGetValue(inf.ppid, out parent);
                    if (!launcher && parent != null && IsAppDiscord(parent.path)) { inf.done = true; continue; }  // helper

                    IntPtr h = OpenProcess(ACCESS, false, pid);
                    if (h == IntPtr.Zero) { inf.done = true; continue; }
                    try {
                        bool inJob; IsProcessInJob(h, job, out inJob);
                        int err;
                        if (launcher) {                            // launchers: cap them and the Discord they start inherits it
                            inf.done = true;
                            EnsureAllPrefs();                       // an update may have just unpacked a new version
                            if (inJob) continue;
                            if (Active(job) == 0) FreshJobIfEmpty();
                            if (Assign(h, out err)) { Tune(h); Log("caught Discord's launcher before it started Discord"); }
                            else Log("could not catch Discord's launcher (error " + err + ")");
                            continue;
                        }
                        if (!IsMain(inf.path)) {                   // a helper (e.g. the new client's discord_media.exe) that
                            inf.done = true;                        // didn't come from Discord's main process: cap it, never restart
                            if (inJob) continue;
                            if (Assign(h, out err)) { Tune(h); Log("capped Discord's " + Path.GetFileName(inf.path) + " (started on its own)"); }
                            else Log("could not cap Discord's " + Path.GetFileName(inf.path) + " (error " + err + "); left running");
                            continue;
                        }
                        bool prefChanged = EnsurePref(inf.path, gpu);
                        if (inJob) { inf.done = true; NewDiscordSession(); KeepJobName(h); continue; }   // inherited the cap from a caught launcher

                        // A second copy started while Discord is already open just hands over to it and exits: leave it be.
                        bool otherMain = false;
                        foreach (var q in seen) {
                            if (q.Key == pid || q.Value == null || !IsMain(q.Value.path)) continue;
                            Info qp; seen.TryGetValue(q.Value.ppid, out qp);
                            if (qp == null || !IsAppDiscord(qp.path)) { otherMain = true; break; }
                        }
                        if (otherMain) { inf.done = true; continue; }

                        // Discord's main process got going before we saw its launcher. Try to cap it where it stands.
                        var helpers = new List<uint>();
                        foreach (var q in seen) if (q.Value != null && q.Value.ppid == pid && IsAppDiscord(q.Value.path)) helpers.Add(q.Key);
                        if (Active(job) == 0) FreshJobIfEmpty();
                        bool mainOk = Assign(h, out err);
                        int missed = 0;
                        if (mainOk) {
                            Tune(h); KeepJobName(h);
                            foreach (var hp in helpers) {
                                IntPtr hh = OpenProcess(ACCESS, false, hp); int e2;
                                if (hh == IntPtr.Zero || !Assign(hh, out e2)) missed++; else Tune(hh);
                                if (hh != IntPtr.Zero) CloseHandle(hh);
                            }
                        }
                        bool gpuLate = prefChanged && helpers.Count > 0;   // its GPU process may already be on the other GPU
                        if (mainOk && missed == 0 && !gpuLate) {
                            inf.done = true; NewDiscordSession();
                            Log(helpers.Count == 0 ? "caught Discord as it started" : "caught Discord and its " + helpers.Count + " helper processes");
                            continue;
                        }
                        string why = !mainOk ? "Discord was started outside the cap (error " + err + ")"
                                   : missed > 0 ? missed + " of Discord's processes started before the cap could catch them"
                                   : "Discord updated to a new version and may be on the wrong GPU";
                        double age = AgeSeconds(h);
                        if (age < SafeRestartAge && DateTime.Now > cooldown) {
                            Log(why + "; it just opened, so restarting it capped");
                            CloseHandle(h); h = IntPtr.Zero;
                            KillAllDiscord(); Thread.Sleep(1000); Launch(LaunchTarget());
                            cooldown = DateTime.Now.AddSeconds(10);
                            break;                                    // list is stale now
                        }
                        inf.done = true;
                        Log(why + ". It has been open " + (int)age + " s, so it is left alone in case you're in a call; " +
                            "it will be fully capped next time it starts (or press Restart Discord)");
                    } finally { if (h != IntPtr.Zero) CloseHandle(h); }
                }

                if ((DateTime.Now - lastPrefs).TotalSeconds >= 30) { EnsureAllPrefs(); lastPrefs = DateTime.Now; }

                RunCommandFile();
                foreach (var v in seen.Values) if (v != null && v.mainWin) { runningFolder = Path.GetDirectoryName(v.path); break; }
                if (profileDirty) ApplyProfile();
                Control(seen);
                if (switchStep != 0) GpuSwitch(seen);

                if ((DateTime.Now - lastMeter).TotalMilliseconds >= 250) {
                    Meter(discordPids.Count); lastMeter = DateTime.Now;
                }

                if ((DateTime.Now - lastTrim).TotalMinutes >= 5) { EmptyWorkingSet(GetCurrentProcess()); lastTrim = DateTime.Now; }
            } catch (Exception ex) { Log("error: " + ex.Message); Thread.Sleep(1000); }
            Thread.Sleep(100);
        }
    }
}

// ---------------------------------------------------------------- v6: NVIDIA driver profile for Discord.exe
// Uses NVIDIA's own driver-settings API (nvapi64.dll, the same database NVIDIA Control Panel edits). Only the
// "Discord" profile's Discord.exe entry is touched, and only two settings; Remove CordCap takes both back out.
//   power management: "Normal" (optimal power). If the global setting is "Prefer maximum performance", Discord's
//     voice/video engine opens the RTX even when Discord draws on the iGPU, which can hold the RTX at full clocks.
//   max frame rate: a cap while Discord draws on the NVIDIA GPU; removed when it draws elsewhere.
static class Nv {
    [DllImport("nvapi64.dll", EntryPoint = "nvapi_QueryInterface", CallingConvention = CallingConvention.Cdecl)] static extern IntPtr Q(uint id);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int F0();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int FSess(out IntPtr s);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int FS(IntPtr s);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int FFind(IntPtr s, [MarshalAs(UnmanagedType.LPWStr)] string app, out IntPtr prof, IntPtr appStruct);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int FCreateProf(IntPtr s, IntPtr info, out IntPtr prof);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int FCreateApp(IntPtr s, IntPtr prof, IntPtr app);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int FSet(IntPtr s, IntPtr prof, IntPtr setting);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int FGet(IntPtr s, IntPtr prof, uint id, IntPtr setting);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int FDel(IntPtr s, IntPtr prof, uint id);

    const uint PSTATE = 0x1057EB71, FRL = 0x10835002, OPTIMAL_POWER = 5;
    const int APP_SIZE = 4 + 4 + 4096 * 3, SET_SIZE = 12320, PROF_SIZE = 4116, NOT_FOUND = -166, SETTING_NOT_FOUND = -160;
    static bool tried, ok;

    static T D<T>(uint id) where T : class { IntPtr p = Q(id); return p == IntPtr.Zero ? null : (T)(object)Marshal.GetDelegateForFunctionPointer(p, typeof(T)); }
    static IntPtr Zeroed(int size, int version) {
        IntPtr b = Marshal.AllocHGlobal(size); for (int i = 0; i < size; i += 4) Marshal.WriteInt32(b, i, 0);
        Marshal.WriteInt32(b, 0, size | (version << 16)); return b;
    }
    static bool Init() {
        if (tried) return ok; tried = true;
        try { ok = D<F0>(0x0150E828)() == 0; } catch { ok = false; }      // no NVIDIA driver: nvapi64.dll is missing
        return ok;
    }

    // Runs fn on a loaded driver-settings session with Discord.exe's profile. create: make a profile if none exists.
    static string With(bool create, bool save, Func<IntPtr, IntPtr, string> fn) {
        if (!Init()) return "no NVIDIA driver";
        IntPtr s; if (D<FSess>(0x0694D52E)(out s) != 0) return "NVIDIA settings unavailable";
        try {
            if (D<FS>(0x375DBD6B)(s) != 0) return "NVIDIA settings could not be loaded";
            IntPtr app = Zeroed(APP_SIZE, 1), prof;
            try {
                int r = D<FFind>(0xEEE566B2)(s, "discord.exe", out prof, app);
                if (r == NOT_FOUND) {
                    if (!create) return "no NVIDIA profile for Discord";
                    IntPtr pi = Zeroed(PROF_SIZE, 1);
                    try {
                        WriteStr(pi, 4, "CordCap: Discord");
                        if (D<FCreateProf>(0xCC176068)(s, pi, out prof) != 0) return "could not create an NVIDIA profile";
                    } finally { Marshal.FreeHGlobal(pi); }
                    IntPtr na = Zeroed(APP_SIZE, 1);
                    try { WriteStr(na, 8, "discord.exe"); if (D<FCreateApp>(0x4347A9DE)(s, prof, na) != 0) return "could not add Discord to the NVIDIA profile"; }
                    finally { Marshal.FreeHGlobal(na); }
                } else if (r != 0) return "NVIDIA profile lookup failed (" + r + ")";
            } finally { Marshal.FreeHGlobal(app); }
            string result = fn(s, prof);
            if (save && D<FS>(0xFCBC7E14)(s) != 0) return "NVIDIA settings could not be saved";
            return result;
        } finally { D<FS>(0xDAD9CFF8)(s); }
    }
    static void WriteStr(IntPtr b, int at, string v) { for (int i = 0; i < v.Length; i++) Marshal.WriteInt16(b, at + i * 2, v[i]); }

    static int SetDword(IntPtr s, IntPtr prof, uint id, uint v) {
        IntPtr st = Zeroed(SET_SIZE, 1);
        try { Marshal.WriteInt32(st, 4100, (int)id); Marshal.WriteInt32(st, 8220, (int)v); return D<FSet>(0x577DD202)(s, prof, st); }
        finally { Marshal.FreeHGlobal(st); }
    }
    // Value Discord.exe gets, and whether it is set on its own profile (location 0) or inherited (global/defaults).
    static string Read(IntPtr s, IntPtr prof, uint id, out uint v) {
        IntPtr st = Zeroed(SET_SIZE, 1); v = 0;
        try {
            if (D<FGet>(0x73BF8338)(s, prof, id, st) != 0) return "default";
            v = (uint)Marshal.ReadInt32(st, 8220);
            return Marshal.ReadInt32(st, 4108) == 0 ? "Discord's profile" : "inherited";
        } finally { Marshal.FreeHGlobal(st); }
    }
    static string Describe(IntPtr s, IntPtr prof) {
        uint p, f; string pw = Read(s, prof, PSTATE, out p), fr = Read(s, prof, FRL, out f);
        return "power " + (p == 1 ? "max performance" : p == OPTIMAL_POWER ? "Normal" : p == 0 ? "adaptive" : "mode " + p) + " (" + pw + "), " +
               "frame cap " + (f == 0 ? "none" : f + " fps") + " (" + fr + ")";
    }

    public static string Apply(int fps) {          // fps 0 = no cap from CordCap. Writes only what differs.
        return With(true, false, delegate(IntPtr s, IntPtr prof) {
            uint p, f; string pw = Read(s, prof, PSTATE, out p), fr = Read(s, prof, FRL, out f);
            var errs = new List<string>(); bool changed = false; int r;
            if (!(pw == "Discord's profile" && p == OPTIMAL_POWER)) {
                r = SetDword(s, prof, PSTATE, OPTIMAL_POWER); changed = true; if (r != 0) errs.Add("power " + r); }
            if (fps > 0 && !(fr == "Discord's profile" && f == fps)) {
                r = SetDword(s, prof, FRL, (uint)fps); changed = true; if (r != 0) errs.Add("frame cap " + r); }
            if (fps == 0 && fr == "Discord's profile") {
                r = D<FDel>(0xE4A26362)(s, prof, FRL); changed = true; if (r != 0 && r != SETTING_NOT_FOUND) errs.Add("remove cap " + r); }
            if (changed) { r = D<FS>(0xFCBC7E14)(s); if (r != 0) errs.Add("save " + r); }
            return (errs.Count > 0 ? "NVIDIA error codes (" + string.Join(", ", errs.ToArray()) + "): " : changed ? "" : "already set: ") + Describe(s, prof);
        });
    }
    public static string Current() { return With(false, false, Describe); }          // read-only
    public static string Reset() {
        return With(false, false, delegate(IntPtr s, IntPtr prof) {
            D<FDel>(0xE4A26362)(s, prof, PSTATE); D<FDel>(0xE4A26362)(s, prof, FRL);
            int r = D<FS>(0xFCBC7E14)(s); return (r != 0 ? "save error " + r + ": " : "") + Describe(s, prof); });
    }
}


// ---------------------------------------------------------------- installer: CordCap.exe installs and removes itself
// Per user, no admin rights: files in %LOCALAPPDATA%\Programs\CordCap, a sign-in task, Start menu shortcuts, a
// desktop "Switch Discord GPU" shortcut on PCs with two GPUs, and an entry in Settings > Apps (HKCU) to remove it.
// DISCORDCAP_TEST=1 uses separate names and never starts the watcher, so an install can be tried beside a real one;
// DISCORDCAP_YES=1 answers the confirmation dialogs (for automated tests only).
static class Installer {
    public static readonly bool TestMode = Environment.GetEnvironmentVariable("DISCORDCAP_TEST") == "1";
    static readonly bool AutoYes = Environment.GetEnvironmentVariable("DISCORDCAP_YES") == "1";
    static string Sfx { get { return TestMode ? " TEST" : ""; } }
    public static string TaskName { get { return "CordCap" + Sfx; } }
    public static string Dir {
        get { return Path.Combine(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs"), "CordCap" + (TestMode ? "-TEST" : "")); } }
    static string Exe { get { return Path.Combine(Dir, "CordCap.exe"); } }
    static string UninstallKey { get { return @"Software\Microsoft\Windows\CurrentVersion\Uninstall\CordCap" + (TestMode ? "-TEST" : ""); } }
    static string MenuDir { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "CordCap" + Sfx); } }
    static string DesktopLink { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Switch Discord GPU" + Sfx + ".lnk"); } }
    const string Title = "CordCap";

    public static bool IsInstalledCopy {
        get { return string.Equals(Path.GetFullPath(Application.ExecutablePath), Path.GetFullPath(Exe), StringComparison.OrdinalIgnoreCase); } }

    static bool Ask(string text) {
        return AutoYes || MessageBox.Show(text, Title, MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes;
    }
    static void Tell(string text, bool error) {
        if (!AutoYes) MessageBox.Show(text, Title, MessageBoxButtons.OK, error ? MessageBoxIcon.Error : MessageBoxIcon.Information);
    }

    static int Run(string file, string args) {
        var p = Process.Start(new ProcessStartInfo(file, args) { CreateNoWindow = true, UseShellExecute = false,
                                                                 RedirectStandardOutput = true, RedirectStandardError = true });
        p.StandardOutput.ReadToEnd(); p.StandardError.ReadToEnd(); p.WaitForExit(15000);
        return p.HasExited ? p.ExitCode : -1;
    }
    static string TaskCommand() { return TaskCommandOf(TaskName); }
    static string TaskCommandOf(string name) { return TaskField(name, "Command"); }   // the exe a sign-in task runs
    static string TaskField(string name, string tag) {   // a field of a sign-in task, "" if unreadable, or null if there's no task
        try {
            var p = Process.Start(new ProcessStartInfo("schtasks.exe", "/Query /TN \"" + name + "\" /XML") {
                CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true });
            string xml = p.StandardOutput.ReadToEnd(); p.StandardError.ReadToEnd(); p.WaitForExit(15000);
            if (p.ExitCode != 0) return null;
            string open = "<" + tag + ">";
            int a = xml.IndexOf(open), b = xml.IndexOf("</" + tag + ">");
            if (a < 0 || b <= a) return "";
            return xml.Substring(a + open.Length, b - a - open.Length).Replace("&quot;", "\"").Replace("&apos;", "'").Replace("&lt;", "<").Replace("&gt;", ">").Replace("&amp;", "&");
        } catch { return null; }
    }
    static bool Running() { Mutex m; return Mutex.TryOpenExisting(@"Local\CordCapWatcher", out m); }
    static void Command(string dir, string c) { try { File.WriteAllText(Path.Combine(dir, "command.txt"), c); } catch { } }

    // No arguments (or --install): open the running CordCap, offer an update, or install.
    public static void Launch(bool forceInstall) {
        string task = TaskCommand();
        string self = Path.GetFullPath(Application.ExecutablePath);
        if (task != null && task != "" && File.Exists(task) && !forceInstall) {      // already installed
            bool same = string.Equals(Path.GetFullPath(task), self, StringComparison.OrdinalIgnoreCase);
            if (!same && Ask("CordCap is already installed (" + task + ").\r\n\r\nReplace it with this copy? Your settings are kept, and Discord keeps running.")) {
                Update(task); return; }
            Command(Path.GetDirectoryName(task), "show");                                       // just open its window
            if (!Running() && !TestMode) Run("schtasks.exe", "/Run /TN \"" + TaskName + "\"");
            return;
        }
        Install();
    }

    static void Update(string installed) {
        try {
            StopRunning();
            File.Copy(Application.ExecutablePath, installed, true);
            if (string.Equals(Path.GetFullPath(installed), Path.GetFullPath(Exe), StringComparison.OrdinalIgnoreCase)) {
                string args = TaskField(TaskName, "Arguments");      // same cap and cores it was installed with
                if (!string.IsNullOrEmpty(args)) CreateTask(args);   // brings older tasks up to this version (normal priority)
                RegisterUninstall();
            }
            Command(Path.GetDirectoryName(installed), "show");
            if (!TestMode) Run("schtasks.exe", "/Run /TN \"" + TaskName + "\"");
            Tell("CordCap is updated and running. It took over Discord without restarting it.", false);
        } catch (Exception ex) { Tell("The update failed: " + ex.Message, true); }
    }

    static void StopRunning() {
        if (TestMode) return;                  // never stop a real CordCap from a test install
        foreach (var p in Process.GetProcessesByName("CordCap"))
            if (p.Id != Process.GetCurrentProcess().Id) try { p.Kill(); p.WaitForExit(3000); } catch { }
        Thread.Sleep(500);
    }

    // The last two physical cores Windows lists (needs 6+ cores; else all cores). Discord can't spread over the whole CPU.
    // (Earlier versions said games use these cores last; Windows makes no such promise.)
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetLogicalProcessorInformation(IntPtr buf, ref uint len);
    public static ulong DiscordCores() {
        try {
            uint len = 0; GetLogicalProcessorInformation(IntPtr.Zero, ref len);
            IntPtr buf = Marshal.AllocHGlobal((int)len);
            try {
                if (!GetLogicalProcessorInformation(buf, ref len)) return 0;
                int size = IntPtr.Size == 8 ? 32 : 24; var cores = new List<ulong>();
                for (int off = 0; off + size <= len; off += size)
                    if (Marshal.ReadInt32(buf, off + IntPtr.Size) == 0)                         // RelationProcessorCore
                        cores.Add((ulong)Marshal.ReadIntPtr(buf, off).ToInt64());
                if (cores.Count < 6) return 0;
                cores.Sort();
                return cores[cores.Count - 1] | cores[cores.Count - 2];
            } finally { Marshal.FreeHGlobal(buf); }
        } catch { return 0; }
    }

    // CordCap used to be called DiscordCap. Installing over it takes its settings and the job Discord is running in
    // (so Discord isn't restarted), then removes its sign-in task, shortcuts, Settings > Apps entry and installed files.
    static string LegacyTask { get { return "Discord (CPU capped)" + Sfx; } }
    static bool HasLegacy() { return TaskCommandOf(LegacyTask) != null; }
    static void MigrateLegacy() {
        string legacyExe = TaskCommandOf(LegacyTask);
        if (legacyExe == null) return;
        if (!TestMode) foreach (var p in Process.GetProcessesByName("DiscordCap")) try { p.Kill(); p.WaitForExit(3000); } catch { }
        string legacyDir = legacyExe != "" ? Path.GetDirectoryName(legacyExe) : null;
        if (legacyDir != null)
            foreach (var f in new[] { "settings.ini", "job.txt" }) {
                string from = Path.Combine(legacyDir, f), to = Path.Combine(Dir, f);
                try { if (File.Exists(from) && (f == "job.txt" || !File.Exists(to))) File.Copy(from, to, true); } catch { }
            }
        Run("schtasks.exe", "/Delete /TN \"" + LegacyTask + "\" /F");
        try { Registry.CurrentUser.DeleteSubKeyTree(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\DiscordCap" + (TestMode ? "-TEST" : ""), false); } catch { }
        try { string m = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "DiscordCap" + Sfx); if (Directory.Exists(m)) Directory.Delete(m, true); } catch { }
        string legacyInstall = Path.Combine(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs"), "DiscordCap" + (TestMode ? "-TEST" : ""));
        if (Directory.Exists(legacyInstall))   // only its own installed copy; a DiscordCap folder anywhere else is left alone
            try { Process.Start(new ProcessStartInfo("cmd.exe", "/c ping 127.0.0.1 -n 5 >nul & rmdir /s /q \"" + legacyInstall + "\"") {
                      CreateNoWindow = true, UseShellExecute = false, WindowStyle = ProcessWindowStyle.Hidden }); } catch { }
    }

    static void Install() {
        ulong mask = DiscordCores();
        bool legacy = HasLegacy();
        string cores = mask == 0 ? "all your CPU cores (this CPU has fewer than 6 cores)" : "two of your CPU's cores (the last two), so it can't spread over all of them";
        if (!Ask("CordCap keeps Discord's CPU use low and can move Discord between your GPUs. It never changes Discord's own files.\r\n\r\n" +
                 "Installing it will:\r\n" +
                 "  - start CordCap when you sign in to Windows (no admin rights needed)\r\n" +
                 "  - cap Discord at 10% CPU while you use it and 5% while it's quiet, on " + cores + "\r\n" +
                 "  - set which GPU Discord uses, and on NVIDIA cards give Discord \"Normal\" power in its driver profile\r\n" +
                 "  - add CordCap to the Start menu, and to Settings > Apps, where you can remove it\r\n" +
                 (legacy ? "  - replace DiscordCap (CordCap's earlier name), keeping its settings; Discord keeps running\r\n" : "") + "\r\n" +
                 "Install CordCap now?")) return;
        try {
            StopRunning();
            Directory.CreateDirectory(Dir);
            MigrateLegacy();
            if (!string.Equals(Path.GetFullPath(Application.ExecutablePath), Exe, StringComparison.OrdinalIgnoreCase))
                File.Copy(Application.ExecutablePath, Exe, true);
            string args = "10 0x" + mask.ToString("X");
            if (!CreateTask(args)) { Tell("Windows wouldn't create the sign-in task, so CordCap was not installed.", true); return; }
            Shortcuts();
            RegisterUninstall();
            Command(Dir, "show");
            if (!TestMode) Run("schtasks.exe", "/Run /TN \"" + TaskName + "\"");
            Tell("CordCap is installed and running: look for its icon in the taskbar's notification area.\r\n\r\n" +
                 (legacy ? "It replaced DiscordCap and took over Discord without restarting it.\r\n\r\n" : "") +
                 "If Discord is already open, it gets capped the next time it starts. To cap it right away, press Restart Discord in CordCap's window.", false);
        } catch (Exception ex) { Tell("The install failed: " + ex.Message, true); }
    }

    static bool CreateTask(string args) {
        string user = System.Security.Principal.WindowsIdentity.GetCurrent().Name;
        Func<string, string> x = System.Security.SecurityElement.Escape;
        string xml = "<?xml version=\"1.0\" encoding=\"UTF-16\"?>\r\n" +
            "<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">\r\n" +
            "  <RegistrationInfo><Description>Starts CordCap, which keeps Discord's CPU use low.</Description></RegistrationInfo>\r\n" +
            "  <Triggers><LogonTrigger><Enabled>true</Enabled><UserId>" + x(user) + "</UserId></LogonTrigger></Triggers>\r\n" +
            "  <Principals><Principal id=\"Author\"><UserId>" + x(user) + "</UserId><LogonType>InteractiveToken</LogonType><RunLevel>LeastPrivilege</RunLevel></Principal></Principals>\r\n" +
            "  <Settings>\r\n" +
            "    <RestartOnFailure><Interval>PT1M</Interval><Count>999</Count></RestartOnFailure>\r\n" +
            "    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>\r\n" +
            "    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>\r\n" +
            "    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>\r\n" +
            "    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>\r\n" +
            "    <Priority>4</Priority>\r\n" +                    // 4 = normal priority; the default 7 is Below Normal
            "  </Settings>\r\n" +
            "  <Actions Context=\"Author\"><Exec><Command>" + x(Exe) + "</Command><Arguments>" + x(args) + "</Arguments><WorkingDirectory>" + x(Dir) + "</WorkingDirectory></Exec></Actions>\r\n" +
            "</Task>\r\n";
        string f = Path.Combine(Path.GetTempPath(), "discordcap-task.xml");
        File.WriteAllText(f, xml, Encoding.Unicode);
        try { return Run("schtasks.exe", "/Create /TN \"" + TaskName + "\" /XML \"" + f + "\" /F") == 0; }
        finally { try { File.Delete(f); } catch { } }
    }

    static void Link(string path, string args, string description) {
        Type t = Type.GetTypeFromProgID("WScript.Shell"); object sh = Activator.CreateInstance(t);
        object lnk = t.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, sh, new object[] { path });
        Type lt = lnk.GetType();
        lt.InvokeMember("TargetPath", BindingFlags.SetProperty, null, lnk, new object[] { Exe });
        lt.InvokeMember("Arguments", BindingFlags.SetProperty, null, lnk, new object[] { args });
        lt.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, lnk, new object[] { Dir });
        lt.InvokeMember("IconLocation", BindingFlags.SetProperty, null, lnk, new object[] { Exe + ",0" });
        lt.InvokeMember("Description", BindingFlags.SetProperty, null, lnk, new object[] { description });
        lt.InvokeMember("Save", BindingFlags.InvokeMethod, null, lnk, null);
    }

    static void Shortcuts() {
        Directory.CreateDirectory(MenuDir);
        Link(Path.Combine(MenuDir, "CordCap.lnk"), "", "Open CordCap");
        Link(Path.Combine(MenuDir, "Switch Discord GPU.lnk"), "--toggle-gpu", "Switch Discord between your two GPUs");
        Link(Path.Combine(MenuDir, "Remove CordCap.lnk"), "--uninstall", "Remove CordCap");
        try { GpuWatch.Init(); } catch { }
        if (GpuWatch.TargetLuid(1) != null) Link(DesktopLink, "--toggle-gpu", "Switch Discord between your two GPUs");
    }

    static void RegisterUninstall() {
        using (var k = Registry.CurrentUser.CreateSubKey(UninstallKey)) {
            k.SetValue("DisplayName", "CordCap" + Sfx);
            k.SetValue("DisplayVersion", Program.Version);
            k.SetValue("Publisher", "CordCap");
            k.SetValue("DisplayIcon", Exe + ",0");
            k.SetValue("InstallLocation", Dir);
            k.SetValue("UninstallString", "\"" + Exe + "\" --uninstall");
            k.SetValue("NoModify", 1, RegistryValueKind.DWord); k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
            k.SetValue("EstimatedSize", (int)(new FileInfo(Exe).Length / 1024), RegistryValueKind.DWord);
        }
    }

    // --uninstall (Settings > Apps, or the Start menu): the running CordCap asks and removes itself; if it isn't
    // running, remove everything from here.
    public static void UninstallFromOutside() {
        string task = TaskCommand();
        string dir = task != null && task != "" ? Path.GetDirectoryName(task) : Path.GetDirectoryName(Application.ExecutablePath);
        if (Running() && !TestMode) { Command(dir, "uninstall"); return; }
        if (!Ask("Remove CordCap? It stops capping Discord, deletes its sign-in task, shortcuts and files, clears Discord's GPU setting " +
                 "and NVIDIA profile changes, and restarts Discord normally if it's open.")) return;
        string err = null;
        if (TestMode) { if (Run("schtasks.exe", "/Delete /TN \"" + TaskName + "\" /F") != 0) err = "The test task wasn't found."; }
        else { Guard.InitForRemoval(dir); err = Guard.Uninstall(); }
        RemoveArtifacts();
        Tell(err ?? "CordCap is removed.", err != null);
    }

    // Shortcuts, the Settings > Apps entry, and the installed files (deleted a moment after this process exits).
    public static void RemoveArtifacts() {
        try { if (Directory.Exists(MenuDir)) Directory.Delete(MenuDir, true); } catch { }
        try { if (File.Exists(DesktopLink)) File.Delete(DesktopLink); } catch { }
        try { Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, false); } catch { }
        if (Directory.Exists(Dir))             // only the installed copy's folder; a copy run from anywhere else stays
            try {
                Process.Start(new ProcessStartInfo("cmd.exe", "/c ping 127.0.0.1 -n 5 >nul & rmdir /s /q \"" + Dir + "\"") {
                    CreateNoWindow = true, UseShellExecute = false, WindowStyle = ProcessWindowStyle.Hidden });
            } catch { }
    }
}

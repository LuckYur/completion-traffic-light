using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;

static class Native
{
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern int GetWindowLong(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll")] public static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);
    [DllImport("user32.dll")] public static extern int GetWindowRgn(IntPtr hWnd, IntPtr hRgn);
    [DllImport("gdi32.dll")] public static extern IntPtr CreateRectRgn(int nLeft, int nTop, int nRight, int nBottom);
    [DllImport("gdi32.dll")] public static extern bool DeleteObject(IntPtr hObject);
    [DllImport("gdi32.dll")] public static extern int GetRgnBox(IntPtr hRgn, out RECT lprc);
    [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
}

/// <summary>PictureBox with double buffering so the per-frame animation does not flicker.</summary>
sealed class BufferedPicture : PictureBox
{
    public BufferedPicture()
    {
        DoubleBuffered = true;
    }
}

/// <summary>
/// The floating traffic light: a small always-on-top window outside the DeepSeek
/// Harness window that mirrors the aggregate turn state published by the Host half.
/// </summary>
static class Program
{
    const int ExpandedWidth = 150;
    const int CollapsedWidth = 22;
    const int WindowHeight = 42;
    const int IdleCollapseDelay = 2500;
    const double WindowOpacity = 0.92;
    const int ClickSlop = 4;

    static readonly Color Red = Color.FromArgb(255, 77, 79);
    static readonly Color Amber = Color.FromArgb(255, 176, 32);
    static readonly Color Green = Color.FromArgb(34, 197, 94);
    static readonly Color IdleColor = Color.FromArgb(122, 128, 144);

    static Color cardTop = Color.FromArgb(255, 30, 35, 48);
    static Color cardBottom = Color.FromArgb(255, 13, 16, 23);
    static Color textColor = Color.FromArgb(245, 232, 236, 245);
    static Color edgeColor = Color.FromArgb(26, 255, 255, 255);
    static Color dimEdge = Color.FromArgb(46, 255, 255, 255);
    static Color shineColor = Color.FromArgb(140, 255, 255, 255);
    static int highlightAlpha = 16;
    static int sweepAlpha = 60;
    static int dimLightAlpha = 58;

    /// <summary>User-chosen picture behind the card, and the file it was copied from.</summary>
    static Bitmap background;
    static string backgroundFile;

    static Form form;
    static BufferedPicture picture;
    static ToolTip tooltip;
    static Timer animTimer;
    static Timer tickTimer;
    static FileSystemWatcher watcher;
    static int watchPending;

    static string stateFile;
    static string positionFile;
    static int parentPid;

    static string current = "idle";
    static long flashUntil;
    static bool dragging;
    static bool moved;
    static bool hover;
    static bool collapsed;
    static int dragX;
    static int dragY;
    static int ticks;
    static string lastVisual = string.Empty;
    static string lastTip = string.Empty;
    static long idleSince;
    static double animPhase;
    static int runs;
    static int waits;
    static Bitmap bgCache;
    static string bgKey = string.Empty;
    static Bitmap frame;
    static GraphicsPath cardPath;
    static bool snapshotMode;

    [STAThread]
    static void Main(string[] args)
    {
        string snapshotPath = null;
        string snapshotState = "running";
        double snapshotPhase = 0.15;
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i] == "-StateFile") stateFile = args[i + 1];
            else if (args[i] == "-ParentPid") int.TryParse(args[i + 1], out parentPid);
            else if (args[i] == "-Snapshot") snapshotPath = args[i + 1];
            else if (args[i] == "-State") snapshotState = args[i + 1];
            else if (args[i] == "-Phase") double.TryParse(args[i + 1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out snapshotPhase);
        }

        // Without this flag Windows bitmap-stretches the window on a scaled display,
        // which turns the rounded corners and the text into a blurry mess.
        try { Native.SetProcessDPIAware(); } catch { }

        backgroundFile = BackgroundFile();
        LoadBackground();

        if (!string.IsNullOrEmpty(snapshotPath))
        {
            current = snapshotState;
            animPhase = snapshotPhase;
            RenderSnapshot(snapshotPath, 3);
            return;
        }

        if (string.IsNullOrEmpty(stateFile)) return;

        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        BuildUi();
        Application.Run(form);
    }

    static void BuildUi()
    {
        positionFile = PositionFile();

        form = new Form();
        form.FormBorderStyle = FormBorderStyle.None;
        form.StartPosition = FormStartPosition.Manual;
        form.TopMost = true;
        form.ShowInTaskbar = false;
        form.BackColor = cardBottom;
        form.Opacity = WindowOpacity;
        form.Width = ExpandedWidth;
        form.Height = WindowHeight;

        int savedX;
        int savedY;
        if (LoadPosition(out savedX, out savedY))
        {
            form.Left = savedX;
            form.Top = savedY;
        }
        else
        {
            Rectangle area = Screen.PrimaryScreen.WorkingArea;
            form.Left = area.Right - ExpandedWidth;
            form.Top = area.Bottom - WindowHeight - 24;
        }
        KeepOnScreen();

        picture = new BufferedPicture();
        picture.Dock = DockStyle.Fill;
        picture.BackColor = cardBottom;
        picture.SizeMode = PictureBoxSizeMode.Normal;
        form.Controls.Add(picture);

        tooltip = new ToolTip();
        tooltip.InitialDelay = 600;
        tooltip.ReshowDelay = 200;
        tooltip.AutoPopDelay = 8000;

        UpdateRegion();

        picture.MouseDown += OnMouseDown;
        picture.MouseMove += OnMouseMove;
        picture.MouseUp += OnMouseUp;
        picture.MouseEnter += (s, e) =>
        {
            hover = true;
            if (collapsed) SetCollapsed(false);
        };
        picture.MouseLeave += (s, e) => { hover = false; moved = false; dragging = false; };
        picture.DoubleClick += (s, e) => ActivateApp();

        ContextMenuStrip menu = new ContextMenuStrip();
        menu.Items.Add("回到 DeepSeek Harness", null, (s, e) => ActivateApp());
        menu.Items.Add("选择背景图…", null, (s, e) => ChooseBackground());
        menu.Items.Add("清除背景图", null, (s, e) => ClearBackground());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("重新显示", null, (s, e) => Reload());
        menu.Items.Add("重置位置", null, (s, e) => ResetPosition());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("关闭红绿灯", null, (s, e) => form.Close());
        picture.ContextMenuStrip = menu;
        form.ContextMenuStrip = menu;

        animTimer = new Timer();
        animTimer.Interval = 33;
        animTimer.Tick += (s, e) =>
        {
            animPhase = (animPhase + 0.033 / 1.6) % 1.0;
            RenderFrame();
        };

        tickTimer = new Timer();
        tickTimer.Interval = 1000;
        tickTimer.Tick += (s, e) => OnTick();
        tickTimer.Start();
        StartWatcher();

        form.Shown += (s, e) =>
        {
            HideFromSwitcher();
            UpdateRegion();
            UpdateVisual();
        };
        form.FormClosed += (s, e) =>
        {
            tickTimer.Stop();
            animTimer.Stop();
            if (watcher != null)
            {
                watcher.EnableRaisingEvents = false;
                watcher.Dispose();
                watcher = null;
            }
            if (bgCache != null) bgCache.Dispose();
            if (frame != null) frame.Dispose();
            if (cardPath != null) cardPath.Dispose();
        };
    }

    static void StartWatcher()
    {
        try
        {
            string dir = Path.GetDirectoryName(Path.GetFullPath(stateFile));
            string name = Path.GetFileName(stateFile);
            watcher = new FileSystemWatcher(dir, name);
            watcher.NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName;
            watcher.Changed += OnStateFileChanged;
            watcher.Created += OnStateFileChanged;
            watcher.Renamed += OnStateFileChanged;
            watcher.EnableRaisingEvents = true;
        }
        catch
        {
            // Without the watcher the 1 s timer is the only poller left
            watcher = null;
        }
    }

    static void OnStateFileChanged(object sender, FileSystemEventArgs e)
    {
        if (System.Threading.Interlocked.Exchange(ref watchPending, 1) == 1) return;
        try
        {
            form.BeginInvoke(new Action(() =>
            {
                System.Threading.Interlocked.Exchange(ref watchPending, 0);
                if (!form.IsDisposed) OnTick();
            }));
        }
        catch
        {
            System.Threading.Interlocked.Exchange(ref watchPending, 0);
        }
    }

    static void OnMouseDown(object sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) return;
        dragging = true;
        moved = false;
        dragX = e.X;
        dragY = e.Y;
    }

    static void OnMouseMove(object sender, MouseEventArgs e)
    {
        if (!dragging) return;
        int dx = e.X - dragX;
        int dy = e.Y - dragY;
        if (Math.Abs(dx) + Math.Abs(dy) > ClickSlop) moved = true;
        form.Left = form.Left + dx;
        form.Top = form.Top + dy;
    }

    static void OnMouseUp(object sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) return;
        bool wasDragging = dragging;
        dragging = false;
        if (!wasDragging) return;
        if (moved)
        {
            KeepOnScreen();
            SavePosition();
            return;
        }
        // A click without movement is the shortcut to the app window
        ActivateApp();
    }

    static void OnTick()
    {
        ticks++;

        // Exit with the Host so no orphan window is left behind
        if (parentPid > 0 && ticks % 10 == 0)
        {
            try
            {
                Process.GetProcessById(parentPid);
            }
            catch
            {
                form.Close();
                return;
            }
        }

        LightState next = ReadState();
        if (next.State != current) current = next.State;
        runs = next.Runs;
        waits = next.Waits;
        if (next.State == "done" && next.At > 0 && next.At + 8000 > flashUntil) flashUntil = next.At + 8000;

        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        bool busy = current == "running" || current == "waiting";
        if (busy)
        {
            idleSince = 0;
            SetCollapsed(false);
        }
        else
        {
            if (idleSince == 0) idleSince = now;
            if (!hover && !collapsed && now - idleSince > IdleCollapseDelay) SetCollapsed(true);
        }

        UpdateTooltip();
        UpdateVisual();
        RepairRegionIfEmpty();

        // Animate only while busy or just finished; a still card costs nothing
        bool wantAnim = busy || now < flashUntil;
        if (wantAnim)
        {
            if (!animTimer.Enabled) animTimer.Start();
        }
        else if (animTimer.Enabled)
        {
            animTimer.Stop();
            UpdateVisual();
            RenderFrame();
        }
    }

    static void UpdateTooltip()
    {
        string tip;
        if (current == "running")
            tip = runs > 0 ? "深求：" + runs + " 个会话运行中" : "深求：运行中";
        else if (current == "waiting")
            tip = waits > 0 ? "深求：" + waits + " 个会话等待你处理" : "深求：等待你处理";
        else if (current == "done")
            tip = "深求：已全部完成";
        else
            tip = "深求：空闲";
        tip += "\n单击回到 DeepSeek Harness";
        if (tip == lastTip) return;
        lastTip = tip;
        if (tooltip != null && picture != null) tooltip.SetToolTip(picture, tip);
    }

    static void UpdateVisual()
    {
        bool justDone = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() < flashUntil;
        string visual = current + "|" + justDone + "|" + collapsed;
        if (visual == lastVisual) return;
        lastVisual = visual;
        RenderFrame();
    }

    static void SetCollapsed(bool value)
    {
        if (collapsed == value) return;
        collapsed = value;
        Rectangle screen = Screen.FromControl(form).WorkingArea;
        int width = value ? CollapsedWidth : ExpandedWidth;
        int top = form.Top;
        if (top < screen.Top) top = screen.Top;
        if (top + WindowHeight > screen.Bottom) top = screen.Bottom - WindowHeight;
        form.SetBounds(screen.Right - width, top, width, WindowHeight);
        UpdateRegion();
        lastVisual = string.Empty;
        UpdateVisual();
    }

    static void UpdateRegion()
    {
        int w = form.Width;
        int h = form.Height;
        // A zero size (handle rebuild) would produce an empty region and hide the window for good
        if (w < 8 || h < 8) return;
        int r = Math.Min(14, Math.Min(w / 2, h / 2));
        if (r < 2) r = 2;
        using (GraphicsPath path = new GraphicsPath())
        {
            path.AddArc(0, 0, r, r, 180, 90);
            path.AddArc(w - r, 0, r, r, 270, 90);
            path.AddArc(w - r, h - r, r, r, 0, 90);
            path.AddArc(0, h - r, r, r, 90, 90);
            path.CloseFigure();
            form.Region = new Region(path);
        }
    }

    static void RepairRegionIfEmpty()
    {
        try
        {
            IntPtr probe = Native.CreateRectRgn(0, 0, 0, 0);
            int type = Native.GetWindowRgn(form.Handle, probe);
            bool empty;
            if (type == 1)
            {
                // NULLREGION: the window keeps a valid rectangle but paints nothing.
                empty = true;
            }
            else if (type == 2 || type == 3)
            {
                // SIMPLE / COMPLEX: the region is real only while its box has area.
                // A rounded-rectangle path can survive with an empty box after a
                // DPI or session change, and that hides the window for good.
                Native.RECT box;
                empty = Native.GetRgnBox(probe, out box) == 0
                    || box.Right - box.Left < 8
                    || box.Bottom - box.Top < 8;
            }
            else
            {
                // ERROR: no region at all; rebuild so the rounded corners return.
                empty = true;
            }
            Native.DeleteObject(probe);
            if (empty)
            {
                UpdateRegion();
                form.Invalidate();
            }
        }
        catch
        {
        }
    }

    static void Reload()
    {
        try
        {
            form.Hide();
            System.Threading.Thread.Sleep(80);
            form.Show();
            form.TopMost = true;
            UpdateRegion();
            lastVisual = string.Empty;
            UpdateVisual();
        }
        catch
        {
        }
    }

    static void HideFromSwitcher()
    {
        try
        {
            int ex = Native.GetWindowLong(form.Handle, -20);
            ex = (ex & ~0x40000) | 0x80;
            Native.SetWindowLong(form.Handle, -20, ex);
        }
        catch
        {
        }
    }

    static void ActivateApp()
    {
        try
        {
            foreach (Process process in Process.GetProcessesByName("DeepSeek Harness"))
            {
                IntPtr handle = process.MainWindowHandle;
                if (handle == IntPtr.Zero) continue;
                if (Native.IsIconic(handle)) Native.ShowWindow(handle, 9);
                Native.SetForegroundWindow(handle);
                return;
            }
        }
        catch
        {
        }
    }

    // ---- placement -------------------------------------------------------

    static string PositionFile()
    {
        try
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "dsh-completion-traffic-light");
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, "window-pos.txt");
        }
        catch
        {
            return null;
        }
    }

    static bool LoadPosition(out int x, out int y)
    {
        x = 0;
        y = 0;
        try
        {
            if (positionFile == null || !File.Exists(positionFile)) return false;
            string[] parts = File.ReadAllText(positionFile).Trim().Split(',');
            if (parts.Length != 2) return false;
            if (!int.TryParse(parts[0], out x)) return false;
            if (!int.TryParse(parts[1], out y)) return false;
            return IsOnScreen(x, y);
        }
        catch
        {
            return false;
        }
    }

    static void SavePosition()
    {
        try
        {
            if (positionFile == null) return;
            File.WriteAllText(positionFile, form.Left.ToString() + "," + form.Top.ToString());
        }
        catch
        {
        }
    }

    static void ResetPosition()
    {
        try
        {
            Rectangle area = Screen.PrimaryScreen.WorkingArea;
            form.Left = area.Right - (collapsed ? CollapsedWidth : ExpandedWidth);
            form.Top = area.Bottom - WindowHeight - 24;
            KeepOnScreen();
            SavePosition();
            lastVisual = string.Empty;
            UpdateVisual();
        }
        catch
        {
        }
    }

    static bool IsOnScreen(int x, int y)
    {
        Rectangle probe = new Rectangle(x, y, ExpandedWidth, WindowHeight);
        foreach (Screen screen in Screen.AllScreens)
        {
            Rectangle overlap = Rectangle.Intersect(screen.WorkingArea, probe);
            if (overlap.Width > probe.Width / 2 && overlap.Height > probe.Height / 2) return true;
        }
        return false;
    }

    static void KeepOnScreen()
    {
        try
        {
            Screen target = Screen.FromRectangle(new Rectangle(form.Left, form.Top, form.Width, form.Height));
            Rectangle area = target.WorkingArea;
            if (form.Left < area.Left - form.Width + 24) form.Left = area.Left;
            if (form.Top < area.Top - form.Height + 24) form.Top = area.Top;
            if (form.Left > area.Right - 24) form.Left = area.Right - form.Width;
            if (form.Top > area.Bottom - 24) form.Top = area.Bottom - form.Height;
        }
        catch
        {
        }
    }

    // ---- background picture ----------------------------------------------

    static string BackgroundFile()
    {
        try
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "dsh-completion-traffic-light");
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, "background.img");
        }
        catch
        {
            return null;
        }
    }

    static void LoadBackground()
    {
        if (background != null)
        {
            background.Dispose();
            background = null;
        }
        try
        {
            if (backgroundFile == null || !File.Exists(backgroundFile)) return;
            // Read through a copy: Bitmap(path) keeps the file locked, so the next
            // "choose background" would fail while the window is open.
            byte[] bytes = File.ReadAllBytes(backgroundFile);
            using (MemoryStream stream = new MemoryStream(bytes))
            {
                background = new Bitmap(stream);
            }
        }
        catch
        {
            background = null;
        }
    }

    static void ChooseBackground()
    {
        try
        {
            using (OpenFileDialog dialog = new OpenFileDialog())
            {
                dialog.Title = "选择背景图";
                dialog.Filter = "图片|*.png;*.jpg;*.jpeg;*.bmp;*.gif";
                dialog.CheckFileExists = true;
                if (dialog.ShowDialog() != DialogResult.OK) return;
                File.Copy(dialog.FileName, backgroundFile, true);
                LoadBackground();
                RefreshBackground();
            }
        }
        catch
        {
        }
    }

    static void ClearBackground()
    {
        try
        {
            if (backgroundFile != null && File.Exists(backgroundFile)) File.Delete(backgroundFile);
        }
        catch
        {
        }
        LoadBackground();
        RefreshBackground();
    }

    static void RefreshBackground()
    {
        if (bgCache != null) { bgCache.Dispose(); bgCache = null; }
        bgKey = string.Empty;
        lastVisual = string.Empty;
        UpdateVisual();
    }

    // ---- state -----------------------------------------------------------

    struct LightState
    {
        public string State;
        public long At;
        public int Runs;
        public int Waits;
    }

    static LightState ReadState()
    {
        LightState result;
        result.State = "idle";
        result.At = 0;
        result.Runs = 0;
        result.Waits = 0;
        try
        {
            if (!File.Exists(stateFile)) return result;
            string text = File.ReadAllText(stateFile).Trim();
            if (text.Length == 0) return result;
            int colon = text.IndexOf(':');
            string head = colon < 0 ? text : text.Substring(0, colon);
            if (colon >= 0)
            {
                long at;
                if (long.TryParse(text.Substring(colon + 1), out at)) result.At = at;
            }
            string[] parts = head.Split('|');
            if (parts.Length > 0) result.State = parts[0];
            if (parts.Length > 1) int.TryParse(parts[1], out result.Runs);
            if (parts.Length > 2) int.TryParse(parts[2], out result.Waits);
        }
        catch
        {
            // A half-written file must not blank the light; keep the last state
            result.State = current;
            result.At = 0;
        }
        return result;
    }

    static Color StateColor(string state)
    {
        if (state == "running") return Red;
        if (state == "waiting") return Amber;
        if (state == "done") return Green;
        return IdleColor;
    }

    static string StateLabel(string state)
    {
        if (state == "running") return "运行中";
        if (state == "waiting") return "待处理";
        if (state == "done") return "已完成";
        return "待命";
    }

    /// <summary>Static card: the chosen picture (or a vertical gradient), highlight and 1px inner edge.</summary>
    static Bitmap NewBackground(int w, int h)
    {
        Bitmap bmp = new Bitmap(w, h);
        using (Graphics g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int r = Math.Min(14, Math.Min(w / 2, h / 2));
            if (r < 2) r = 2;
            if (cardPath != null) cardPath.Dispose();
            cardPath = new GraphicsPath();
            cardPath.AddArc(0, 0, r, r, 180, 90);
            cardPath.AddArc(w - r, 0, r, r, 270, 90);
            cardPath.AddArc(w - r, h - r, r, r, 0, 90);
            cardPath.AddArc(0, h - r, r, r, 90, 90);
            cardPath.CloseFigure();

            g.SetClip(cardPath);
            if (background != null)
            {
                // Cover-fit: fill the card, crop the overflow, keep the aspect ratio
                double scale = Math.Max((double)w / background.Width, (double)h / background.Height);
                int dw = (int)Math.Ceiling(background.Width * scale);
                int dh = (int)Math.Ceiling(background.Height * scale);
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.DrawImage(background, new Rectangle((w - dw) / 2, (h - dh) / 2, dw, dh));

                // A dark veil keeps the three lights and the label legible on any picture:
                // darker on the left where the lights sit, lighter towards the label
                using (LinearGradientBrush veil = new LinearGradientBrush(new Rectangle(0, 0, Math.Max(2, w), Math.Max(2, h)), Color.FromArgb(190, 8, 11, 18), Color.FromArgb(120, 8, 11, 18), 0f))
                    g.FillRectangle(veil, 0, 0, w, h);
            }
            else
            {
                Rectangle rect = new Rectangle(0, 0, w, h);
                using (LinearGradientBrush grad = new LinearGradientBrush(rect, cardTop, cardBottom, 90f))
                {
                    // Clip then fill: painting a small brush over the whole path leaves a seam
                    g.FillRectangle(grad, 0, 0, w, h);
                }
            }
            int half = Math.Max(2, h / 2);
            if (highlightAlpha > 0)
            {
                using (LinearGradientBrush hl = new LinearGradientBrush(new Rectangle(0, 0, w, half), Color.FromArgb(highlightAlpha, 255, 255, 255), Color.FromArgb(0, 255, 255, 255), 90f))
                {
                    g.FillRectangle(hl, 0, 0, w, half);
                }
            }
            g.ResetClip();
            using (Pen pen = new Pen(edgeColor, 1f)) g.DrawPath(pen, cardPath);
        }
        return bmp;
    }

    static void DrawLight(Graphics g, int cx, int cy, Color color, bool active, double glow)
    {
        const int radius = 7;
        if (!active)
        {
            // A picture behind the card needs a firmer eye than a plain gradient does
            int fill = background != null ? 96 : dimLightAlpha;
            int ring = background != null ? 84 : dimEdge.A;
            using (SolidBrush dim = new SolidBrush(Color.FromArgb(fill, color)))
                g.FillEllipse(dim, cx - radius, cy - radius, radius * 2, radius * 2);
            using (Pen edge = new Pen(Color.FromArgb(ring, dimEdge)))
                g.DrawEllipse(edge, cx - radius, cy - radius, radius * 2 - 1, radius * 2 - 1);
            return;
        }

        int[] radii = new int[] { 20, 15, 11 };
        int[] alphas = new int[] { 18, 38, 58 };
        for (int i = 0; i < radii.Length; i++)
        {
            int alpha = Math.Min(255, (int)(alphas[i] * glow));
            if (alpha <= 0) continue;
            using (SolidBrush brush = new SolidBrush(Color.FromArgb(alpha, color)))
                g.FillEllipse(brush, cx - radii[i], cy - radii[i], radii[i] * 2, radii[i] * 2);
        }

        using (SolidBrush body = new SolidBrush(color))
            g.FillEllipse(body, cx - radius, cy - radius, radius * 2, radius * 2);
        using (SolidBrush shine = new SolidBrush(shineColor))
            g.FillEllipse(shine, cx - radius + 2, cy - radius + 1, radius, 4);
    }

    static void RenderFrame()
    {
        if (picture == null) return;
        int w = picture.ClientSize.Width;
        int h = picture.ClientSize.Height;
        if (w <= 2 || h <= 2) return;

        string key = w.ToString() + "x" + h.ToString();
        if (bgCache == null || bgKey != key)
        {
            if (bgCache != null) bgCache.Dispose();
            if (frame != null) frame.Dispose();
            bgCache = NewBackground(w, h);
            frame = new Bitmap(w, h);
            bgKey = key;
            picture.Image = frame;
        }

        using (Graphics g = Graphics.FromImage(frame))
        {
            PaintCard(g, w, h);
        }

        picture.Refresh();
    }

    static void RenderSnapshot(string path, int scale)
    {
        int w = ExpandedWidth;
        int h = WindowHeight;
        collapsed = false;
        snapshotMode = true;
        bgCache = NewBackground(w, h);
        using (Bitmap bmp = new Bitmap(w * scale, h * scale))
        {
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.ScaleTransform(scale, scale);
                PaintCard(g, w, h);
            }
            bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
        }
    }

    static void PaintCard(Graphics g, int w, int h)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = snapshotMode ? TextRenderingHint.AntiAliasGridFit : TextRenderingHint.ClearTypeGridFit;
        g.DrawImageUnscaled(bgCache, 0, 0);

        string state = current;
        double phase = animPhase;
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        bool justDone = now < flashUntil;
        double breath = 0.5 + 0.5 * (0.5 + 0.5 * Math.Sin(phase * 2 * Math.PI));
        Color color = StateColor(state);

        if (collapsed)
        {
            double glow = (state == "running" || state == "waiting") ? breath : 0.85;
            DrawLight(g, w / 2, h / 2, color, state != "idle", glow);
            return;
        }

        // A soft band in the state colour sweeps across the card
        if ((state == "running" || state == "waiting") && cardPath != null)
        {
            double sweep = (phase * 0.5) % 1.0;
            int bandW = 52;
            int bx = (int)(-bandW + sweep * (w + bandW * 2));
            Rectangle bandRect = new Rectangle(bx, 0, bandW, h);
            Color clear = Color.FromArgb(0, color.R, color.G, color.B);
            Color body = Color.FromArgb(sweepAlpha, color.R, color.G, color.B);
            using (LinearGradientBrush band = new LinearGradientBrush(bandRect, clear, clear, 0f))
            {
                ColorBlend blend = new ColorBlend(3);
                blend.Colors = new Color[] { clear, body, clear };
                blend.Positions = new float[] { 0f, 0.5f, 1f };
                band.InterpolationColors = blend;
                g.SetClip(cardPath);
                g.FillRectangle(band, bandRect);
                g.ResetClip();
            }
        }

        double glowRunning = (state == "running") ? breath : 1.0;
        double glowWaiting = (state == "waiting") ? breath : 1.0;
        DrawLight(g, 20, 21, Red, state == "running", glowRunning);
        DrawLight(g, 46, 21, Amber, state == "waiting", glowWaiting);
        DrawLight(g, 72, 21, Green, state == "done", 1.0);

        // Running: an arc orbiting the red light, with a three-step tail
        if (state == "running")
        {
            float startAngle = (float)((phase * 360) % 360);
            int[] lags = new int[] { 8, 16, 24 };
            foreach (int lag in lags)
            {
                int tailAlpha = 130 - lag * 4;
                using (Pen pen = new Pen(Color.FromArgb(tailAlpha, Red), 2f))
                    g.DrawArc(pen, 20 - 11, 21 - 11, 22, 22, startAngle - lag, 10);
            }
            using (Pen pen = new Pen(Color.FromArgb(210, Red), 2f))
                g.DrawArc(pen, 20 - 11, 21 - 11, 22, 22, startAngle, 100);
        }

        // Just finished: two ripples spreading out of the green light
        if (justDone)
        {
            for (int i = 0; i < 2; i++)
            {
                double p = (phase * 1.5 + i * 0.5) % 1.0;
                int rr = (int)(6 + p * 8);
                int alpha = (int)((1 - p) * 140);
                if (alpha <= 0) continue;
                using (Pen pen = new Pen(Color.FromArgb(alpha, Green), 1.6f))
                    g.DrawEllipse(pen, 72 - rr, 21 - rr, rr * 2, rr * 2);
            }
        }

        // Accent bar in the state colour, then the label
        using (SolidBrush bar = new SolidBrush(Color.FromArgb(200, color)))
            g.FillRectangle(bar, 87, 16, 2, 10);

        // The finished label fades once the first burst of attention is over
        int labelAlpha = 245;
        if (state == "done" && now > flashUntil) labelAlpha = 150;
        using (Font font = new Font("Microsoft YaHei UI", 9f))
        using (SolidBrush brush = new SolidBrush(Color.FromArgb(labelAlpha, textColor)))
        {
            // A soft drop shadow keeps the label readable on a busy picture
            if (background != null)
            {
                using (SolidBrush shadow = new SolidBrush(Color.FromArgb(labelAlpha * 3 / 4, 0, 0, 0)))
                    g.DrawString(StateLabel(state), font, shadow, 95, 13);
            }
            g.DrawString(StateLabel(state), font, brush, 94, 12);
        }

        // Completion flash: the whole card glows green for a second
        if (justDone && cardPath != null)
        {
            long flashAge = 8000 - (flashUntil - now);
            if (flashAge < 1000)
            {
                int flashAlpha = (int)(52 * (1 - flashAge / 1000.0));
                if (flashAlpha > 0)
                {
                    using (SolidBrush brush = new SolidBrush(Color.FromArgb(flashAlpha, Green)))
                    {
                        g.SetClip(cardPath);
                        g.FillRectangle(brush, 0, 0, w, h);
                        g.ResetClip();
                    }
                }
            }
        }
    }
}

// Tap2x - watches the Roblox window for the purple "2x tap power" button and clicks it.
// Toggle with the "\" key or the window's button. Closing the window exits.
// Build: csc -nologo -optimize -target:winexe -win32icon:Tap2x.ico -r:System.Drawing.dll -r:System.Windows.Forms.dll Tap2x.cs
// Test:  build with -target:exe -out:test.exe, then  test.exe --test screenshot.png
using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using System.Reflection;

[assembly: AssemblyTitle("Tap2x")]
[assembly: AssemblyProduct("Tap2x")]
[assembly: AssemblyVersion("1.0.1.0")]
[assembly: AssemblyFileVersion("1.0.1.0")]
[assembly: AssemblyInformationalVersion("1.0.1")]

static class Tap2x
{
    // ---------- tuning ----------
    const int ScanIntervalMs = 300;   // button stays ~5s, so this is plenty
    const int CooldownMs = 1200;      // wait after a click before clicking again
    const int Step = 2;               // sample every Nth pixel (speed)
    const int MinBlobSamples = 120;   // ignore small purple bits (in sampled pixels)

    public static bool IsButtonPurple(int r, int g, int b)
    {
        // Lavender/purple of the button: high blue, mid red, green clearly present.
        // Excludes the saturated magenta on tools (green ~45).
        bool lavender = b >= 150 && g >= 60 && g <= 195 && r >= 95 && r <= 232
            && b - r >= 20 && r - g >= 30 && b - g >= 60;
        // Brighter magenta-purple of the newer button art (Dec 2026, e.g. 230,60,250):
        // blue near max, red close behind, green low.
        bool vivid = b >= 215 && r >= 140 && g <= 130 && b - r >= -10 && r - g >= 90;
        return lavender || vivid;
    }

    // ---------- win32 ----------
    [DllImport("user32.dll")] public static extern bool RegisterHotKey(IntPtr h, int id, uint mod, uint vk);
    [DllImport("user32.dll")] public static extern bool UnregisterHotKey(IntPtr h, int id);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll")] static extern bool GetClientRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] static extern bool ClientToScreen(IntPtr h, ref POINT p);
    [DllImport("user32.dll")] static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int i);
    [DllImport("user32.dll", SetLastError = true)] static extern uint SendInput(uint n, INPUT[] i, int size);
    [DllImport("user32.dll")] static extern bool SetProcessDPIAware();

    [StructLayout(LayoutKind.Sequential)] struct RECT { public int L, T, R, B; }
    [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] struct MOUSEINPUT { public int dx, dy; public uint data, flags, time; public IntPtr extra; }
    [StructLayout(LayoutKind.Sequential)] struct INPUT { public uint type; public MOUSEINPUT mi; }   // must be exactly 40 bytes on x64 or SendInput rejects it
    const uint M_MOVE = 0x1, M_LDOWN = 0x2, M_LUP = 0x4, M_VDESK = 0x4000, M_ABS = 0x8000;
    public const uint VK_BACKSLASH = 0xDC; // OEM_5 = "\" on US layouts
    public const int HOTKEY_ID = 1;

    public static volatile bool Enabled = false;
    public static int Clicks = 0;
    static MainForm form;
    static readonly object snapLock = new object();
    static Bitmap lastCapture;          // most recent capture, for "Save snapshot"

    [STAThread]
    static void Main(string[] args)
    {
        SetProcessDPIAware();
        if (args.Length == 2 && args[0] == "--test") { Debug = true; RunTest(args[1]); return; }
        if (args.Length == 3 && args[0] == "--watch") { Watch(int.Parse(args[1]), args[2]); return; }

        bool created;
        using (var mutex = new Mutex(true, "Tap2x_single_instance", out created))
        {
            if (!created) { MessageBox.Show("Tap2x is already running.", "Tap2x"); return; }
            Application.EnableVisualStyles();
            form = new MainForm();
            new Thread(ScanLoop) { IsBackground = true }.Start();
            Application.Run(form);
        }
    }

    public static void Toggle()
    {
        Enabled = !Enabled;
        ThreadPool.QueueUserWorkItem(_ => { try { Console.Beep(Enabled ? 1200 : 500, 120); } catch { } });
        form.RefreshState();
    }

    public const string Version = "1.0.1";

    static void Status(string s) { try { form.SetStatus(s); } catch { } }

    // ---------- scanning ----------
    static void ScanLoop()
    {
        string lastStatus = null;
        while (true)
        {
            Thread.Sleep(ScanIntervalMs);
            if (!Enabled) continue;
            string status;
            try
            {
                IntPtr hwnd = GetForegroundWindow();
                if (!IsRoblox(hwnd)) { status = "Waiting: Roblox window is not in front"; goto report; }

                RECT cr; GetClientRect(hwnd, out cr);
                var origin = new POINT(); ClientToScreen(hwnd, ref origin);
                int w = cr.R - cr.L, h = cr.B - cr.T;
                if (w < 50 || h < 50) { status = "Waiting: Roblox is minimized"; goto report; }

                int purple0;
                Point? hit = CaptureAndFind(origin, w, h, out purple0);
                if (hit == null) { status = "Scanning... (no 2x button visible)"; goto report; }
                if (!Enabled) continue;

                int samples = (w / Step) * (h / Step);
                bool alreadyGlowing = purple0 > samples / 30;   // 2x already active: glow can't be the signal

                // 1) let the pop-in animation finish: wait until the purple amount stops growing
                for (int i = 0; i < 4 && hit != null; i++)
                {
                    Thread.Sleep(120);
                    int p; Point? again = CaptureAndFind(origin, w, h, out p);
                    if (again == null) { hit = null; break; }
                    bool stable = Math.Abs(p - purple0) <= Math.Max(150, purple0 / 8);
                    hit = again; purple0 = p;
                    if (stable) break;
                }
                if (hit == null || !Enabled) { status = "Scanning... (no 2x button visible)"; goto report; }

                // 2) glide onto the button and hover, 3) click in place until the glow shows up
                POINT home; GetCursorPos(out home);
                int sx = origin.X + hit.Value.X, sy = origin.Y + hit.Value.Y;
                GlideTo(sx, sy);
                Hover(260);
                int tries = 0; bool ok = false; int purple1 = purple0;
                for (tries = 1; tries <= 5 && Enabled; tries++)
                {
                    PressRelease(100);
                    Point? after = null;
                    for (int poll = 0; poll < 3; poll++)
                    {
                        Hover(110);
                        after = CaptureAndFind(origin, w, h, out purple1);
                        if (purple1 - purple0 > samples / 50) break;
                    }
                    bool glow = purple1 - purple0 > samples / 50;
                    Log("click " + tries + " at " + sx + "," + sy + ": purple " + purple0 + " -> " + purple1
                        + (glow ? "  GLOW" : "") + (after == null ? "  button gone" : "  button still there"));
                    if (glow || (alreadyGlowing && after == null)) { ok = true; break; }
                    if (after == null) break;                  // timed out / vanished without effect
                    int nx = origin.X + after.Value.X, ny = origin.Y + after.Value.Y;
                    if (Math.Abs(nx - sx) > 6 || Math.Abs(ny - sy) > 6) { sx = nx; sy = ny; GlideTo(sx, sy); Hover(150); }
                }
                Thread.Sleep(80);
                SetCursorPos(home.X, home.Y);

                Clicks++;
                string t = DateTime.Now.ToString("HH:mm:ss");
                if (ok) Status("2x activated" + (tries > 1 ? " (on click " + tries + ")" : "") + "  " + t);
                else
                {
                    Status("Clicked but 2x didn't activate (" + t + "). Snapshot saved.");
                    try { SaveSnapshot(); } catch { }
                }
                form.RefreshStateAsync();
                lastStatus = "Clicked";   // keep the click message visible instead of "Scanning..."
                Thread.Sleep(CooldownMs);
                continue;
            }
            catch (Exception ex) { status = "Error: " + ex.Message; }
        report:
            if (status != lastStatus && !(lastStatus != null && lastStatus.StartsWith("Clicked") && status.StartsWith("Scanning")))
                Status(status);
            lastStatus = status;
        }
    }

    static bool IsRoblox(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;
        var sb = new StringBuilder(64);
        GetWindowText(hwnd, sb, 64);
        if (sb.ToString() == "Roblox") return true;   // covers the Microsoft Store version too
        uint pid; GetWindowThreadProcessId(hwnd, out pid);
        try
        {
            using (var p = Process.GetProcessById((int)pid))
                return p.ProcessName.StartsWith("RobloxPlayer", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    // Finds the largest roughly-round purple blob; returns its center in bitmap coords.
    public static Point? FindButton(Bitmap bmp) { int p; return FindButton(bmp, out p); }

    public static Point? FindButton(Bitmap bmp, out int purpleCount)
    {
        purpleCount = 0;
        int W = bmp.Width, H = bmp.Height;
        int gw = W / Step, gh = H / Step;
        var mask = new bool[gw * gh];

        var data = bmp.LockBits(new Rectangle(0, 0, W, H), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
        int stride = data.Stride;
        var px = new byte[stride * H];
        Marshal.Copy(data.Scan0, px, 0, px.Length);
        bmp.UnlockBits(data);
        for (int gy = 0; gy < gh; gy++)
            for (int gx = 0; gx < gw; gx++)
            {
                int o = gy * Step * stride + gx * Step * 4;
                if (IsButtonPurple(px[o + 2], px[o + 1], px[o])) { mask[gy * gw + gx] = true; purpleCount++; }
            }

        var seen = new bool[mask.Length];
        var stack = new int[mask.Length];
        Point? best = null; int bestCount = 0;
        for (int start = 0; start < mask.Length; start++)
        {
            if (!mask[start] || seen[start]) continue;
            int sp = 0, count = 0; long sx = 0, sy = 0;
            int minX = int.MaxValue, minY = int.MaxValue, maxX = 0, maxY = 0;
            stack[sp++] = start; seen[start] = true;
            while (sp > 0)
            {
                int i = stack[--sp], x = i % gw, y = i / gw;
                count++; sx += x; sy += y;
                if (x < minX) minX = x; if (x > maxX) maxX = x;
                if (y < minY) minY = y; if (y > maxY) maxY = y;
                if (x > 0 && mask[i - 1] && !seen[i - 1]) { seen[i - 1] = true; stack[sp++] = i - 1; }
                if (x < gw - 1 && mask[i + 1] && !seen[i + 1]) { seen[i + 1] = true; stack[sp++] = i + 1; }
                if (y > 0 && mask[i - gw] && !seen[i - gw]) { seen[i - gw] = true; stack[sp++] = i - gw; }
                if (y < gh - 1 && mask[i + gw] && !seen[i + gw]) { seen[i + gw] = true; stack[sp++] = i + gw; }
            }
            if (count < MinBlobSamples) continue;
            int bw = maxX - minX + 1, bh = maxY - minY + 1;
            double aspect = (double)bw / bh;
            double fill = (double)count / (bw * bh);       // circle ~0.785, minus the white hand
            if (aspect < 0.7 || aspect > 1.4 || fill < 0.35 || fill > 0.95) continue;
            // center of the bounding box = center of the circle (the hand doesn't skew it)
            int cx = (minX + maxX) / 2 * Step, cy = (minY + maxY) / 2 * Step;
            double R = (bw + bh) / 4.0 * Step;
            // Real 2x buttons are big (R ~70-95 at ~1000px tall); the small purple "x2" boost
            // badge by the XP bar (R ~33) looks the same otherwise.
            if (R < H * 0.05) continue;
            if (!LooksLikeButton(px, stride, W, H, cx, cy, R)) continue;
            if (count > bestCount) { bestCount = count; best = new Point(cx, cy); }
        }
        return best;
    }

    public static bool Debug = false;

    // The 2x button = purple disk with a white (now yellow) hand in the middle, standing alone.
    // A purple character glow fails this: no white hand, and purple keeps going past the "edge".
    static bool LooksLikeButton(byte[] px, int stride, int W, int H, int cx, int cy, double R)
    {
        int ringIn = 0, ringOut = 0, n = 48;
        for (int k = 0; k < n; k++)
        {
            double a = k * 2 * Math.PI / n, ca = Math.Cos(a), sa = Math.Sin(a);
            if (PurpleAt(px, stride, W, H, (int)(cx + ca * R * 0.85), (int)(cy + sa * R * 0.85))) ringIn++;
            if (PurpleAt(px, stride, W, H, (int)(cx + ca * R * 1.3), (int)(cy + sa * R * 1.3))) ringOut++;
        }
        int white = 0, total = 0;
        int r6 = (int)(R * 0.6), stepIn = Math.Max(1, r6 / 20);
        for (int dy = -r6; dy <= r6; dy += stepIn)
            for (int dx = -r6; dx <= r6; dx += stepIn)
            {
                if (dx * dx + dy * dy > r6 * r6) continue;
                int x = cx + dx, y = cy + dy;
                if (x < 0 || y < 0 || x >= W || y >= H) continue;
                total++;
                int o = y * stride + x * 4;
                int pb = px[o], pg = px[o + 1], pr = px[o + 2];
                bool whiteHand = pb >= 205 && pg >= 205 && pr >= 205;
                bool yellowHand = pr >= 200 && pg >= 140 && pb <= 150 && pr - pb >= 90;   // hand turned yellow (Dec 2026)
                if (whiteHand || yellowHand) white++;
            }
        double fin = (double)ringIn / n, fout = (double)ringOut / n, fw = total == 0 ? 0 : (double)white / total;
        bool ok = fin >= 0.7 && fout <= 0.65 && fw >= 0.08 && fw <= 0.7;
        if (Debug) Console.WriteLine("  candidate " + cx + "," + cy + " R=" + (int)R + " ringIn=" + fin.ToString("0.00")
            + " ringOut=" + fout.ToString("0.00") + " white=" + fw.ToString("0.00") + (ok ? "  -> BUTTON" : "  -> rejected"));
        return ok;
    }

    static bool PurpleAt(byte[] px, int stride, int W, int H, int x, int y)
    {
        if (x < 0 || y < 0 || x >= W || y >= H) return false;
        int o = y * stride + x * 4;
        return IsButtonPurple(px[o + 2], px[o + 1], px[o]);
    }

    // Roblox only notices a click if it sees the mouse arrive first, so: real move events,
    // pause a few frames, press, hold, release, pause again, then put the mouse back.
    static Point? CaptureAndFind(POINT origin, int w, int h, out int purple)
    {
        var bmp = new Bitmap(w, h, PixelFormat.Format32bppRgb);
        using (var g = Graphics.FromImage(bmp))
            g.CopyFromScreen(origin.X, origin.Y, 0, 0, new Size(w, h));
        Point? hit = FindButton(bmp, out purple);
        lock (snapLock) { if (lastCapture != null) lastCapture.Dispose(); lastCapture = bmp; }
        return hit;
    }

    // ---------- mouse helpers ----------
    // Glide over in small relative steps (real mouse-move events), then snap exactly onto the target.
    static void GlideTo(int x, int y)
    {
        for (int i = 0; i < 30; i++)
        {
            POINT cur; GetCursorPos(out cur);
            int dx = x - cur.X, dy = y - cur.Y;
            if (Math.Abs(dx) <= 1 && Math.Abs(dy) <= 1) break;
            SendRel(Clamp(dx / 3 + Math.Sign(dx), 60), Clamp(dy / 3 + Math.Sign(dy), 60));
            Thread.Sleep(8);
        }
        SetCursorPos(x, y);
    }

    // Stay on the spot, nudging 1px back and forth every frame so Roblox keeps seeing the hover.
    static void Hover(int ms)
    {
        var sw = Stopwatch.StartNew(); int d = 1;
        while (sw.ElapsedMilliseconds < ms) { SendRel(d, 0); d = -d; Thread.Sleep(16); }
    }

    static void PressRelease(int holdMs)
    {
        if (Send(M_LDOWN) == 0) Log("SendInput mouse-down FAILED, error " + Marshal.GetLastWin32Error());
        Thread.Sleep(holdMs);
        if (Send(M_LUP) == 0) Log("SendInput mouse-up FAILED, error " + Marshal.GetLastWin32Error());
    }

    static int Clamp(int v, int lim) { return v > lim ? lim : v < -lim ? -lim : v; }

    static void SendRel(int dx, int dy)
    {
        var inp = new INPUT[1];
        inp[0].mi.dx = dx; inp[0].mi.dy = dy; inp[0].mi.flags = M_MOVE;
        SendInput(1, inp, Marshal.SizeOf(typeof(INPUT)));
    }

    static readonly object logLock = new object();
    static void Log(string s)
    {
        try
        {
            lock (logLock)
                File.AppendAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "tap2x.log"),
                    DateTime.Now.ToString("HH:mm:ss.fff") + "  " + s + Environment.NewLine);
        }
        catch { }
    }

    static void MoveAbs(int x, int y)
    {
        int vx = GetSystemMetrics(76), vy = GetSystemMetrics(77);   // virtual screen origin
        int vw = GetSystemMetrics(78), vh = GetSystemMetrics(79);   // virtual screen size
        var inp = new INPUT[1];
        inp[0].mi.dx = (int)(((long)(x - vx) * 65535 + vw / 2) / (vw - 1));
        inp[0].mi.dy = (int)(((long)(y - vy) * 65535 + vh / 2) / (vh - 1));
        inp[0].mi.flags = M_MOVE | M_ABS | M_VDESK;
        SendInput(1, inp, Marshal.SizeOf(typeof(INPUT)));
    }

    static uint Send(uint flags)
    {
        var inp = new INPUT[1];
        inp[0].mi.flags = flags;
        return SendInput(1, inp, Marshal.SizeOf(typeof(INPUT)));
    }

    public static string SaveSnapshot()
    {
        Bitmap copy;
        lock (snapLock) { if (lastCapture == null) return null; copy = new Bitmap(lastCapture); }
        using (copy)
        {
            Point? hit = FindButton(copy);
            using (var g = Graphics.FromImage(copy))
                if (hit != null)
                    using (var pen = new Pen(Color.Red, 3))
                        g.DrawEllipse(pen, hit.Value.X - 15, hit.Value.Y - 15, 30, 30);
            string dir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "snapshots");
            Directory.CreateDirectory(dir);
            string file = Path.Combine(dir, "snap_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".png");
            copy.Save(file, ImageFormat.Png);
            return file;
        }
    }

    // Diagnostics: passively screenshot the Roblox window for N seconds, log detections, save frames.
    static void Watch(int seconds, string outDir)
    {
        Directory.CreateDirectory(outDir);
        Debug = true;
        var end = DateTime.Now.AddSeconds(seconds);
        int frame = 0; DateTime lastPlain = DateTime.MinValue;
        while (DateTime.Now < end)
        {
            Thread.Sleep(250);
            IntPtr hwnd = GetForegroundWindow();
            var sb = new StringBuilder(64); GetWindowText(hwnd, sb, 64);
            string t = DateTime.Now.ToString("HH:mm:ss.fff");
            if (!IsRoblox(hwnd)) { Console.WriteLine(t + " foreground is not Roblox: '" + sb + "'"); Thread.Sleep(750); continue; }
            RECT cr; GetClientRect(hwnd, out cr);
            var origin = new POINT(); ClientToScreen(hwnd, ref origin);
            int w = cr.R - cr.L, h = cr.B - cr.T;
            using (var bmp = new Bitmap(w, h, PixelFormat.Format32bppRgb))
            {
                using (var g = Graphics.FromImage(bmp)) g.CopyFromScreen(origin.X, origin.Y, 0, 0, new Size(w, h));
                Console.WriteLine(t + " roblox " + w + "x" + h + " @" + origin.X + "," + origin.Y);
                int pc; var hit = FindButton(bmp, out pc); Console.WriteLine("purple samples: " + pc + " of " + (bmp.Width/Step)*(bmp.Height/Step));
                POINT cur; GetCursorPos(out cur);
                Console.WriteLine("   result: " + (hit == null ? "none" : "BUTTON at " + hit.Value.X + "," + hit.Value.Y) + "   cursor " + cur.X + "," + cur.Y);
                if (hit != null || (DateTime.Now - lastPlain).TotalSeconds > 5)
                {
                    if (hit == null) lastPlain = DateTime.Now;
                    bmp.Save(Path.Combine(outDir, "f" + (frame++).ToString("000") + (hit != null ? "_hit" : "") + ".png"), ImageFormat.Png);
                }
            }
        }
    }

    static void RunTest(string path)
    {
        using (var src = new Bitmap(path))
        using (var bmp = src.Clone(new Rectangle(0, 0, src.Width, src.Height), PixelFormat.Format32bppRgb))
        {
            int pc; var hit = FindButton(bmp, out pc); Console.WriteLine("purple samples: " + pc + " of " + (bmp.Width/Step)*(bmp.Height/Step));
            Console.WriteLine(hit == null ? "NOT FOUND" : "FOUND at " + hit.Value.X + "," + hit.Value.Y);
        }
    }
}

class MainForm : Form
{
    readonly Label stateLabel = new Label(), statusLabel = new Label();
    readonly Button toggleBtn = new Button(), snapBtn = new Button();

    public MainForm()
    {
        Text = "Tap2x";
        try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(320, 150);
        Font = new Font("Segoe UI", 9f);
        TopMost = false;

        stateLabel.SetBounds(12, 10, 296, 40);
        stateLabel.Font = new Font("Segoe UI", 18f, FontStyle.Bold);
        stateLabel.TextAlign = ContentAlignment.MiddleCenter;

        statusLabel.SetBounds(12, 54, 296, 36);
        statusLabel.TextAlign = ContentAlignment.MiddleCenter;
        statusLabel.ForeColor = Color.DimGray;
        statusLabel.Text = "Press \\ to turn on";

        toggleBtn.SetBounds(12, 100, 170, 36);
        toggleBtn.Click += (s, e) => Tap2x.Toggle();

        snapBtn.SetBounds(190, 100, 118, 36);
        snapBtn.Text = "Save snapshot";
        snapBtn.Click += (s, e) =>
        {
            string f = Tap2x.SaveSnapshot();
            if (f == null) MessageBox.Show("Nothing captured yet. Turn it ON with Roblox in front first.", "Tap2x");
            else Process.Start("explorer.exe", "/select,\"" + f + "\"");
        };

        Controls.AddRange(new Control[] { stateLabel, statusLabel, toggleBtn, snapBtn });
        RefreshState();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        if (!Tap2x.RegisterHotKey(Handle, Tap2x.HOTKEY_ID, 0x4000 /*NOREPEAT*/, Tap2x.VK_BACKSLASH))
            SetStatus("Couldn't grab the \\ key (another app uses it). Use the button.");
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        Tap2x.UnregisterHotKey(Handle, Tap2x.HOTKEY_ID);
        base.OnFormClosed(e);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x0312 && m.WParam.ToInt32() == Tap2x.HOTKEY_ID) Tap2x.Toggle();
        base.WndProc(ref m);
    }

    public void RefreshState()
    {
        bool on = Tap2x.Enabled;
        stateLabel.Text = (on ? "ON" : "OFF") + "   ·   clicks: " + Tap2x.Clicks;
        stateLabel.ForeColor = on ? Color.FromArgb(0, 150, 60) : Color.FromArgb(200, 40, 40);
        toggleBtn.Text = on ? "Turn OFF  ( \\ )" : "Turn ON  ( \\ )";
        Text = "Tap2x " + Tap2x.Version + " - " + (on ? "ON" : "OFF");
        if (!on) statusLabel.Text = "Press \\ to turn on";
    }

    public void RefreshStateAsync() { if (IsHandleCreated) BeginInvoke((Action)RefreshState); }

    public void SetStatus(string s)
    {
        if (!IsHandleCreated) return;
        BeginInvoke((Action)(() => { if (Tap2x.Enabled || !s.StartsWith("Waiting")) statusLabel.Text = s; }));
    }
}

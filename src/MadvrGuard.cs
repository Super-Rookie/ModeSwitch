// madVR stutter guard. With madVR in fullscreen windowed mode, Windows hands the player's window
// straight to the display ("Independent Flip"). After a while (usually 35-37 minutes) madVR can
// get stuck presenting one refresh late every second until Windows composes the screen again
// (going windowed, or a Snipping Tool screenshot, clears it, and doing it before the stutter
// starts pushes it back). While a player is the fullscreen foreground window, this covers its
// monitor with an invisible, click-through window for a moment every few minutes, which makes
// Windows compose briefly. The player keeps focus and is back on top when the window closes.
using System;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

sealed class MadvrGuard
{
    readonly Func<bool> enabled;
    readonly Func<int> minutes;
    readonly Func<int> holdMs;
    readonly Func<string> players;
    readonly Action<string> log;
    readonly Timer timer = new Timer();
    IntPtr fullscreenWnd;        // the player window seen fullscreen at the last check
    DateTime since;              // when it went fullscreen, or was last covered

    public MadvrGuard(Func<bool> enabled, Func<int> minutes, Func<int> holdMs, Func<string> players, Action<string> log)
    {
        this.enabled = enabled;
        this.minutes = minutes;
        this.holdMs = holdMs;
        this.players = players;
        this.log = log;
        timer.Interval = 5000;
        timer.Tick += (s, e) => Check();
        timer.Start();
    }

    void Check()
    {
        IntPtr wnd;
        Rectangle monitor;
        string name;
        if (!enabled() || !FullscreenPlayer(out wnd, out monitor, out name)) { fullscreenWnd = IntPtr.Zero; return; }
        if (wnd != fullscreenWnd) { fullscreenWnd = wnd; since = DateTime.Now; return; }

        int every = Math.Max(1, minutes());
        if ((DateTime.Now - since).TotalMinutes < every) return;
        since = DateTime.Now;
        int hold = Math.Max(100, holdMs());
        Cover(monitor, hold);
        log(string.Format("covered the screen for {0} ms after {1} min of {2} fullscreen", hold, every, name));
    }

    // True if the foreground window belongs to one of `players` and covers its whole monitor.
    bool FullscreenPlayer(out IntPtr wnd, out Rectangle monitor, out string name)
    {
        monitor = Rectangle.Empty;
        name = null;
        wnd = GetForegroundWindow();
        if (wnd == IntPtr.Zero) return false;

        uint pid;
        GetWindowThreadProcessId(wnd, out pid);
        try { using (var p = Process.GetProcessById((int)pid)) name = p.ProcessName; }
        catch { return false; }
        bool match = false;
        foreach (string part in players().Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
            if (name.StartsWith(part.Trim(), StringComparison.OrdinalIgnoreCase)) { match = true; break; }
        if (!match) return false;

        RECT wr;
        if (!GetWindowRect(wnd, out wr)) return false;
        var mi = new MONITORINFO { cbSize = Marshal.SizeOf(typeof(MONITORINFO)) };
        if (!GetMonitorInfo(MonitorFromWindow(wnd, 2 /* MONITOR_DEFAULTTONEAREST */), ref mi)) return false;
        RECT m = mi.rcMonitor;
        if (wr.Left > m.Left || wr.Top > m.Top || wr.Right < m.Right || wr.Bottom < m.Bottom) return false;
        monitor = Rectangle.FromLTRB(m.Left, m.Top, m.Right, m.Bottom);
        return true;
    }

    static void Cover(Rectangle bounds, int hold)
    {
        var cover = new CoverWindow(bounds);
        cover.Show();
        var t = new Timer();
        t.Interval = hold;
        t.Tick += (s, e) => { t.Stop(); t.Dispose(); cover.Close(); cover.Dispose(); };
        t.Start();
    }

    // Borderless, topmost, never activated, click-through, and almost fully transparent. Alpha is
    // 1 rather than 0: Windows may skip a window that is completely transparent.
    sealed class CoverWindow : Form
    {
        public CoverWindow(Rectangle bounds)
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            Bounds = bounds;
            BackColor = Color.Black;
            Opacity = 1 / 255.0;
            TopMost = true;
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                // WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE
                cp.ExStyle |= 0x8 | 0x80 | 0x80000 | 0x20 | 0x08000000;
                return cp;
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)] struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] struct MONITORINFO { public int cbSize; public RECT rcMonitor, rcWork; public uint dwFlags; }
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr wnd, out uint pid);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr wnd, out RECT r);
    [DllImport("user32.dll")] static extern IntPtr MonitorFromWindow(IntPtr wnd, uint flags);
    [DllImport("user32.dll")] static extern bool GetMonitorInfo(IntPtr mon, ref MONITORINFO mi);
}

// Counts raw mouse reports per device using Windows Raw Input (WM_INPUT).
// Build: csc /nologo /target:exe /out:RawRate.exe RawRate.cs
// The app's accurate meter, M933Meter.exe, is this same file built as a window app by build.ps1.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

// A visible, focused window: Windows 11 throttles raw mouse input sent to
// background windows (RIDEV_INPUTSINK) to about 125 Hz, which hides the real rate.
class RawRate : Form
{
    [StructLayout(LayoutKind.Sequential)]
    struct RID { public ushort page, usage; public uint flags; public IntPtr target; }
    [StructLayout(LayoutKind.Sequential)]
    struct HDR { public uint type, size; public IntPtr dev, wparam; }

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool RegisterRawInputDevices(RID[] d, uint n, uint size);
    [DllImport("user32.dll")]
    static extern uint GetRawInputData(IntPtr h, uint cmd, out HDR data, ref uint size, uint hsize);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern uint GetRawInputDeviceInfo(IntPtr dev, uint cmd, StringBuilder data, ref uint size);

    const int WM_INPUT = 0x00FF;
    const uint RID_HEADER = 0x10000005, RIDI_DEVICENAME = 0x20000007, RIDEV_INPUTSINK = 0x100;

    static readonly double TickMs = 1000.0 / Stopwatch.Frequency;
    readonly Dictionary<IntPtr, List<long>> ts = new Dictionary<IntPtr, List<long>>();
    readonly Dictionary<IntPtr, double> best = new Dictionary<IntPtr, double>();
    readonly Dictionary<IntPtr, string> names = new Dictionary<IntPtr, string>();

    // Window mode ("gui"): live numbers in this window, for the M933 "Accurate 8K test" button.
    public static bool Gui; public static int Secs; public static string PriorityText = "";
    int bestReports;
    public Label Info;

    RawRate()
    {
        Text = Gui ? "M933 accurate polling test (Esc to close)" : "Polling test: keep this window focused and move the mouse over it";
        Width = 900; Height = 600; TopMost = true; StartPosition = FormStartPosition.CenterScreen; KeyPreview = true;
        BackColor = System.Drawing.Color.FromArgb(20, 20, 20);
        Info = new Label { Text = Gui ? "Move the mouse fast in big circles over this window.\nThe test starts now." : "Move the mouse fast in circles over this window.\nResults appear in the terminal.", Dock = DockStyle.Fill,
            ForeColor = System.Drawing.Color.White, Font = new System.Drawing.Font("Segoe UI", Gui ? 26 : 18),
            TextAlign = System.Drawing.ContentAlignment.MiddleCenter };
        Controls.Add(Info);
        KeyDown += (s, e) => { if (e.KeyCode == Keys.Escape) Close(); };
    }

    void Register(uint flags)
    {
        var rid = new[] { new RID { page = 1, usage = 2, flags = flags, target = Handle } };
        if (!RegisterRawInputDevices(rid, 1, (uint)Marshal.SizeOf(typeof(RID))))
            throw new Exception("RegisterRawInputDevices failed: " + Marshal.GetLastWin32Error());
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        // RIDEV_NOLEGACY (0x30 with page/usage): no WM_MOUSEMOVE per report, less work per message.
        Register(0x30);
    }

    // After the test: normal mouse messages again, so the window can be clicked and closed.
    public void EndTest() { Register(0); }

    [DllImport("user32.dll")] static extern uint GetRawInputBuffer(IntPtr data, ref uint size, uint hsize);
    IntPtr rawBuf = Marshal.AllocHGlobal(1 << 16);
    static readonly int HdrSize = Marshal.SizeOf(typeof(HDR));

    void Add(IntPtr dev, long now)
    {
        List<long> l;
        if (!ts.TryGetValue(dev, out l)) ts[dev] = l = new List<long>();
        l.Add(now);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_INPUT)
        {
            long now = Stopwatch.GetTimestamp();
            HDR h; uint size = (uint)HdrSize;
            if (GetRawInputData(m.LParam, RID_HEADER, out h, ref size, size) != unchecked((uint)-1) && h.type == 0) Add(h.dev, now);
            // Fast mice: drain every report already queued in one go instead of one message each,
            // so the message loop doesn't fall behind (and Windows doesn't merge reports).
            while (true)
            {
                uint cb = 1 << 16;
                uint n = GetRawInputBuffer(rawBuf, ref cb, (uint)HdrSize);
                if (n == 0 || n == unchecked((uint)-1)) break;
                now = Stopwatch.GetTimestamp();
                IntPtr p = rawBuf;
                for (uint i = 0; i < n; i++)
                {
                    // RAWINPUTHEADER: dwType @0, dwSize @4, hDevice @8 (read directly, no marshalling).
                    if (Marshal.ReadInt32(p, 0) == 0) Add(Marshal.ReadIntPtr(p, 8), now);
                    long step = (Marshal.ReadInt32(p, 4) + IntPtr.Size - 1) & ~(IntPtr.Size - 1);   // NEXTRAWINPUTBLOCK
                    p = new IntPtr(p.ToInt64() + step);
                }
            }
            DefWndProc(ref m);
            return;
        }
        base.WndProc(ref m);
    }

    string DevName(IntPtr dev)
    {
        string n;
        if (names.TryGetValue(dev, out n)) return n;
        uint sz = 512; var sb = new StringBuilder(512);
        GetRawInputDeviceInfo(dev, RIDI_DEVICENAME, sb, ref sz);
        n = sb.ToString();
        int v = n.IndexOf("VID_", StringComparison.OrdinalIgnoreCase);
        n = v >= 0 ? n.Substring(v, Math.Min(17, n.Length - v)) : (n.Length > 0 ? n : "unknown");
        return names[dev] = n;
    }

    // Report rate during continuous movement: windows of 100 ms with no gap over 20 ms.
    static double BurstRate(List<long> l)
    {
        double peak = 0; int start = 0;
        for (int i = 1; i < l.Count; i++)
        {
            if ((l[i] - l[i - 1]) * TickMs > 20) { start = i; continue; }
            while ((l[i] - l[start]) * TickMs > 100) start++;
            double span = (l[i] - l[start]) * TickMs;
            if (span >= 90) peak = Math.Max(peak, (i - start) / span * 1000);
        }
        return peak;
    }

    void Tick(int sec)
    {
        long cut = Stopwatch.GetTimestamp() - Stopwatch.Frequency;
        foreach (var kv in ts)
        {
            var recent = kv.Value.Where(t => t >= cut).ToList();
            if (recent.Count < 2) continue;
            var iv = new List<double>();
            for (int i = 1; i < recent.Count; i++) { double d = (recent[i] - recent[i - 1]) * TickMs; if (d < 20) iv.Add(d); }
            iv.Sort();
            double med = iv.Count > 0 ? iv[iv.Count / 2] : 0;
            double burst = BurstRate(recent);
            double b; best.TryGetValue(kv.Key, out b); best[kv.Key] = Math.Max(b, burst);
            Console.WriteLine("{0,3}s  {1}  reports: {2,5}/s  moving rate: {3,6:0} Hz  median gap: {4:0.000} ms",
                sec, DevName(kv.Key), recent.Count, burst, med);
            if (Gui && DevName(kv.Key).StartsWith("VID_3554", StringComparison.OrdinalIgnoreCase))
            {
                bestReports = Math.Max(bestReports, recent.Count);
                Info.Text = string.Format("{0} reports/s\n\nmoving rate {1:0} Hz   gap {2:0.000} ms\nbest so far: {3} reports/s, {4:0} Hz\n\n{5}   {6} s left",
                    recent.Count, burst, med, bestReports, best[kv.Key], PriorityText, Secs - sec);
            }
            kv.Value.RemoveAll(t => t < cut);
        }
    }

    [DllImport("avrt.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr AvSetMmThreadCharacteristicsW(string task, ref uint index);
    [DllImport("avrt.dll", SetLastError = true)]
    static extern bool AvSetMmThreadPriority(IntPtr h, int priority);

    [STAThread]
    static void Main(string[] args)
    {
        int secs = args.Length > 0 ? int.Parse(args[0]) : 20;
        Gui = args.Length > 1 && args[1] == "gui"; Secs = secs;
        if (args.Length > 1 && args[1] == "wait")
        {
            Console.WriteLine("Press Enter, then move the mouse fast in circles for {0} seconds.", secs);
            Console.ReadLine();
        }
        // As Razer's Polling Rate Tester does: Realtime priority (needs admin; Windows silently
        // gives High otherwise) and a Highest-priority input thread, so nothing on the PC delays
        // the WM_INPUT handling. This is what lets it count the full 8 kHz.
        var me = Process.GetCurrentProcess();
        me.PriorityClass = ProcessPriorityClass.RealTime;
        System.Threading.Thread.CurrentThread.Priority = System.Threading.ThreadPriority.Highest;
        me.Refresh();
        // Without admin: ask Windows' multimedia scheduler (MMCSS, used by audio and games) to run
        // this input thread in the realtime range. No admin needed. "Pro Audio" is the top task.
        uint taskIndex = 0; IntPtr mm = AvSetMmThreadCharacteristicsW("Pro Audio", ref taskIndex);
        bool mmOk = mm != IntPtr.Zero && AvSetMmThreadPriority(mm, 2);   // AVRT_PRIORITY_CRITICAL
        PriorityText = me.PriorityClass == ProcessPriorityClass.RealTime ? "Realtime priority: accurate up to 8K" : "Not realtime (no admin): reads low above ~4K";
        Console.WriteLine("Priority: {0}, MMCSS: {1}", me.PriorityClass, mmOk ? "on (Pro Audio, critical)" : "off (error " + Marshal.GetLastWin32Error() + ")");
        var w = new RawRate();
        Console.WriteLine("Move the mouse fast in circles for {0} seconds...", secs);
        int n = 0;
        var timer = new Timer { Interval = 1000 };
        timer.Tick += (s, e) =>
        {
            w.Tick(++n);
            if (n >= secs)
            {
                timer.Stop();
                if (!Gui) { w.Close(); return; }
                w.EndTest();
                var dev = w.best.Keys.FirstOrDefault(k => w.DevName(k).StartsWith("VID_3554", StringComparison.OrdinalIgnoreCase));
                w.Info.Text = dev == IntPtr.Zero ? "No movement from the M933 was seen.\n\nPress Esc to close."
                    : string.Format("Done.\n\nBest: {0} reports/s\nPeak moving rate: {1:0} Hz\n\n{2}\nPress Esc to close.", w.bestReports, w.best[dev], PriorityText);
            }
        };
        w.Shown += (s, e) => { w.Activate(); timer.Start(); };
        Application.Run(w);
        Console.WriteLine();
        Console.WriteLine("Best moving rate per mouse:");
        foreach (var kv in w.best) Console.WriteLine("  {0}  {1:0} Hz", w.DevName(kv.Key), kv.Value);
    }
}

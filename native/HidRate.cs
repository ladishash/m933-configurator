// Counts input reports read straight from each M933 HID collection (no Windows raw input),
// to see which channel carries the full polling rate.
// Build: csc /nologo /platform:x64 /target:exe /out:HidRate.exe HidRate.cs
// Run:   HidRate.exe [seconds]   then move the mouse fast in circles.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

static class HidRate
{
    [DllImport("hid.dll")] static extern void HidD_GetHidGuid(out Guid g);
    [DllImport("hid.dll")] static extern bool HidD_GetPreparsedData(SafeFileHandle h, out IntPtr p);
    [DllImport("hid.dll")] static extern bool HidD_FreePreparsedData(IntPtr p);
    [DllImport("hid.dll")] static extern int HidP_GetCaps(IntPtr p, out CAPS c);
    [DllImport("hid.dll")] static extern bool HidD_SetNumInputBuffers(SafeFileHandle h, int n);
    [StructLayout(LayoutKind.Sequential)]
    struct CAPS
    {
        public ushort Usage, UsagePage, InputLen, OutputLen, FeatureLen;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)] public ushort[] Reserved;
        public ushort a, b, c, d, e, f, g, h, i, j;
    }
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode)] static extern IntPtr SetupDiGetClassDevsW(ref Guid g, IntPtr e, IntPtr w, int f);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode)] static extern bool SetupDiEnumDeviceInterfaces(IntPtr s, IntPtr d, ref Guid g, int i, ref IFD data);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode)] static extern bool SetupDiGetDeviceInterfaceDetailW(IntPtr s, ref IFD data, IntPtr detail, int size, out int req, IntPtr dev);
    [DllImport("setupapi.dll")] static extern bool SetupDiDestroyDeviceInfoList(IntPtr s);
    [StructLayout(LayoutKind.Sequential)] struct IFD { public int cb; public Guid g; public int flags; public IntPtr r; }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateFileW(string n, uint acc, uint share, IntPtr sa, uint disp, uint flags, IntPtr t);

    static List<string> Paths()
    {
        Guid g; HidD_GetHidGuid(out g);
        var set = SetupDiGetClassDevsW(ref g, IntPtr.Zero, IntPtr.Zero, 0x12);
        var res = new List<string>();
        var d = new IFD { cb = Marshal.SizeOf(typeof(IFD)) };
        for (int i = 0; SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref g, i, ref d); i++)
        {
            int req; SetupDiGetDeviceInterfaceDetailW(set, ref d, IntPtr.Zero, 0, out req, IntPtr.Zero);
            var buf = Marshal.AllocHGlobal(req);
            Marshal.WriteInt32(buf, IntPtr.Size == 8 ? 8 : 6);
            if (SetupDiGetDeviceInterfaceDetailW(set, ref d, buf, req, out req, IntPtr.Zero)) res.Add(Marshal.PtrToStringUni(buf + 4));
            Marshal.FreeHGlobal(buf);
        }
        SetupDiDestroyDeviceInfoList(set);
        return res;
    }

    class Chan { public string Name; public int InLen; public FileStream Fs; public long Count; public byte[] Last; }

    static int Main(string[] args)
    {
        int secs = args.Length > 0 ? int.Parse(args[0]) : 15;
        Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.High;
        var chans = new List<Chan>();
        foreach (var p in Paths().Where(x => x.IndexOf("vid_3554", StringComparison.OrdinalIgnoreCase) >= 0))
        {
            var probe = CreateFileW(p, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
            if (probe.IsInvalid) continue;
            IntPtr pd; CAPS c = new CAPS();
            if (HidD_GetPreparsedData(probe, out pd)) { HidP_GetCaps(pd, out c); HidD_FreePreparsedData(pd); }
            probe.Dispose();
            int pid = p.IndexOf("pid_", StringComparison.OrdinalIgnoreCase), mi = p.IndexOf("mi_", StringComparison.OrdinalIgnoreCase);
            string name = string.Format("{0} {1,-11} page {2:X4} usage {3:X2} in {4,2}",
                p.Substring(pid, 8).ToUpper(), p.Substring(mi, p.IndexOf('#', mi) - mi), c.UsagePage, c.Usage, c.InputLen);
            if (c.InputLen == 0) { Console.WriteLine("  skip (no input)   " + name); continue; }
            var h = CreateFileW(p, 0x80000000, 3, IntPtr.Zero, 3, 0x40000000, IntPtr.Zero);   // read, overlapped
            if (h.IsInvalid) { Console.WriteLine("  can't read (err {0,3}) {1}", Marshal.GetLastWin32Error(), name); continue; }
            HidD_SetNumInputBuffers(h, 512);
            chans.Add(new Chan { Name = name, InLen = c.InputLen, Fs = new FileStream(h, FileAccess.Read, 1, true) });
            Console.WriteLine("  reading           " + name);
        }
        if (chans.Count == 0) { Console.WriteLine("No readable M933 channel."); return 1; }

        foreach (var ch in chans)
        {
            var c = ch;
            new Thread(() =>
            {
                var b = new byte[c.InLen];
                try { while (true) { int r = c.Fs.Read(b, 0, b.Length); if (r <= 0) return; Interlocked.Increment(ref c.Count); c.Last = (byte[])b.Clone(); } }
                catch { }
            }) { IsBackground = true, Priority = ThreadPriority.Highest }.Start();
        }

        Console.WriteLine("\nMove the mouse fast in circles for {0} seconds...", secs);
        var best = new Dictionary<Chan, long>();
        var prev = chans.ToDictionary(c => c, c => 0L);
        for (int s = 1; s <= secs; s++)
        {
            Thread.Sleep(1000);
            foreach (var c in chans)
            {
                long now = Interlocked.Read(ref c.Count), n = now - prev[c]; prev[c] = now;
                long b; best.TryGetValue(c, out b); best[c] = Math.Max(b, n);
                if (n > 0) Console.WriteLine("{0,3}s  {1}  {2,5} reports/s   last: {3}", s, c.Name, n,
                    c.Last == null ? "" : BitConverter.ToString(c.Last.Take(8).ToArray()));
            }
        }
        Console.WriteLine("\nBest reports per second per channel:");
        foreach (var c in chans) Console.WriteLine("  {0}  {1,5}/s", c.Name, best.ContainsKey(c) ? best[c] : 0);
        return 0;
    }
}

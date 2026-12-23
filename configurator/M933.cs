// M933 Configurator: reads and writes the Redragon M933 settings directly over its vendor
// HID channel, using the packet format of Redragon's HIDUsb.dll:
//   report 0x08, 17 bytes: [08, cmd, 00, addrHi, addrLo, len, data x10, 0x55 - sum(bytes 0..15)]
//   cmd 0x08 = read settings memory, cmd 0x07 = write settings memory.
// Settings memory stores each value with a check byte so that the pair adds up to 0x55.
// Build: ..\build.ps1 (needs only the compiler that comes with Windows)
// Command line: M933.exe list | probe | dump [file] [hexlen] | rate [hz] [-v]
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32.SafeHandles;

static class Hid
{
    [DllImport("hid.dll")] public static extern void HidD_GetHidGuid(out Guid g);
    [DllImport("hid.dll")] public static extern bool HidD_GetPreparsedData(SafeFileHandle h, out IntPtr p);
    [DllImport("hid.dll")] public static extern bool HidD_FreePreparsedData(IntPtr p);
    [DllImport("hid.dll")] public static extern int HidP_GetCaps(IntPtr p, out CAPS c);
    [StructLayout(LayoutKind.Sequential)]
    public struct CAPS
    {
        public ushort Usage, UsagePage, InputLen, OutputLen, FeatureLen;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)] public ushort[] Reserved;
        public ushort a, b, c, d, e, f, g, h, i, j;
    }
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr SetupDiGetClassDevsW(ref Guid g, IntPtr e, IntPtr w, int f);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode)]
    static extern bool SetupDiEnumDeviceInterfaces(IntPtr s, IntPtr d, ref Guid g, int i, ref IFD data);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode)]
    static extern bool SetupDiGetDeviceInterfaceDetailW(IntPtr s, ref IFD data, IntPtr detail, int size, out int req, IntPtr dev);
    [DllImport("setupapi.dll")] static extern bool SetupDiDestroyDeviceInfoList(IntPtr s);
    [StructLayout(LayoutKind.Sequential)] struct IFD { public int cb; public Guid g; public int flags; public IntPtr r; }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern SafeFileHandle CreateFileW(string n, uint acc, uint share, IntPtr sa, uint disp, uint flags, IntPtr t);

    public static List<string> Paths()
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
            if (SetupDiGetDeviceInterfaceDetailW(set, ref d, buf, req, out req, IntPtr.Zero))
                res.Add(Marshal.PtrToStringUni(buf + 4));
            Marshal.FreeHGlobal(buf);
        }
        SetupDiDestroyDeviceInfoList(set);
        return res;
    }
}

// Named lock/signal objects that both the admin app and normal-user programs (M933cli, a
// normal launch of M933.exe) can open. Objects made by an admin process are admin-only by default.
static class Shared
{
    static SecurityIdentifier Users { get { return new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null); } }

    public static Mutex Mutex(string name, bool initiallyOwned, out bool created)
    {
        created = false;
        try
        {
            var sec = new MutexSecurity();
            sec.AddAccessRule(new MutexAccessRule(Users, MutexRights.Synchronize | MutexRights.Modify, AccessControlType.Allow));
            return new System.Threading.Mutex(initiallyOwned, name, out created, sec);
        }
        catch (UnauthorizedAccessException)
        {
            try { return System.Threading.Mutex.OpenExisting(name, MutexRights.Synchronize | MutexRights.Modify); } catch { return null; }
        }
    }

    public static EventWaitHandle Event(string name)
    {
        try
        {
            var sec = new EventWaitHandleSecurity();
            sec.AddAccessRule(new EventWaitHandleAccessRule(Users, EventWaitHandleRights.Synchronize | EventWaitHandleRights.Modify, AccessControlType.Allow));
            bool created;
            return new EventWaitHandle(false, EventResetMode.AutoReset, name, out created, sec);
        }
        catch (UnauthorizedAccessException)
        {
            try { return EventWaitHandle.OpenExisting(name, EventWaitHandleRights.Synchronize | EventWaitHandleRights.Modify); } catch { return null; }
        }
    }
}

class Mouse : IDisposable
{
    public string Path; public Hid.CAPS Caps;
    FileStream fs;

    public static IEnumerable<Mouse> FindAll()
    {
        foreach (var p in Hid.Paths().Where(x => x.IndexOf("vid_3554", StringComparison.OrdinalIgnoreCase) >= 0))
        {
            var h = Hid.CreateFileW(p, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
            if (h.IsInvalid) continue;
            IntPtr pd; Hid.CAPS c = new Hid.CAPS();
            if (Hid.HidD_GetPreparsedData(h, out pd)) { Hid.HidP_GetCaps(pd, out c); Hid.HidD_FreePreparsedData(pd); }
            h.Dispose();
            yield return new Mouse { Path = p, Caps = c };
        }
    }

    public bool Wireless { get { return Path.IndexOf("pid_fb35", StringComparison.OrdinalIgnoreCase) >= 0; } }
    // Vendor 3554 makes the wireless chip in many brands of mice. Never write M933 settings to one of those.
    public bool IsM933 { get { return Wireless || Path.IndexOf("pid_fb36", StringComparison.OrdinalIgnoreCase) >= 0; } }

    // Only one conversation with the mouse at a time, across this app's threads and M933cli.
    // Every open handle receives every reply, and replies are matched only by command and
    // address, so two talking at once (battery check + auto rate) could take each other's answers.
    // Held from Open until Dispose; always used as `using (var m = Mouse.Open())` on one thread.
    static readonly Mutex io = OpenIo();
    static Mutex OpenIo() { bool c; return Shared.Mutex(@"Local\M933.MouseIO", false, out c); }   // null: no lock possible, go without
    bool holdsIo;

    // The settings channel: vendor usage page, 17-byte in/out reports.
    public static Mouse Open()
    {
        bool got = true;
        if (io != null) try { got = io.WaitOne(5000); } catch (AbandonedMutexException) { got = true; }
        if (!got) throw new Exception("The mouse is busy with another task. Try again in a moment.");
        try
        {
            // Cable first: with the cable plugged in, the receiver may still be listed.
            var all = FindAll().Where(x => x.IsM933).OrderBy(x => x.Wireless).ToList();
            var m = all.FirstOrDefault(x => x.Caps.OutputLen == 17 && x.Caps.UsagePage >= 0xFF00)
                 ?? all.FirstOrDefault(x => x.Caps.OutputLen == 17);
            if (m == null) throw new Exception("Mouse not found. Plug in the cable or the receiver and move the mouse.");
            var h = Hid.CreateFileW(m.Path, 0xC0000000, 3, IntPtr.Zero, 3, 0x40000000, IntPtr.Zero);
            if (h.IsInvalid) throw new Exception("Could not open the mouse (error " + Marshal.GetLastWin32Error() + "). Close the Redragon app and try again.");
            m.fs = new FileStream(h, FileAccess.ReadWrite, 1, true);
            m.holdsIo = io != null;
            return m;
        }
        catch { if (io != null) io.ReleaseMutex(); throw; }
    }

    public static byte Checksum(byte[] p) { int s = 0; for (int i = 0; i < 16; i++) s += p[i]; return (byte)(0x55 - s); }

    public static byte[] Packet(byte cmd, int addr, byte len, byte[] data = null)
    {
        var p = new byte[17];
        p[0] = 0x08; p[1] = cmd; p[2] = 0; p[3] = (byte)(addr >> 8); p[4] = (byte)addr; p[5] = len;
        if (data != null) Array.Copy(data, 0, p, 6, Math.Min(10, data.Length));
        p[16] = Checksum(p);
        return p;
    }

    readonly List<byte[]> inbox = new List<byte[]>();
    Task reader;
    void StartReader()
    {
        if (reader != null) return;
        reader = Task.Run(async () =>
        {
            int n = Math.Max(17, (int)Caps.InputLen);
            while (true)
            {
                var b = new byte[n];
                int r;
                try { r = await fs.ReadAsync(b, 0, n); } catch { return; }
                if (r <= 0) return;
                lock (inbox) { inbox.Add(b.Take(r).ToArray()); Monitor.PulseAll(inbox); }
            }
        });
    }

    // Send one packet; return the first reply with the same command and address, or null.
    public virtual byte[] Send(byte[] p, int timeoutMs = 500)
    {
        StartReader();
        lock (inbox) inbox.Clear();
        fs.Write(p, 0, p.Length); fs.Flush();
        var until = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        lock (inbox)
        {
            while (true)
            {
                var hit = inbox.FirstOrDefault(x => x.Length >= 17 && x[0] == p[0] && x[1] == p[1] && x[3] == p[3] && x[4] == p[4]);
                if (hit != null) return hit;
                var left = until - DateTime.UtcNow;
                if (left <= TimeSpan.Zero) return null;
                Monitor.Wait(inbox, left);
            }
        }
    }

    public byte[] ReadFlash(int addr, int len)
    {
        var outp = new List<byte>();
        for (int a = addr; a < addr + len; a += 10)
        {
            byte n = (byte)Math.Min(10, addr + len - a);
            var r = Send(Packet(0x08, a, n));
            if (r == null) throw new Exception(string.Format("The mouse did not answer (address 0x{0:X4}). Move it to wake it up and try again.", a));
            outp.AddRange(r.Skip(6).Take(n));
        }
        return outp.ToArray();
    }

    // Write up to 10 bytes, then read back to verify.
    public void WriteFlash(int addr, byte[] data)
    {
        if (data.Length == 0 || data.Length > 10) throw new ArgumentException("1-10 bytes per write");
        if (addr < 0 || addr + data.Length > 0xC1) throw new ArgumentException("address outside the settings area");
        if (Send(Packet(0x07, addr, (byte)data.Length, data)) == null)
            throw new Exception(string.Format("The mouse did not accept the write at 0x{0:X4}.", addr));
        var back = ReadFlash(addr, data.Length);
        if (!back.SequenceEqual(data))
            throw new Exception(string.Format("Write to 0x{0:X4} did not stick: wrote {1}, read {2}", addr, Hex(data), Hex(back)));
    }

    // Key-combo and macro storage (0x100-0x1AFF), outside the settings area. Same write command as
    // Redragon's driver uses there (0x07, 10 bytes a packet), then the whole block is read back.
    public void WriteData(int addr, byte[] data)
    {
        if (addr < 0x100 || addr + data.Length > 0x1B00) throw new ArgumentException("address outside the combo/macro area");
        for (int i = 0; i < data.Length; i += 10)
        {
            var part = data.Skip(i).Take(10).ToArray();
            if (Send(Packet(0x07, addr + i, (byte)part.Length, part)) == null)
                throw new Exception(string.Format("The mouse did not accept the write at 0x{0:X4}.", addr + i));
        }
        var back = ReadFlash(addr, data.Length);
        if (!back.SequenceEqual(data)) throw new Exception(string.Format("Write to 0x{0:X4} did not stick.", addr));
    }

    // Battery status (command 0x04, as in HIDUsb's UsbServer_ReadBatteryLevel). Returns the raw reply.
    public byte[] ReadBatteryRaw() { return Send(Packet(0x04, 0, 0), 800); }

    public void WriteRange(int addr, byte[] data)
    {
        for (int i = 0; i < data.Length; i += 10)
            WriteFlash(addr + i, data.Skip(i).Take(10).ToArray());
    }

    public static string Hex(byte[] b) { return string.Join(" ", b.Select(x => x.ToString("X2"))); }
    public void Dispose()
    {
        if (fs != null) { fs.Dispose(); fs = null; }
        if (holdsIo) { holdsIo = false; io.ReleaseMutex(); }
    }
}

// Layout of the settings memory, as decoded from this mouse.
// Hears about changes made on the mouse itself. After a press of the DPI button the mouse sends
// "08 0A 00 00 00 0A 01 ..." on the settings channel by itself, with the new stage already in its memory
// (seen 2026-12-22 over the receiver). This only listens on its own handle and never sends anything,
// so it costs the mouse nothing.
class ChangeWatch
{
    readonly HashSet<string> open = new HashSet<string>();
    public event Action Changed;   // raised on a background thread

    // Starts listening on every settings channel not listened to yet: the receiver, the cable or both.
    public void Scan()
    {
        try
        {
            foreach (var m in Mouse.FindAll().Where(x => x.IsM933 && x.Caps.InputLen >= 17 && x.Caps.OutputLen == 17 && x.Caps.UsagePage >= 0xFF00))
            {
                lock (open) if (!open.Add(m.Path)) continue;
                var h = Hid.CreateFileW(m.Path, 0x80000000, 3, IntPtr.Zero, 3, 0x40000000, IntPtr.Zero);
                if (h.IsInvalid) { lock (open) open.Remove(m.Path); continue; }
                Listen(m.Path, new FileStream(h, FileAccess.Read, 1, true), m.Caps.InputLen);
            }
        }
        catch { }
    }

    async void Listen(string path, FileStream fs, int len)
    {
        var b = new byte[len];
        try
        {
            while (true)
            {
                int n = await fs.ReadAsync(b, 0, len).ConfigureAwait(false);
                if (n <= 0) break;
                if (n >= 17 && b[0] == 0x08 && b[1] == 0x0A && Changed != null) Changed();
            }
        }
        catch { }   // unplugged: Scan runs again when a device comes back
        fs.Dispose();
        lock (open) open.Remove(path);
    }
}

static class Map
{
    public const int Rate = 0x00, LevelCount = 0x02, CurrentLevel = 0x04, DpiTable = 0x0C, DpiColors = 0x2C, Levels = 8, Size = 0xC1;
    // Found by changing one setting at a time in Redragon's app and comparing memory dumps.
    public const int Lod = 0x0A, Debounce = 0xA9, MotionSync = 0xAB, Sleep = 0xAD, AngleSnap = 0xAF, Ripple = 0xB1,
                     HighPerf = 0xB5, HighPerfTime = 0xB7, Mode = 0xB9;   // times are in 10-second steps
    public static readonly int[] Rates = { 125, 250, 500, 1000, 2000, 4000, 8000 };
    public static readonly byte[] RateCodes = { 0x08, 0x04, 0x02, 0x01, 0x10, 0x20, 0x40 };
    public static string RateName(byte code)
    {
        int i = Array.IndexOf(RateCodes, code);
        return i >= 0 ? Rates[i] + " Hz" : string.Format("unknown (0x{0:X2})", code);
    }
    public static byte[] Pair(int v) { return new[] { (byte)v, (byte)(0x55 - v) }; }
    public static bool PairOk(byte[] m, int a) { return (byte)(m[a] + m[a + 1]) == 0x55; }

    // DPI entry: [lo, lo, hi, check] with a 10-bit number, its top bits repeated for X and Y in hi. The other bits
    // of hi say how to read it, the way Redragon's app does for this sensor (OM76):
    //   up to 10000: dpi/10 - 1      10100 to 30000: dpi/100, flag 0x22      30200 to 45000: dpi/200, flag 0x33
    public const int MinDpi = 100, MaxDpi = 45000;
    public static int DecodeDpi(byte[] m, int i)
    {
        int a = DpiTable + 4 * i, hi = m[a + 2];
        int raw = m[a] | (((hi >> 2) & 3) << 8);
        int dpi = (hi & 0x22) != 0 ? raw * 100 : (raw + 1) * 10;
        return (hi & 0x11) != 0 ? dpi * 2 : dpi;
    }
    public static bool DpiOk(byte[] m, int i) { int a = DpiTable + 4 * i; return (byte)(m[a] + m[a + 1] + m[a + 2] + m[a + 3]) == 0x55; }
    // The steps Redragon's app offers: 10, above 10000 100, and above 26000 200.
    public static int DpiStep(int dpi) { return dpi <= 10000 ? 10 : dpi <= 26000 ? 100 : 200; }
    public static int SnapDpi(int dpi)
    {
        dpi = Math.Max(MinDpi, Math.Min(MaxDpi, dpi));
        return dpi / DpiStep(dpi) * DpiStep(dpi);
    }
    public static byte[] EncodeDpi(int dpi)
    {
        if (dpi != SnapDpi(dpi)) throw new ArgumentException("The mouse can't store " + dpi + " DPI");
        int raw = dpi <= 10000 ? dpi / 10 - 1 : dpi <= 30000 ? dpi / 100 : dpi / 200;
        int flag = dpi <= 10000 ? 0 : dpi <= 30000 ? 0x22 : 0x33, h = raw >> 8;
        byte lo = (byte)raw, hi = (byte)(flag | (h << 2) | (h << 6));
        return new[] { lo, lo, hi, (byte)(0x55 - lo - lo - hi) };
    }
    public static Color DecodeColor(byte[] m, int i) { int a = DpiColors + 4 * i; return Color.FromArgb(m[a], m[a + 1], m[a + 2]); }
    public static byte[] EncodeColor(Color c) { return new[] { c.R, c.G, c.B, (byte)(0x55 - c.R - c.G - c.B) }; }
}

// ---- button functions, key combos and macros ----
// Decoded on 2026-12-17 by setting each function in Redragon's app and reading the mouse back
// (dumps\buttons). Button slots: 4 bytes at 0x60 + 4*slot, [type, a, b, 0x55 - type - a - b].
//   01 m 00  mouse button (m: 01 left, 02 right, 04 middle, 08 back, 10 forward)
//   02 n 00  DPI (01 loop, 02 up, 03 down)        03 n 00  scroll left (01) / right (02)
//   0B n 00  scroll up (01) / down (02)            04 i t   fire key: interval i ms, t times (0 = while held)
//   05 00 00 key combo or media key, stored at 0x100 + 0x20*slot
//   06 s r   macro stored at 0x300 + 0x180*slot; r = repeat count, FE until released, FF until pressed again
//   07 00 00 polling-rate switch                   0A lo hi DPI lock (raw = dpi/10 - 1)    00 00 00 disabled
// Combo block: [n, n events of 3 bytes, 0x55 - sum]. Event: [0x80 press | 0x40 release | kind, lo, hi],
// kind 0 = modifier bits (01 Ctrl, 02 Shift, 04 Alt, 08 Win), 1 = key (HID usage), 2 = media (consumer usage).
// Macro block: [name length, name (30 bytes, FF padded), n, n events of 5 bytes, 0x55 - sum from byte 0x1F].
// Macro event: [press/release | kind, code, 0, delay ms high, delay ms low].
static class Btn
{
    // 5 buttons, as in Redragon's app. (Its Config.ini says 6, but slot 5 at 0x74 is no button on this
    // mouse: set to scroll up on 2026-12-17, nothing pressed it. Slots 3 and 4 were confirmed by pressing them.)
    public const int Slots = 5;
    public static int SlotAddr(int s) { return 0x60 + 4 * s; }
    public static int ComboAddr(int s) { return 0x100 + 0x20 * s; }
    public static int MacroAddr(int s) { return 0x300 + 0x180 * s; }
    // Shown in Redragon's numbering (1-5 match its picture).
    public static readonly int[] Order = { 0, 1, 2, 4, 3 };
    public static readonly string[] Names = { "Left button", "Right button", "Wheel click", "Back side button", "Front side button" };
    public static readonly byte[][] Defaults = { new byte[] { 1, 1, 0 }, new byte[] { 1, 2, 0 }, new byte[] { 1, 4, 0 }, new byte[] { 1, 8, 0 }, new byte[] { 1, 0x10, 0 } };

    public static byte[] Slot(byte t, byte a, byte b) { return new[] { t, a, b, (byte)(0x55 - t - a - b) }; }
    public static bool IsLeftClick(byte[] m, int s) { int a = SlotAddr(s); return m[a] == 1 && m[a + 1] == 1 && m[a + 2] == 0; }

    public static readonly string[] MouseNames = { "Left click", "Right click", "Middle click", "Back", "Forward" };
    public static readonly byte[] MouseCodes = { 1, 2, 4, 8, 0x10 };
    public static readonly string[] MediaNames = { "Play/Pause", "Next track", "Previous track", "Stop", "Mute", "Volume up", "Volume down",
        "Media player", "Email", "Calculator", "This PC", "Search", "Browser home", "Browser back", "Browser forward", "Browser refresh", "Browser favorites" };
    public static readonly int[] MediaCodes = { 0xCD, 0xB5, 0xB6, 0xB7, 0xE2, 0xE9, 0xEA, 0x183, 0x18A, 0x192, 0x194, 0x221, 0x223, 0x224, 0x225, 0x227, 0x22A };

    public static string ModName(int bits)
    {
        var p = new List<string>();
        if ((bits & 1) != 0) p.Add("Ctrl"); if ((bits & 2) != 0) p.Add("Shift"); if ((bits & 4) != 0) p.Add("Alt"); if ((bits & 8) != 0) p.Add("Win");
        return string.Join("+", p);
    }

    // Combo: modifiers down, key down, key up, modifiers up.
    public static byte[] ComboBlock(int mods, int key)
    {
        var ev = new List<byte[]>();
        if (mods != 0) ev.Add(new byte[] { 0x80, (byte)mods, 0 });
        ev.Add(new byte[] { 0x81, (byte)key, 0 }); ev.Add(new byte[] { 0x41, (byte)key, 0 });
        if (mods != 0) ev.Add(new byte[] { 0x40, (byte)mods, 0 });
        return Block(ev);
    }
    public static byte[] MediaBlock(int usage)
    {
        return Block(new List<byte[]> { new byte[] { 0x82, (byte)usage, (byte)(usage >> 8) }, new byte[] { 0x42, (byte)usage, (byte)(usage >> 8) } });
    }
    static byte[] Block(List<byte[]> ev)
    {
        var b = new List<byte> { (byte)ev.Count };
        foreach (var e in ev) b.AddRange(e);
        b.Add((byte)(0x55 - b.Sum(x => x)));
        return b.ToArray();
    }

    public class MacroEvent { public bool Down; public int Kind, Code, Delay; }
    public const int MaxMacroEvents = 70;

    public static byte[] MacroBlock(string name, List<MacroEvent> ev)
    {
        var nb = Encoding.ASCII.GetBytes(name.Length > 30 ? name.Substring(0, 30) : name);
        var b = Enumerable.Repeat((byte)0xFF, 0x20 + 5 * ev.Count + 1).ToArray();
        b[0] = (byte)nb.Length; Array.Copy(nb, 0, b, 1, nb.Length);
        b[0x1F] = (byte)ev.Count;
        for (int i = 0; i < ev.Count; i++)
        {
            var e = ev[i]; int o = 0x20 + 5 * i, d = Math.Max(0, Math.Min(65535, e.Delay));
            b[o] = (byte)((e.Down ? 0x80 : 0x40) | e.Kind); b[o + 1] = (byte)e.Code; b[o + 2] = 0; b[o + 3] = (byte)(d >> 8); b[o + 4] = (byte)d;
        }
        int s = 0; for (int i = 0x1F; i < 0x20 + 5 * ev.Count; i++) s += b[i];
        b[0x20 + 5 * ev.Count] = (byte)(0x55 - s);
        return b;
    }

    // Reads macro number idx from the mouse: the header, then only as many steps as it says it has.
    public static byte[] ReadMacro(Mouse m, int idx)
    {
        var head = m.ReadFlash(MacroAddr(idx), 0x20);
        int n = head[0x1F] <= MaxMacroEvents ? head[0x1F] : 0;
        return head.Concat(m.ReadFlash(MacroAddr(idx) + 0x20, 5 * n + 1)).ToArray();
    }

    // Reads a macro block back; null if empty or damaged.
    public static Tuple<string, List<MacroEvent>> ParseMacro(byte[] b)
    {
        if (b == null || b.Length < 0x21 || b[0] > 30 || b[0x1F] == 0 || b[0x1F] > MaxMacroEvents) return null;
        int n = b[0x1F]; if (0x20 + 5 * n >= b.Length) return null;
        int s = 0; for (int i = 0x1F; i < 0x20 + 5 * n; i++) s += b[i];
        if ((byte)(0x55 - s) != b[0x20 + 5 * n]) return null;
        var ev = new List<MacroEvent>();
        for (int i = 0; i < n; i++)
        {
            int o = 0x20 + 5 * i;
            ev.Add(new MacroEvent { Down = (b[o] & 0x80) != 0, Kind = b[o] & 0x0F, Code = b[o + 1], Delay = (b[o + 3] << 8) | b[o + 4] });
        }
        return Tuple.Create(Encoding.ASCII.GetString(b, 1, b[0]), ev);
    }

    // What a combo block does, for display; null if empty or damaged.
    public static string DescribeCombo(byte[] b)
    {
        if (b == null || b.Length < 2 || b[0] == 0 || b[0] > 6 || 1 + 3 * b[0] >= b.Length) return null;
        int n = b[0], s = 0; for (int i = 0; i < 1 + 3 * n; i++) s += b[i];
        if ((byte)(0x55 - s) != b[1 + 3 * n]) return null;
        int mods = 0; string key = null;
        for (int i = 0; i < n; i++)
        {
            int o = 1 + 3 * i, k = b[o] & 0x0F; if ((b[o] & 0x80) == 0) continue;
            if (k == 0) mods |= b[o + 1];
            else if (k == 1) key = Keys.HidName(b[o + 1]);
            else if (k == 2) { int u = b[o + 1] | (b[o + 2] << 8), j = Array.IndexOf(MediaCodes, u); return j >= 0 ? MediaNames[j] : string.Format("Media key 0x{0:X}", u); }
        }
        return (mods != 0 ? ModName(mods) + (key != null ? "+" : "") : "") + (key ?? "");
    }

    public static string RepeatName(int r) { return r == 0xFE ? "while held" : r == 0xFF ? "until pressed again" : r <= 1 ? "once" : r + " times"; }

    // Keyboard keys: .NET Keys <-> HID usage.
    public static class Keys
    {
        static readonly Dictionary<System.Windows.Forms.Keys, int> map = Build();
        static Dictionary<System.Windows.Forms.Keys, int> Build()
        {
            var d = new Dictionary<System.Windows.Forms.Keys, int>();
            for (int i = 0; i < 26; i++) d[System.Windows.Forms.Keys.A + i] = 0x04 + i;
            for (int i = 1; i <= 9; i++) d[System.Windows.Forms.Keys.D0 + i] = 0x1E + i - 1;
            d[System.Windows.Forms.Keys.D0] = 0x27;
            for (int i = 0; i < 12; i++) d[System.Windows.Forms.Keys.F1 + i] = 0x3A + i;
            for (int i = 0; i < 12; i++) d[System.Windows.Forms.Keys.F13 + i] = 0x68 + i;
            for (int i = 1; i <= 9; i++) d[System.Windows.Forms.Keys.NumPad0 + i] = 0x59 + i - 1;
            d[System.Windows.Forms.Keys.NumPad0] = 0x62;
            var o = new object[] {
                System.Windows.Forms.Keys.Enter, 0x28, System.Windows.Forms.Keys.Escape, 0x29, System.Windows.Forms.Keys.Back, 0x2A, System.Windows.Forms.Keys.Tab, 0x2B,
                System.Windows.Forms.Keys.Space, 0x2C, System.Windows.Forms.Keys.OemMinus, 0x2D, System.Windows.Forms.Keys.Oemplus, 0x2E,
                System.Windows.Forms.Keys.OemOpenBrackets, 0x2F, System.Windows.Forms.Keys.OemCloseBrackets, 0x30, System.Windows.Forms.Keys.OemPipe, 0x31,
                System.Windows.Forms.Keys.OemSemicolon, 0x33, System.Windows.Forms.Keys.OemQuotes, 0x34, System.Windows.Forms.Keys.Oemtilde, 0x35,
                System.Windows.Forms.Keys.Oemcomma, 0x36, System.Windows.Forms.Keys.OemPeriod, 0x37, System.Windows.Forms.Keys.OemQuestion, 0x38,
                System.Windows.Forms.Keys.CapsLock, 0x39, System.Windows.Forms.Keys.PrintScreen, 0x46, System.Windows.Forms.Keys.Scroll, 0x47,
                System.Windows.Forms.Keys.Pause, 0x48, System.Windows.Forms.Keys.Insert, 0x49, System.Windows.Forms.Keys.Home, 0x4A,
                System.Windows.Forms.Keys.PageUp, 0x4B, System.Windows.Forms.Keys.Delete, 0x4C, System.Windows.Forms.Keys.End, 0x4D,
                System.Windows.Forms.Keys.PageDown, 0x4E, System.Windows.Forms.Keys.Right, 0x4F, System.Windows.Forms.Keys.Left, 0x50,
                System.Windows.Forms.Keys.Down, 0x51, System.Windows.Forms.Keys.Up, 0x52, System.Windows.Forms.Keys.NumLock, 0x53,
                System.Windows.Forms.Keys.Divide, 0x54, System.Windows.Forms.Keys.Multiply, 0x55, System.Windows.Forms.Keys.Subtract, 0x56,
                System.Windows.Forms.Keys.Add, 0x57, System.Windows.Forms.Keys.Decimal, 0x63, System.Windows.Forms.Keys.Apps, 0x65 };
            for (int i = 0; i < o.Length; i += 2) d[(System.Windows.Forms.Keys)o[i]] = (int)o[i + 1];
            return d;
        }
        public static int Hid(System.Windows.Forms.Keys k) { int v; return map.TryGetValue(k, out v) ? v : 0; }
        public static string HidName(int code)
        {
            foreach (var kv in map) if (kv.Value == code)
                {
                    var k = kv.Key;
                    if (k >= System.Windows.Forms.Keys.D0 && k <= System.Windows.Forms.Keys.D9) return ((char)('0' + (k - System.Windows.Forms.Keys.D0))).ToString();
                    return k.ToString().Replace("Oem", "").Replace("NumPad", "Num ");
                }
            return string.Format("key 0x{0:X2}", code);
        }
        // Modifier bit for a modifier key, 0 for anything else.
        public static int ModBit(System.Windows.Forms.Keys k)
        {
            switch (k)
            {
                case System.Windows.Forms.Keys.ControlKey: case System.Windows.Forms.Keys.LControlKey: case System.Windows.Forms.Keys.RControlKey: return 1;
                case System.Windows.Forms.Keys.ShiftKey: case System.Windows.Forms.Keys.LShiftKey: case System.Windows.Forms.Keys.RShiftKey: return 2;
                case System.Windows.Forms.Keys.Menu: case System.Windows.Forms.Keys.LMenu: case System.Windows.Forms.Keys.RMenu: return 4;
                case System.Windows.Forms.Keys.LWin: case System.Windows.Forms.Keys.RWin: return 8;
            }
            return 0;
        }
    }

    // A button slot as text; combo/macro blocks are passed when the slot uses them (null otherwise).
    public static string Describe(byte[] m, int s, byte[] combo, byte[] macro)
    {
        int a = SlotAddr(s); byte t = m[a], x = m[a + 1], y = m[a + 2];
        if ((byte)(t + x + y + m[a + 3]) != 0x55) return "unknown (damaged entry)";
        switch (t)
        {
            case 0: return "Disabled";
            case 1: { int i = Array.IndexOf(MouseCodes, x); return i >= 0 ? MouseNames[i] : "Mouse button " + x; }
            case 2: return x == 1 ? "DPI loop" : x == 2 ? "DPI up" : x == 3 ? "DPI down" : "DPI " + x;
            case 3: return x == 1 ? "Scroll left" : "Scroll right";
            case 0x0B: return x == 1 ? "Scroll up" : "Scroll down";
            case 4: return "Fire key (" + (y == 0 ? "while held" : y + "x") + ", every " + x + " ms)";
            case 5: { string c = DescribeCombo(combo); return c == null ? "Keyboard shortcut (empty)" : (Array.IndexOf(MediaNames, c) >= 0 || c.StartsWith("Media") ? c : "Keys: " + c); }
            case 6: { var mc = ParseMacro(macro); return mc == null ? "Macro (empty)" : "Macro: " + mc.Item1 + " (" + mc.Item2.Count / 2 + " keys, " + RepeatName(y) + ")"; }
            case 7: return "Polling rate switch";
            case 0x0A: return "DPI lock at " + (((x | (y << 8)) + 1) * 10);
        }
        return string.Format("unknown ({0:X2} {1:X2} {2:X2})", t, x, y);
    }
}

// ---- battery percent, worked out the way Redragon's own driver (HIDUsb.dll) does it ----
// The mouse's own percent byte moves in big steps (75 -> 95 -> 100). Redragon's driver ignores it
// while the voltage is known: it looks the voltage up in a 21-point table (one point per 5%),
// interpolates to 1% steps, then smooths the shown number so voltage sag can't make it jump.
// Taken from HIDUsb.dll v2024-08-13 (default table and timings; Redragon's app doesn't change them).
class BatteryEstimate
{
    // mV at 0, 5, 10 ... 100 %.
    public static readonly int[] Curve = { 3050, 3420, 3480, 3540, 3600, 3660, 3720, 3760, 3800, 3840, 3880,
                                           3920, 3940, 3960, 3980, 4000, 4020, 4040, 4060, 4080, 4110 };

    // Same integer math as the driver. charging = flag byte == 1.
    public static int FromVoltage(int mv, bool charging)
    {
        if (mv >= Curve[20]) return charging ? 99 : 100;
        int i = 0;
        while (i < 21 && mv >= Curve[i]) i++;
        if (i == 21) return 0;
        if (i == 0) return 1;
        int p = 5 * (i - 1) + (mv - Curve[i - 1]) / ((Curve[i] - Curve[i - 1]) / 5);
        return p == 0 || p == 15 ? p + 1 : p;   // the driver never shows 0 or exactly 15 here
    }

    int shown = -1; DateTime last, fullSince = DateTime.MinValue;
    readonly List<int> startReads = new List<int>();
    public int Shown { get { return shown; } }
    public bool Settled { get { return startReads.Count >= 3; } }   // false: still a rough value

    // The driver steps the shown number 1% per 10 s (1% per 5 min when charging above 85%).
    // M933 reads far less often, so the steps owed for the time since the last read are applied at once.
    public int Update(int fw, bool charging, int mv, DateTime now)
    {
        int target = mv > 0 ? FromVoltage(mv, charging) : fw;
        // Start from the middle of the first 3 readings, so one reading taken during a voltage dip
        // (or spike) can't set the starting number. Until then, show the latest reading as a rough value.
        if (startReads.Count < 3)
        {
            startReads.Add(target);
            last = now; fullSince = DateTime.MinValue;
            if (startReads.Count < 3) return shown = target;
            var sorted = startReads.OrderBy(x => x).ToList();
            return shown = sorted[1];
        }
        double secs = Math.Max(0, (now - last).TotalSeconds);
        int steps = Math.Max(1, (int)(secs / 10));
        last = now;
        if (!charging)
        {
            fullSince = DateTime.MinValue;
            // On battery the number only goes down: never up, so a recovering voltage can't bounce it.
            if (fw == 0) shown = 0;
            else if (shown > target) shown = Math.Max(target, shown - steps);
            if (fw <= 15 && shown > 15) shown = 15;
        }
        else
        {
            if (target >= 95 && shown >= 85) { if (shown < 99) shown = Math.Min(99, shown + Math.Max(1, (int)(secs / 300))); }
            else if (target - shown > 10) shown = Math.Min(target - 10, shown + steps);
            // 100% only once the mouse has said "full" for a while (driver: 10 reads in a row, 10 s apart).
            if (fw >= 100)
            {
                if (fullSince == DateTime.MinValue) fullSince = now;
                else if ((now - fullSince).TotalSeconds >= 100) shown = 100;
            }
            else fullSince = DateTime.MinValue;
        }
        shown = Math.Max(0, Math.Min(100, shown));
        return shown;
    }
}

// How long the mouse will last, from the app's own battery log: percent used per hour of use over the
// last 7 days. "Use" is time the mouse was moving (one log row about once a minute while it moves).
static class BatteryHistory
{
    // Hours of use left, or -1 if there isn't enough history yet.
    public static double HoursLeft(IEnumerable<string> lines, int percentNow, DateTime now)
    {
        double hours = 0, used = 0;
        var run = new List<Tuple<DateTime, int>>();
        Action close = () =>
        {
            if (run.Count >= 20)   // short runs are mostly the smoothing settling
            {
                // Middle of the first and last 9 readings, so one odd reading doesn't count.
                double drop = Mid(run.Take(9)) - Mid(run.Skip(run.Count - 9)), h = 0;
                for (int i = 1; i < run.Count; i++) { double d = (run[i].Item1 - run[i - 1].Item1).TotalHours; if (d > 0 && d <= 5 / 60.0) h += d; }
                hours += h; used += Math.Max(0, drop);
            }
            run.Clear();
        };
        foreach (var l in lines)
        {
            var f = l.Split(','); DateTime t; int p;
            if (f.Length < 4 || !int.TryParse(f[1], out p) || !DateTime.TryParseExact(f[0], "yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out t)) continue;
            if (t < now.AddDays(-7) || t > now.AddMinutes(1)) continue;
            if (f[3] != "wireless") { close(); continue; }   // on the cable: a new run starts after it
            run.Add(Tuple.Create(t, p));
        }
        close();
        return hours < 3 || used < 10 ? -1 : percentNow / (used / hours);
    }
    static int Mid(IEnumerable<Tuple<DateTime, int>> r) { var v = r.Select(x => x.Item2).OrderBy(x => x).ToList(); return v[v.Count / 2]; }
}

// Decides when auto rate may switch: fast into a game, slow out of it. Every switch is a write to the mouse's
// settings memory, and most of them came from alt-tabbing, so the game rate is held while the game still runs.
class ModeWatch
{
    public const int Quick = 4;   // seconds: two checks in a row
    public int? Stable;                           // the mode the mouse was last set for; null = check it now
    int? candidate; int checks; DateTime since;
    public void Reset() { Stable = null; candidate = null; checks = 0; }

    // Call every 2 seconds with what the mouse should be doing now.
    // hold: seconds the game rate is kept after leaving the game (Quick once it has closed or the mouse is used elsewhere).
    // Returns seconds left before switching, 0 = switch now, -1 = nothing to switch.
    // back: returning to the game that was just played, which needs no second look.
    public int Tick(int mode, int hold, bool back, DateTime now)
    {
        if (candidate != mode || now < since) { candidate = mode; since = now; checks = 1; } else checks++;
        if (Stable == mode) return -1;
        // The first of two checks already stands for up to 2 seconds of the wait.
        bool leaving = Stable == MainForm.ModeGame && mode == MainForm.ModeDesktop;
        double left = (leaving ? Math.Max(Quick, hold) : Quick) - 2 - (now - since).TotalSeconds;
        if (back && mode == MainForm.ModeGame) return 0;
        return checks >= 2 && left <= 0.5 ? 0 : Math.Max(1, (int)Math.Ceiling(left));
    }
    public bool Settled(int mode) { return Stable == mode && candidate == mode && checks >= 2; }
}

// How much the mouse was used since you alt-tabbed out of a game. A high rate costs battery only while the mouse
// is awake, which is until about 10 s after it last moved. So typing a reply is free however long it takes,
// and using the mouse for something else uses up the allowance. Back in the game, it starts over.
class AwayMeter
{
    // Seconds of mouse use allowed: a chat app means a quick reply, anything else means you're doing something else.
    public const int InChat = 60, Elsewhere = 15, AwakeFor = 10;
    double used; DateTime last = DateTime.MinValue, moved = DateTime.MinValue; Point pos;
    public int Left(bool chat) { return Math.Max(0, (int)Math.Ceiling((chat ? InChat : Elsewhere) - used)); }

    // Call every 2 seconds with the pointer position.
    public void Tick(bool inGame, Point cursor, DateTime now)
    {
        if (cursor != pos) { pos = cursor; moved = now; }
        double secs = (now - last).TotalSeconds; last = now;
        if (inGame) used = 0;
        else if (secs > 0 && (now - moved).TotalSeconds < AwakeFor) used += Math.Min(secs, 4);   // at most 4: the PC may have slept in between
    }
}

// A backup file: the 193-byte settings area first, exactly as in older backups (which hold nothing else),
// then the contents of the macros and shortcuts the buttons use:
//   "M933BLK1", count, count x [address hi, lo, length hi, lo, data], first 8 bytes of SHA-256 over all of it.
class BackupFile
{
    public byte[] Settings;
    public List<KeyValuePair<int, byte[]>> Blocks;   // null: an older backup without them
    static readonly byte[] Magic = Encoding.ASCII.GetBytes("M933BLK1");

    static byte[] Hash(byte[] b, int len) { using (var h = System.Security.Cryptography.SHA256.Create()) return h.ComputeHash(b, 0, len).Take(8).ToArray(); }

    public byte[] ToBytes()
    {
        var o = new List<byte>(Settings.Take(Map.Size));
        if (Blocks == null) return o.ToArray();
        o.AddRange(Magic); o.Add((byte)Blocks.Count);
        foreach (var b in Blocks) { o.Add((byte)(b.Key >> 8)); o.Add((byte)b.Key); o.Add((byte)(b.Value.Length >> 8)); o.Add((byte)b.Value.Length); o.AddRange(b.Value); }
        o.AddRange(Hash(o.ToArray(), o.Count));
        return o.ToArray();
    }

    // Throws with a readable message if the file isn't a usable backup.
    public static BackupFile Parse(byte[] f)
    {
        if (f.Length < Map.Size) throw new Exception("That file is too short to be a full backup.");
        var r = new BackupFile { Settings = f.Take(Map.Size).ToArray() };
        if (!Map.PairOk(r.Settings, Map.Rate) || !Map.PairOk(r.Settings, Map.LevelCount)) throw new Exception("That file doesn't look like an M933 backup.");
        int p = Map.Size;
        if (f.Length < p + Magic.Length || !f.Skip(p).Take(Magic.Length).SequenceEqual(Magic)) return r;
        const string bad = "That backup file is damaged, so nothing was restored.";
        if (f.Length < p + Magic.Length + 9 || !Hash(f, f.Length - 8).SequenceEqual(f.Skip(f.Length - 8))) throw new Exception(bad);
        p += Magic.Length;
        int n = f[p++], end = f.Length - 8;
        r.Blocks = new List<KeyValuePair<int, byte[]>>();
        for (int i = 0; i < n; i++)
        {
            if (p + 4 > end) throw new Exception(bad);
            int a = (f[p] << 8) | f[p + 1], len = (f[p + 2] << 8) | f[p + 3]; p += 4;
            if (len == 0 || p + len > end || a < 0x100 || a + len > 0x1B00) throw new Exception(bad);
            r.Blocks.Add(new KeyValuePair<int, byte[]>(a, f.Skip(p).Take(len).ToArray())); p += len;
        }
        if (p != end) throw new Exception(bad);
        return r;
    }

    // Reads the macro and shortcut blocks that these settings' buttons point at.
    public static BackupFile Read(Mouse m, byte[] settings)
    {
        var r = new BackupFile { Settings = (byte[])settings.Clone(), Blocks = new List<KeyValuePair<int, byte[]>>() };
        for (int s = 0; s < Btn.Slots; s++)
        {
            byte t = settings[Btn.SlotAddr(s)], idx = settings[Btn.SlotAddr(s) + 1];
            int a = t == 5 ? Btn.ComboAddr(s) : t == 6 && idx < 16 ? Btn.MacroAddr(idx) : 0;
            if (a == 0 || r.Blocks.Any(b => b.Key == a)) continue;
            r.Blocks.Add(new KeyValuePair<int, byte[]>(a, t == 5 ? m.ReadFlash(a, 0x20) : Btn.ReadMacro(m, idx)));
        }
        return r;
    }

    // Writes this backup, only where the mouse differs. Macros go first, so a button never points at old contents.
    public void WriteTo(Mouse m, byte[] now)
    {
        if (Blocks != null)
            foreach (var b in Blocks)
                if (!m.ReadFlash(b.Key, b.Value.Length).SequenceEqual(b.Value)) m.WriteData(b.Key, b.Value);
        for (int a = 0; a < Map.Size; a += 10)
        {
            var want = Settings.Skip(a).Take(10).ToArray();
            if (!want.SequenceEqual(now.Skip(a).Take(want.Length))) m.WriteFlash(a, want);
        }
    }

    // Does a button run a macro or shortcut whose contents aren't in this file?
    public bool MissingContents { get { return Blocks == null && Enumerable.Range(0, Btn.Slots).Any(s => Settings[Btn.SlotAddr(s)] == 5 || Settings[Btn.SlotAddr(s)] == 6); } }
}

// ---- look: colours, fonts and painted controls (Redragon M933 design system) ----
static class Ui
{
    // Rounded rectangle path; radius in pixels.
    public static System.Drawing.Drawing2D.GraphicsPath Round(RectangleF r, float rad)
    {
        var p = new System.Drawing.Drawing2D.GraphicsPath();
        float d = Math.Min(rad * 2, Math.Min(r.Width, r.Height));
        if (d <= 0) { p.AddRectangle(r); return p; }
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }
    static bool HasFont(string n)
    {
        try { using (var c = new System.Drawing.Text.InstalledFontCollection()) return c.Families.Any(f => f.Name.Equals(n, StringComparison.OrdinalIgnoreCase)); }
        catch { return false; }
    }
    static string Pick(params string[] names) { foreach (var n in names) if (HasFont(n)) return n; return "Segoe UI"; }
    // The design's fonts (Archivo, Recursive, Source Code Pro) are used if installed; otherwise close Windows fonts.
    public static readonly string HeadFam = Pick("Archivo SemiBold", "Archivo", "Bahnschrift SemiBold", "Segoe UI Semibold");
    public static readonly string BodyFam = Pick("Recursive", "Segoe UI");
    public static readonly string LabelFam = Pick("Recursive", "Segoe UI Semibold", "Segoe UI");
    public static readonly string MonoFam = Pick("Source Code Pro", "Cascadia Mono", "Consolas");
    public static readonly string IconFam = Pick("Segoe Fluent Icons", "Segoe MDL2 Assets");
    public static Font Head(float pt) { return new Font(HeadFam, pt, HeadFam.StartsWith("Archivo") ? FontStyle.Bold : FontStyle.Regular); }
    public static Font Body(float pt) { return new Font(BodyFam, pt); }
    public static Font Label(float pt) { return new Font(LabelFam, pt, LabelFam == "Recursive" ? FontStyle.Bold : FontStyle.Regular); }
    public static Font Mono(float pt, bool bold = false) { return new Font(MonoFam, pt, bold ? FontStyle.Bold : FontStyle.Regular); }
    public static Font Icon(float pt) { return new Font(IconFam, pt); }
    // Numbered marker: ties a row on the Buttons tab to the button on the mouse photo. Red while its row is pointed at.
    public static void Marker(Graphics g, Rectangle r, int num, bool hot, Font f)
    {
        using (var b = new SolidBrush(hot ? MainForm.Red : MainForm.Highest)) g.FillEllipse(b, r);
        using (var p = new Pen(hot ? MainForm.Red : MainForm.Outline)) g.DrawEllipse(p, r);
        TextRenderer.DrawText(g, num.ToString(), f, new Rectangle(r.X, r.Y, r.Width + 1, r.Height + 1), hot ? Color.White : MainForm.Ink,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
    }
    public static Color Mix(Color a, Color b, double t) { return Color.FromArgb((int)(a.R + (b.R - a.R) * t), (int)(a.G + (b.G - a.G) * t), (int)(a.B + (b.B - a.B) * t)); }
}

// A card: rounded corners, 1px hairline border. Children inherit its colour as their background.
class Card : Panel
{
    public int Radius = 12; public Color Border = MainForm.Line; public float Edge = 1f;
    public Card()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        BackColor = MainForm.CardBg;
    }
    protected override void OnPaintBackground(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Parent != null ? Parent.BackColor : MainForm.PageBg);
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        using (var path = Ui.Round(new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f), Radius))
        {
            using (var b = new SolidBrush(BackColor)) g.FillPath(b, path);
            if (Border != Color.Empty) using (var p = new Pen(Border, Edge)) g.DrawPath(p, path);
        }
    }
}

// A flat rounded button. Colours come from BackColor, ForeColor and FlatAppearance.BorderColor,
// so code that recolours a button (selected polling rate) keeps working.
class RButton : Button
{
    public int Radius = 8;
    public string Sub;          // second line under the text, left-aligned (presets)
    public bool Chevron;        // "opens something" arrow at the right edge
    public RButton Over;        // sits on top of this button: takes its colour until pointed at
    public float Edge = 1f;     // border width
    bool hover;
    // The colour it is showing right now.
    public Color Face
    {
        get
        {
            if (Over != null && !hover) return Over.Face;
            if (!hover || !Enabled) return BackColor;
            return BackColor.ToArgb() == MainForm.Red.ToArgb() ? MainForm.RedHover : BackColor.ToArgb() == MainForm.High.ToArgb() ? MainForm.Highest : Ui.Mix(BackColor, Color.White, 0.06);
        }
    }
    public RButton()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        FlatStyle = FlatStyle.Flat; Cursor = Cursors.Hand; FlatAppearance.BorderSize = 0;
    }
    protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }
    static readonly Font subFont = Ui.Body(9f);
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Over != null ? Over.Face : Parent != null ? Parent.BackColor : MainForm.PageBg);
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        Color fill = Face;
        using (var path = Ui.Round(new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f), Radius))
        {
            using (var b = new SolidBrush(fill)) g.FillPath(b, path);
            var bc = FlatAppearance.BorderColor;
            if (Over == null && bc != Color.Empty && bc.ToArgb() != fill.ToArgb()) using (var p = new Pen(bc, Edge)) g.DrawPath(p, path);
        }
        if (Focused && ShowFocusCues)
            using (var path = Ui.Round(new RectangleF(2, 2, Width - 5, Height - 5), Math.Max(2, Radius - 2)))
            using (var p = new Pen(fill.ToArgb() == MainForm.Ink.ToArgb() ? MainForm.PageBg : MainForm.Ink, 1.5f)) g.DrawPath(p, path);
        if (Sub != null)
        {
            const TextFormatFlags line = TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding;
            int w = Width - Padding.Horizontal, mid = Height / 2;
            TextRenderer.DrawText(g, Text, Font, new Rectangle(Padding.Left, mid - 19, w, 20), ForeColor, fill, line);
            TextRenderer.DrawText(g, Sub, subFont, new Rectangle(Padding.Left, mid + 1, w, 16), MainForm.Grey, fill, line);
            return;
        }
        if (Chevron)
        {
            int cx = Width - 18, cy = Height / 2;
            using (var p = new Pen(hover ? MainForm.Ink : MainForm.Grey, 1.6f)) g.DrawLines(p, new[] { new Point(cx - 2, cy - 4), new Point(cx + 2, cy), new Point(cx - 2, cy + 4) });
        }
        bool left = TextAlign == ContentAlignment.MiddleLeft;
        var tr = left ? new Rectangle(Padding.Left, 0, Width - Padding.Left - (Chevron ? 32 : 8), Height) : ClientRectangle;
        TextRenderer.DrawText(g, Text, Font, tr, Enabled ? ForeColor : MainForm.Outline, fill,
            (left ? TextFormatFlags.Left : TextFormatFlags.HorizontalCenter) | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
    }
}

// Keyboard use for the controls that are drawn from scratch: Enter or Space presses them, and a ring shows where the focus is.
abstract class KeyControl : Control
{
    protected bool hover;
    protected KeyControl() { SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true); Cursor = Cursors.Hand; }
    protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
    protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyCode == Keys.Enter || e.KeyCode == Keys.Space) { e.Handled = true; OnClick(EventArgs.Empty); }
    }
    protected void Ring(Graphics g, RectangleF r, float rad)
    {
        if (Focused && ShowFocusCues) using (var path = Ui.Round(r, rad)) using (var p = new Pen(MainForm.Ink, 1.5f)) g.DrawPath(p, path);
    }
}

// Underlined tab with an icon, as in the design's tab bar.
class TabBtn : KeyControl
{
    public string Glyph = ""; bool sel;
    public bool Selected { get { return sel; } set { sel = value; Invalidate(); } }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; g.Clear(BackColor);
        Color ink = sel || hover ? MainForm.Ink : MainForm.Grey;
        using (var f = Ui.Icon(11f)) TextRenderer.DrawText(g, Glyph, f, new Rectangle(10, 0, 22, Height - 2), ink, TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter | TextFormatFlags.NoPadding);
        TextRenderer.DrawText(g, Text, Font, new Rectangle(36, 0, Width - 36, Height - 2), ink, TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
        if (sel) using (var b = new SolidBrush(MainForm.Ink)) g.FillRectangle(b, 0, Height - 2, Width, 2);
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        Ring(g, new RectangleF(1, 3, Width - 3, Height - 9), 6);
    }
}

// Dark drop-down: owner-drawn items plus a repainted frame and chevron, so no light system parts show.
class DarkCombo : ComboBox
{
    public DarkCombo()
    {
        DropDownStyle = ComboBoxStyle.DropDownList; FlatStyle = FlatStyle.Flat; DrawMode = DrawMode.OwnerDrawFixed; MaxDropDownItems = 14; ItemHeight = 26;   // 32 px tall, like the buttons
        BackColor = MainForm.High; ForeColor = MainForm.Ink; Cursor = Cursors.Hand;
    }
    protected override void OnDrawItem(DrawItemEventArgs e)
    {
        if (e.Index < 0) return;
        bool edit = (e.State & DrawItemState.ComboBoxEdit) != 0, hi = !edit && (e.State & DrawItemState.Selected) != 0;
        Color bg = hi ? MainForm.Highest : edit ? BackColor : MainForm.High;
        using (var b = new SolidBrush(bg)) e.Graphics.FillRectangle(b, e.Bounds);
        TextRenderer.DrawText(e.Graphics, GetItemText(Items[e.Index]), Font, new Rectangle(e.Bounds.X + 6, e.Bounds.Y, e.Bounds.Width - 6, e.Bounds.Height),
            Enabled ? ForeColor : MainForm.Outline, bg, TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
    }
    protected override void WndProc(ref Message m)
    {
        base.WndProc(ref m);
        if (m.Msg == 0x000F) using (var g = Graphics.FromHwnd(Handle)) PaintFace(g);                                  // WM_PAINT
        else if ((m.Msg == 0x0317 || m.Msg == 0x0318) && m.WParam != IntPtr.Zero) using (var g = Graphics.FromHdc(m.WParam)) PaintFace(g);  // WM_PRINT, WM_PRINTCLIENT
    }
    void PaintFace(Graphics g)
    {
        var r = ClientRectangle;
        Color bg = Enabled ? BackColor : MainForm.CardBg;
        // Fill before turning on anti-aliasing, or the system's light border shows through at the top and left edge.
        using (var b = new SolidBrush(Parent != null ? Parent.BackColor : MainForm.CardBg)) g.FillRectangle(b, r);
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        using (var path = Ui.Round(new RectangleF(0.5f, 0.5f, r.Width - 1.5f, r.Height - 1.5f), 8))
        {
            using (var b = new SolidBrush(bg)) g.FillPath(b, path);
            using (var p = new Pen(Focused && Enabled ? MainForm.Outline : MainForm.Line)) g.DrawPath(p, path);
        }
        string txt = SelectedIndex >= 0 ? GetItemText(Items[SelectedIndex]) : "";
        TextRenderer.DrawText(g, txt, Font, new Rectangle(8, 0, r.Width - 32, r.Height), Enabled ? ForeColor : MainForm.Outline, bg,
            TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        int cx = r.Right - 14, cy = r.Height / 2;
        using (var p = new Pen(Enabled ? MainForm.Grey : MainForm.Outline, 1.6f)) g.DrawLines(p, new[] { new Point(cx - 4, cy - 2), new Point(cx, cy + 2), new Point(cx + 4, cy - 2) });
    }
    protected override void OnSelectedIndexChanged(EventArgs e) { base.OnSelectedIndexChanged(e); Invalidate(); }
    protected override void OnEnabledChanged(EventArgs e) { base.OnEnabledChanged(e); Invalidate(); }
}
// Small round status dot (connection).
class Dot : Control
{
    public Color Fill = MainForm.Outline;
    public Dot() { SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true); Size = new Size(10, 10); TabStop = false; }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; g.Clear(BackColor); g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        using (var b = new SolidBrush(Fill)) g.FillEllipse(b, 1, 1, Width - 3, Height - 3);
    }
}

// Mouse glyph on a raised square (header mark).
class LogoMark : Control
{
    public LogoMark() { SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true); Size = new Size(40, 40); TabStop = false; }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; g.Clear(BackColor); g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        using (var path = Ui.Round(new RectangleF(0, 0, Width - 1, Height - 1), 8)) using (var b = new SolidBrush(MainForm.High)) g.FillPath(b, path);
        using (var f = Ui.Icon(15f)) TextRenderer.DrawText(g, "\uE962", f, ClientRectangle, MainForm.Ink, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
    }
}

// DPI slider. The scale is logarithmic, so each doubling (400, 800, 1600...) takes the same distance and
// the low values people use most aren't squeezed into one end. The other stages show as dots in their light colour.
class Slider : KeyControl
{
    public const int Min = Map.MinDpi, Max = Map.MaxDpi;
    static readonly int[] Ticks = { 100, 200, 400, 800, 1600, 3200, 6400, 12800, 25600, Max };
    static readonly Font tickFont = Ui.Body(8.25f);
    readonly List<KeyValuePair<int, Color>> marks = new List<KeyValuePair<int, Color>>();
    int v = 400;
    public event EventHandler ValueChanged;
    public int Value { get { return v; } set { int n = Math.Max(Min, Math.Min(Max, value)), s = StepAt(n); n = n / s * s; if (n != v) { v = n; Invalidate(); if (ValueChanged != null) ValueChanged(this, EventArgs.Empty); } } }
    static int StepAt(int dpi) { return Math.Max(50, Map.DpiStep(dpi)); }
    public int StepUp { get { return StepAt(v + 1); } }
    public int StepDown { get { return StepAt(v); } }
    public Slider() { Height = 48; }
    public void SetMarks(IEnumerable<KeyValuePair<int, Color>> m) { marks.Clear(); marks.AddRange(m); Invalidate(); }
    float X(int dpi) { return 8 + (float)((Width - 16) * Math.Log(Math.Max(Min, Math.Min(Max, dpi)) / (double)Min) / Math.Log(Max / (double)Min)); }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; g.Clear(BackColor);
        const int y = 14; float x = X(v);
        foreach (int t in Ticks)
        {
            int tx = (int)Math.Round(X(t));
            using (var p = new Pen(MainForm.Outline)) g.DrawLine(p, tx, y + 11, tx, y + 14);
            string s = t.ToString(); int w = TextRenderer.MeasureText(g, s, tickFont, Size.Empty, TextFormatFlags.NoPadding).Width;
            TextRenderer.DrawText(g, s, tickFont, new Point(Math.Max(0, Math.Min(Width - w, tx - w / 2)), y + 17), t == v ? MainForm.Ink : MainForm.Grey, TextFormatFlags.NoPadding);
        }
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        using (var track = Ui.Round(new RectangleF(8, y - 2, Width - 16, 4), 2)) using (var b = new SolidBrush(MainForm.Highest)) g.FillPath(b, track);
        if (x > 10) using (var fill = Ui.Round(new RectangleF(8, y - 2, x - 8, 4), 2)) using (var b = new SolidBrush(MainForm.Grey)) g.FillPath(b, fill);
        foreach (var m in marks)
        {
            float mx = X(m.Key);
            using (var b = new SolidBrush(MainForm.CardBg)) g.FillEllipse(b, mx - 6, y - 6, 12, 12);
            using (var b = new SolidBrush(m.Value)) g.FillEllipse(b, mx - 4, y - 4, 8, 8);
        }
        using (var b = new SolidBrush(hover ? Color.White : MainForm.Ink)) g.FillEllipse(b, x - 8, y - 8, 16, 16);
        Ring(g, new RectangleF(x - 11, y - 11, 22, 22), 11);
    }
    void Set(int mx)
    {
        double t = Math.Max(0, Math.Min(1, (mx - 8) / (double)(Width - 16)));
        double dpi = Min * Math.Pow(Max / (double)Min, t); int s = StepAt((int)dpi);
        Value = (int)Math.Round(dpi / s) * s;
    }
    protected override bool IsInputKey(Keys k) { return k == Keys.Left || k == Keys.Right || k == Keys.Up || k == Keys.Down || base.IsInputKey(k); }
    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Right || e.KeyCode == Keys.Up) { Value += StepUp; e.Handled = true; }
        else if (e.KeyCode == Keys.Left || e.KeyCode == Keys.Down) { Value -= StepDown; e.Handled = true; }
        else base.OnKeyDown(e);
    }
    protected override void OnMouseDown(MouseEventArgs e) { Focus(); if (e.Button == MouseButtons.Left) Set(e.X); }
    protected override void OnMouseMove(MouseEventArgs e) { if (e.Button == MouseButtons.Left) Set(e.X); }
}

// On/off switch: red pill with a white knob on the right when on, dark pill with a grey knob when off.
class Switch : CheckBox
{
    public string Note;   // grey line under the text
    static readonly Font noteFont = Ui.Body(9f);
    public Switch() { SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true); Cursor = Cursors.Hand; }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; g.Clear(BackColor); g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        int h = 22, w = 40, y = Note != null ? 0 : (Height - h) / 2;
        using (var path = Ui.Round(new RectangleF(0.5f, y + 0.5f, w - 1, h - 1), h / 2f))
        {
            using (var b = new SolidBrush(Checked ? MainForm.Red : MainForm.Highest)) g.FillPath(b, path);
            if (!Checked) using (var p = new Pen(MainForm.Line)) g.DrawPath(p, path);
        }
        int k = h - 8, kx = Checked ? w - k - 4 : 4;
        using (var b = new SolidBrush(Checked ? Color.White : MainForm.Grey)) g.FillEllipse(b, kx, y + 4, k, k);
        if (Focused && ShowFocusCues) using (var path = Ui.Round(new RectangleF(0.5f, y + 0.5f, w - 1, h - 1), h / 2f)) using (var p = new Pen(MainForm.Ink, 1.5f)) g.DrawPath(p, path);
        TextRenderer.DrawText(g, Text, Font, new Point(w + 12, y + (h - Font.Height) / 2), Enabled ? ForeColor : MainForm.Outline, TextFormatFlags.NoPadding);
        if (Note != null) TextRenderer.DrawText(g, Note, noteFont, new Point(w + 12, y + h), MainForm.Grey, TextFormatFlags.NoPadding);
    }
}

// A DPI stage card: "Stage n", DPI value and a dot in its light colour; red border on the one in use.
class StageCard : KeyControl
{
    public int Dpi, Num; public Color Bar; public bool Selected;
    static readonly Font tag = Ui.Body(9f), val = Ui.Mono(13.5f), unit = Ui.Body(9f);
    // Clicking the dot changes the light colour.
    public bool OnDot(Point p) { return p.X >= Width - 36 && p.Y <= 32; }
    bool dotHot;
    protected override void OnMouseMove(MouseEventArgs e) { bool d = OnDot(e.Location); if (d != dotHot) { dotHot = d; Invalidate(); } base.OnMouseMove(e); }
    protected override void OnMouseLeave(EventArgs e) { dotHot = false; base.OnMouseLeave(e); }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; g.Clear(BackColor); g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        using (var path = Ui.Round(new RectangleF(1, 1, Width - 2.5f, Height - 2.5f), 8))
        {
            using (var b = new SolidBrush(hover ? MainForm.High : MainForm.SurfLow)) g.FillPath(b, path);
            using (var p = new Pen(Selected ? MainForm.Red : MainForm.Line, Selected ? 2 : 1)) g.DrawPath(p, path);
        }
        using (var dot = new SolidBrush(Bar)) g.FillEllipse(dot, Width - 22, 12, 10, 10);
        if (dotHot) using (var p = new Pen(MainForm.Ink, 1.5f)) g.DrawEllipse(p, Width - 25.5f, 8.5f, 17, 17);
        TextRenderer.DrawText(g, "Stage " + Num, tag, new Point(12, 9), Selected ? MainForm.Ink : MainForm.Grey, TextFormatFlags.NoPadding);
        string s = Dpi.ToString();
        TextRenderer.DrawText(g, s, val, new Point(12, 31), MainForm.Ink, TextFormatFlags.NoPadding);
        TextRenderer.DrawText(g, "DPI", unit, new Point(18 + TextRenderer.MeasureText(g, s, val, Size.Empty, TextFormatFlags.NoPadding).Width, 37), MainForm.Grey, TextFormatFlags.NoPadding);
        Ring(g, new RectangleF(4.5f, 4.5f, Width - 10, Height - 10), 5);
    }
}

// Battery glyph in the header, filled to the level.
class BatteryIcon : Control
{
    int level = -1; Color fill = MainForm.Grey;
    public BatteryIcon() { SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true); Size = new Size(24, 12); TabStop = false; }
    public void Set(int l, Color c) { level = l; fill = c; Invalidate(); }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; g.Clear(BackColor); g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        using (var path = Ui.Round(new RectangleF(0.5f, 0.5f, 20, 11), 3)) using (var p = new Pen(MainForm.Outline)) g.DrawPath(p, path);
        using (var b = new SolidBrush(MainForm.Outline)) g.FillRectangle(b, 21.5f, 4, 2, 4);
        if (level > 0) using (var path = Ui.Round(new RectangleF(2.5f, 2.5f, Math.Max(2f, 16f * level / 100), 7), 1.5f)) using (var b = new SolidBrush(fill)) g.FillPath(b, path);
    }
}

// Battery level as a bar, with a tick at the level the low-battery warning comes at.
class LevelBar : Control
{
    int level = -1, mark; Color fill = MainForm.Grey;
    public LevelBar() { SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true); Height = 16; TabStop = false; }
    public void Set(int l, Color c) { level = l; fill = c; Invalidate(); }
    public int Mark { set { mark = value; Invalidate(); } }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; g.Clear(BackColor); g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        using (var path = Ui.Round(new RectangleF(0, 4, Width - 1, 8), 4)) using (var b = new SolidBrush(MainForm.Highest)) g.FillPath(b, path);
        if (level > 0) using (var path = Ui.Round(new RectangleF(0, 4, Math.Max(8, (Width - 1) * level / 100f), 8), 4)) using (var b = new SolidBrush(fill)) g.FillPath(b, path);
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.None;
        int x = (Width - 1) * mark / 100;
        using (var b = new SolidBrush(BackColor)) g.FillRectangle(b, x - 2, 0, 5, 16);
        using (var b = new SolidBrush(MainForm.Grey)) g.FillRectangle(b, x, 0, 1, 16);
    }
}

// The Live test's big number, with its unit right behind it.
class HzLabel : Label
{
    static readonly Font unit = Ui.Head(18f);
    public HzLabel() { SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true); }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; g.Clear(BackColor);
        TextRenderer.DrawText(g, Text, Font, new Point(0, 0), ForeColor, TextFormatFlags.NoPadding);
        int w = TextRenderer.MeasureText(g, Text, Font, Size.Empty, TextFormatFlags.NoPadding).Width;
        TextRenderer.DrawText(g, "Hz", unit, new Point(w + 12, (int)Math.Round(Ascent(g, Font) - Ascent(g, unit))), MainForm.Grey, TextFormatFlags.NoPadding);
    }
    static float Ascent(Graphics g, Font f) { return f.SizeInPoints * g.DpiY / 72f * f.FontFamily.GetCellAscent(f.Style) / f.FontFamily.GetEmHeight(f.Style); }
}

// The last 20 seconds of the Live test, one bar per quarter second: the newest is red, the dashed line is the rate
// set on the mouse. It repaints at most 4 times a second and stops while the mouse is still.
class RateChart : Control
{
    const int N = 80, Gutter = 48;
    static readonly Font axis = Ui.Mono(8.25f), hint = Ui.Body(9.75f);
    readonly double[] v = new double[N]; int filled, still, target;
    public RateChart() { SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true); TabStop = false; }
    public int Target { set { if (target != value) { target = value; Invalidate(); } } }
    public void Clear() { filled = still = 0; Invalidate(); }
    // Returns whether there is something new to draw.
    public bool Push(double hz)
    {
        still = hz > 0 ? 0 : still + 1;
        if (still > 4 || (filled == 0 && hz <= 0)) return false;
        Array.Copy(v, 1, v, 0, N - 1); v[N - 1] = hz; filled = Math.Min(N, filled + 1);
        return true;
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; g.Clear(BackColor);
        double max = target; for (int i = N - filled; i < N; i++) max = Math.Max(max, v[i]);
        int top = Map.Rates.FirstOrDefault(r => r * 1.08 >= max); if (top == 0) top = Map.Rates[Map.Rates.Length - 1];
        int bottom = Height - 9, plot = bottom - 8;
        Func<double, int> Y = hz => bottom - (int)Math.Round(Math.Min(1, hz / (top * 1.08)) * plot);
        int parts = top >= 500 ? 4 : top / 125;
        using (var p = new Pen(MainForm.Line))
            for (int i = 0; i <= parts; i++)
            {
                int hz = top / parts * i, y = Y(hz);
                g.DrawLine(p, Gutter, y, Width, y);
                TextRenderer.DrawText(g, hz.ToString(), axis, new Rectangle(0, y - 8, Gutter - 12, 16), hz == target ? MainForm.Ink : MainForm.Grey,
                    TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            }
        float step = (Width - Gutter) / (float)N;
        using (var old = new SolidBrush(Ui.Mix(MainForm.Highest, MainForm.Outline, 0.5))) using (var now = new SolidBrush(MainForm.Red))
            for (int i = N - filled; i < N; i++)
            {
                int x = Gutter + (int)Math.Round(i * step), x2 = Gutter + (int)Math.Round((i + 1) * step) - 3, y = Y(v[i]);
                if (bottom > y) g.FillRectangle(i == N - 1 ? now : old, x, y, x2 - x, bottom - y);
            }
        if (target > 0) using (var p = new Pen(MainForm.Ink) { DashPattern = new[] { 4f, 4f } }) g.DrawLine(p, Gutter, Y(target), Width, Y(target));
        if (filled == 0) TextRenderer.DrawText(g, "Move the mouse to start", hint, new Rectangle(Gutter, 0, Width - Gutter, Height), MainForm.Grey, BackColor, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
    }
}

// The mouse picture, drawn centred: redragon.png if it is next to the exe (as with redragon.ico), else the built-in
// mouse.png. Both are 205x383 with a transparent background.
class MouseView : Control
{
    static Image img;
    public static Image Img
    {
        get
        {
            if (img != null) return img;
            var own = typeof(MouseView).Assembly;
            try
            {
                var f = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(own.Location), "redragon.png");
                if (File.Exists(f)) using (var im = Image.FromFile(f)) if (im.Width == 205 && im.Height == 383) return img = new Bitmap(im);
            }
            catch { }
            using (var s = own.GetManifestResourceStream("mouse.png")) using (var im = Image.FromStream(s)) return img = new Bitmap(im);
        }
    }
    // Where each button is on the picture (its pixels) and where its marker goes; numbered like the rows on the Buttons tab.
    static readonly Point[] Spots = { new Point(50, 112), new Point(154, 112), new Point(102, 50), new Point(8, 141), new Point(12, 190) };
    static readonly Point[] Marks = { new Point(50, 112), new Point(154, 112), new Point(102, 24), new Point(-14, 124), new Point(-14, 208) };
    static readonly Font markFont = Ui.Label(8.25f);
    bool markers; int hot = -1;
    public bool Markers { get { return markers; } set { markers = value; Invalidate(); } }
    public int Hot { get { return hot; } set { if (hot != value) { hot = value; Invalidate(); } } }
    public MouseView() { SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true); TabStop = false; }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; g.Clear(BackColor);
        g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
        var im = Img;
        // Stored at the size it is shown, so normally drawn 1:1 (sharp); only shrunk if the space is smaller.
        float k = Math.Min(1f, Math.Min(Width / (float)im.Width, Height / (float)im.Height));
        int w = (int)(im.Width * k), h = (int)(im.Height * k);
        int ox = (Width - w) / 2, oy = (Height - h) / 2;
        g.DrawImage(im, ox, oy, w, h);
        if (!markers) return;
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.Default;
        for (int i = 0; i < Marks.Length; i++)
        {
            int mx = ox + (int)(Marks[i].X * k), my = oy + (int)(Marks[i].Y * k);
            using (var p = new Pen(i == hot ? MainForm.Red : MainForm.Grey)) g.DrawLine(p, mx, my, ox + Spots[i].X * k, oy + Spots[i].Y * k);
            Ui.Marker(g, new Rectangle(mx - 11, my - 11, 22, 22), i + 1, i == hot, markFont);
        }
    }
}

// The same numbered marker at the start of a row on the Buttons tab.
class RowMarker : Control
{
    public int Num; bool hot;
    static readonly Font f = Ui.Label(8.25f);
    public bool Hot { get { return hot; } set { hot = value; Invalidate(); } }
    public RowMarker() { SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true); Size = new Size(24, 24); TabStop = false; }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; g.Clear(BackColor); g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        Ui.Marker(g, new Rectangle(1, 1, 22, 22), Num, hot, f);
    }
}

class MainForm : Form
{
    [StructLayout(LayoutKind.Sequential)] struct RID { public ushort page, usage; public uint flags; public IntPtr target; }
    [StructLayout(LayoutKind.Sequential)] struct HDR { public uint type, size; public IntPtr dev, wparam; }
    [DllImport("user32.dll")] static extern bool RegisterRawInputDevices(RID[] d, uint n, uint size);
    [DllImport("user32.dll")] static extern uint GetRawInputData(IntPtr h, uint cmd, out HDR data, ref uint size, uint hsize);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern uint GetRawInputDeviceInfo(IntPtr dev, uint cmd, StringBuilder data, ref uint size);

    // Design-system colours (see redragon_m933_design_system.md).
    public static readonly Color Red = Color.FromArgb(0xE6, 0x1E, 0x2A),            // only for what is active now (rate, stage, switches) or needs saving
                                 RedHover = Color.FromArgb(0x8E, 0x1C, 0x1D),       // secondary-container
                                 PageBg = Color.FromArgb(0x13, 0x13, 0x15),         // surface
                                 SurfLow = Color.FromArgb(0x1B, 0x1B, 0x1D),        // surface-container-low: header, status bar
                                 CardBg = Color.FromArgb(0x1F, 0x1F, 0x21),         // surface-container: cards
                                 High = Color.FromArgb(0x2A, 0x2A, 0x2C),           // surface-container-high: controls
                                 Highest = Color.FromArgb(0x35, 0x34, 0x37),
                                 Lowest = Color.FromArgb(0x0E, 0x0E, 0x10),         // recessed wells
                                 Ink = Color.FromArgb(0xE5, 0xE1, 0xE4), Grey = Color.FromArgb(0xAD, 0xAA, 0xAD),
                                 Outline = Color.FromArgb(0x78, 0x76, 0x79), Line = Color.FromArgb(0x30, 0x30, 0x32),
                                 Success = Color.FromArgb(0x22, 0xC5, 0x5E), ErrorInk = Color.FromArgb(0xFF, 0xB4, 0xAB);
    readonly string backupDir = System.IO.Path.Combine(DataDir, "backups");

    byte[] mem;
    Label status, conn, liveHz, livePeak, liveGap, rateTile, testRate, battBig, lastBackup;
    RateChart chart; BatteryIcon battIcon; LevelBar battBar;
    Dot connDot;
    MouseView mouseView;
    readonly List<Button> rateButtons = new List<Button>();
    readonly List<TabBtn> navs = new List<TabBtn>();
    readonly List<Panel> pages = new List<Panel>();
    readonly StageCard[] cards = new StageCard[Map.Levels];
    readonly int[] dpiVals = new int[Map.Levels];
    readonly Color[] colors = new Color[Map.Levels];
    int edit, inUse, stages = 4;
    ComboBox stageCount;
    Slider slider; NumericUpDown dpiBox;
    bool loading;
    const int HeadH = 68, TabsH = 44, StatusH = 28, SideW = 300, MainX = 24 + SideW + 16;

    public MainForm()
    {
        Text = "M933 Configurator";
        Icon = AppIcon(32);
        if (Icon == null) try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
        Font = Ui.Body(9.75f);
        BackColor = PageBg; ForeColor = Ink;
        ClientSize = new Size(MainX + 992 + 24, 696);
        FormBorderStyle = FormBorderStyle.FixedSingle; MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        DoubleBuffered = true;

        // Header: logo, name, connection / battery / polling rate, and the global Reload / Apply to mouse actions.
        var head = new Panel { Dock = DockStyle.Top, Height = HeadH, BackColor = SurfLow };
        head.Paint += (s, e) => { using (var p = new Pen(Line)) e.Graphics.DrawLine(p, 0, head.Height - 1, head.Width, head.Height - 1); };
        head.Controls.Add(new LogoMark { Location = new Point(24, 14) });
        var title = new Label { Text = "Redragon M933", Font = Ui.Head(13.5f), ForeColor = Ink, AutoSize = true, Location = new Point(76, 12) };
        head.Controls.Add(title);
        connDot = new Dot { Location = new Point(77, 45) };
        conn = new Label { AutoSize = true, Location = new Point(90, 40), Font = Ui.Body(9f), ForeColor = Ink, Text = "Not connected" };
        conn.TextChanged += (s, e) => { connDot.Fill = conn.Text == "" || conn.Text == "Not connected" ? Outline : Success; connDot.Invalidate(); };
        battIcon = new BatteryIcon { Location = new Point(212, 43) };
        battLabel = new Label { AutoSize = true, Location = new Point(240, 40), Font = Ui.Body(9f), ForeColor = Grey, Text = "Battery -" };
        // The battery follows the connection text, which changes length.
        conn.SizeChanged += (s, e) => { battIcon.Left = conn.Right + 16; battLabel.Left = battIcon.Right + 4; };
        head.Controls.AddRange(new Control[] { connDot, conn, battIcon, battLabel });
        battIcon.Left = conn.Right + 16; battLabel.Left = battIcon.Right + 4;
        var reloadTop = Pill("Reload", new Point(ClientSize.Width - 24 - 150 - 8 - 96, 18), 96);
        reloadTop.Click += (s, e) => { if (ConfirmDiscard("reloading")) LoadAll(); };
        presetTips.SetToolTip(reloadTop, "Read the settings from the mouse again (F5)");
        var applyTop = Pill("Apply to mouse", new Point(ClientSize.Width - 24 - 150, 18), 150);
        applyTop.Click += (s, e) => ApplyDpi();
        applyButtons.Add(applyTop);
        presetTips.SetToolTip(applyTop, "Save your changes to the mouse (Ctrl+S)");
        head.Controls.AddRange(new Control[] { reloadTop, applyTop });

        // Tab bar with underlined, icon tabs.
        var tabBar = new Panel { Location = new Point(MainX, HeadH), Size = new Size(ClientSize.Width - MainX - 24, TabsH), BackColor = PageBg };
        tabBar.Paint += (s, e) => { using (var p = new Pen(Line)) e.Graphics.DrawLine(p, 0, tabBar.Height - 1, tabBar.Width, tabBar.Height - 1); };
        string[] tabs = { "DPI && Rate", "Live test", "Settings", "Auto rate", "Buttons" };
        string[] glyphs = { "\uEC4A", "\uE9D9", "\uE713", "\uE895", "\uE962" };
        int tx = 0;
        for (int i = 0; i < tabs.Length; i++)
        {
            int idx = i;
            string label = tabs[i].Replace("&&", "&");   // drawn with NoPrefix
            var b = new TabBtn { Text = label, Glyph = glyphs[i], Font = Ui.Label(9.75f), BackColor = PageBg, Location = new Point(tx, 2) };
            b.Size = new Size(36 + TextRenderer.MeasureText(label, b.Font, Size.Empty, TextFormatFlags.NoPrefix).Width + 14, TabsH - 3);
            tx += b.Width + 8;
            b.Click += (s, e) => ShowPage(idx);
            navs.Add(b); tabBar.Controls.Add(b);
        }
        LoadCfg();

        status = new Label { Dock = DockStyle.Bottom, Height = StatusH, Padding = new Padding(24, 6, 0, 0), BackColor = SurfLow, ForeColor = Grey, Font = Ui.Body(9f) };
        var statusLine = new Panel { Dock = DockStyle.Bottom, Height = 1, BackColor = Line };

        pages.Add(BuildDpiPage()); pages.Add(BuildTestPage()); pages.Add(BuildSettingsPage()); pages.Add(BuildAutoPage()); pages.Add(BuildButtonsPage());
        foreach (var p in pages) Controls.Add(p);
        Controls.Add(statusLine); Controls.Add(status); Controls.Add(tabBar); Controls.Add(head);
        var side = BuildSide(); Controls.Add(side); side.BringToFront();
        ShowPage(0);
        Load += (s, e) => FitScreen(Screen.FromControl(this).WorkingArea.Size);   // not earlier: creating the window would add the scroll bars to its size

        Shown += (s, e) => LoadAll();
        meterTimer = new System.Windows.Forms.Timer { Interval = 250 };
        meterTimer.Tick += (s, e) => TickMeter();
        VisibleChanged += (s, e) => UpdateMeter();
        Activated += (s, e) => UpdateMeter();
        Deactivate += (s, e) => UpdateMeter();
        Resize += (s, e) => UpdateMeter();   // minimize / restore
        SetupTray();
        FixStartupPath();
        HookDirty();
        SetupChanges();
        autoTimer = new System.Windows.Forms.Timer { Interval = 2000 };
        autoTimer.Tick += (s, e) => { AutoTick(); ShowAutoMode(); };
        autoTimer.Start();
        Microsoft.Win32.SystemEvents.PowerModeChanged += OnPower;
        FormClosed += (s, e) => Microsoft.Win32.SystemEvents.PowerModeChanged -= OnPower;
        AutoLog("app started, auto rate " + (CfgInt("autoRate", 0) == 1 ? "on" : "off") + ", connection: " + ConnectionNow());
    }

    // On a screen too small for the window (such as a laptop at 150% scaling), shrink it to fit and scroll the rest.
    // A few pixels under the taskbar don't matter, so a 1366x768 screen still shows it whole.
    void FitScreen(Size area)
    {
        if (Width <= area.Width && Height <= area.Height + 8) return;
        var full = ClientSize; var frame = Size - ClientSize;
        AutoScrollMinSize = full; AutoScroll = true;
        // The scroll bar for the short side takes some room from the other side.
        int w = full.Width + (Height > area.Height ? SystemInformation.VerticalScrollBarWidth : 0), h = full.Height + (Width > area.Width ? SystemInformation.HorizontalScrollBarHeight : 0);
        Size = new Size(Math.Min(w + frame.Width, area.Width), Math.Min(h + frame.Height, area.Height));
        CenterToScreen();
    }

    // Windows scrolls to the control that has focus, which hid the left side at start. Only follow the Tab key.
    bool tabbing;
    protected override bool ProcessTabKey(bool forward) { tabbing = true; try { return base.ProcessTabKey(forward); } finally { tabbing = false; } }
    protected override Point ScrollToControl(Control c) { return tabbing ? base.ScrollToControl(c) : DisplayRectangle.Location; }

    // ---- automatic polling rate: gaming rate while a game is in front, lower rate otherwise ----
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] static extern IntPtr MonitorFromWindow(IntPtr h, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool GetMonitorInfo(IntPtr m, ref MONITORINFO i);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder s, int n);
    [StructLayout(LayoutKind.Sequential)] struct RECT { public int L, T, R, B; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct MONITORINFO { public int cbSize; public RECT rcMonitor, rcWork; public uint dwFlags; }

    const string DefaultNotGames = "chrome, msedge, firefox, opera, opera_gx, brave, vivaldi, vlc, mpc-hc64, mpc-be64, potplayermini64, wmplayer, Video.UI, Microsoft.Media.Player, explorer, Teams, ms-teams, zoom, obs64, PowerPoint, POWERPNT, Netflix, spotify, discord, M933";
    // Alt-tabbing to one of these is usually a quick reply. WhatsApp from the Store runs as WhatsApp.Root.
    const string DefaultChatApps = "discord, whatsapp, whatsapp.root, telegram, signal, slack, teams, ms-teams, messenger";
    System.Windows.Forms.Timer autoTimer;
    ToolStripMenuItem trayAuto;
    CheckBox autoSwitch; ComboBox autoGameRate, autoIdleRate, autoCableRate; TextBox autoGames, autoNotGames; Label autoNow;
    // Auto modes: what the mouse should be doing right now.
    public const int ModeDesktop = 0, ModeGame = 1, ModeCable = 2, ModeSaver = 3;
    readonly ModeWatch watch = new ModeWatch(); readonly AwayMeter away = new AwayMeter(); bool autoWriting;
    static readonly string[] ModeNames = { "Desktop", "Game mode", "On cable", "Low battery" };

    // The cable shows up as its own USB device (PID FB36); the receiver is FB35.
    static bool CableConnected()
    {
        try { return Hid.Paths().Any(p => p.IndexOf("vid_3554&pid_fb36", StringComparison.OrdinalIgnoreCase) >= 0); }
        catch { return false; }
    }
    // Which of the mouse's two USB devices are present: "cable", "receiver", both or none.
    static string ConnectionNow()
    {
        try
        {
            var ps = Hid.Paths();
            bool c = ps.Any(p => p.IndexOf("vid_3554&pid_fb36", StringComparison.OrdinalIgnoreCase) >= 0);
            bool r = ps.Any(p => p.IndexOf("vid_3554&pid_fb35", StringComparison.OrdinalIgnoreCase) >= 0);
            return c && r ? "cable+receiver" : c ? "cable" : r ? "receiver" : "none";
        }
        catch { return "unknown"; }
    }
    string lastConn;
    Label autoWarn;
    void UpdateAutoWarn() { if (autoWarn != null) autoWarn.Visible = CfgInt("autoRate", 0) == 1; }

    // One line per auto-rate event, so a switch that didn't happen can be traced afterwards.
    static void AutoLog(string line)
    {
        try
        {
            var f = System.IO.Path.Combine(DataDir, "auto-rate-log.txt");
            var fi = new FileInfo(f);
            if (fi.Exists && fi.Length > 256 * 1024) { File.Delete(f + ".old"); File.Move(f, f + ".old"); }
            File.AppendAllText(f, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture) + "  " + line + "\r\n");
        }
        catch { }
    }

    void OnPower(object s, Microsoft.Win32.PowerModeChangedEventArgs e)
    {
        if (e.Mode != Microsoft.Win32.PowerModes.Resume) return;
        try { BeginInvoke((Action)(() => { AutoLog("resumed from sleep"); lastConn = null; watch.Reset(); })); } catch { }
    }
    string lastApp = "";

    static HashSet<string> Names(string s)
    {
        return new HashSet<string>(s.Split(new[] { ',', '\n', '\r', ';' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(x => x.Trim().ToLowerInvariant().Replace(".exe", "")).Where(x => x.Length > 0));
    }

    // Is the app in front a game? Listed games always count; "never" list never counts;
    // anything else counts if its window covers the whole monitor (fullscreen or fullscreen windowed).
    bool ForegroundIsGame(out string app)
    {
        app = "";
        IntPtr h = GetForegroundWindow();
        if (h == IntPtr.Zero) return false;
        var cls = new StringBuilder(64); GetClassName(h, cls, 64);
        string c = cls.ToString();
        if (c == "Progman" || c == "WorkerW" || c == "Shell_TrayWnd") { app = "desktop"; return false; }
        uint pid; GetWindowThreadProcessId(h, out pid);
        try { app = Process.GetProcessById((int)pid).ProcessName; } catch { return false; }
        string a = app.ToLowerInvariant();
        if (Names(cfg.ContainsKey("games") ? cfg["games"] : "").Contains(a)) return true;
        if (Names(cfg.ContainsKey("notGames") ? cfg["notGames"] : DefaultNotGames).Contains(a)) return false;
        RECT r; if (!GetWindowRect(h, out r)) return false;
        var mi = new MONITORINFO { cbSize = Marshal.SizeOf(typeof(MONITORINFO)) };
        if (!GetMonitorInfo(MonitorFromWindow(h, 2), ref mi)) return false;
        return r.L <= mi.rcMonitor.L && r.T <= mi.rcMonitor.T && r.R >= mi.rcMonitor.R && r.B >= mi.rcMonitor.B;
    }

    void AutoTick()
    {
        string app;
        bool game = ForegroundIsGame(out app);
        bool back = game && app == gameApp;   // the same game as last time
        if (game) gameApp = app;
        lastApp = app;
        if (CfgInt("autoRate", 0) != 1)
        {
            if (trayAuto != null) trayAuto.Text = "Auto rate: off";
            if (autoNow != null) autoNow.Text = "Auto rate is off";
            return;
        }
        // On the cable there's no battery to save: always the cable rate, game or not.
        bool cable = CableConnected();
        int mode = ModeFor(cable, game);
        if (pendingMode.HasValue && pendingMode != mode) ClearPending();   // that switch no longer applies
        // Cable plugged/unplugged or receiver appeared (e.g. after a reboot): don't trust what we
        // last wrote, check the mouse again right away.
        string conn = ConnectionNow();
        if (conn != lastConn)
        {
            if (lastConn != null) AutoLog("connection changed: " + lastConn + " -> " + conn);
            lastConn = conn; watch.Stable = null;
        }
        // Alt-tabbed out: keep the game rate while the game still runs, until the mouse is really used elsewhere.
        away.Tick(game, Cursor.Position, DateTime.UtcNow);
        int left = away.Left(Names(cfg.ContainsKey("chatApps") ? cfg["chatApps"] : DefaultChatApps).Contains(app.ToLowerInvariant()));
        bool holding = watch.Stable == ModeGame && mode == ModeDesktop && left > 0 && Running(gameApp);
        int wait = watch.Tick(mode, holding ? int.MaxValue : ModeWatch.Quick, back, DateTime.UtcNow);
        if (autoNow != null)
            autoNow.Text = cable ? "USB cable connected: using the cable rate"
                : saverOn ? "Battery is low: holding " + Map.RateName(CodeFor(ModeSaver)) + " until you charge the mouse"
                : "In front now: " + (app == "" ? "nothing" : app) + (game ? "  (counts as a game)" : "  (not a game)");
        if (watch.Settled(mode)) ClearPending();   // back where we were: nothing to switch
        if (autoNow != null && pendingMode.HasValue)
            autoNow.Text += ", waiting for the mouse: move it to switch to " + Map.RateName(pendingCode);
        else if (autoNow != null && holding && wait > 0)
            autoNow.Text += ", keeping " + Map.RateName(CodeFor(ModeGame)) + " for " + gameApp
                + " until the mouse is used " + left + " more seconds outside it";
        if (wait != 0) return;
        // Already tried and the mouse was asleep: WakeTick retries at the next input, no need to keep asking.
        if (pendingMode == mode && LastInputTick() == pendingInput) return;
        WriteAutoRate(mode, CodeFor(mode), app);
    }

    string gameApp = "";   // the last game that was in front
    static bool Running(string name)
    {
        if (name == "") return false;
        try { var ps = Process.GetProcessesByName(name); foreach (var p in ps) p.Dispose(); return ps.Length > 0; } catch { return false; }
    }

    int ModeFor(bool cable, bool game) { return cable ? ModeCable : saverOn ? ModeSaver : game ? ModeGame : ModeDesktop; }

    byte CodeFor(int mode)
    {
        if (mode == ModeSaver) return Map.RateCodes[Math.Max(0, Array.IndexOf(Map.Rates, Math.Min(1000, CfgInt("idleRate", 1000))))];
        int hz = mode == ModeCable ? CfgInt("cableRate", 4000) : mode == ModeGame ? CfgInt("gameRate", 2000) : CfgInt("idleRate", 1000);
        return Map.RateCodes[Math.Max(0, Array.IndexOf(Map.Rates, hz))];
    }

    // The battery check reads the rate too, about once a minute and only while the mouse is moving. If it
    // isn't what auto rate last set (missed at boot, changed by hand or by another app), set it again.
    // There is no separate timer for this: that one mostly asked a sleeping mouse.
    void CheckRate(byte code)
    {
        if (code == 0 || CfgInt("autoRate", 0) != 1 || !watch.Stable.HasValue || pendingMode.HasValue || autoWriting) return;
        if (code == CodeFor(watch.Stable.Value)) return;
        AutoLog("check " + ModeNames[watch.Stable.Value] + ": the mouse was at " + Map.RateName(code));
        WriteAutoRate(watch.Stable.Value, CodeFor(watch.Stable.Value), lastApp);
    }

    // Low battery saver: below the chosen level auto rate stays at 1000 Hz or less, games too, until the mouse is charged.
    bool saverOn;
    public static bool SaverNext(bool on, int level, bool cable, int at) { return at > 0 && !cable && (on ? level <= at + 5 : level <= at); }
    void UpdateSaver(int level, bool cable)
    {
        bool was = saverOn;
        saverOn = SaverNext(was, level, cable, CfgInt("saverAt", 20));
        if (saverOn == was || CfgInt("autoRate", 0) != 1) return;
        AutoLog("low battery saver " + (saverOn ? "on" : "off") + " at " + level + "%");
        if (saverOn) tray.ShowBalloonTip(8000, "Mouse battery saver on", "Holding " + Map.RateName(CodeFor(ModeSaver)) + ", in games too, until you charge the mouse.", ToolTipIcon.Info);
    }

    // The wireless mouse stops answering ~10 s after it was last moved and wakes when moved.
    // A switch that failed for that reason is retried as soon as there is new input,
    // instead of waiting for the next 2-second check.
    [StructLayout(LayoutKind.Sequential)] struct LASTINPUT { public uint cbSize, dwTime; }
    [DllImport("user32.dll", EntryPoint = "GetLastInputInfo")] static extern bool GetLastInput(ref LASTINPUT i);
    static uint LastInputTick() { var i = new LASTINPUT { cbSize = 8 }; return GetLastInput(ref i) ? i.dwTime : 0; }
    int? pendingMode; byte pendingCode; string pendingApp; uint pendingInput;
    System.Windows.Forms.Timer wakeTimer;

    void ClearPending()
    {
        pendingMode = null;
        if (wakeTimer != null) wakeTimer.Stop();
    }

    void WakeTick()
    {
        if (!pendingMode.HasValue || autoWriting || CfgInt("autoRate", 0) != 1) return;
        if (LastInputTick() == pendingInput) return;   // no new input since the last try
        string app;
        if (ModeFor(CableConnected(), ForegroundIsGame(out app)) != pendingMode) { ClearPending(); return; }   // back in the game (or out of it) meanwhile
        WriteAutoRate(pendingMode.Value, CodeFor(pendingMode.Value), pendingApp);   // the chosen rate may have changed since
    }

    // Writes the rate in the background, only if the mouse has a different one (no needless writes).
    void WriteAutoRate(int mode, byte code, string app)
    {
        if (autoWriting) return;
        autoWriting = true;
        uint inputAtTry = LastInputTick();
        Task.Run(() =>
        {
            try
            {
                using (var m = Mouse.Open())
                {
                    var now = m.ReadFlash(Map.Rate, 2);
                    if (now[0] == code && (byte)(now[0] + now[1]) == 0x55) return "already " + Map.RateName(code);
                    m.WriteFlash(Map.Rate, Map.Pair(code));
                    return "changed " + Map.RateName(now[0]) + " -> " + Map.RateName(code) + (m.Wireless ? " (receiver)" : " (cable)");
                }
            }
            catch (Exception ex) { return "FAILED: " + ex.Message; }
        }).ContinueWith(t =>
        {
            autoWriting = false;
            string res = t.Result;
            bool failed = res.StartsWith("FAILED");
            if (!(failed && pendingMode.HasValue))   // log each failure streak once, not every retry
                AutoLog("switch " + ModeNames[mode] + ": " + res + ", in front: " + (app == "" ? "nothing" : app));
            if (failed)
            {
                // Mouse idle, asleep or unplugged: retry on the next input (and on the next check).
                pendingMode = mode; pendingCode = code; pendingApp = app; pendingInput = inputAtTry;
                if (wakeTimer == null) { wakeTimer = new System.Windows.Forms.Timer { Interval = 250 }; wakeTimer.Tick += (ws, we) => WakeTick(); }
                wakeTimer.Start();
                trayAuto.Text = "Auto rate: waiting for mouse (" + ModeNames[mode] + ": " + Map.RateName(code) + ")";
                return;
            }
            // Record what the mouse now has, even if the foreground changed meanwhile:
            // the next check then switches it back if needed.
            ClearPending();
            watch.Stable = mode;
            RateKnown(code); ShowAutoMode();
            if (mem != null) { mem[Map.Rate] = code; mem[Map.Rate + 1] = (byte)(0x55 - code); if (Visible && !dirty) ShowMem(); }
            trayAuto.Text = "Auto rate: " + ModeNames[mode] + ": " + Map.RateName(code);
            if (autoNow != null) autoNow.Text = "Switched to " + Map.RateName(code) + " for "
                + (mode == ModeCable ? "the USB cable" : app == "" ? "the desktop" : app) + " at " + DateTime.Now.ToString("HH:mm");
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    Panel BuildAutoPage()
    {
        var p = Page();
        var c = Box(p, 0, 0, p.Width, 232, "Automatic polling rate", "One rate for games, a lower one for everything else, one for the cable. The low battery saver holds 1000 Hz or less until you charge");
        autoSwitch = Toggle("Switch polling rate automatically", new Point(20, 68));
        autoSwitch.Width = 400;
        autoSwitch.Checked = CfgInt("autoRate", 0) == 1;
        autoSwitch.CheckedChanged += (s, e) => { cfg["autoRate"] = autoSwitch.Checked ? "1" : "0"; SaveCfg(); watch.Reset(); ClearPending(); UpdateAutoWarn(); ShowAutoMode(); };
        c.Controls.Add(autoSwitch);

        // One tile per situation; the one the mouse is set for now gets the red border (ShowAutoMode).
        Action<int, int, string, ComboBox> tile = (i, mode, name, box) =>
        {
            var t = new Card { Location = new Point(20 + i * 241, 108), Size = new Size(229, 80), BackColor = SurfLow, Radius = 8 };
            t.Controls.Add(SmallLabel(name, 12, 11));
            autoNowTag[mode] = new Label { Text = "Now", AutoSize = false, Size = new Size(48, 16), TextAlign = ContentAlignment.MiddleRight, Location = new Point(171, 11), Font = Ui.Body(9f), ForeColor = Grey, Visible = false };
            t.Controls.Add(autoNowTag[mode]); t.Controls.Add(box);
            autoTiles[mode] = t; c.Controls.Add(t);
        };
        var hz = Map.Rates.Select(r => r + " Hz").ToArray();
        autoGameRate = Combo(new Point(12, 36), 205, hz, Map.Rates);
        SetCombo(autoGameRate, CfgInt("gameRate", 2000));
        autoGameRate.SelectedIndexChanged += (s, e) => { cfg["gameRate"] = GetCombo(autoGameRate).ToString(); SaveCfg(); watch.Stable = null; };
        tile(0, ModeGame, "In games", autoGameRate);
        autoIdleRate = Combo(new Point(12, 36), 205, hz, Map.Rates);
        SetCombo(autoIdleRate, CfgInt("idleRate", 1000));
        autoIdleRate.SelectedIndexChanged += (s, e) => { cfg["idleRate"] = GetCombo(autoIdleRate).ToString(); SaveCfg(); watch.Stable = null; };
        tile(1, ModeDesktop, "Everything else", autoIdleRate);
        autoCableRate = Combo(new Point(12, 36), 205, hz, Map.Rates);
        SetCombo(autoCableRate, CfgInt("cableRate", 4000));
        autoCableRate.SelectedIndexChanged += (s, e) => { cfg["cableRate"] = GetCombo(autoCableRate).ToString(); SaveCfg(); watch.Stable = null; };
        tile(2, ModeCable, "On USB cable", autoCableRate);
        var saver = Combo(new Point(12, 36), 205, new[] { "Off", "Below 10%", "Below 20%", "Below 30%", "Below 50%" }, new[] { 0, 10, 20, 30, 50 });
        SetCombo(saver, CfgInt("saverAt", 20));
        saver.SelectedIndexChanged += (s, e) => { cfg["saverAt"] = GetCombo(saver).ToString(); SaveCfg(); if (trayLevel >= 0) UpdateSaver(trayLevel, trayCable); };
        tile(3, ModeSaver, "Low battery saver", saver);
        autoNow = new Label { AutoSize = false, Size = new Size(c.Width - 36, 20), Location = new Point(18, 200), Font = Ui.Body(9f), ForeColor = Grey, AutoEllipsis = true };
        c.Controls.Add(autoNow);

        var gc = Box(p, 0, 244, p.Width, p.Height - 244, "What counts as a game", "Any app that fills the whole screen. List exceptions here as program names separated by commas");
        gc.Controls.Add(SmallLabel("Always a game, for example cs2, VALORANT-Win64-Shipping", 20, 72));
        autoGames = new TextBox { Multiline = true, Text = cfg.ContainsKey("games") ? cfg["games"] : "" };
        Field(gc, autoGames, 20, 96, 470, 120);
        gc.Controls.Add(SmallLabel("Never a game, for example browsers and video players", 502, 72));
        autoNotGames = new TextBox { Multiline = true, Text = cfg.ContainsKey("notGames") ? cfg["notGames"] : DefaultNotGames };
        Field(gc, autoNotGames, 502, 96, 470, 120);
        var save = Pill("Save lists", new Point(20, 232), 120, true);
        save.Click += (s, e) =>
        {
            cfg["games"] = string.Join(", ", Names(autoGames.Text));
            cfg["notGames"] = string.Join(", ", Names(autoNotGames.Text));
            SaveCfg(); watch.Stable = null;
            Status("Saved the game lists.");
        };
        var addLast = Pill("Add last app as a game", new Point(152, 232), 200);
        addLast.Click += (s, e) =>
        {
            // The app that was in front before this window (M933 itself is skipped).
            if (string.IsNullOrEmpty(prevApp)) { Status("Switch to your game first, then come back and press this.", true); return; }
            var set = Names(autoGames.Text); set.Add(prevApp.ToLowerInvariant());
            autoGames.Text = string.Join(", ", set);
            Status("Added " + prevApp + ". Press Save lists to keep it.");
        };
        gc.Controls.AddRange(new Control[] { save, addLast });
        gc.Controls.Add(Desc("The game rate stays while you reply in a chat app such as Discord or WhatsApp. It drops soon after you use the mouse in another app, or close the game.", 502, 232, 470));
        return p;
    }

    readonly Card[] autoTiles = new Card[4]; readonly Label[] autoNowTag = new Label[4];
    // Marks the situation the mouse was last set for. Nothing is marked while auto rate is off or hasn't set a rate yet.
    void ShowAutoMode()
    {
        int now = CfgInt("autoRate", 0) == 1 && watch.Stable.HasValue ? watch.Stable.Value : -1;
        for (int i = 0; i < autoTiles.Length; i++)
        {
            Color want = i == now ? Red : Line;
            if (autoTiles[i] == null || autoTiles[i].Border == want) continue;
            autoNowTag[i].Visible = i == now; autoTiles[i].Border = want; autoTiles[i].Edge = i == now ? 2f : 1f; autoTiles[i].Invalidate();
        }
    }

    // Remember the last app in front other than M933, for "Add last app as a game".
    string prevApp = "";
    protected override void OnActivated(EventArgs e)
    {
        base.OnActivated(e);
        if (!string.IsNullOrEmpty(lastApp) && !lastApp.Equals("M933", StringComparison.OrdinalIgnoreCase) && lastApp != "desktop") prevApp = lastApp;
    }

    // Any edit to a setting marks the window as having unsaved changes.
    void HookDirty()
    {
        EventHandler d = (s, e) => MarkDirty();
        slider.ValueChanged += d; dpiBox.ValueChanged += d; stageCount.SelectedIndexChanged += d;
        foreach (var c in new ComboBox[] { modeBox, lodBox, hpTime, debounceBox, sleepBox }) c.SelectedIndexChanged += d;
        foreach (var c in new CheckBox[] { highPerf, ripple, angle, msync }) c.CheckedChanged += d;
        foreach (var c in cards) c.Click += d;
    }

    // ---- background mode (tray) and low-battery reminders ----
    public bool StartHidden;
    bool allowShow, exiting, toldAboutTray, checking;
    NotifyIcon tray; ToolStripMenuItem trayBattery;
    Label battLabel, battDetail;
    ComboBox warnBox; CheckBox startupSwitch, trayCloseSwitch;
    readonly HashSet<int> warned = new HashSet<int>();
    readonly BatteryEstimate battEst = new BatteryEstimate();
    readonly Dictionary<string, string> cfg = new Dictionary<string, string>();
    // Settings, battery log and backups live in %APPDATA%\M933, not next to the exe:
    // the app is installed in Program Files, where files shouldn't change.
    public static readonly string DataDir = InitDataDir();
    public static readonly bool Elevated = new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
    static string InitDataDir()
    {
        string d = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "M933");
        try
        {
            Directory.CreateDirectory(d);
            // One-time move from the old place next to the exe (copy only what isn't there yet).
            string old = AppDomain.CurrentDomain.BaseDirectory;
            foreach (var f in new[] { "settings.ini", "battery-log.csv" })
                if (File.Exists(System.IO.Path.Combine(old, f)) && !File.Exists(System.IO.Path.Combine(d, f)))
                    File.Copy(System.IO.Path.Combine(old, f), System.IO.Path.Combine(d, f));
            string ob = System.IO.Path.Combine(old, "backups"), nb = System.IO.Path.Combine(d, "backups");
            if (Directory.Exists(ob))
            {
                Directory.CreateDirectory(nb);
                foreach (var f in Directory.GetFiles(ob))
                {
                    string t = System.IO.Path.Combine(nb, System.IO.Path.GetFileName(f));
                    if (!File.Exists(t)) File.Copy(f, t);
                }
            }
        }
        catch { }
        return d;
    }
    static readonly string SettingsFile = System.IO.Path.Combine(DataDir, "settings.ini");
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run", RunName = "M933 Configurator";

    void LoadCfg()
    {
        try { foreach (var l in File.ReadAllLines(SettingsFile)) { int i = l.IndexOf('='); if (i > 0) cfg[l.Substring(0, i)] = l.Substring(i + 1); } } catch { }
    }
    void SaveCfg() { try { File.WriteAllLines(SettingsFile, cfg.Select(kv => kv.Key + "=" + kv.Value)); } catch { } }
    int CfgInt(string k, int d) { string v; int r; return cfg.TryGetValue(k, out v) && int.TryParse(v, out r) ? r : d; }
    int Threshold { get { return CfgInt("warnAt", 20); } }

    void SetupTray()
    {
        tray = new NotifyIcon { Icon = Icon ?? SystemIcons.Application, Text = "M933", Visible = true };
        var menu = new ContextMenuStrip();
        menu.Items.Add("Open M933", null, (s, e) => ShowFromTray());
        trayBattery = new ToolStripMenuItem("Battery: checking...") { Enabled = false };
        menu.Items.Add(trayBattery);
        trayAuto = new ToolStripMenuItem("Auto rate: off") { Enabled = false };
        menu.Items.Add(trayAuto);
        menu.Items.Add("Check battery now", null, (s, e) => CheckBattery());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit", null, (s, e) => ExitApp());
        tray.ContextMenuStrip = menu;
        tray.DoubleClick += (s, e) => ShowFromTray();
        tray.BalloonTipClicked += (s, e) => ShowFromTray();

        var first = new System.Windows.Forms.Timer { Interval = 3000 };
        first.Tick += (s, e) => { first.Stop(); CheckBattery(); };
        first.Start();
        // About once a minute, but only right after the M933 itself moves (see BattMoved): its radio
        // is awake and sending 1000-8000 reports a second then, so one extra 16-byte exchange costs
        // practically nothing, and an idle or asleep mouse is never woken up just to report its battery.
        var every = new System.Windows.Forms.Timer { Interval = 5000 };
        every.Tick += (s, e) =>
        {
            if (!battArmed && !checking && (DateTime.Now - lastBattTry).TotalSeconds >= battEvery) battArmed = true;
            if (battArmed && !rawOn) ApplyRawInput();   // also retries if registering failed before
        };
        every.Start();
    }

    // Battery reads: wait for the next M933 movement, at most once per battEvery seconds.
    const int battEvery = 60;
    DateTime lastBattTry = DateTime.MinValue;
    bool battArmed;

    void BattMoved()
    {
        battArmed = false; ApplyRawInput();
        BeginInvoke((Action)CheckBattery);
    }

    // Started with --tray: stay hidden until opened from the tray icon.
    protected override void SetVisibleCore(bool value)
    {
        if (StartHidden && !allowShow) { value = false; if (!IsHandleCreated) CreateHandle(); }
        base.SetVisibleCore(value);
    }

    public void ShowFromTray()
    {
        bool wasShownBefore = allowShow || !StartHidden;
        bool wasHidden = !Visible;
        allowShow = true;
        Show(); WindowState = FormWindowState.Normal; Activate();
        // Re-read when coming back from the tray, so the window never shows old settings.
        if (wasShownBefore && wasHidden && mem != null && !dirty) LoadAll();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!exiting && e.CloseReason == CloseReason.UserClosing && !ConfirmDiscard("closing")) { e.Cancel = true; return; }
        if (!exiting && e.CloseReason == CloseReason.UserClosing && trayCloseSwitch.Checked)
        {
            e.Cancel = true; Hide();
            if (!toldAboutTray)
            {
                toldAboutTray = true;
                tray.ShowBalloonTip(5000, "M933 is still running", "It keeps checking your mouse battery. Right-click the tray icon to exit.", ToolTipIcon.Info);
            }
            return;
        }
        tray.Visible = false;
        base.OnFormClosing(e);
    }

    void ExitApp()
    {
        if (Visible && !ConfirmDiscard("exiting")) return;
        exiting = true; tray.Visible = false;
        if (trayIconHandle != IntPtr.Zero) DestroyIcon(trayIconHandle);
        Application.Exit();
    }

    // If the folder was moved while "Start with Windows" is on, point the startup entry at this copy.
    // Installed as admin: "Start with Windows" is a logon task with highest privileges, because a
    // Run-key entry would start M933 without admin. Move an old Run-key entry over to the task.
    void FixStartupPath()
    {
        try
        {
            using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey, true))
            {
                var v = k == null ? null : k.GetValue(RunName) as string;
                if (v == null) return;
                if (Elevated) { if (RegisterAppTask(AppTask, true)) k.DeleteValue(RunName, false); return; }
                string want = "\"" + Application.ExecutablePath + "\" --tray";
                if (!string.Equals(v, want, StringComparison.OrdinalIgnoreCase)) k.SetValue(RunName, want);
            }
        }
        catch { }
    }

    public const string AppTask = "M933 Configurator", AppOpenTask = "M933 Configurator open";
    [DllImport("user32.dll")] static extern bool AllowSetForegroundWindow(int pid);

    static int RunHidden(string exe, string args, int waitMs = 15000)
    {
        var psi = new ProcessStartInfo(exe, args) { UseShellExecute = false, CreateNoWindow = true };
        using (var pr = Process.Start(psi)) { pr.WaitForExit(waitMs); return pr.HasExited ? pr.ExitCode : -1; }
    }

    static bool TaskExists(string name) { return RunHidden("schtasks.exe", "/query /tn \"" + name + "\"") == 0; }

    // Starts a scheduled task (no prompt). The window it opens may take the front.
    public static bool RunTask(string name)
    {
        AllowSetForegroundWindow(-1);
        try { return RunHidden("schtasks.exe", "/run /tn \"" + name + "\"") == 0; } catch { return false; }
    }

    // Registers M933 as a task for this user with highest privileges. logon: start in the tray at sign-in;
    // otherwise only when started. No battery or time limits (defaults would stop it on a laptop).
    public static bool RegisterAppTask(string name, bool logon)
    {
        if (!Elevated) return false;
        string user = Environment.UserDomainName + "\\" + Environment.UserName, exe = Application.ExecutablePath;
        string ps =
            "$a = New-ScheduledTaskAction -Execute '" + exe.Replace("'", "''") + "'" + (logon ? " -Argument '--tray'" : "") + ";" +
            "$p = New-ScheduledTaskPrincipal -UserId '" + user + "' -LogonType Interactive -RunLevel Highest;" +
            "$s = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit ([TimeSpan]::Zero) -MultipleInstances IgnoreNew;" +
            (logon ? "$t = New-ScheduledTaskTrigger -AtLogOn -User '" + user + "';" +
                     "Register-ScheduledTask -TaskName '" + name + "' -Action $a -Principal $p -Settings $s -Trigger $t -Force | Out-Null"
                   : "Register-ScheduledTask -TaskName '" + name + "' -Action $a -Principal $p -Settings $s -Force | Out-Null");
        try { return RunHidden("powershell.exe", "-NoProfile -ExecutionPolicy Bypass -Command \"" + ps.Replace("\"", "\\\"") + "\"", 60000) == 0; }
        catch { return false; }
    }

    void CheckBattery()
    {
        if (checking) return;
        checking = true;
        lastBattTry = DateTime.Now;
        Task.Run(() =>
        {
            try
            {
                using (var m = Mouse.Open())
                {
                    var r = m.ReadBatteryRaw();
                    byte rate = 0; try { rate = m.ReadFlash(Map.Rate, 1)[0]; lastRate = rate; } catch { }
                    return Tuple.Create(r, m.Wireless, rate);
                }
            }
            catch { return Tuple.Create((byte[])null, false, (byte)0); }
        }).ContinueWith(t => { checking = false; ShowBattery(t.Result.Item1, t.Result.Item2); CheckRate(t.Result.Item3); }, TaskScheduler.FromCurrentSynchronizationContext());
    }


    // Percent used per hour changes slowly, so the log is read at most once an hour.
    double perHour = -1; DateTime perHourAt = DateTime.MinValue;
    double HoursLeft(int level)
    {
        if ((DateTime.Now - perHourAt).TotalMinutes >= 60)
        {
            perHourAt = DateTime.Now;
            try { double h = BatteryHistory.HoursLeft(File.ReadLines(System.IO.Path.Combine(DataDir, "battery-log.csv")), 100, DateTime.Now); perHour = h > 0 ? 100 / h : -1; }
            catch { perHour = -1; }
        }
        return perHour > 0 ? level / perHour : -1;
    }

    // Reply data: [percent, flag, voltage mV high, voltage mV low].
    void ShowBattery(byte[] r, bool wireless)
    {
        if (r == null || r[5] < 2 || r[6] > 100)
        {
            // The mouse goes quiet ~10 s after it was last moved, so keep the last known
            // battery number and rate on the icon; only the tooltip says it didn't answer.
            trayBattery.Text = "Battery: mouse not answering";
            RefreshTrayIcon();
            // Try again at the first M933 movement after 10 s (it answers then), instead of waiting a minute.
            lastBattTry = DateTime.Now.AddSeconds(10 - battEvery);
            tray.Text = "M933 - mouse asleep or not connected" + (lastRate != 0 ? " - " + Map.RateName(lastRate) : "");
            return;
        }
        int fw = r[6], mv = (r[8] << 8) | r[9], thr = Threshold;
        bool cable = !wireless;
        // Charging: the driver uses the flag byte (1 = charging). The cable reply does set it (seen 2026-12-17:
        // "55 01 0F D7" = 85%, charging, 4.055 V); the cable also counts as charging, just in case.
        int level = battEst.Update(fw, r[7] == 1 || cable, mv, DateTime.Now);
        string s = "Battery " + level + "%" + (cable ? " (on cable)" : "");
        battLabel.Text = s; trayBattery.Text = s;
        SetTrayNumber(level, level <= thr && !cable, cable);
        LogBattery(level, fw, mv, cable);
        battLabel.ForeColor = level <= thr && !cable ? Red : Grey;
        Color bc = cable ? Success : level <= thr ? Red : Grey;
        battIcon.Set(level, bc); battBar.Set(level, bc); battBig.Text = level + "%";
        if (battEst.Settled || cable) UpdateSaver(level, cable);
        double left = cable ? -1 : HoursLeft(level);
        battDetail.Text = (left >= 0 ? "About " + (left < 1.5 ? "1 hour" : Math.Round(left) + " hours") + " of use left, going by the last 7 days" : cable ? "On the USB cable" : "Time left appears after a few hours of use")
            + string.Format("\n{0:0.00} V, mouse says {1}%. Checked {2:HH:mm}", mv / 1000.0, fw, DateTime.Now);
        // Warn once at the chosen level, again at 10% and 5%. Reset after charging.
        if (cable || level > thr + 5) { warned.Clear(); return; }
        var due = new[] { thr, 10, 5 }.Where(x => x <= thr && level <= x && !warned.Contains(x)).ToList();
        if (due.Count == 0) return;
        warned.UnionWith(due);
        tray.ShowBalloonTip(10000, "Mouse battery low: " + level + "%", "Plug in the USB cable to charge it.", ToolTipIcon.Warning);
    }

    [StructLayout(LayoutKind.Sequential)] struct LASTINPUTINFO { public uint cbSize, dwTime; }
    [DllImport("user32.dll")] static extern bool GetLastInputInfo(ref LASTINPUTINFO i);
    volatile byte lastRate;
    static int IdleSeconds()
    {
        var i = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf(typeof(LASTINPUTINFO)) };
        return GetLastInputInfo(ref i) ? (int)(((uint)Environment.TickCount - i.dwTime) / 1000) : 0;
    }

    // One line per check, to see how fast the battery really drains: time, %, volts, connection, polling rate.
    // percent = the number shown (Redragon's method); mouse_percent = the mouse's own coarse byte.
    // Older rows, written before mouse_percent existed, have one column fewer and their percent is the mouse's byte.
    bool logHeaderOk;
    void LogBattery(int level, int fw, int mv, bool cable)
    {
        try
        {
            var f = System.IO.Path.Combine(DataDir, "battery-log.csv");
            const string header = "time,percent,volts,connection,polling_hz,mouse_percent";
            if (!File.Exists(f)) File.AppendAllText(f, header + "\r\n");
            else if (!logHeaderOk)
            {
                var lines = File.ReadAllLines(f);
                if (lines.Length > 0 && lines[0] != header) { lines[0] = header; File.WriteAllLines(f, lines); }
            }
            logHeaderOk = true;
            string rate = lastRate != 0 ? Map.RateName(lastRate).Replace(" Hz", "") : "";
            File.AppendAllText(f, string.Format(System.Globalization.CultureInfo.InvariantCulture, "{0:yyyy-MM-dd HH:mm},{1},{2:0.000},{3},{4},{5}\r\n",
                DateTime.Now, level, mv / 1000.0, cable ? "cable" : "wireless", rate, fw));
        }
        catch { }
    }

    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);
    IntPtr trayIconHandle;

    // Tray icon showing the battery number: white normally, red when low, green on the cable.
    // Short rate label for the tray icon: 1000 -> "1K", 2000 -> "2K", 500 -> "500".
    static string RateShort(byte code)
    {
        int i = Array.IndexOf(Map.RateCodes, code);
        if (i < 0) return "";
        int hz = Map.Rates[i];
        return hz >= 1000 ? (hz / 1000) + "K" : hz.ToString();
    }

    // Tray icon: battery number on top (white, red when low, green on the cable; "?" if unknown),
    // polling rate badge underneath: red for 2K and up (gaming), grey for 1K and below.
    public static Bitmap DrawNumber(int level, bool low, bool cable, byte rate)
    {
        var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            string t = level < 0 ? "?" : level >= 100 ? "99" : level.ToString();   // two digits fit; 100 shows as 99
            Color c = level < 0 ? Color.FromArgb(160, 160, 160) : low ? Color.FromArgb(255, 60, 60) : cable ? Color.FromArgb(80, 230, 120) : Color.White;
            string r = RateShort(rate);
            using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
            {
                if (r == "")
                {
                    using (var f = new Font("Segoe UI", t.Length > 1 ? 19f : 22f, FontStyle.Bold, GraphicsUnit.Pixel))
                    using (var b = new SolidBrush(c)) g.DrawString(t, f, b, new RectangleF(0, 0, 32, 30), sf);
                    return bmp;
                }
                using (var f = new Font("Segoe UI", 17f, FontStyle.Bold, GraphicsUnit.Pixel))
                using (var b = new SolidBrush(c)) g.DrawString(t, f, b, new RectangleF(-2, -2, 36, 20), sf);
                bool fast = Array.IndexOf(Map.RateCodes, rate) >= 4;   // 2000 Hz and up
                using (var pill = new SolidBrush(fast ? MainForm.Red : Color.FromArgb(85, 85, 85)))
                    g.FillRectangle(pill, 1, 17, 30, 15);
                using (var f = new Font("Segoe UI", r.Length > 2 ? 12f : 14f, FontStyle.Bold, GraphicsUnit.Pixel))
                using (var b = new SolidBrush(Color.White)) g.DrawString(r, f, b, new RectangleF(-2, 16, 36, 17), sf);
            }
        }
        return bmp;
    }

    // Last battery reading, kept so the icon can be redrawn when only the rate changes.
    int trayLevel = -1; bool trayLow, trayCable;

    void RefreshTrayIcon()
    {
        if (tray == null) return;
        if (trayLevel < 0 && lastRate == 0) { tray.Icon = Icon ?? SystemIcons.Application; return; }
        SetTrayNumber(trayLevel, trayLow, trayCable);
    }

    // Called whenever the rate on the mouse is known to have changed.
    void RateKnown(byte code)
    {
        if (Array.IndexOf(Map.RateCodes, code) < 0) return;
        lastRate = code;
        if (rateTile != null) rateTile.Text = Map.RateName(code);
        if (testRate != null) { testRate.Text = Map.RateName(code); chart.Target = Map.Rates[Array.IndexOf(Map.RateCodes, code)]; }
        RefreshTrayIcon();
    }

    void SetTrayNumber(int level, bool low, bool cable)
    {
        trayLevel = level; trayLow = low; trayCable = cable;
        string r = lastRate != 0 ? " - " + Map.RateName(lastRate) : "";
        tray.Text = (level < 0 ? "M933 - mouse not answering" : "M933 - Battery " + level + "%" + (cable ? " (on cable)" : "")) + r;
        using (var bmp = DrawNumber(level, low, cable, lastRate))
        {
            IntPtr h = bmp.GetHicon();
            tray.Icon = Icon.FromHandle(h);
            if (trayIconHandle != IntPtr.Zero) DestroyIcon(trayIconHandle);
            trayIconHandle = h;
        }
    }

    bool StartupOn()
    {
        if (TaskExists(AppTask)) return true;
        using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey)) return k != null && k.GetValue(RunName) != null;
    }

    void SetStartup(bool on)
    {
        try
        {
            if (Elevated)
            {
                // As admin: a logon task, so it also starts as admin (no prompt at sign-in).
                if (on && !RegisterAppTask(AppTask, true)) throw new Exception("couldn't create the startup task");
                if (!on) RunHidden("schtasks.exe", "/delete /f /tn \"" + AppTask + "\"");
                using (var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RunKey)) k.DeleteValue(RunName, false);
            }
            else
            {
                using (var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RunKey))
                    if (on) k.SetValue(RunName, "\"" + Application.ExecutablePath + "\" --tray");
                    else k.DeleteValue(RunName, false);
            }
            Status(on ? "M933 will start in the tray when you sign in to Windows." : "M933 won't start with Windows any more.");
        }
        catch (Exception ex) { Status("Couldn't change the startup setting: " + ex.Message, true); }
    }

    // Left column, as in the design: the mouse and its specs (from Redragon's spec sheet, not read from the mouse).
    Panel BuildSide()
    {
        int top = HeadH + 12;
        var p = new Panel { Location = new Point(24, top), Size = new Size(SideW, ClientSize.Height - top - StatusH - 1 - 12), BackColor = PageBg };
        const int specsH = 96;
        var stage = new Card { Location = new Point(0, 0), Size = new Size(SideW, p.Height - specsH - 12), BackColor = Lowest };
        stage.Controls.Add(Heading("M933-ULT", 20, 16));
        stage.Controls.Add(Desc("Tri-mode wireless \u00B7 dual 8K polling", 20, 40, SideW - 40));
        mouseView = new MouseView { Location = new Point(20, 68), Size = new Size(SideW - 40, stage.Height - 68 - 16) };
        stage.Controls.Add(mouseView);
        p.Controls.Add(stage);
        var specs = new[] {
            new[] { "Polling now", lastRate != 0 ? Map.RateName(lastRate) : "-" }, new[] { "Sensor", "3953 optical" },
            new[] { "Sensor limit", "45000 DPI" }, new[] { "Battery size", "400 mAh Li-ion" } };
        var list = new Card { Location = new Point(0, stage.Bottom + 12), Size = new Size(SideW, specsH) };
        for (int i = 0; i < specs.Length; i++)
        {
            int y = 6 + i * 21;
            list.Controls.Add(new Label { Text = specs[i][0], Font = Ui.Body(9f), ForeColor = Grey, AutoSize = false, Size = new Size(110, 20), TextAlign = ContentAlignment.MiddleLeft, Location = new Point(18, y) });
            var val = new Label { Text = specs[i][1], Font = Ui.Mono(9f), ForeColor = Ink, AutoSize = false, Size = new Size(150, 20), TextAlign = ContentAlignment.MiddleRight, Location = new Point(SideW - 18 - 150, y) };
            if (i == 0) rateTile = val;   // the rate on the mouse, kept current by RateKnown
            list.Controls.Add(val);
        }
        p.Controls.Add(list);
        return p;
    }

    Panel Page()
    {
        int top = HeadH + TabsH + 12;
        return new Panel { Location = new Point(MainX, top), Size = new Size(ClientSize.Width - MainX - 24, ClientSize.Height - top - StatusH - 1 - 12), BackColor = PageBg };
    }

    // A card with an optional title and grey description, added to parent.
    Card Box(Control parent, int x, int y, int w, int h, string title = null, string desc = null)
    {
        var c = new Card { Location = new Point(x, y), Size = new Size(w, h) };
        if (title != null) c.Controls.Add(Heading(title, 20, 16));
        if (desc != null) c.Controls.Add(Desc(desc, 20, 40, w - 40));
        parent.Controls.Add(c);
        return c;
    }

    Label Heading(string text, int x, int y)
    {
        return new Label { Text = text, Font = Ui.Head(11.5f), ForeColor = Ink, AutoSize = true, Location = new Point(x - 3, y) };
    }

    Label Desc(string text, int x, int y, int maxWidth)
    {
        return new Label { Text = text, Font = Ui.Body(9f), ForeColor = Grey, AutoSize = true, MaximumSize = new Size(maxWidth, 0), Location = new Point(x - 2, y) };
    }

    Button Pill(string text, Point p, int w, bool primary = false)
    {
        var b = new RButton { Text = text, Location = p, Size = new Size(w, 32), BackColor = primary ? Ink : High, ForeColor = primary ? PageBg : Ink, Font = Ui.Label(9.75f) };
        b.FlatAppearance.BorderColor = primary ? Ink : Line;
        return b;
    }

    // Polling-rate segment: red when it's the rate on the mouse, blends into the dark well otherwise.
    void RateStyle(Button b, bool on)
    {
        b.BackColor = on ? Red : Lowest; b.ForeColor = on ? Color.White : Grey;
        b.FlatAppearance.BorderColor = on ? Red : Lowest;
        b.Invalidate();
    }

    // A text box sunk into a rounded dark well.
    Card Field(Control parent, TextBox t, int x, int y, int w, int h)
    {
        var c = new Card { Location = new Point(x, y), Size = new Size(w, h), BackColor = Lowest, Radius = 8 };
        t.BorderStyle = BorderStyle.None; t.BackColor = Lowest; t.ForeColor = Ink; t.Font = Ui.Mono(9.75f);
        t.Location = new Point(10, 8); t.Width = w - 20;
        if (t.Multiline) t.Height = h - 14;
        c.Controls.Add(t); parent.Controls.Add(c);
        return c;
    }

    Panel BuildDpiPage()
    {
        var p = Page();
        var dc = Box(p, 0, 0, 992, 208, "DPI stages", "Click a stage to use and edit it. Click its dot to change the light colour");
        dc.Controls.Add(SmallLabel("Stages", 856, 24));
        stageCount = new DarkCombo { Location = new Point(908, 16), Width = 64 };
        for (int i = 1; i <= 8; i++) stageCount.Items.Add(i);
        stageCount.SelectedIndexChanged += (s, e) => { stages = stageCount.SelectedIndex + 1; if (edit >= stages) PickStage(0); if (inUse >= stages) inUse = 0; LayoutCards(); };
        dc.Controls.Add(stageCount);
        slider = new Slider { Location = new Point(12, 148), Width = 764 };
        slider.ValueChanged += (s, e) => { if (loading) return; dpiVals[edit] = slider.Value; ShowDpi(slider.Value); cards[edit].Dpi = slider.Value; cards[edit].Invalidate(); };
        var minus = Pill("\u2212", new Point(800, 148), 32);
        minus.Click += (s, e) => slider.Value -= slider.StepDown;
        var well = new Card { Location = new Point(840, 148), Size = new Size(92, 32), BackColor = Lowest, Radius = 8 };
        dpiBox = new NumericUpDown { Minimum = Map.MinDpi, Maximum = Map.MaxDpi, Increment = 50, Location = new Point(4, 7), Width = 108, BackColor = Lowest, ForeColor = Ink, BorderStyle = BorderStyle.None, TextAlign = HorizontalAlignment.Center, Font = Ui.Mono(10.5f) };
        dpiBox.ValueChanged += (s, e) => { if (!loading) { slider.Value = (int)dpiBox.Value; ShowDpi(slider.Value); } };
        // The light spin arrows sit past the well's right edge and are clipped away: -/+, arrow keys and the wheel do that.
        well.Controls.Add(dpiBox);
        var plus = Pill("+", new Point(940, 148), 32);
        plus.Click += (s, e) => slider.Value += slider.StepUp;
        minus.AccessibleName = "Lower the DPI"; plus.AccessibleName = "Raise the DPI";
        dc.Controls.AddRange(new Control[] { slider, minus, well, plus });

        for (int i = 0; i < Map.Levels; i++)
        {
            int idx = i;
            cards[i] = new StageCard { Num = i + 1, Location = new Point(20 + i * 120, 68), Size = new Size(112, 64) };   // LayoutCards sets the widths
            cards[i].Click += (s, e) => PickStage(idx);
            cards[i].MouseClick += (s, e) => { if (cards[idx].OnDot(e.Location)) PickColor(idx); };
            dc.Controls.Add(cards[i]);
        }

        var rc = Box(p, 0, 220, 464, 136, "Polling rate (Hz)");
        // Warns that auto rate will overwrite a rate picked here. The link opens the Auto rate tab.
        const string warnText = "Auto rate is on and will change this. ", warnLink = "Open Auto rate";
        autoWarn = new LinkLabel { AutoSize = true, Location = new Point(18, 40), ForeColor = Grey, Font = Ui.Body(9f), Text = warnText + warnLink,
                                   LinkArea = new LinkArea(warnText.Length, warnLink.Length), LinkColor = Ink, ActiveLinkColor = Grey, VisitedLinkColor = Ink };
        ((LinkLabel)autoWarn).LinkClicked += (s, e) => ShowPage(3);
        rc.Controls.Add(autoWarn);
        UpdateAutoWarn();
        var seg = new Card { Location = new Point(20, 68), Size = new Size(424, 48), BackColor = Lowest, Radius = 8 };
        for (int i = 0; i < Map.Rates.Length; i++)
        {
            int idx = i;
            var b = Pill(Map.Rates[i].ToString(), new Point(4 + i * 60, 4), 56);
            b.Height = 40;
            ((RButton)b).Radius = 4; b.Font = Ui.Mono(9.75f);
            RateStyle(b, false);
            b.Click += (s, e) => SetRate(idx);
            rateButtons.Add(b); seg.Controls.Add(b);
        }
        rc.Controls.Add(seg);

        // Quick presets: one click writes rate, mode, High Performance, motion sync and sleep time.
        // DPI, LOD, debounce, ripple and angle snap are left as they are.
        // Each preset can be changed with the gear next to it; changes are kept in settings.ini.
        var pc = Box(p, 476, 220, 516, 136, "Quick presets", "Set rate, mode, motion sync and sleep in one click");
        for (int i = 0; i < 3; i++)
        {
            int idx = i, px = 20 + i * 164;
            var b = (RButton)Pill("", new Point(px, 68), 148);
            b.Height = 48; b.Sub = ""; b.Padding = new Padding(12, 0, 36, 0);
            b.Click += (s, e) => ApplyPreset(LoadPreset(idx));
            var g = (RButton)Pill("\uE713", new Point(px + 114, 78), 28);
            g.Height = 28; g.Radius = 6; g.Over = b;
            g.Font = Ui.Icon(10.5f); g.ForeColor = Grey; g.AccessibleName = "Change preset " + (i + 1);
            g.Click += (s, e) => EditPreset(idx);
            b.MouseEnter += (s, e) => g.Invalidate(); b.MouseLeave += (s, e) => g.Invalidate();
            presetTips.SetToolTip(g, "Change what this preset does");
            presetButtons[i] = b;
            pc.Controls.Add(b); pc.Controls.Add(g); g.BringToFront();
            ShowPreset(idx);
        }

        var sc = Box(p, 0, 368, 992, p.Height - 368, "Sensor");
        sc.Controls.Add(SmallLabel("Sensor mode", 20, 52));
        modeBox = Combo(new Point(20, 76), 160, new[] { "LP", "HP" }, new[] { 0, 1 });
        sc.Controls.Add(SmallLabel("Lift-off distance", 200, 52));
        lodBox = Combo(new Point(200, 76), 160, new[] { "1 mm", "2 mm" }, new[] { 1, 2 });
        highPerf = Toggle("High performance mode", new Point(380, 44));
        highPerf.Width = 220;
        hpTime = Combo(new Point(380, 76), 160, new[] { "30 s", "1 min", "2 min", "5 min", "10 min", "15 min" }, new[] { 3, 6, 12, 30, 60, 90 });
        sc.Controls.Add(new Panel { Location = new Point(620, 20), Size = new Size(1, sc.Height - 40), BackColor = Line });
        ripple = Toggle("Ripple control", new Point(644, 14), "Smooths out jitter. Turns angle snap off");
        angle = Toggle("Angle snap", new Point(644, 62), "Straightens your lines. Turns ripple control off");
        msync = Toggle("Motion sync", new Point(644, 110), "Times sensor reads to the polling rate");
        foreach (var t in new[] { ripple, angle, msync }) t.Width = 336;
        // Redragon's app turns ripple control off when angle snap goes on, and the other way round.
        ripple.CheckedChanged += (s, e) => { if (ripple.Checked) angle.Checked = false; };
        angle.CheckedChanged += (s, e) => { if (angle.Checked) ripple.Checked = false; };
        modeNote = Desc("Sensor mode is locked at 2000 Hz and above, as in Redragon's app", 20, 120, 580);
        sc.Controls.AddRange(new Control[] { modeBox, lodBox, highPerf, hpTime, ripple, angle, msync, modeNote });
        return p;
    }

    Panel BuildTestPage()
    {
        var p = Page();
        // Opaque labels only in here: the meter refreshes them from inside the 8K input flood.
        var box = new Card { Location = new Point(0, 0), Size = p.Size, BackColor = Lowest, Cursor = Cursors.Cross };
        box.Controls.Add(Heading("Live polling rate", 20, 16));
        box.Controls.Add(Desc("Move the mouse fast in circles over this box", 20, 40, 560));
        liveHz = new HzLabel { Text = "0", Font = Ui.Mono(60f), ForeColor = Ink, AutoSize = false, Size = new Size(320, 100), Location = new Point(18, 72) };
        box.Controls.Add(liveHz);
        // Gap between reports: 0.125 ms = 8000 Hz, 0.25 = 4000, 0.5 = 2000, 1.0 = 1000. Shows the true
        // rate even when the mouse isn't moved fast enough to send a report in every slot.
        Func<string, int, int, Label> stat = (name, x, w) =>
        {
            box.Controls.Add(new Label { Text = name, Font = Ui.Body(9f), ForeColor = Grey, AutoSize = true, Location = new Point(x - 2, 104) });
            var l = new Label { Text = "-", Font = Ui.Mono(12f), ForeColor = Ink, AutoSize = false, Size = new Size(w, 24), Location = new Point(x - 3, 124) };
            box.Controls.Add(l);
            return l;
        };
        livePeak = stat("Peak", 416, 120);
        liveGap = stat("Average gap", 560, 220);
        testRate = stat("Set on the mouse", 812, 160);
        chart = new RateChart { Location = new Point(20, 188), Size = new Size(952, p.Height - 188 - 52), BackColor = Lowest, Cursor = Cursors.Cross };
        box.Controls.Add(chart);
        var reset = Pill("Reset", new Point(872, 20), 100);
        reset.Click += (s, e) => { peak = 0; livePeak.Text = "-"; liveGap.Text = "-"; chart.Clear(); };
        box.Controls.Add(reset);
        var accurate = Pill("Accurate 8K test", new Point(704, 20), 160, true);
        accurate.Click += (s, e) => RunAccurateMeter();
        accurate.Visible = !Elevated;   // as admin this meter itself runs at Realtime
        box.Controls.Add(accurate);
        box.Controls.Add(Desc(Elevated
            ? "Running as admin with realtime priority while this tab is open, accurate up to 8000 Hz"
            : "This meter reads low above about 4000 Hz. \"Accurate 8K test\" opens a realtime meter that counts the full 8000 Hz.",
            20, p.Height - 36, 940));
        p.Controls.Add(box);
        return p;
    }

    // ---- accurate meter: M933Meter.exe at Realtime priority, started through a scheduled task ----
    // Counting the full 8 kHz needs Realtime priority (admin). setup-8k-meter.ps1, run once as admin,
    // installs the meter in Program Files and a run-on-demand task, so this starts it without a prompt.
    const string MeterTask = "M933 8K meter";

    void RunAccurateMeter()
    {
        AllowSetForegroundWindow(-1);   // ASFW_ANY: let the meter window take the front (it needs focus for input)
        if (RunHidden("schtasks.exe", "/run /tn \"" + MeterTask + "\"") == 0)
        {
            Status("Accurate meter started: move the mouse fast in big circles over its window.");
            return;
        }
        string setup = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "setup-8k-meter.ps1");
        if (!File.Exists(setup) || !File.Exists(System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "M933Meter.exe")))
        { Status("The accurate meter files are missing next to M933.exe (setup-8k-meter.ps1, M933Meter.exe).", true); return; }
        var r = MessageBox.Show(this,
            "The accurate 8K test needs a one-time setup.\n\n" +
            "Windows will ask for administrator approval once. The setup copies the meter to \"C:\\Program Files\\M933 Meter\" " +
            "and adds a task that runs only that meter, only when you press this button. After that there is no prompt.\n\n" +
            "To undo it later, run setup-8k-meter.ps1 -Remove as administrator.\n\nRun the setup now?",
            "M933 accurate 8K test", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        if (r != DialogResult.Yes) return;
        try
        {
            string user = Environment.UserDomainName + "\\" + Environment.UserName;
            var psi = new ProcessStartInfo("powershell.exe",
                "-NoProfile -ExecutionPolicy Bypass -File \"" + setup + "\" -User \"" + user + "\"")
                { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden };
            using (var pr = Process.Start(psi)) pr.WaitForExit(60000);
        }
        catch (System.ComponentModel.Win32Exception) { Status("Setup cancelled: the admin approval was declined.", true); return; }
        AllowSetForegroundWindow(-1);
        if (RunHidden("schtasks.exe", "/run /tn \"" + MeterTask + "\"") == 0)
            Status("Setup done. Accurate meter started: move the mouse fast in big circles over its window.");
        else
            Status("Setup didn't finish, so the accurate meter isn't installed.", true);
    }

    Panel BuildSettingsPage()
    {
        var p = Page();
        // Three rows of equal-height pairs that fill the page.
        const int r1 = 208, r2 = 168, y2 = r1 + 12, y3 = y2 + r2 + 12; int r3 = p.Height - y3;
        var bk = Box(p, 0, 0, 490, r1, "Backup", "Settings are stored in the mouse itself. A backup holds all of them, with the macros and shortcuts your buttons use.");
        var backup = Pill("Back up settings", new Point(20, 88), 160);
        backup.Click += (s, e) => Backup();
        var restore = Pill("Restore a backup", new Point(192, 88), 160);
        restore.Click += (s, e) => Restore();
        lastBackup = Desc("", 20, 176, 450);
        bk.Controls.AddRange(new Control[] { backup, restore, lastBackup, new Panel { Location = new Point(20, 160), Size = new Size(450, 1), BackColor = Line } });
        ShowLastBackup();

        var bp = Box(p, 0, y2, 490, r2, "Buttons and power");
        bp.Controls.Add(SmallLabel("Debounce time", 20, 52));
        debounceBox = Combo(new Point(20, 76), 160, new[] { "2 ms", "4 ms", "6 ms", "8 ms", "10 ms", "12 ms" }, new[] { 2, 4, 6, 8, 10, 12 });
        bp.Controls.Add(SmallLabel("Mouse sleep time", 192, 52));
        sleepBox = Combo(new Point(192, 76), 160, new[] { "1 min", "2 min", "3 min", "5 min", "10 min" }, new[] { 6, 12, 18, 30, 60 });
        bp.Controls.AddRange(new Control[] { debounceBox, sleepBox });
        bp.Controls.Add(Desc("Saved when you press Apply to mouse (Ctrl+S)", 20, 128, 450));

        Box(p, 0, y3, 490, r3, "Firmware", "This app doesn't update firmware. Use Redragon's own updater, with the mouse on the USB cable, because a failed firmware write can leave the mouse unusable.");

        var bt = Box(p, 502, 0, 490, r1, "Battery");
        battBig = new Label { Text = "-", AutoSize = false, Size = new Size(116, 48), Location = new Point(14, 44), Font = Ui.Mono(28f), ForeColor = Ink };
        battBar = new LevelBar { Location = new Point(140, 48), Width = 330, Mark = Threshold };
        battDetail = new Label { Text = "Checking...", AutoSize = true, MaximumSize = new Size(334, 0), Location = new Point(138, 68), Font = Ui.Body(9f), ForeColor = Grey };
        bt.Controls.Add(SmallLabel("Warn me at", 20, 116));
        warnBox = Combo(new Point(20, 140), 160, new[] { "10%", "15%", "20%", "25%", "30%" }, new[] { 10, 15, 20, 25, 30 });
        SetCombo(warnBox, Threshold);
        warnBox.SelectedIndexChanged += (s, e) => { cfg["warnAt"] = GetCombo(warnBox).ToString(); SaveCfg(); warned.Clear(); battBar.Mark = Threshold; };
        var checkNow = Pill("Check now", new Point(192, 140), 120);
        checkNow.Click += (s, e) => CheckBattery();
        bt.Controls.AddRange(new Control[] { battBig, battBar, battDetail, warnBox, checkNow });
        bt.Controls.Add(Desc("A tray notification comes at this level, then again at 10% and 5%", 20, 180, 450));

        var ap = Box(p, 502, y2, 490, r2, "Background");
        trayCloseSwitch = Toggle("Keep running in the tray when closed", new Point(20, 52), "Auto rate and battery warnings stop when M933 exits");
        trayCloseSwitch.Width = 440;
        trayCloseSwitch.Checked = CfgInt("closeToTray", 1) == 1;
        trayCloseSwitch.CheckedChanged += (s, e) => { cfg["closeToTray"] = trayCloseSwitch.Checked ? "1" : "0"; SaveCfg(); };
        startupSwitch = Toggle("Start with Windows", new Point(20, 104), "Opens in the tray when you sign in");
        startupSwitch.Width = 440;
        startupSwitch.Checked = StartupOn();
        startupSwitch.CheckedChanged += (s, e) => SetStartup(startupSwitch.Checked);
        ap.Controls.AddRange(new Control[] { trayCloseSwitch, startupSwitch });

        var fr = Box(p, 502, y3, 490, r3, "Factory reset", "Every setting and button back to how the mouse came. A backup is saved first.");
        var frb = Pill("Reset to factory defaults", new Point(20, 76), 200);
        frb.Click += (s, e) => FactoryReset();
        fr.Controls.Add(frb);
        return p;
    }

    void ShowLastBackup()
    {
        if (lastBackup == null) return;
        try
        {
            var last = Directory.Exists(backupDir) ? new DirectoryInfo(backupDir).GetFiles("*.bin").OrderByDescending(f => f.LastWriteTime).FirstOrDefault() : null;
            lastBackup.Text = last == null ? "No backups yet" : "Last backup: " + last.LastWriteTime.ToString("d MMM yyyy, HH:mm");
        }
        catch { lastBackup.Text = ""; }
    }

    // ---- sensor, button and power settings ----
    ComboBox modeBox, lodBox, hpTime, debounceBox, sleepBox;
    CheckBox highPerf, ripple, angle, msync;
    Label modeNote;

    Label SmallLabel(string t, int x, int y) { return new Label { Text = t, AutoSize = true, Location = new Point(x - 2, y), Font = Ui.Label(9f), ForeColor = Ink }; }

    ComboBox Combo(Point p, int w, string[] names, int[] vals)
    {
        var c = new DarkCombo { Location = p, Width = w, Tag = vals.ToList() };
        c.Items.AddRange(names);
        return c;
    }

    // Shows a stored value; one not in the list is added so it's never silently changed.
    void SetCombo(ComboBox c, int v)
    {
        var vals = (List<int>)c.Tag;
        int i = vals.IndexOf(v);
        if (i < 0) { vals.Add(v); c.Items.Add(v + " (as stored)"); i = vals.Count - 1; }
        c.SelectedIndex = i;
    }
    int GetCombo(ComboBox c) { return ((List<int>)c.Tag)[Math.Max(0, c.SelectedIndex)]; }

    CheckBox Toggle(string t, Point p, string note = null)
    {
        return new Switch { Text = t, Note = note, Location = p, Size = new Size(260, note == null ? 28 : 40), ForeColor = Ink };
    }

    static bool HighRate(byte code) { return code == 0x10 || code == 0x20 || code == 0x40; }

    void ShowSensor()
    {
        SetCombo(modeBox, mem[Map.Mode]); SetCombo(lodBox, mem[Map.Lod]);
        SetCombo(hpTime, mem[Map.HighPerfTime]); SetCombo(debounceBox, mem[Map.Debounce]); SetCombo(sleepBox, mem[Map.Sleep]);
        highPerf.Checked = mem[Map.HighPerf] == 1;
        msync.Checked = mem[Map.MotionSync] == 1;
        ripple.Checked = mem[Map.Ripple] == 1;
        angle.Checked = mem[Map.AngleSnap] == 1;
        modeBox.Enabled = !HighRate(mem[Map.Rate]);
        modeNote.Visible = !modeBox.Enabled;
    }

    // Address/value pairs for the sensor, button and power settings as shown on screen.
    List<KeyValuePair<int, int>> SensorWrites()
    {
        var w = new List<KeyValuePair<int, int>>();
        Action<int, int> add = (a, v) => w.Add(new KeyValuePair<int, int>(a, v));
        if (modeBox.Enabled) add(Map.Mode, GetCombo(modeBox));
        add(Map.Lod, GetCombo(lodBox));
        add(Map.HighPerf, highPerf.Checked ? 1 : 0);
        add(Map.HighPerfTime, GetCombo(hpTime));
        add(Map.MotionSync, msync.Checked ? 1 : 0);
        add(Map.Ripple, ripple.Checked ? 1 : 0);
        add(Map.AngleSnap, angle.Checked ? 1 : 0);
        add(Map.Debounce, GetCombo(debounceBox));
        add(Map.Sleep, GetCombo(sleepBox));
        return w;
    }

    void ShowPage(int i)
    {
        // Opening Buttons reads them fresh, unless there are unsaved DPI edits (then it shows what it has).
        if (i == 4 && currentPage != 4) BeginInvoke((Action)(() => { if (dirty) ShowButtons(); else LoadButtons(); }));
        currentPage = i;
        UpdateMeter();
        for (int k = 0; k < pages.Count; k++) pages[k].Visible = k == i;
        for (int k = 0; k < navs.Count; k++) navs[k].Selected = k == i;
        mouseView.Markers = i == 4;
    }

    // The stages in use share the full width of the row.
    void LayoutCards()
    {
        int w = Math.Min(312, (952 - 8 * (stages - 1)) / stages);
        for (int i = 0; i < Map.Levels; i++)
        {
            cards[i].Visible = i < stages;
            if (i < stages) cards[i].Bounds = new Rectangle(20 + i * (w + 8), 68, w, 64);
            cards[i].Dpi = dpiVals[i]; cards[i].Bar = colors[i]; cards[i].Selected = i == inUse;
            cards[i].Invalidate();
        }
        slider.SetMarks(Enumerable.Range(0, stages).Where(i => i != edit).Select(i => new KeyValuePair<int, Color>(dpiVals[i], colors[i])));
    }

    void PickStage(int i)
    {
        edit = inUse = i;
        loading = true; slider.Value = dpiVals[i]; loading = false;
        ShowDpi(dpiVals[i]);
        LayoutCards();
    }

    // The number box, with arrow and wheel steps that fit the range it's in.
    void ShowDpi(int dpi)
    {
        bool was = loading;
        loading = true; dpiBox.Increment = slider.StepUp; dpiBox.Value = dpi; loading = was;
    }

    void Status(string s, bool error = false) { status.Text = s; status.ForeColor = error ? ErrorInk : Grey; }

    bool Do(string what, Action<Mouse> a)
    {
        Cursor = Cursors.WaitCursor;
        try
        {
            using (var m = Mouse.Open())
            {
                conn.Text = m.Wireless ? "2.4 GHz receiver" : "USB cable";
                a(m);
            }
            return true;
        }
        catch (Exception ex) { Status(what + " failed: " + ex.Message, true); return false; }
        finally { Cursor = Cursors.Default; }
    }

    void LoadAll()
    {
        string backupError = null;
        bool first = !Directory.Exists(backupDir) || !Directory.GetFiles(backupDir, "*.bin").Any();
        if (!Do("Reading the mouse", m =>
        {
            mem = m.ReadFlash(0, Map.Size);
            if (first) try { SaveBackup("first-read", BackupFile.Read(m, mem)); } catch (Exception ex) { backupError = ex.Message; }   // the settings were still read: show them
        })) return;
        ShowMem(); SetDirty(false);
        Status(RedragonOpen() ? "Read the settings. Redragon's app is open: close it, because it can overwrite these settings."
                              : "Read the settings from the mouse.", RedragonOpen());
        if (backupError != null) Status("Read the settings, but the first backup wasn't saved: " + backupError, true);
    }

    static bool RedragonOpen()
    {
        try { return Process.GetProcesses().Any(p => p.ProcessName.IndexOf("Redragon", StringComparison.OrdinalIgnoreCase) >= 0); }
        catch { return false; }
    }

    // ---- unsaved changes ----
    bool dirty, suppressDirty;
    readonly List<Button> applyButtons = new List<Button>();
    void MarkDirty() { if (!suppressDirty && mem != null) SetDirty(true); }
    void SetDirty(bool d)
    {
        dirty = d;
        foreach (var b in applyButtons)
        {
            b.BackColor = d ? Red : High; b.ForeColor = d ? Color.White : Grey;   // quiet until there is something to save
            b.FlatAppearance.BorderColor = d ? Red : Line;
            b.Invalidate();
        }
        if (d) Status("Unsaved changes. Press Apply to mouse (Ctrl+S) to save them to the mouse.");
    }

    // ---- changes made on the mouse itself (its DPI button) ----
    readonly ChangeWatch changes = new ChangeWatch();
    System.Windows.Forms.Timer rescan;
    bool changeReading, changeAgain;

    void SetupChanges()
    {
        changes.Changed += () => { try { BeginInvoke((Action)MouseChanged); } catch { } };   // no window yet, or closing
        Task.Run((Action)changes.Scan);
        // Plugging in the cable or the receiver sends a burst of messages: look once, after they stop.
        rescan = new System.Windows.Forms.Timer { Interval = 1000 };
        rescan.Tick += (s, e) => { rescan.Stop(); Task.Run((Action)changes.Scan); };
    }

    // Reads the stage and the rate again. Not while hidden in the tray: opening the window reads everything anyway.
    void MouseChanged()
    {
        if (mem == null || !Visible) return;
        if (changeReading) { changeAgain = true; return; }
        changeReading = true;
        var seen = mem;
        Task.Run(() =>
        {
            for (int i = 0; i < 3; i++)
            {
                Thread.Sleep(i == 0 ? 30 : 250);
                try { using (var m = Mouse.Open()) return m.ReadFlash(0, 6); } catch { }
            }
            return null;
        }).ContinueWith(t =>
        {
            changeReading = false;
            if (t.Result != null && mem == seen) ShowChange(t.Result);   // otherwise everything was read again meanwhile
            if (changeAgain) { changeAgain = false; MouseChanged(); }
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    // now: the first 6 bytes of the settings (rate, number of stages, stage in use, each with its check byte).
    void ShowChange(byte[] now)
    {
        if (!Map.PairOk(now, Map.Rate) || !Map.PairOk(now, Map.LevelCount) || !Map.PairOk(now, Map.CurrentLevel)) return;
        int stage = now[Map.CurrentLevel];
        bool moved = stage != mem[Map.CurrentLevel];
        Array.Copy(now, mem, now.Length);
        if (!dirty)
        {
            ShowMem();
            if (moved) Status("Stage " + (inUse + 1) + " (" + dpiVals[inUse] + " DPI) is in use, changed on the mouse.");
            return;
        }
        // Unsaved edits stay as they are; only the selection and the rate follow the mouse.
        suppressDirty = true;
        try { if (stage < stages) PickStage(stage); } finally { suppressDirty = false; }
        for (int i = 0; i < rateButtons.Count; i++) RateStyle(rateButtons[i], mem[Map.Rate] == Map.RateCodes[i]);
        modeBox.Enabled = !HighRate(mem[Map.Rate]); modeNote.Visible = !modeBox.Enabled;
        MarkPresets(); RateKnown(mem[Map.Rate]);
    }

    // Asks before throwing away unsaved edits. Returns false if the user cancels.
    bool ConfirmDiscard(string what)
    {
        if (!dirty) return true;
        var r = MessageBox.Show(this, "You have unsaved changes. Save them to the mouse before " + what + "?", "M933", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
        if (r == DialogResult.Cancel) return false;
        if (r == DialogResult.Yes) { ApplyDpi(); return !dirty; }
        SetDirty(false);
        return true;
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys key)
    {
        if (key == (Keys.Control | Keys.S)) { ApplyDpi(); return true; }
        if (key == Keys.F5) { if (ConfirmDiscard("reloading")) LoadAll(); return true; }
        if (key == (Keys.Control | Keys.D1)) { ShowPage(0); return true; }
        if (key == (Keys.Control | Keys.D2)) { ShowPage(1); return true; }
        if (key == (Keys.Control | Keys.D3)) { ShowPage(2); return true; }
        if (key == (Keys.Control | Keys.D4)) { ShowPage(3); return true; }
        if (key == (Keys.Control | Keys.D5)) { ShowPage(4); return true; }
        return base.ProcessCmdKey(ref msg, key);
    }

    // ---- buttons: remapping, key combos, media keys and macros ----
    readonly Button[] btnFunc = new Button[Btn.Slots];
    readonly byte[][] comboData = new byte[Btn.Slots][], macroData = new byte[Btn.Slots][];

    Panel BuildButtonsPage()
    {
        var p = Page();
        var c = Box(p, 0, 0, 992, p.Height, "Buttons", "Click a function to change it. Changes are saved to the mouse right away and read back to check.");
        for (int i = 0; i < Btn.Slots; i++)
        {
            int s = Btn.Order[i], y = 80 + i * 68, row = i;
            var mark = new RowMarker { Num = i + 1, Location = new Point(20, y + 12) };
            c.Controls.Add(mark);
            c.Controls.Add(new Label { Text = Btn.Names[s], AutoSize = false, Size = new Size(180, 48), TextAlign = ContentAlignment.MiddleLeft, Location = new Point(56, y), Font = Ui.Body(9.75f), ForeColor = Ink });
            var b = (RButton)Pill("-", new Point(240, y), 732);
            b.Height = 48; b.Chevron = true;
            b.TextAlign = ContentAlignment.MiddleLeft; b.Padding = new Padding(16, 0, 0, 0);
            b.Click += (sn, e) => EditButton(s);
            // Pointing at a row (or tabbing to it) lights up the same number on the mouse photo.
            Action<bool> light = on => { mark.Hot = on; if (on) mouseView.Hot = row; else if (mouseView.Hot == row) mouseView.Hot = -1; };
            b.MouseEnter += (sn, e) => light(true); b.GotFocus += (sn, e) => light(true);
            b.MouseLeave += (sn, e) => light(false); b.LostFocus += (sn, e) => light(false);
            btnFunc[s] = b; c.Controls.Add(b);
        }
        int fy = p.Height - 56;
        c.Controls.Add(new Panel { Location = new Point(20, fy - 24), Size = new Size(952, 1), BackColor = Line });
        c.Controls.Add(Desc("Left click always stays on at least one button, so you can't lock yourself out", 20, fy + 8, 560));
        var reload = Pill("Read again", new Point(688, fy), 136);
        reload.Click += (s, e) => LoadButtons();
        var reset = Pill("Default buttons", new Point(836, fy), 136);
        reset.Click += (s, e) => ResetButtons();
        c.Controls.AddRange(new Control[] { reload, reset });
        return p;
    }

    // Reads the button slots and any combo/macro blocks they use.
    void LoadButtons()
    {
        if (!ConfirmDiscard("reading the buttons")) return;
        if (!Do("Reading the buttons", m => { mem = m.ReadFlash(0, Map.Size); ReadBlocks(m); })) return;
        ShowMem(); SetDirty(false); ShowButtons();
    }

    void ReadBlocks(Mouse m)
    {
        for (int s = 0; s < Btn.Slots; s++)
        {
            byte t = mem[Btn.SlotAddr(s)], idx = mem[Btn.SlotAddr(s) + 1];
            comboData[s] = t == 5 ? m.ReadFlash(Btn.ComboAddr(s), 0x20) : null;
            // the slot names which macro it plays (Redragon's app uses the button's own number)
            if (t == 6 && idx < 16) macroData[s] = Btn.ReadMacro(m, idx);
            else macroData[s] = null;
        }
    }

    void ShowButtons()
    {
        if (mem == null) return;
        for (int s = 0; s < Btn.Slots; s++) btnFunc[s].Text = Btn.Describe(mem, s, comboData[s], macroData[s]);
    }

    // Writes the data block first (so the button never points at old data), then the slot.
    bool SaveButton(int s, byte[] slot, int dataAddr, byte[] data, string what)
    {
        if (mem == null) { Status("Read the mouse first.", true); return false; }
        var after = (byte[])mem.Clone(); Array.Copy(slot, 0, after, Btn.SlotAddr(s), 4);
        if (!Enumerable.Range(0, Btn.Slots).Any(i => Btn.IsLeftClick(after, i)))
        {
            MessageBox.Show(this, "At least one button has to stay on Left click, or you couldn't click anything to change it back.", "M933", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return false;
        }
        if (!ConfirmDiscard("changing a button")) return false;
        bool ok = Do("Saving the button", m =>
        {
            if (data != null) m.WriteData(dataAddr, data);
            m.WriteFlash(Btn.SlotAddr(s), slot);
            mem = m.ReadFlash(0, Map.Size);
            ReadBlocks(m);
        });
        if (ok) { ShowMem(); SetDirty(false); ShowButtons(); Status(Btn.Names[s] + " is now: " + what + ". Saved and verified."); }
        return ok;
    }

    void ResetButtons()
    {
        if (MessageBox.Show(this, "Put all 5 buttons back to their defaults (left, right, middle, back, forward)?", "M933", MessageBoxButtons.OKCancel) != DialogResult.OK) return;
        if (!ConfirmDiscard("resetting the buttons")) return;
        bool ok = Do("Resetting the buttons", m =>
        {
            for (int s = 0; s < Btn.Slots; s++) { var d = Btn.Defaults[s]; m.WriteFlash(Btn.SlotAddr(s), Btn.Slot(d[0], d[1], d[2])); }
            mem = m.ReadFlash(0, Map.Size); ReadBlocks(m);
        });
        if (ok) { ShowMem(); SetDirty(false); ShowButtons(); Status("Buttons are back to their defaults. Saved and verified."); }
    }

    Form Dialog(string title, int w, int h)
    {
        var f = new Form { Text = title, FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false, ShowInTaskbar = false,
                           StartPosition = FormStartPosition.CenterParent, BackColor = CardBg, ForeColor = Ink, ClientSize = new Size(w, h), Font = Ui.Body(9f) };
        f.HandleCreated += (s, e) => DarkTitle(f.Handle);
        return f;
    }

    // A text box that takes every key, for recording shortcuts and macros.
    class KeyBox : TextBox
    {
        public KeyBox() { ReadOnly = true; ShortcutsEnabled = false; }
        protected override bool IsInputKey(Keys k) { return true; }
        protected override bool ProcessCmdKey(ref Message msg, Keys k) { return false; }
    }

    static readonly string[] FuncKinds = { "Mouse button", "DPI", "Scroll", "Fire key (rapid left click)", "Keyboard shortcut", "Media key", "Macro", "Polling rate switch", "DPI lock", "Disabled" };
    static readonly int[] DpiLockValues = { 100, 200, 400, 600, 800, 1000, 1200, 1600, 2000, 2400 };

    void EditButton(int s)
    {
        if (mem == null) { Status("Read the mouse first.", true); return; }
        int a = Btn.SlotAddr(s); byte t = mem[a], x = mem[a + 1], y = mem[a + 2];
        using (var f = Dialog("Button: " + Btn.Names[s], 460, 380))
        {
            f.Controls.Add(SmallLabel("Function", 20, 18));
            var kind = Combo(new Point(20, 40), 420, FuncKinds, Enumerable.Range(0, FuncKinds.Length).ToArray());
            f.Controls.Add(kind);
            var detail = new Panel { Location = new Point(0, 84), Size = new Size(460, 230), BackColor = CardBg };
            f.Controls.Add(detail);

            // state for the detail panels
            int comboMods = 0, comboKey = 0;
            if (t == 5 && comboData[s] != null && comboData[s][0] > 0 && comboData[s][0] <= 6)
                for (int i = 0; i < comboData[s][0]; i++) { int o = 1 + 3 * i; if ((comboData[s][o] & 0x80) == 0) continue; int k = comboData[s][o] & 0xF; if (k == 0) comboMods |= comboData[s][o + 1]; else if (k == 1) comboKey = comboData[s][o + 1]; }
            var mc = t == 6 ? Btn.ParseMacro(macroData[s]) : null;
            string macroName = mc != null ? mc.Item1 : "Macro " + (Array.IndexOf(Btn.Order, s) + 1);   // numbered like the rows
            var macroEv = mc != null ? mc.Item2 : new List<Btn.MacroEvent>();
            int macroRepeat = t == 6 ? y : 1;

            Func<byte[]> build = null; Func<string> label = null; Func<byte[]> data = null; int dataAddr = 0;
            Action<int> show = k =>
            {
                detail.Controls.Clear(); data = null;
                switch (k)
                {
                    case 0:
                    {
                        detail.Controls.Add(SmallLabel("Acts as", 20, 0));
                        var c = Combo(new Point(20, 22), 220, Btn.MouseNames, Btn.MouseCodes.Select(v => (int)v).ToArray());
                        SetCombo(c, t == 1 ? x : Btn.MouseCodes[0]); detail.Controls.Add(c);
                        build = () => Btn.Slot(1, (byte)GetCombo(c), 0); label = () => Btn.MouseNames[c.SelectedIndex];
                        break;
                    }
                    case 1:
                    {
                        detail.Controls.Add(SmallLabel("Does", 20, 0));
                        var c = Combo(new Point(20, 22), 220, new[] { "DPI loop (next stage)", "DPI up", "DPI down" }, new[] { 1, 2, 3 });
                        SetCombo(c, t == 2 && x >= 1 && x <= 3 ? x : 1); detail.Controls.Add(c);
                        build = () => Btn.Slot(2, (byte)GetCombo(c), 0); label = () => (string)c.SelectedItem;
                        break;
                    }
                    case 2:
                    {
                        detail.Controls.Add(SmallLabel("Scrolls", 20, 0));
                        var c = Combo(new Point(20, 22), 220, new[] { "Up", "Down", "Left", "Right" }, new[] { 0x0B01, 0x0B02, 0x0301, 0x0302 });
                        SetCombo(c, (t == 0x0B || t == 3) ? (t << 8) | x : 0x0B01); detail.Controls.Add(c);
                        build = () => { int v = GetCombo(c); return Btn.Slot((byte)(v >> 8), (byte)v, 0); }; label = () => "Scroll " + ((string)c.SelectedItem).ToLower();
                        break;
                    }
                    case 3:
                    {
                        detail.Controls.Add(SmallLabel("Clicks", 20, 0));
                        var times = Combo(new Point(20, 22), 180, new[] { "While held", "1 time", "2 times", "3 times" }, new[] { 0, 1, 2, 3 });
                        detail.Controls.Add(SmallLabel("Every", 220, 0));
                        var iv = Combo(new Point(220, 22), 180, new[] { "10 ms", "20 ms", "30 ms", "50 ms", "75 ms", "100 ms", "150 ms", "200 ms", "255 ms" }, new[] { 10, 20, 30, 50, 75, 100, 150, 200, 255 });
                        SetCombo(times, t == 4 && y <= 3 ? y : 3); SetCombo(iv, t == 4 && x >= 10 ? x : 10);
                        detail.Controls.Add(times); detail.Controls.Add(iv);
                        build = () => Btn.Slot(4, (byte)GetCombo(iv), (byte)GetCombo(times)); label = () => "Fire key";
                        break;
                    }
                    case 4:
                    {
                        detail.Controls.Add(SmallLabel("Click the box and press the shortcut (for example Ctrl+C)", 20, 0));
                        var kb = new KeyBox(); Field(detail, kb, 20, 24, 420, 34);
                        Action upd = () => kb.Text = comboKey == 0 ? "" : (comboMods != 0 ? Btn.ModName(comboMods) + "+" : "") + Btn.Keys.HidName(comboKey);
                        upd();
                        kb.KeyDown += (sn, e) =>
                        {
                            e.Handled = true; e.SuppressKeyPress = true;
                            if (Btn.Keys.ModBit(e.KeyCode) != 0) return;
                            int hid = Btn.Keys.Hid(e.KeyCode); if (hid == 0) return;
                            comboMods = (e.Control ? 1 : 0) | (e.Shift ? 2 : 0) | (e.Alt ? 4 : 0) | ((GetKeyState(0x5B) < 0 || GetKeyState(0x5C) < 0) ? 8 : 0);
                            comboKey = hid; upd();
                        };
                        detail.Controls.Add(Desc("One key, with any of Ctrl, Shift, Alt and Win.", 20, 66, 420));
                        build = () => comboKey == 0 ? null : Btn.Slot(5, 0, 0);
                        data = () => Btn.ComboBlock(comboMods, comboKey); dataAddr = Btn.ComboAddr(s);
                        label = () => kb.Text;
                        break;
                    }
                    case 5:
                    {
                        detail.Controls.Add(SmallLabel("Key", 20, 0));
                        var c = Combo(new Point(20, 22), 260, Btn.MediaNames, Enumerable.Range(0, Btn.MediaNames.Length).ToArray());
                        int cur = 0; string d = t == 5 ? Btn.DescribeCombo(comboData[s]) : null; if (d != null && Array.IndexOf(Btn.MediaNames, d) >= 0) cur = Array.IndexOf(Btn.MediaNames, d);
                        SetCombo(c, cur); detail.Controls.Add(c);
                        build = () => Btn.Slot(5, 0, 0);
                        data = () => Btn.MediaBlock(Btn.MediaCodes[GetCombo(c)]); dataAddr = Btn.ComboAddr(s);
                        label = () => (string)c.SelectedItem;
                        break;
                    }
                    case 6:
                    {
                        var sum = new Label { AutoSize = true, Location = new Point(20, 4), Font = Ui.Label(9.5f), ForeColor = Ink };
                        Action upd = () => sum.Text = macroEv.Count == 0 ? "No macro recorded yet" : macroName + ": " + macroEv.Count / 2 + " keys, " + macroEv.Count + " steps";
                        upd(); detail.Controls.Add(sum);
                        var ed = Pill("Edit macro", new Point(20, 30), 200);
                        ed.Click += (sn, e) => { if (EditMacro(ref macroName, macroEv)) upd(); };
                        detail.Controls.Add(ed);
                        detail.Controls.Add(SmallLabel("Plays", 20, 80));
                        var rep = Combo(new Point(20, 102), 220, new[] { "Once", "2 times", "3 times", "5 times", "10 times", "While held", "Until pressed again" }, new[] { 1, 2, 3, 5, 10, 0xFE, 0xFF });
                        SetCombo(rep, macroRepeat >= 1 ? macroRepeat : 1); detail.Controls.Add(rep);
                        build = () => macroEv.Count == 0 ? null : Btn.Slot(6, (byte)s, (byte)GetCombo(rep));
                        data = () => Btn.MacroBlock(macroName, macroEv); dataAddr = Btn.MacroAddr(s);
                        label = () => "Macro " + macroName;
                        break;
                    }
                    case 7:
                        detail.Controls.Add(Desc("Each press steps to the next polling rate.", 20, 4, 420));
                        build = () => Btn.Slot(7, 0, 0); label = () => "Polling rate switch";
                        break;
                    case 8:
                    {
                        detail.Controls.Add(SmallLabel("DPI while held", 20, 0));
                        var c = Combo(new Point(20, 22), 180, DpiLockValues.Select(v => v + " DPI").ToArray(), DpiLockValues);
                        int cur = t == 0x0A ? (x + 1) * 10 : 400; SetCombo(c, cur); detail.Controls.Add(c);
                        build = () => Btn.Slot(0x0A, (byte)(GetCombo(c) / 10 - 1), 0); label = () => "DPI lock at " + GetCombo(c);
                        break;
                    }
                    default:
                        detail.Controls.Add(Desc("The button does nothing.", 20, 4, 420));
                        build = () => Btn.Slot(0, 0, 0); label = () => "Disabled";
                        break;
                }
            };
            int start = t == 1 ? 0 : t == 2 ? 1 : (t == 3 || t == 0x0B) ? 2 : t == 4 ? 3 : t == 6 ? 6 : t == 7 ? 7 : t == 0x0A ? 8 : t == 0 ? 9
                      : t == 5 ? (Array.IndexOf(Btn.MediaNames, Btn.DescribeCombo(comboData[s]) ?? "") >= 0 ? 5 : 4) : 0;
            SetCombo(kind, start); show(start);
            kind.SelectedIndexChanged += (sn, e) => show(GetCombo(kind));

            var save = Pill("Save to mouse", new Point(20, 326), 150, true);
            var cancel = Pill("Cancel", new Point(180, 326), 100);
            save.Click += (sn, e) =>
            {
                var slot = build();
                if (slot == null) { Status(GetCombo(kind) == 6 ? "Record a macro first." : "Press a shortcut first.", true); return; }
                if (SaveButton(s, slot, dataAddr, data != null ? data() : null, label())) f.DialogResult = DialogResult.OK;
            };
            cancel.Click += (sn, e) => f.DialogResult = DialogResult.Cancel;
            f.Controls.AddRange(new Control[] { save, cancel });
            f.CancelButton = cancel;
            f.ShowDialog(this);
        }
    }

    [DllImport("user32.dll")] static extern short GetKeyState(int vk);

    // Records a macro: key presses and releases with the time between them (or a fixed delay).
    bool EditMacro(ref string name, List<Btn.MacroEvent> events)
    {
        var ev = events.Select(e => new Btn.MacroEvent { Down = e.Down, Kind = e.Kind, Code = e.Code, Delay = e.Delay }).ToList();
        using (var f = Dialog("Macro", 460, 520))
        {
            f.Controls.Add(SmallLabel("Name", 20, 16));
            var nm = new TextBox { Text = name, MaxLength = 30 };
            Field(f, nm, 20, 38, 420, 32);
            var list = new ListBox { Location = new Point(20, 84), Size = new Size(260, 330), BackColor = Lowest, ForeColor = Ink, BorderStyle = BorderStyle.None, Font = Ui.Mono(9.5f), IntegralHeight = false };
            list.HandleCreated += (s, e) => { try { SetWindowTheme(list.Handle, "DarkMode_Explorer", null); } catch { } };   // dark scroll bar
            f.Controls.Add(list);
            var info = new Label { AutoSize = true, Location = new Point(20, 420), ForeColor = Grey, Font = Ui.Body(9f) };
            f.Controls.Add(info);
            Action refresh = () =>
            {
                list.BeginUpdate(); list.Items.Clear();
                foreach (var e in ev)
                {
                    string k = e.Kind == 0 ? Btn.ModName(e.Code) : Btn.Keys.HidName(e.Code);
                    list.Items.Add((e.Down ? "Press " : "Release ") + k);
                    if (e.Delay > 0) list.Items.Add("   " + e.Delay + " ms");
                }
                list.EndUpdate();
                if (list.Items.Count > 0) list.TopIndex = list.Items.Count - 1;
                info.Text = ev.Count + " of " + Btn.MaxMacroEvents + " steps (each press and each release is a step)";
            };
            refresh();

            var fixedDelay = new RadioButton { Text = "Fixed delay", Location = new Point(300, 84), AutoSize = true, ForeColor = Ink, Checked = true };
            var realDelay = new RadioButton { Text = "Record real delays", Location = new Point(300, 150), AutoSize = true, ForeColor = Ink };
            var delayBox = Combo(new Point(300, 108), 140, new[] { "10 ms", "20 ms", "50 ms", "100 ms", "200 ms" }, new[] { 10, 20, 50, 100, 200 });
            SetCombo(delayBox, 10);
            f.Controls.AddRange(new Control[] { fixedDelay, realDelay, delayBox });

            var rec = Pill("Start recording", new Point(300, 196), 140, true);
            var undo = Pill("Remove last", new Point(300, 240), 140);
            var clear = Pill("Clear", new Point(300, 284), 140);
            var catcher = new KeyBox { Location = new Point(-200, -200), Size = new Size(10, 10) };   // off-screen key target
            f.Controls.AddRange(new Control[] { rec, undo, clear, catcher });
            f.Controls.Add(Desc("While recording, every key you press is added. Click Stop (or anywhere) to finish.", 300, 330, 140));

            bool recording = false; var sw = new Stopwatch(); var held = new HashSet<int>();
            Action<bool, Keys> add = (down, k) =>
            {
                int mb = Btn.Keys.ModBit(k), hid = Btn.Keys.Hid(k);
                if (mb == 0 && hid == 0) return;
                int code = mb != 0 ? mb : hid, id = (mb != 0 ? 0x100 : 0) | code;
                if (down) { if (!held.Add(id)) return; } else if (!held.Remove(id)) return;   // skip key auto-repeat
                if (ev.Count >= Btn.MaxMacroEvents) { info.Text = "A macro can hold " + Btn.MaxMacroEvents + " steps."; return; }
                if (ev.Count > 0) ev[ev.Count - 1].Delay = realDelay.Checked ? (int)Math.Min(65535, Math.Max(1, sw.ElapsedMilliseconds)) : GetCombo(delayBox);
                sw.Restart();
                ev.Add(new Btn.MacroEvent { Down = down, Kind = mb != 0 ? 0 : 1, Code = code, Delay = 0 });
                refresh();
            };
            catcher.KeyDown += (s, e) => { e.Handled = true; e.SuppressKeyPress = true; if (recording) add(true, e.KeyCode); };
            catcher.KeyUp += (s, e) => { e.Handled = true; if (recording) add(false, e.KeyCode); };
            // Keys reach the hidden box only while it has focus, so clicking anything (Stop included)
            // ends the recording. The click on Stop that caused it must not start a new one.
            int stoppedAt = 0;
            Action stop = () => { recording = false; held.Clear(); rec.Text = "Start recording"; stoppedAt = Environment.TickCount; };
            catcher.LostFocus += (s, e) => { if (recording) stop(); };
            rec.Click += (s, e) =>
            {
                if (recording) { stop(); return; }
                if (Environment.TickCount - stoppedAt < 700) return;   // this click is the one that stopped it
                recording = true; held.Clear();
                rec.Text = "Stop recording";
                sw.Restart(); catcher.Focus();
            };
            undo.Click += (s, e) => { if (ev.Count > 0) { ev.RemoveAt(ev.Count - 1); if (ev.Count > 0) ev[ev.Count - 1].Delay = 0; refresh(); } };
            clear.Click += (s, e) => { ev.Clear(); refresh(); };

            var ok = Pill("OK", new Point(20, 466), 120, true);
            var cancel = Pill("Cancel", new Point(150, 466), 100);
            ok.Click += (s, e) =>
            {
                if (recording) { recording = false; rec.Text = "Start recording"; }
                // A key still held at the end gets its release added, so nothing stays stuck down.
                foreach (var e2 in ev.ToList().Where(x => x.Down))
                {
                    int downs = ev.Count(x => x.Down && x.Kind == e2.Kind && x.Code == e2.Code), ups = ev.Count(x => !x.Down && x.Kind == e2.Kind && x.Code == e2.Code);
                    if (downs > ups && ev.Count < Btn.MaxMacroEvents) ev.Add(new Btn.MacroEvent { Down = false, Kind = e2.Kind, Code = e2.Code });
                }
                if (ev.Count > 0) ev[ev.Count - 1].Delay = 0;
                string n = new string(nm.Text.Trim().Where(ch => ch >= 32 && ch < 127).ToArray());
                if (n == "") { nm.Focus(); return; }
                f.Tag = n; f.DialogResult = DialogResult.OK;
            };
            cancel.Click += (s, e) => { recording = false; f.DialogResult = DialogResult.Cancel; };
            f.Controls.AddRange(new Control[] { ok, cancel });
            if (f.ShowDialog(this) != DialogResult.OK) return false;
            name = (string)f.Tag;
            events.Clear(); events.AddRange(ev);
            return true;
        }
    }

    // ---- factory reset: the settings image Redragon's app wrote with its Restore button (dumps\buttons) ----
    const string FactoryImage =
        "015405500154005500550154272700074F4F00B79F9F0017EFEF00773F3F44937F7F88CF7F7F88CF7F7F88CFFF0000560000FF5600FF005600FFFF57FF00FF57FF00FF5700FFFF57FFFFFF58" +
        "025380D503520154FF00FF57005580D5035200550101005301020052010400500108004C011000440201005202010052000000550700004E020200510203005000000055000000550000005500" +
        "0000550000005501FF00FF07044B0154084D015412430055005500550055064F01540A4B00550055";

    void FactoryReset()
    {
        var img = Enumerable.Range(0, FactoryImage.Length / 2).Select(i => Convert.ToByte(FactoryImage.Substring(2 * i, 2), 16)).ToArray();
        if (img.Length != Map.Size) { Status("Internal error: factory image is the wrong size.", true); return; }
        if (MessageBox.Show(this, "Reset every setting and button to factory defaults?\n\nDPI stages, polling rate (1000 Hz), sensor settings, debounce, sleep time and all buttons go back to how the mouse came. Your current settings are backed up first, so you can restore them on this page.",
                            "Factory reset", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK) return;
        if (!ConfirmDiscard("resetting")) return;
        string undo = null;
        bool ok = Do("Factory reset", m =>
        {
            mem = m.ReadFlash(0, Map.Size);
            undo = SaveBackup("before-factory-reset", BackupFile.Read(m, mem));
            for (int a = 0; a < Map.Size; a += 10)
            {
                var want = img.Skip(a).Take(Math.Min(10, Map.Size - a)).ToArray();
                if (!want.SequenceEqual(mem.Skip(a).Take(want.Length))) m.WriteFlash(a, want);
            }
            mem = m.ReadFlash(0, Map.Size);
            ReadBlocks(m);
        });
        if (!ok) UndoHint(undo);
        if (ok) { ShowMem(); SetDirty(false); ShowButtons(); Status("Factory settings written and verified. Your previous settings are saved as " + System.IO.Path.GetFileName(undo) + "."); }
    }

    // ---- quick presets: write a group of settings in one click ----
    class Preset { public string Name; public int Rate, Mode, HighPerf, MotionSync, Sleep; }   // Rate: a rate code, or -1 = leave as is

    static readonly Preset[] DefaultPresets = {
        new Preset { Name = "Battery saver", Rate = 0x01, Mode = 0, HighPerf = 0, MotionSync = 1, Sleep = 6 },
        new Preset { Name = "Balanced",      Rate = 0x10, Mode = 0, HighPerf = 0, MotionSync = 1, Sleep = 6 },
        new Preset { Name = "Performance",   Rate = 0x20, Mode = 1, HighPerf = 0, MotionSync = 0, Sleep = 18 } };

    readonly Button[] presetButtons = new Button[3];
    readonly ToolTip presetTips = new ToolTip();

    // settings.ini: preset1=Name|rate|mode|highPerf|motionSync|sleep (rate -1 = leave unchanged)
    Preset LoadPreset(int i)
    {
        var d = DefaultPresets[i];
        string v;
        if (cfg.TryGetValue("preset" + (i + 1), out v))
        {
            var f = v.Split('|');
            int r, mo, hp, ms, sl;
            if (f.Length == 6 && f[0].Trim() != "" && int.TryParse(f[1], out r) && int.TryParse(f[2], out mo) && int.TryParse(f[3], out hp)
                && int.TryParse(f[4], out ms) && int.TryParse(f[5], out sl)
                && (r == -1 || Array.IndexOf(Map.RateCodes, (byte)r) >= 0) && mo >= 0 && mo <= 1 && hp >= 0 && hp <= 1 && ms >= 0 && ms <= 1 && sl > 0 && sl <= 250)
                return new Preset { Name = f[0].Trim(), Rate = r, Mode = mo, HighPerf = hp, MotionSync = ms, Sleep = sl };
        }
        return new Preset { Name = d.Name, Rate = d.Rate, Mode = d.Mode, HighPerf = d.HighPerf, MotionSync = d.MotionSync, Sleep = d.Sleep };
    }

    void SavePreset(int i, Preset p)
    {
        if (p == null) cfg.Remove("preset" + (i + 1));
        else cfg["preset" + (i + 1)] = string.Join("|", p.Name.Replace("|", "/"), p.Rate, p.Mode, p.HighPerf, p.MotionSync, p.Sleep);
        SaveCfg();
        ShowPreset(i);
    }

    static string Describe(Preset p)
    {
        return (p.Rate < 0 ? "rate unchanged" : Map.RateName((byte)p.Rate)) + ", " + (p.Mode == 1 ? "HP" : "LP") + " mode, high performance " + (p.HighPerf == 1 ? "on" : "off")
            + ", motion sync " + (p.MotionSync == 1 ? "on" : "off") + ", sleep after " + (p.Sleep % 6 == 0 ? (p.Sleep / 6) + " min" : (p.Sleep * 10) + " s");
    }

    void ShowPreset(int i)
    {
        var p = LoadPreset(i);
        presetButtons[i].Text = p.Name;
        ((RButton)presetButtons[i]).Sub = (p.Rate < 0 ? "Keeps rate" : Map.RateName((byte)p.Rate)) + ", " + (p.Mode == 1 ? "HP" : "LP");
        MarkPresets();
        presetTips.SetToolTip(presetButtons[i], Describe(p));
    }

    // Red border on the preset whose settings are all on the mouse now.
    void MarkPresets()
    {
        for (int i = 0; i < presetButtons.Length; i++)
        {
            var b = (RButton)presetButtons[i];
            if (b == null) continue;
            var p = LoadPreset(i);
            bool on = mem != null && (p.Rate < 0 || mem[Map.Rate] == p.Rate) && mem[Map.Mode] == p.Mode && mem[Map.HighPerf] == p.HighPerf
                      && mem[Map.MotionSync] == p.MotionSync && mem[Map.Sleep] == p.Sleep;
            b.FlatAppearance.BorderColor = on ? Red : Line; b.Edge = on ? 2f : 1f;
            b.Invalidate();
        }
    }

    // The gear: a small dialog to change one preset.
    void EditPreset(int i)
    {
        var p = LoadPreset(i);
        using (var f = new Form { Text = "Preset " + (i + 1), FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false,
                                  ShowInTaskbar = false, StartPosition = FormStartPosition.CenterParent, BackColor = CardBg, ForeColor = Ink,
                                  ClientSize = new Size(380, 410), Font = Ui.Body(9f) })
        {
            f.HandleCreated += (s, e) => DarkTitle(f.Handle);
            int y = 18;
            f.Controls.Add(SmallLabel("Name", 20, y));
            var name = new TextBox { Text = p.Name, MaxLength = 20 };
            Field(f, name, 20, y + 22, 340, 32);
            y += 66;
            var rateNames = new List<string> { "Leave unchanged" }; rateNames.AddRange(Map.Rates.Select(r => r + " Hz"));
            var rateVals = new List<int> { -1 }; rateVals.AddRange(Map.RateCodes.Select(c => (int)c));
            f.Controls.Add(SmallLabel("Polling rate", 20, y));
            var rate = Combo(new Point(20, y + 22), 160, rateNames.ToArray(), rateVals.ToArray());
            f.Controls.Add(SmallLabel("Sensor mode", 200, y));
            var mode = Combo(new Point(200, y + 22), 160, new[] { "LP", "HP" }, new[] { 0, 1 });
            y += 62;
            f.Controls.Add(SmallLabel("High performance mode", 20, y));
            var hp = Combo(new Point(20, y + 22), 160, new[] { "Off", "On" }, new[] { 0, 1 });
            f.Controls.Add(SmallLabel("Motion sync", 200, y));
            var ms = Combo(new Point(200, y + 22), 160, new[] { "Off", "On" }, new[] { 0, 1 });
            y += 62;
            f.Controls.Add(SmallLabel("Sleep after", 20, y));
            var sl = Combo(new Point(20, y + 22), 160, new[] { "1 min", "2 min", "3 min", "5 min", "10 min" }, new[] { 6, 12, 18, 30, 60 });
            foreach (var c in new[] { rate, mode, hp, ms, sl }) f.Controls.Add(c);
            SetCombo(rate, p.Rate); SetCombo(mode, p.Mode); SetCombo(hp, p.HighPerf); SetCombo(ms, p.MotionSync); SetCombo(sl, p.Sleep);
            y += 66;
            bool auto = cfg.ContainsKey("autoRate") && cfg["autoRate"] == "1";
            f.Controls.Add(Desc(auto ? "Auto rate is on, so it will set its own rate again within a minute. Choose \"Leave unchanged\" to let auto rate handle the rate."
                                     : "DPI, LOD, debounce, ripple and angle snap are not changed by presets.", 20, y, 340));
            var save = Pill("Save", new Point(20, 352), 110, true);
            var cancel = Pill("Cancel", new Point(140, 352), 100);
            var reset = Pill("Default", new Point(250, 352), 110);
            save.Click += (s, e) =>
            {
                string n = name.Text.Trim();
                if (n == "") { name.Focus(); return; }
                SavePreset(i, new Preset { Name = n, Rate = GetCombo(rate), Mode = GetCombo(mode), HighPerf = GetCombo(hp), MotionSync = GetCombo(ms), Sleep = GetCombo(sl) });
                Status("Preset " + (i + 1) + " saved: " + n + " - " + Describe(LoadPreset(i)) + ".");
                f.DialogResult = DialogResult.OK;
            };
            cancel.Click += (s, e) => f.DialogResult = DialogResult.Cancel;
            reset.Click += (s, e) =>
            {
                var d = DefaultPresets[i];
                name.Text = d.Name; SetCombo(rate, d.Rate); SetCombo(mode, d.Mode); SetCombo(hp, d.HighPerf); SetCombo(ms, d.MotionSync); SetCombo(sl, d.Sleep);
            };
            f.Controls.AddRange(new Control[] { save, cancel, reset });
            f.AcceptButton = save; f.CancelButton = cancel;
            f.ShowDialog(this);
        }
    }

    void ApplyPreset(Preset p)
    {
        if (!ConfirmDiscard("applying the preset")) return;
        var w = new List<KeyValuePair<int, int>> {
            new KeyValuePair<int, int>(Map.Mode, p.Mode), new KeyValuePair<int, int>(Map.HighPerf, p.HighPerf),
            new KeyValuePair<int, int>(Map.MotionSync, p.MotionSync), new KeyValuePair<int, int>(Map.Sleep, p.Sleep) };
        if (p.Rate >= 0) w.Add(new KeyValuePair<int, int>(Map.Rate, p.Rate));
        bool ok = Do("Applying the preset", m =>
        {
            var now = m.ReadFlash(0, Map.Size);
            foreach (var kv in w)
                if (now[kv.Key] != kv.Value || !Map.PairOk(now, kv.Key)) m.WriteFlash(kv.Key, Map.Pair(kv.Value));
            mem = m.ReadFlash(0, Map.Size);
        });
        if (ok) { ShowMem(); SetDirty(false); peak = 0; Status(p.Name + " preset applied and verified: " + Describe(p) + "."); }
    }

    void ShowMem()
    {
        suppressDirty = true;
        try { ShowMemCore(); } finally { suppressDirty = false; }
        MarkPresets();
        RateKnown(mem[Map.Rate]);   // reads, presets, saves and restores all come through here
    }

    void ShowMemCore()
    {
        for (int i = 0; i < rateButtons.Count; i++)
        {
            RateStyle(rateButtons[i], mem[Map.Rate] == Map.RateCodes[i]);
        }
        for (int i = 0; i < Map.Levels; i++) { dpiVals[i] = Math.Max(Map.MinDpi, Math.Min(Map.MaxDpi, Map.DecodeDpi(mem, i))); colors[i] = Map.DecodeColor(mem, i); }
        stages = Math.Max(1, Math.Min(8, (int)mem[Map.LevelCount]));
        inUse = Math.Min(mem[Map.CurrentLevel], stages - 1);
        stageCount.SelectedIndex = stages - 1;
        PickStage(inUse);
        ShowSensor();
    }

    void SetRate(int idx)
    {
        byte code = Map.RateCodes[idx];
        if (Do("Setting the polling rate", m =>
        {
            if (mem == null) mem = m.ReadFlash(0, Map.Size);
            m.WriteFlash(Map.Rate, Map.Pair(code));
        }))
        {
            mem[Map.Rate] = code; mem[Map.Rate + 1] = (byte)(0x55 - code);
            for (int i = 0; i < rateButtons.Count; i++) RateStyle(rateButtons[i], i == idx);
            peak = 0; RateKnown(code); MarkPresets();
            modeBox.Enabled = !HighRate(code); modeNote.Visible = !modeBox.Enabled;
            Status("Polling rate set to " + Map.Rates[idx] + " Hz and verified on the mouse."
                + (CfgInt("autoRate", 0) == 1 ? " Auto rate is on, so it will change this again within a minute." : ""), CfgInt("autoRate", 0) == 1);
        }
    }

    void PickColor(int i)
    {
        using (var d = new ColorDialog { Color = colors[i], FullOpen = true })
            if (d.ShowDialog(this) == DialogResult.OK) { colors[i] = d.Color; LayoutCards(); MarkDirty(); }
    }

    void ApplyDpi()
    {
        if (mem == null) { LoadAll(); if (mem == null) return; }
        int n = stages, cur = inUse < n ? inUse : 0;
        var table = new List<byte>(); var cols = new List<byte>();
        for (int i = 0; i < Map.Levels; i++)
        {
            // A stage you didn't change keeps the exact bytes it has.
            bool same = Map.DpiOk(mem, i) && Map.DecodeDpi(mem, i) == dpiVals[i];
            table.AddRange(same ? mem.Skip(Map.DpiTable + 4 * i).Take(4) : Map.EncodeDpi(Map.SnapDpi(dpiVals[i])));
            cols.AddRange(Map.EncodeColor(colors[i]));
        }
        var sensor = SensorWrites();
        int writes = 0;
        bool ok = Do("Saving settings", m =>
        {
            // Compare against what's on the mouse right now, not what was read when the window
            // opened, and write only what differs (saves needless writes to the mouse's memory).
            var now = m.ReadFlash(0, Map.Size);
            if (!table.SequenceEqual(now.Skip(Map.DpiTable).Take(32))) { m.WriteRange(Map.DpiTable, table.ToArray()); writes++; }
            if (!cols.SequenceEqual(now.Skip(Map.DpiColors).Take(32))) { m.WriteRange(Map.DpiColors, cols.ToArray()); writes++; }
            sensor.Insert(0, new KeyValuePair<int, int>(Map.LevelCount, n));
            sensor.Insert(1, new KeyValuePair<int, int>(Map.CurrentLevel, cur));
            foreach (var kv in sensor)
                if (now[kv.Key] != kv.Value || !Map.PairOk(now, kv.Key)) { m.WriteFlash(kv.Key, Map.Pair(kv.Value)); writes++; }
            mem = m.ReadFlash(0, Map.Size);
        });
        if (ok)
        {
            ShowMem(); SetDirty(false);
            Status(writes == 0 ? "Nothing to save: the mouse already has these settings."
                : string.Format("Saved and verified ({0} change{1}). Stage {2} ({3} DPI) is in use.", writes, writes == 1 ? "" : "s", cur + 1, Map.DecodeDpi(mem, cur)));
        }
    }

    // Settings plus the contents of the macros and shortcuts in use, read in the same conversation.
    string SaveBackup(string tag, BackupFile b)
    {
        Directory.CreateDirectory(backupDir);
        var f = System.IO.Path.Combine(backupDir, string.Format("m933-{0:yyyyMMdd-HHmmss}-{1}.bin", DateTime.Now, tag));
        File.WriteAllBytes(f, b.ToBytes());
        ShowLastBackup();
        return f;
    }

    // A restore or reset that stopped partway: the mouse may have part of the new settings, so name the way back.
    void UndoHint(string undo) { if (undo != null) Status(status.Text + " To go back, restore " + System.IO.Path.GetFileName(undo) + ".", true); }

    void Backup()
    {
        BackupFile b = null;
        if (!Do("Reading the mouse", m => b = BackupFile.Read(m, m.ReadFlash(0, Map.Size)))) return;
        Status("Saved " + SaveBackup("manual", b));
    }

    void Restore()
    {
        using (var d = new OpenFileDialog { InitialDirectory = backupDir, Filter = "M933 backup (*.bin)|*.bin" })
        {
            if (d.ShowDialog(this) != DialogResult.OK) return;
            BackupFile file;
            try { file = BackupFile.Parse(File.ReadAllBytes(d.FileName)); } catch (Exception ex) { Status(ex.Message, true); return; }
            string note = file.MissingContents ? "\n\nThis is an older backup without macro and shortcut contents. Buttons set to one will use whatever is stored on the mouse now." : "";
            if (MessageBox.Show(this, "Write this backup to the mouse?\n\n" + System.IO.Path.GetFileName(d.FileName) + note, "Restore", MessageBoxButtons.OKCancel) != DialogResult.OK) return;
            string undo = null;
            bool ok = Do("Restoring", m =>
            {
                mem = m.ReadFlash(0, Map.Size);
                var before = BackupFile.Read(m, mem);
                // The restore can also overwrite macros no button uses now: keep those in the undo file too.
                if (file.Blocks != null)
                    foreach (var b in file.Blocks)
                    {
                        int i = before.Blocks.FindIndex(x => x.Key == b.Key);
                        if (i >= 0 && before.Blocks[i].Value.Length >= b.Value.Length) continue;
                        if (i >= 0) before.Blocks.RemoveAt(i);
                        before.Blocks.Add(new KeyValuePair<int, byte[]>(b.Key, m.ReadFlash(b.Key, b.Value.Length)));
                    }
                undo = SaveBackup("before-restore", before);   // so the restore itself can be undone
                file.WriteTo(m, mem);
                mem = m.ReadFlash(0, Map.Size); ReadBlocks(m);
            });
            if (!ok) UndoHint(undo);
            if (ok) { ShowMem(); SetDirty(false); ShowButtons(); Status("Restored " + System.IO.Path.GetFileName(d.FileName) + " and verified. Previous settings saved as " + System.IO.Path.GetFileName(undo) + "."); }
        }
    }

    // ---- live polling rate meter (raw input, this window focused) ----
    int count; long windowStart = Stopwatch.GetTimestamp(); double peak;
    // Report times in the current 0.25 s window, for the median gap.
    readonly long[] stamps = new long[16384]; int nStamps;
    readonly double[] gapSum = new double[4]; readonly int[] gapN = new int[4]; int gapIdx;
    void Stamp() { count++; if (nStamps < stamps.Length) stamps[nStamps++] = Stopwatch.GetTimestamp(); }
    readonly Dictionary<IntPtr, bool> isOurs = new Dictionary<IntPtr, bool>();

    // Window, taskbar and tray icon: redragon.ico if it is next to the exe (the installer copies it), else the built-in m933.ico.
    // That file holds one 256 px PNG, which .NET 4 can't draw at small sizes itself, so it is scaled here.
    static Bitmap dragon;
    static Icon AppIcon(int size)
    {
        try
        {
            if (dragon == null)
            {
                var f = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(typeof(MainForm).Assembly.Location), "redragon.ico");
                var b = File.ReadAllBytes(f);
                int n = BitConverter.ToUInt16(b, 4), best = -1, bestW = 0;
                for (int i = 0; i < n; i++)
                {
                    int e = 6 + 16 * i, w = b[e] == 0 ? 256 : b[e], off = BitConverter.ToInt32(b, e + 12);
                    if (off + 8 <= b.Length && b[off] == 0x89 && b[off + 1] == 0x50 && w > bestW) { best = i; bestW = w; }
                }
                if (best < 0) return new Icon(f, size, size);   // ordinary (non-PNG) icon file
                int len = BitConverter.ToInt32(b, 6 + 16 * best + 8), o = BitConverter.ToInt32(b, 6 + 16 * best + 12);
                using (var ms = new MemoryStream(b, o, len)) using (var im = Image.FromStream(ms)) dragon = new Bitmap(im);
            }
            using (var bmp = new Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
            {
                using (var g = Graphics.FromImage(bmp))
                {
                    g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                    g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
                    // Fill the square: trim the empty margin, keep the aspect ratio, centre it.
                    var r = Opaque(dragon);
                    float k = Math.Min(size / (float)r.Width, size / (float)r.Height);
                    float w = r.Width * k, h = r.Height * k;
                    g.DrawImage(dragon, new RectangleF((size - w) / 2, (size - h) / 2, w, h), r, GraphicsUnit.Pixel);
                }
                return Icon.FromHandle(bmp.GetHicon());
            }
        }
        catch { return BuiltInIcon(size); }
    }
    static Icon BuiltInIcon(int size)
    {
        try { using (var s = typeof(MainForm).Assembly.GetManifestResourceStream("m933.ico")) return s == null ? null : new Icon(s, size, size); }
        catch { return null; }
    }
    static Rectangle opaque;
    static Rectangle Opaque(Bitmap b)
    {
        if (opaque.Width > 0) return opaque;
        int x0 = b.Width, y0 = b.Height, x1 = -1, y1 = -1;
        for (int y = 0; y < b.Height; y++) for (int x = 0; x < b.Width; x++)
            if (b.GetPixel(x, y).A > 16) { if (x < x0) x0 = x; if (x > x1) x1 = x; if (y < y0) y0 = y; if (y > y1) y1 = y; }
        return opaque = x1 < 0 ? new Rectangle(0, 0, b.Width, b.Height) : Rectangle.FromLTRB(x0, y0, x1 + 1, y1 + 1);
    }
    [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, IntPtr l);

    // Black title bar and window border (Windows 11; older Windows ignores these and keeps its own).
    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)] static extern int SetWindowTheme(IntPtr hwnd, string app, string ids);
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
    void DarkTitleBar() { DarkTitle(Handle); }
    static void DarkTitle(IntPtr h)
    {
        try
        {
            int on = 1, black = 0x000000, white = 0xE4E1E5;   // COLORREF is 0x00BBGGRR
            DwmSetWindowAttribute(h, 20, ref on, 4);      // DWMWA_USE_IMMERSIVE_DARK_MODE
            DwmSetWindowAttribute(h, 35, ref black, 4);   // DWMWA_CAPTION_COLOR
            DwmSetWindowAttribute(h, 34, ref black, 4);   // DWMWA_BORDER_COLOR
            DwmSetWindowAttribute(h, 36, ref white, 4);   // DWMWA_TEXT_COLOR
        }
        catch { }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        DarkTitleBar();
        try { SetWindowTheme(Handle, "DarkMode_Explorer", null); } catch { }   // dark scroll bars, if FitScreen needs them
        // Sharp 16 px title-bar icon (Windows would otherwise shrink the 32 px one).
        var small = AppIcon(16); if (small != null) SendMessage(Handle, 0x0080, IntPtr.Zero, small.Handle);   // WM_SETICON, ICON_SMALL
        rawOn = false;   // a new window has no raw-input registration yet
        ApplyRawInput();
        UpdateMeter();
    }

    // The meter listens to raw mouse input only while the Live test tab is open in a visible
    // window. Everywhere else it's unregistered and its timer is stopped. (It only ever listens;
    // it never sends anything to the mouse.)
    System.Windows.Forms.Timer meterTimer;
    int currentPage;
    public bool MeterOn { get; private set; }
    const uint RIDEV_REMOVE = 0x1;

    void UpdateMeter()
    {
        // Only while you're actually on the Live test: window shown, not minimized, in front, tab open.
        // Otherwise no raw input, no Realtime priority, no CPU use.
        bool on = IsHandleCreated && Visible && WindowState != FormWindowState.Minimized && Form.ActiveForm == this && currentPage == 1;
        if (on == MeterOn) return;
        MeterOn = on;
        ApplyRawInput();
        // Counting the full 8 kHz needs Realtime priority (as Razer's tester does), which Windows
        // only grants to admin. Only while this tab is open; back to normal when leaving it.
        try
        {
            Process.GetCurrentProcess().PriorityClass = on ? (Elevated ? ProcessPriorityClass.RealTime : ProcessPriorityClass.High) : ProcessPriorityClass.Normal;
            Thread.CurrentThread.Priority = on ? ThreadPriority.Highest : ThreadPriority.Normal;
        }
        catch { }
        count = 0; windowStart = Stopwatch.GetTimestamp();
        if (meterTimer != null) meterTimer.Enabled = on;
        if (!on && liveHz != null) liveHz.Text = "0";
    }

    // One raw-mouse registration per process, shared by the Live test meter and the battery
    // watch. INPUTSINK so the battery watch also hears the mouse while the window is hidden in the tray.
    const uint RIDEV_INPUTSINK = 0x100;
    bool rawOn;
    void ApplyRawInput()
    {
        bool want = MeterOn || battArmed;
        if (want == rawOn || !IsHandleCreated) return;
        var rid = new RID { page = 1, usage = 2, flags = want ? RIDEV_INPUTSINK : RIDEV_REMOVE, target = want ? Handle : IntPtr.Zero };
        if (RegisterRawInputDevices(new[] { rid }, 1, (uint)Marshal.SizeOf(typeof(RID)))) rawOn = want;
    }

    bool Ours(IntPtr dev)
    {
        bool v;
        if (isOurs.TryGetValue(dev, out v)) return v;
        uint sz = 512; var sb = new StringBuilder(512);
        GetRawInputDeviceInfo(dev, 0x20000007, sb, ref sz);
        return isOurs[dev] = sb.ToString().IndexOf("VID_3554", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    [DllImport("user32.dll")] static extern uint GetRawInputBuffer(IntPtr data, ref uint size, uint hsize);
    readonly IntPtr rawBuf = Marshal.AllocHGlobal(1 << 16);

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x0219 && rescan != null) { rescan.Stop(); rescan.Start(); }   // WM_DEVICECHANGE
        if (m.Msg == 0x00FF && battArmed && !MeterOn)
        {
            HDR h; uint size = (uint)Marshal.SizeOf(typeof(HDR));
            if (GetRawInputData(m.LParam, 0x10000005, out h, ref size, size) != unchecked((uint)-1) && h.type == 0 && Ours(h.dev)) BattMoved();
            DefWndProc(ref m);
            return;
        }
        if (m.Msg == 0x00FF && MeterOn)
        {
            HDR h; uint size = (uint)Marshal.SizeOf(typeof(HDR));
            bool ours = GetRawInputData(m.LParam, 0x10000005, out h, ref size, size) != unchecked((uint)-1) && h.type == 0 && Ours(h.dev);
            if (ours) { Stamp(); if (battArmed) BattMoved(); }
            // Above ~2 kHz, one message per report falls behind and Windows merges reports:
            // drain everything already queued in one go (this took the count from ~2K to ~5K at 8K).
            while (true)
            {
                uint cb = 1 << 16;
                uint n = GetRawInputBuffer(rawBuf, ref cb, size);
                if (n == 0 || n == unchecked((uint)-1)) break;
                IntPtr p = rawBuf;
                for (uint i = 0; i < n; i++)
                {
                    // RAWINPUTHEADER: dwType @0, dwSize @4, hDevice @8
                    if (Marshal.ReadInt32(p, 0) == 0 && Ours(Marshal.ReadIntPtr(p, 8))) Stamp();
                    p = new IntPtr(p.ToInt64() + ((Marshal.ReadInt32(p, 4) + IntPtr.Size - 1) & ~(IntPtr.Size - 1)));
                }
            }
            // The input flood starves the timer and repaints, so update from here.
            TickMeter();
            DefWndProc(ref m);
            return;
        }
        base.WndProc(ref m);
    }

    void TickMeter()
    {
        long now = Stopwatch.GetTimestamp();
        double secs = (now - windowStart) / (double)Stopwatch.Frequency;
        if (secs < 0.25) return;
        double hz = count / secs;
        count = 0; windowStart = now;
        liveHz.Text = Math.Round(hz).ToString();
        // Average gap between reports while moving = moving time / reports. Windows sometimes hands
        // reports over in small batches (same timestamp), so single gaps jump around, but the total
        // time doesn't. Pauses over 20 ms are left out; smoothed over the last second (4 windows).
        double tick = 1000.0 / Stopwatch.Frequency, sum = 0; int n = 0;
        for (int i = 1; i < nStamps; i++) { double g = (stamps[i] - stamps[i - 1]) * tick; if (g < 20) { sum += g; n++; } }
        nStamps = 0;
        gapSum[gapIdx] = sum; gapN[gapIdx] = n; gapIdx = (gapIdx + 1) % gapSum.Length;
        double tSum = gapSum.Sum(); int tN = gapN.Sum();
        if (tN >= 50 && tSum > 0)
        {
            double avg = tSum / tN;
            liveGap.Text = string.Format("{0:0.000} ms ({1:0} Hz)", avg, 1000 / avg);
            if (liveGap.Visible) liveGap.Refresh();
        }
        if (hz > peak) { peak = hz; livePeak.Text = Math.Round(peak) + " Hz"; }
        bool drawn = chart.Push(hz);
        if (liveHz.Visible) { liveHz.Refresh(); livePeak.Refresh(); if (drawn) chart.Refresh(); }
    }
}

static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        if (args.Length == 0 || args[0] == "--tray")
        {
            // Installed (install-m933.ps1): the app runs as admin through a scheduled task, so a normal
            // launch (shortcut, double-click) hands over to that task: admin, with no prompt.
            if (!MainForm.Elevated && !args.Contains("--here")
                && MainForm.RunTask(args.Length > 0 ? MainForm.AppTask : MainForm.AppOpenTask))
                return 0;
            // One copy only: a second launch opens the window of the one already running.
            bool created;
            using (var single = Shared.Mutex("M933Configurator.Single", true, out created))
            using (var showEvent = Shared.Event("M933Configurator.Show"))
            {
                if (!created || single == null) { if (showEvent != null) showEvent.Set(); return 0; }
                Application.EnableVisualStyles();
                var f = new MainForm { StartHidden = args.Length > 0 };
                var listener = new Thread(() =>
                {
                    while (showEvent.WaitOne())
                        try { f.BeginInvoke((Action)f.ShowFromTray); } catch { }
                }) { IsBackground = true };
                listener.Start();
                Application.Run(f);
            }
            return 0;
        }
        AttachConsole(-1);
        try
        {
            switch (args[0])
            {
                case "list":
                    foreach (var m in Mouse.FindAll())
                        Console.WriteLine("page {0:X4} usage {1:X2} in {2,3} out {3,3} feat {4,3}  {5}",
                            m.Caps.UsagePage, m.Caps.Usage, m.Caps.InputLen, m.Caps.OutputLen, m.Caps.FeatureLen, m.Path);
                    return 0;
                case "dump":
                    {
                        int len = args.Length > 2 ? Convert.ToInt32(args[2], 16) : Map.Size;
                        string file = args.Length > 1 ? args[1] : "flash-backup.bin";
                        using (var m = Mouse.Open())
                        {
                            var data = m.ReadFlash(0, len);
                            File.WriteAllBytes(file, data);
                            for (int i = 0; i < data.Length; i += 16)
                                Console.WriteLine("{0:X4}: {1}", i, Mouse.Hex(data.Skip(i).Take(16).ToArray()));
                            Console.WriteLine("Saved {0} bytes to {1}", data.Length, System.IO.Path.GetFullPath(file));
                        }
                        return 0;
                    }
                case "rate":
                    using (var m = Mouse.Open())
                    {
                        var b = m.ReadFlash(0, 2);
                        Console.WriteLine("Polling rate stored on the mouse: {0}", Map.RateName(b[0]));
                        if (args.Length < 2) return 0;
                        int i = Array.IndexOf(Map.Rates, int.Parse(args[1]));
                        if (i < 0) throw new Exception("Rate must be one of " + string.Join(", ", Map.Rates));
                        m.WriteFlash(0, Map.Pair(Map.RateCodes[i]));
                        Console.WriteLine("Set to {0} and verified.", Map.RateName(m.ReadFlash(0, 2)[0]));
                    }
                    return 0;
                case "battery":
                    using (var m = Mouse.Open())
                    {
                        var r = m.ReadBatteryRaw();
                        Console.WriteLine((m.Wireless ? "receiver" : "cable") + ": " + (r == null ? "no reply" : Mouse.Hex(r)));
                        if (r != null && r[5] >= 2 && r[6] <= 100)
                        {
                            int mv = (r[8] << 8) | r[9];
                            Console.WriteLine("Mouse says {0}%, {1:0.000} V{2} -> Redragon's table: {3}%", r[6], mv / 1000.0,
                                r[7] == 1 ? " (charging)" : "", mv > 0 ? BatteryEstimate.FromVoltage(mv, r[7] == 1) : r[6]);
                        }
                    }
                    return 0;
                case "info":
                    using (var m = Mouse.Open())
                    {
                        var mem = m.ReadFlash(0, Map.Size);
                        Console.WriteLine("Connection: " + (m.Wireless ? "2.4 GHz receiver" : "USB cable"));
                        Console.WriteLine("Polling rate: " + Map.RateName(mem[Map.Rate]));
                        Console.WriteLine("Select mode: {0}  LOD: {1}mm  High Performance: {2} ({3} s)", mem[Map.Mode] == 1 ? "HP" : "LP", mem[Map.Lod], mem[Map.HighPerf] == 1 ? "on" : "off", mem[Map.HighPerfTime] * 10);
                        Console.WriteLine("Motion sync: {0}  Ripple: {1}  Angle snap: {2}  Debounce: {3} ms  Sleep: {4} s", mem[Map.MotionSync], mem[Map.Ripple], mem[Map.AngleSnap], mem[Map.Debounce], mem[Map.Sleep] * 10);
                        Console.WriteLine("Active DPI levels: {0}, in use: level {1}", mem[Map.LevelCount], mem[Map.CurrentLevel] + 1);
                        for (int i = 0; i < Map.Levels; i++)
                        {
                            var c = Map.DecodeColor(mem, i);
                            Console.WriteLine("  level {0}: {1,5} DPI  colour #{2:X2}{3:X2}{4:X2}", i + 1, Map.DecodeDpi(mem, i), c.R, c.G, c.B);
                        }
                    }
                    return 0;
                default:
                    Console.WriteLine("M933.exe            open the configurator window\nM933.exe info | list | dump [file] [hexlen] | rate [hz]");
                    return 0;
            }
        }
        catch (Exception e) { Console.WriteLine("Error: " + e.Message); return 1; }
    }
    [DllImport("kernel32.dll")] static extern bool AttachConsole(int pid);
}
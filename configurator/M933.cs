// M933 Configurator: reads and writes the Redragon M933 settings directly over its vendor
// HID channel, using the packet format of Redragon's HIDUsb.dll:
//   report 0x08, 17 bytes: [08, cmd, 00, addrHi, addrLo, len, data x10, 0x55 - sum(bytes 0..15)]
//   cmd 0x08 = read settings memory, cmd 0x07 = write settings memory.
// Settings memory stores each value with a check byte so that the pair adds up to 0x55.
// Build: csc /nologo /platform:x64 /target:winexe /win32icon:m933.ico /resource:m933.ico /out:M933.exe M933.cs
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

[assembly: System.Reflection.AssemblyTitle("M933 Configurator")]
[assembly: System.Reflection.AssemblyProduct("M933 Configurator")]
[assembly: System.Reflection.AssemblyDescription("Unofficial configurator for the Redragon M933-ULT mouse")]
[assembly: System.Reflection.AssemblyVersion("1.0.0.0")]
[assembly: System.Reflection.AssemblyFileVersion("1.0.0.0")]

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

    // DPI entry: [lo, lo, hi, check]; raw = dpi/10 - 1 (10-bit), top bits repeated for X and Y in hi.
    public static int DecodeDpi(byte[] m, int i)
    {
        int a = DpiTable + 4 * i;
        int raw = m[a] | (((m[a + 2] >> 2) & 3) << 8);
        return (raw + 1) * 10;
    }
    public static byte[] EncodeDpi(int dpi)
    {
        if (dpi < 100 || dpi > 10000) throw new ArgumentException("DPI must be 100 to 10000");
        int raw = dpi / 10 - 1, h = (raw >> 8) & 3;
        byte lo = (byte)raw, hi = (byte)((h << 2) | (h << 6));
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
    public int Min = 100, Max = 10000, Step = 50;
    static readonly int[] Ticks = { 100, 200, 400, 800, 1600, 3200, 6400, 10000 };
    static readonly Font tickFont = Ui.Body(8.25f);
    readonly List<KeyValuePair<int, Color>> marks = new List<KeyValuePair<int, Color>>();
    int v = 400;
    public event EventHandler ValueChanged;
    public int Value { get { return v; } set { int n = Math.Max(Min, Math.Min(Max, value / Step * Step)); if (n != v) { v = n; Invalidate(); if (ValueChanged != null) ValueChanged(this, EventArgs.Empty); } } }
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
        Value = (int)Math.Round(Min * Math.Pow(Max / (double)Min, t) / Step) * Step;
    }
    protected override bool IsInputKey(Keys k) { return k == Keys.Left || k == Keys.Right || k == Keys.Up || k == Keys.Down || base.IsInputKey(k); }
    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Right || e.KeyCode == Keys.Up) { Value += Step; e.Handled = true; }
        else if (e.KeyCode == Keys.Left || e.KeyCode == Keys.Down) { Value -= Step; e.Handled = true; }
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

// The M933 photo (Redragon's product photo, transparent background, pre-scaled to 205x383), drawn centred.
class MouseView : Control
{
    static Image img;
    public static Image Img
    {
        get
        {
            if (img == null) using (var ms = new MemoryStream(Convert.FromBase64String(MouseB64))) img = new Bitmap(Image.FromStream(ms));
            return img;
        }
    }
    // Where each button is on the photo (photo pixels) and where its marker goes; numbered like the rows on the Buttons tab.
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
    const string MouseB64 = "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";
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

        Shown += (s, e) => { if (AutoScroll) AutoScrollPosition = Point.Empty; };   // focus may have scrolled it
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
        slider.ValueChanged += (s, e) => { if (loading) return; dpiVals[edit] = slider.Value; loading = true; dpiBox.Value = slider.Value; loading = false; cards[edit].Dpi = slider.Value; cards[edit].Invalidate(); };
        var minus = Pill("\u2212", new Point(800, 148), 32);
        minus.Click += (s, e) => slider.Value -= slider.Step;
        var well = new Card { Location = new Point(840, 148), Size = new Size(92, 32), BackColor = Lowest, Radius = 8 };
        dpiBox = new NumericUpDown { Minimum = 100, Maximum = 10000, Increment = 50, Location = new Point(4, 7), Width = 108, BackColor = Lowest, ForeColor = Ink, BorderStyle = BorderStyle.None, TextAlign = HorizontalAlignment.Center, Font = Ui.Mono(10.5f) };
        dpiBox.ValueChanged += (s, e) => { if (!loading) slider.Value = (int)dpiBox.Value; };
        // The light spin arrows sit past the well's right edge and are clipped away: -/+, arrow keys and the wheel do that.
        well.Controls.Add(dpiBox);
        var plus = Pill("+", new Point(940, 148), 32);
        plus.Click += (s, e) => slider.Value += slider.Step;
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
        loading = true; slider.Value = dpiVals[i]; dpiBox.Value = dpiVals[i]; loading = false;
        LayoutCards();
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
        for (int i = 0; i < Map.Levels; i++) { dpiVals[i] = Math.Max(100, Math.Min(10000, Map.DecodeDpi(mem, i))); colors[i] = Map.DecodeColor(mem, i); }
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
        for (int i = 0; i < Map.Levels; i++) { table.AddRange(Map.EncodeDpi(dpiVals[i] / 10 * 10)); cols.AddRange(Map.EncodeColor(colors[i])); }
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
// M933 Setup: one exe that installs, updates and removes M933. build.ps1 puts the app's files inside it.
//
// It runs in two halves. The window runs as the signed-in user, who picks the options. It then starts this exe
// again as administrator (that is the Windows prompt) with "--apply", which writes the files to
// "C:\Program Files\M933" and lets install-m933.ps1 do the rest: tasks, shortcuts, the entry in Installed apps.
// The files go straight to Program Files, where only admins can change them, never through a temp folder.
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading.Tasks;
using System.Windows.Forms;

static class Setup
{
    public static readonly string Dest = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "M933");
    public static readonly string Self = Assembly.GetExecutingAssembly().Location;
    public const int NoAdminAccount = 10;   // install-m933.ps1: installed, but this Windows account isn't an administrator
    const int Cancelled = 1223;             // Windows: the prompt was declined

    [STAThread]
    static int Main(string[] args)
    {
        if (args.Length > 1 && args[0] == "--apply") return Apply(args[1] == "remove", args);
        bool remove = args.Length > 0 && args[0] == "--uninstall";
        if (remove && Self.StartsWith(Dest + "\\", StringComparison.OrdinalIgnoreCase))
        {
            // Started from Installed apps: a program can't delete its own folder, so carry on from a copy.
            string copy = Path.Combine(Path.GetTempPath(), "M933-Uninstall-" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".exe");
            File.Copy(Self, copy);
            Process.Start(new ProcessStartInfo(copy, "--uninstall") { UseShellExecute = false, WorkingDirectory = Path.GetTempPath() });
            return 0;
        }
        Application.EnableVisualStyles();
        Application.Run(new SetupWindow(remove));
        return 0;
    }

    // ---- as the signed-in user ----

    static string Quote(string s) { return "\"" + s.Replace("\"", "").TrimEnd('\\') + "\""; }

    // Runs the administrator half and returns its exit code, or -1 if the prompt was declined.
    public static int RunAsAdmin(bool remove, bool startup)
    {
        string a = "--apply " + (remove ? "remove" : "install")
            + " --user " + Quote(WindowsIdentity.GetCurrent().Name)
            + " --appdata " + Quote(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData))
            + " --desktop " + Quote(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory))
            + " --programs " + Quote(Environment.GetFolderPath(Environment.SpecialFolder.Programs))
            + " --startup " + (startup ? "yes" : "no");
        try
        {
            using (var p = Process.Start(new ProcessStartInfo(Self, a) { Verb = "runas", UseShellExecute = true })) { p.WaitForExit(); return p.ExitCode; }
        }
        catch (Win32Exception e) { if (e.NativeErrorCode == Cancelled) return -1; throw; }
    }

    public static bool TaskExists(string name)
    {
        try
        {
            using (var p = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "schtasks.exe"), "/query /tn \"" + name + "\"")
                { UseShellExecute = false, CreateNoWindow = true })) return p.WaitForExit(15000) && p.ExitCode == 0;
        }
        catch { return false; }
    }

    // ---- as administrator ----

    static string Arg(string[] a, string name)
    {
        int i = Array.IndexOf(a, name);
        if (i < 0 || i + 1 >= a.Length) throw new Exception("Setup was started without " + name + ".");
        return a[i + 1];
    }

    static int Apply(bool remove, string[] args)
    {
        try
        {
            if (!new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator)) throw new Exception("Administrator rights are needed.");
            foreach (var name in new[] { "M933", "M933Meter" })
                foreach (var p in Process.GetProcessesByName(name)) using (p) { try { p.Kill(); p.WaitForExit(5000); } catch (InvalidOperationException) { } }

            string script = Path.Combine(Dest, "install-m933.ps1");
            Directory.CreateDirectory(Dest);
            if (remove) Extract("install-m933.ps1");   // this version's own script, whatever the folder holds
            else
            {
                foreach (var f in Assembly.GetExecutingAssembly().GetManifestResourceNames()) Extract(f);
                string keep = Path.Combine(Dest, "Setup.exe");   // Installed apps runs this one to uninstall
                if (!string.Equals(Self, keep, StringComparison.OrdinalIgnoreCase)) WriteFile(keep, File.ReadAllBytes(Self));
            }
            int code = RunScript("-File " + Quote(script) + " -From " + Quote(Dest) + " -AppData " + Quote(Arg(args, "--appdata"))
                + " -ForUser " + Quote(Arg(args, "--user")) + " -Desktop " + Quote(Arg(args, "--desktop")) + " -Programs " + Quote(Arg(args, "--programs"))
                + (remove ? " -Remove" : " -FromSetup -AtSignIn " + (Arg(args, "--startup") == "yes" ? "yes" : "no")));
            if (remove && Self.StartsWith(Path.GetTempPath(), StringComparison.OrdinalIgnoreCase)) MoveFileEx(Self, null, 4);   // delete the copy at the next restart
            return code;
        }
        catch (Exception e)
        {
            Fail(e.Message);
            return 1;
        }
    }

    static void Fail(string why)
    {
        Console.Error.WriteLine(why);
        if (Environment.GetEnvironmentVariable("M933_SETUP_QUIET") == null)
            MessageBox.Show(why, "M933 Setup", MessageBoxButtons.OK, MessageBoxIcon.Error);
    }

    static void Extract(string name)
    {
        using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream(name))
        {
            if (s == null) throw new Exception(name + " is missing from this Setup file. Download it again.");
            var b = new byte[s.Length];
            for (int n = 0, r; n < b.Length; n += r) if ((r = s.Read(b, n, b.Length - n)) == 0) throw new EndOfStreamException();
            WriteFile(Path.Combine(Dest, name), b);
        }
    }

    // A program that was just closed can keep its file locked for a moment.
    static void WriteFile(string path, byte[] data)
    {
        for (int i = 0; ; i++)
            try { File.WriteAllBytes(path, data); return; }
            catch (IOException) { if (i == 20) throw; System.Threading.Thread.Sleep(250); }
            catch (UnauthorizedAccessException) { if (i == 20) throw; System.Threading.Thread.Sleep(250); }
    }

    static int RunScript(string args)
    {
        var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell\\v1.0\\powershell.exe"), "-NoProfile -NonInteractive -ExecutionPolicy Bypass " + args)
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = Environment.SystemDirectory };
        using (var p = Process.Start(psi))
        {
            var err = p.StandardError.ReadToEndAsync();
            string text = p.StandardOutput.ReadToEnd().Trim();
            p.WaitForExit();
            Console.WriteLine(text);
            if (p.ExitCode != 0 && p.ExitCode != NoAdminAccount) Fail((text + "\n" + err.Result).Trim());
            return p.ExitCode;
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool MoveFileEx(string from, string to, int flags);
}

class SetupWindow : Form
{
    static readonly Color Back = Color.FromArgb(19, 19, 21), Line = Color.FromArgb(44, 44, 47), Raised = Color.FromArgb(39, 39, 41),
                          Ink = Color.FromArgb(229, 225, 228), Grey = Color.FromArgb(171, 169, 172);
    readonly bool remove, update;
    readonly Label text; readonly CheckBox startup; readonly Label startupNote; readonly Button go, close;
    bool done;

    public SetupWindow(bool remove)
    {
        this.remove = remove;
        string exe = Path.Combine(Setup.Dest, "M933.exe");
        update = File.Exists(exe);
        var v = Assembly.GetExecutingAssembly().GetName().Version;

        Text = "M933 Setup"; BackColor = Back; ForeColor = Ink; Font = new Font("Segoe UI", 9.75f);
        FormBorderStyle = FormBorderStyle.FixedSingle; MaximizeBox = false; MinimizeBox = false; StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(480, 292);
        Icon = Icon.ExtractAssociatedIcon(Setup.Self);
        AutoScaleMode = AutoScaleMode.None;

        using (var big = new Icon(Icon, 32, 32)) Controls.Add(new PictureBox { Image = big.ToBitmap(), Bounds = new Rectangle(28, 28, 40, 40), SizeMode = PictureBoxSizeMode.CenterImage });
        Controls.Add(new Label { Text = "M933 Configurator", Font = new Font("Segoe UI Semibold", 14f), Bounds = new Rectangle(76, 22, 380, 28) });
        Controls.Add(new Label { Text = "Version " + v.ToString(3) + ", unofficial app for the Redragon M933-ULT", ForeColor = Grey, Bounds = new Rectangle(78, 50, 380, 22) });
        text = new Label { Bounds = new Rectangle(28, 92, 424, 64) };
        startup = new CheckBox { Text = "Start in the tray when I sign in to Windows", Bounds = new Rectangle(30, 160, 420, 24), FlatStyle = FlatStyle.Standard, TabIndex = 0 };
        startupNote = new Label { Text = "Battery warnings and auto rate only work while M933 is running", ForeColor = Grey, Bounds = new Rectangle(46, 184, 406, 22) };
        go = MakeButton(remove ? "Remove" : update ? "Update" : "Install", 236, true); close = MakeButton("Cancel", 348, false);
        go.Click += (s, e) => { if (done) { OpenApp(); Close(); } else Start(); };
        close.Click += (s, e) => Close();
        Controls.AddRange(new Control[] { text, startup, startupNote, go, close });
        AcceptButton = go; CancelButton = close;

        text.Text = remove ? "Remove M933 from this PC? The settings in your mouse don't change, and your M933 settings, battery log and backups are kept."
            : update ? "Updates M933 and keeps your settings. Windows asks for administrator approval once."
            : "Windows asks for administrator approval once. After that, M933 opens without a prompt. Close Redragon's own app first, so the two don't write to the mouse at once.";
        startup.Visible = startupNote.Visible = !remove;
        startup.Checked = !update || Setup.TaskExists("M933 Configurator");
    }

    Button MakeButton(string label, int x, bool primary)
    {
        var b = new Button { Text = label, Bounds = new Rectangle(x, 236, 104, 34), FlatStyle = FlatStyle.Flat, Font = new Font("Segoe UI Semibold", 9.75f),
            BackColor = primary ? Ink : Raised, ForeColor = primary ? Color.FromArgb(24, 24, 26) : Ink, UseVisualStyleBackColor = false, TabIndex = primary ? 1 : 2 };
        b.FlatAppearance.BorderColor = primary ? Ink : Line;
        return b;
    }

    async void Start()
    {
        go.Enabled = close.Enabled = startup.Enabled = false;
        text.Text = remove ? "Removing M933..." : "Installing M933...";
        int code; string problem = null;
        bool atSignIn = startup.Checked;
        try { code = await Task.Run(() => Setup.RunAsAdmin(remove, atSignIn)); } catch (Exception e) { code = 1; problem = e.Message; }
        close.Enabled = startup.Enabled = true;
        if (code == -1) { text.Text = "Nothing was changed, because the Windows prompt was declined."; go.Enabled = true; return; }
        if (code != 0 && code != Setup.NoAdminAccount) { text.Text = "That didn't work" + (problem == null ? "." : ": " + problem) + " You can try again."; go.Enabled = true; return; }
        done = true; close.Text = "Close"; startup.Visible = startupNote.Visible = false;
        if (remove) { text.Text = "M933 is removed. Your settings, battery log and backups were kept."; go.Visible = false; close.Focus(); return; }
        text.Text = (update ? "M933 is updated." : "M933 is installed.") + " Open it from the Desktop or the Start menu."
            + (code == Setup.NoAdminAccount ? "\nThis Windows account isn't an administrator, so the Live test reads low above about 4000 Hz." : "");
        go.Text = "Open M933"; go.Enabled = true; go.Focus();
    }

    static void OpenApp()
    {
        try { Process.Start(new ProcessStartInfo(Path.Combine(Setup.Dest, "M933.exe")) { UseShellExecute = false, WorkingDirectory = Setup.Dest }); } catch { }
    }

    protected override void OnFormClosing(FormClosingEventArgs e) { if (!close.Enabled) e.Cancel = true; base.OnFormClosing(e); }

    // Dark title bar (Windows 10 20H1 and later; older versions ignore it).
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        try { int on = 1; DwmSetWindowAttribute(Handle, 20, ref on, 4); } catch { }
    }
}

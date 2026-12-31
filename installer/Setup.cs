// Pi Remote setup: a per-user installer (no admin rights needed) with the app embedded as payload.zip.
//
//   PiRemote-Setup.exe                 install / update (small window)
//   PiRemote-Setup.exe /S              silent install, does not start Pi Remote
//   Uninstall.exe /uninstall [/S] [/purge]
//                                      remove Pi Remote; /purge (or "Yes" to "also delete settings") also deletes
//                                      %APPDATA%\PiRemote (Pi address, pairing keys, logs)
//
// Installs to %LOCALAPPDATA%\Programs\Pi Remote, adds Start menu + Startup shortcuts, an Apps & features entry
// (HKCU ...\Uninstall\PiRemote) and, only when run as administrator, a firewall rule for PiLink (UDP 4260, Private).
// Built by build.ps1, which generates Version.cs and embeds payload.zip.
using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Management;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

static class Setup
{
    const string AppName = "Pi Remote";
    const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\PiRemote";
    const string AumidKey = @"Software\Classes\AppUserModelId\PiRemote.Companion";
    const string FirewallRule = "Pi Remote (PiLink UDP 4260)";

    static readonly string InstallDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", AppName);
    static readonly string DataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PiRemote");
    static string Launcher { get { return Path.Combine(InstallDir, "Pi Remote.exe"); } }
    static string UninstallExe { get { return Path.Combine(InstallDir, "Uninstall.exe"); } }
    static string StartMenuLnk { get { return ShortcutPath(Environment.SpecialFolder.Programs); } }
    static string StartupLnk { get { return ShortcutPath(Environment.SpecialFolder.Startup); } }

    // DoNotVerify: on a new account the folder may not exist yet, and GetFolderPath would then return "".
    static string ShortcutPath(Environment.SpecialFolder folder)
    {
        return Path.Combine(Environment.GetFolderPath(folder, Environment.SpecialFolderOption.DoNotVerify), AppName + ".lnk");
    }

    static bool silent;
    static bool shortcutFailed;     // the app works without its shortcuts, so this does not stop the install

    [STAThread]
    static int Main(string[] args)
    {
        var a = args.Select(x => x.ToLowerInvariant().Replace('-', '/')).ToList();
        silent = a.Contains("/s") || a.Contains("/silent");
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        try
        {
            if (a.Contains("/uninstall")) return Uninstall(a.Contains("/purge"));
            if (silent) { Install(null); return 0; }
            Application.Run(new SetupForm());
            return 0;
        }
        catch (Exception e)
        {
            if (!silent) MessageBox.Show(e.Message, AppName + " setup", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
    }

    // ============================================================ install

    /// Installs or updates. progress may be null (silent).
    public static void Install(Action<string> progress)
    {
        Action<string> say = s => { if (progress != null) progress(s); };

        say("Closing Pi Remote if it is running...");
        StopRunning();

        say("Copying files...");
        Directory.CreateDirectory(InstallDir);
        // Remove the previous version's files. User data lives in %APPDATA%\PiRemote and is never touched here.
        string self = Assembly.GetExecutingAssembly().Location;
        foreach (var f in Directory.GetFiles(InstallDir)) if (!SamePath(f, self)) TryDelete(f);
        foreach (var d in Directory.GetDirectories(InstallDir)) { try { Directory.Delete(d, true); } catch { } }
        using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("payload.zip"))
        using (var zip = new ZipArchive(s, ZipArchiveMode.Read))
        {
            foreach (var e in zip.Entries)
            {
                string dest = Path.GetFullPath(Path.Combine(InstallDir, e.FullName));
                if (!dest.StartsWith(InstallDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) continue;
                if (e.FullName.EndsWith("/")) { Directory.CreateDirectory(dest); continue; }
                Directory.CreateDirectory(Path.GetDirectoryName(dest));
                e.ExtractToFile(dest, true);
            }
        }
        if (!SamePath(self, UninstallExe)) File.Copy(self, UninstallExe, true);

        say("Creating shortcuts...");
        shortcutFailed = false;
        TryMakeShortcut(StartMenuLnk, "");
        TryMakeShortcut(StartupLnk, "-Autostart");

        say("Registering with Windows...");
        using (var k = Registry.CurrentUser.CreateSubKey(UninstallKey))
        {
            k.SetValue("DisplayName", AppName);
            k.SetValue("DisplayVersion", Version.Text);
            k.SetValue("Publisher", AppName);
            k.SetValue("DisplayIcon", Launcher + ",0");
            k.SetValue("InstallLocation", InstallDir);
            k.SetValue("UninstallString", "\"" + UninstallExe + "\" /uninstall");
            k.SetValue("QuietUninstallString", "\"" + UninstallExe + "\" /uninstall /S");
            k.SetValue("NoModify", 1, RegistryValueKind.DWord);
            k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
            k.SetValue("EstimatedSize", (int)(DirSize(InstallDir) / 1024), RegistryValueKind.DWord);
            k.SetValue("InstallDate", DateTime.Now.ToString("yyyyMMdd"));
        }

        if (IsAdmin())
        {
            say("Allowing PiLink through Windows Firewall...");
            Netsh("advfirewall firewall delete rule name=\"" + FirewallRule + "\"");
            Netsh("advfirewall firewall add rule name=\"" + FirewallRule + "\" dir=in action=allow protocol=UDP localport=4260 profile=private program=\""
                  + Path.Combine(InstallDir, @"PiLink\bin\PiLink.exe") + "\"");
        }
    }

    /// Starts Pi Remote after install: its pairing setup if there is no configuration yet, else the settings window.
    public static void LaunchApp()
    {
        bool configured = File.Exists(Path.Combine(DataDir, "config.json"));
        Process.Start(new ProcessStartInfo(Launcher, configured ? "" : "-Setup") { WorkingDirectory = InstallDir, UseShellExecute = false });
    }

    // ============================================================ uninstall

    static int Uninstall(bool purge)
    {
        if (!silent)
        {
            if (MessageBox.Show("Remove Pi Remote from this PC?", AppName, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return 1;
            if (Directory.Exists(DataDir))
                purge = MessageBox.Show("Also delete your Pi Remote settings and pairing (Pi address, PiLink keys, logs)?\n\n" +
                                        "Choose No to keep them for a later reinstall.", AppName, MessageBoxButtons.YesNo,
                                        MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes;
        }
        StopRunning();
        TryDelete(StartMenuLnk);
        TryDelete(StartupLnk);
        try { Registry.CurrentUser.DeleteSubKeyTree(AumidKey, false); } catch { }
        try { Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, false); } catch { }
        if (IsAdmin()) Netsh("advfirewall firewall delete rule name=\"" + FirewallRule + "\"");
        if (purge) { try { Directory.Delete(DataDir, true); } catch { } }

        // This exe normally lives in the install folder: delete everything else now, the folder once we have exited.
        string self = Assembly.GetExecutingAssembly().Location;
        bool runningInside = self.StartsWith(InstallDir + "\\", StringComparison.OrdinalIgnoreCase);
        if (Directory.Exists(InstallDir))
        {
            foreach (var d in Directory.GetDirectories(InstallDir)) { try { Directory.Delete(d, true); } catch { } }
            foreach (var f in Directory.GetFiles(InstallDir)) if (!SamePath(f, self)) TryDelete(f);
            if (runningInside)
            {
                Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                    "/c ping 127.0.0.1 -n 3 >nul & rmdir /s /q \"" + InstallDir + "\"")
                { CreateNoWindow = true, UseShellExecute = false, WorkingDirectory = Path.GetTempPath() });
            }
            else { try { Directory.Delete(InstallDir, true); } catch { } }
        }
        if (!silent)
            MessageBox.Show("Pi Remote was removed." + (Directory.Exists(DataDir) ? "\n\nYour settings were kept in " + DataDir : ""),
                            AppName, MessageBoxButtons.OK, MessageBoxIcon.Information);
        return 0;
    }

    // ============================================================ helpers

    /// Stops the tray app (powershell running PiRemote.ps1, from any folder, so an older Downloads copy too) and
    /// PiLink.exe, then restores the cursor (PiLink hides it while the pointer is on the Pi).
    static void StopRunning()
    {
        try
        {
            using (var q = new ManagementObjectSearcher("SELECT ProcessId, Name, CommandLine FROM Win32_Process WHERE Name='powershell.exe' OR Name='PiLink.exe' OR Name='Pi Remote.exe'"))
                foreach (ManagementObject p in q.Get())
                {
                    string name = (string)p["Name"], cmd = (string)p["CommandLine"] ?? "";
                    bool ours = !name.Equals("powershell.exe", StringComparison.OrdinalIgnoreCase)
                                || cmd.IndexOf("PiRemote.ps1", StringComparison.OrdinalIgnoreCase) >= 0;
                    if (!ours) continue;
                    try { var pr = Process.GetProcessById((int)(uint)p["ProcessId"]); pr.Kill(); pr.WaitForExit(3000); } catch { }
                }
        }
        catch { }
        SystemParametersInfo(0x57 /* SPI_SETCURSORS */, 0, IntPtr.Zero, 0);
        Thread.Sleep(300);
    }

    static void TryMakeShortcut(string lnk, string args)
    {
        try { MakeShortcut(lnk, args); } catch { shortcutFailed = true; }
    }

    static void MakeShortcut(string lnk, string args)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(lnk));
        Type t = Type.GetTypeFromProgID("WScript.Shell");
        object sh = Activator.CreateInstance(t);
        try
        {
            object s = t.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, sh, new object[] { lnk });
            Type st = s.GetType();
            st.InvokeMember("TargetPath", BindingFlags.SetProperty, null, s, new object[] { Launcher });
            st.InvokeMember("Arguments", BindingFlags.SetProperty, null, s, new object[] { args });
            st.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, s, new object[] { InstallDir });
            st.InvokeMember("IconLocation", BindingFlags.SetProperty, null, s, new object[] { Path.Combine(InstallDir, "PiRemote.ico") + ",0" });
            st.InvokeMember("Description", BindingFlags.SetProperty, null, s, new object[] { "Pi Remote: share keyboard and mouse with the Raspberry Pi" });
            st.InvokeMember("Save", BindingFlags.InvokeMethod, null, s, null);
            Marshal.FinalReleaseComObject(s);
        }
        finally { Marshal.FinalReleaseComObject(sh); }
    }

    static bool IsAdmin()
    {
        try { return new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator); } catch { return false; }
    }

    static void Netsh(string args)
    {
        try
        {
            var p = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "netsh.exe"), args) { CreateNoWindow = true, UseShellExecute = false });
            p.WaitForExit(10000);
        }
        catch { }
    }

    static bool SamePath(string a, string b) { return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase); }
    static void TryDelete(string f) { try { if (File.Exists(f)) File.Delete(f); } catch { } }
    static long DirSize(string d) { try { return new DirectoryInfo(d).GetFiles("*", SearchOption.AllDirectories).Sum(f => f.Length); } catch { return 0; } }

    [DllImport("user32.dll")] static extern bool SystemParametersInfo(uint action, uint param, IntPtr vparam, uint ini);

    // ============================================================ window

    sealed class SetupForm : Form
    {
        readonly Label status = new Label();
        readonly CheckBox launch = new CheckBox();
        readonly Button go = new Button(), cancel = new Button();
        bool done;

        float k = 1f;                                   // DPI scale: layout below is in 96-dpi pixels
        int S(int v) { return (int)Math.Round(v * k); }

        public SetupForm()
        {
            AutoScaleMode = AutoScaleMode.None;         // fonts (in points) follow the DPI by themselves; sizes use S()
            using (var g = Graphics.FromHwnd(IntPtr.Zero)) k = g.DpiX / 96f;   // DeviceDpi says 96 on .NET Fx without app.config
            Text = AppName + " " + Version.Text + " setup";
            Font = new Font("Segoe UI", 9.75f);
            FormBorderStyle = FormBorderStyle.FixedDialog; MaximizeBox = false; MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(S(560), S(300));
            BackColor = Color.White;
            try { Icon = Icon.ExtractAssociatedIcon(Assembly.GetExecutingAssembly().Location); } catch { }

            var band = new Panel { Dock = DockStyle.Top, Height = S(84), BackColor = Color.FromArgb(14, 124, 112) };
            band.Controls.Add(new Label { Text = AppName, ForeColor = Color.White, Font = new Font("Segoe UI Semibold", 17f), AutoSize = true, Location = new Point(S(20), S(10)) });
            band.Controls.Add(new Label { Text = "Use this laptop's keyboard and mouse on your Raspberry Pi", ForeColor = Color.FromArgb(220, 245, 241), AutoSize = true, Location = new Point(S(22), S(54)) });

            var info = new Label
            {
                Text = "Pi Remote " + Version.Text + " will be installed for your account only, without administrator rights, in:\n" +
                       InstallDir + "\n\nIt starts when you sign in and sits in the tray. Updating keeps your settings and pairing.",
                Location = new Point(S(22), S(98)), AutoSize = true, MaximumSize = new Size(S(516), 0)
            };
            status.Location = new Point(S(22), S(206)); status.Size = new Size(S(516), S(24)); status.ForeColor = Color.FromArgb(14, 124, 112);
            launch.Text = "Start Pi Remote when setup finishes"; launch.Checked = true; launch.AutoSize = true; launch.Location = new Point(S(22), S(256));
            go.Text = "Install"; go.Size = new Size(S(96), S(32)); go.Location = new Point(S(340), S(250));
            cancel.Text = "Cancel"; cancel.Size = new Size(S(96), S(32)); cancel.Location = new Point(S(444), S(250));
            go.Click += (s, e) => Run();
            cancel.Click += (s, e) => Close();
            AcceptButton = go; CancelButton = cancel;
            Controls.AddRange(new Control[] { band, info, status, launch, go, cancel });
        }

        void Run()
        {
            if (done)
            {
                if (launch.Checked) { try { LaunchApp(); } catch (Exception ex) { MessageBox.Show("Could not start Pi Remote: " + ex.Message, AppName); } }
                Close(); return;
            }
            go.Enabled = cancel.Enabled = false; UseWaitCursor = true;
            var ui = SynchronizationContext.Current;
            new Thread(() =>
            {
                Exception err = null;
                try { Install(m => ui.Post(_ => status.Text = m, null)); } catch (Exception ex) { err = ex; }
                ui.Post(_ =>
                {
                    UseWaitCursor = false;
                    if (err != null) { status.ForeColor = Color.Firebrick; status.Text = "Setup failed: " + err.Message; cancel.Enabled = true; return; }
                    done = true;
                    status.Text = "Pi Remote " + Version.Text + " is installed" + (shortcutFailed ? ", but a shortcut could not be created." : ".");
                    go.Text = "Finish"; go.Enabled = true; cancel.Visible = false;
                }, null);
            }) { IsBackground = true }.Start();
        }
    }
}

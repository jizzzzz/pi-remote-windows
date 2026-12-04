// Pi Remote.exe: starts PiRemote.ps1 with no console window at all.
// A GUI-subsystem program never gets a console, and PowerShell is started with
// CreateNoWindow, so only Pi Remote's own windows (tray, settings, prompts) ever appear.
// Build (done by Build-Launcher.ps1):
//   csc /target:winexe /win32icon:PiRemote.ico /out:"Pi Remote.exe" Launcher.cs /r:System.Windows.Forms.dll
using System;
using System.Diagnostics;
using System.IO;
using System.Windows.Forms;

static class PiRemoteLauncher {
    [STAThread]
    static void Main(string[] args) {
        string dir = AppDomain.CurrentDomain.BaseDirectory;
        string script = Path.Combine(dir, "PiRemote.ps1");
        string ps = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"WindowsPowerShell\v1.0\powershell.exe");
        string extra = "";
        foreach (string a in args) {
            // Only Pi Remote's own switches are passed on.
            if (a == "-Autostart" || a == "-Setup" || a == "-Restart") extra += " " + a;
        }
        try {
            ProcessStartInfo psi = new ProcessStartInfo(ps,
                "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"" + script + "\"" + extra);
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.WorkingDirectory = dir;
            Process.Start(psi);
        } catch (Exception e) {
            MessageBox.Show("Pi Remote could not start:\n\n" + e.Message, "Pi Remote", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }
}

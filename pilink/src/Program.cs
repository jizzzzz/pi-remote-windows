// PiLink.exe: the PiLink side of Pi Remote. PiRemote.ps1 starts it with redirected stdin/stdout and
// talks JSON lines: commands in ({"cmd":...}), events out ({"ev":...}). EOF on stdin = exit.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace PiLink
{
    static class Program
    {
        static readonly object outLock = new object();
        static readonly object logLock = new object();
        static TextWriter stdout;
        static string logPath;

        static void Emit(Dictionary<string, object> ev)
        {
            var line = W.ToJson(ev);
            lock (outLock) { try { stdout.WriteLine(line); stdout.Flush(); } catch { } }
        }

        static void Log(string msg)
        {
            lock (logLock)
            {
                try
                {
                    var fi = new FileInfo(logPath);
                    if (fi.Exists && fi.Length > 1024 * 1024) { File.Delete(logPath + ".1"); File.Move(logPath, logPath + ".1"); }
                    File.AppendAllText(logPath, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff ") + msg + Environment.NewLine);
                }
                catch { }
            }
        }

        [STAThread]
        static int Main(string[] args)
        {
            N.SetProcessDpiAwarenessContext((IntPtr)(-4));   // per-monitor v2: hook coordinates = physical pixels
            Directory.CreateDirectory(Store.Dir);
            logPath = Path.Combine(Store.Dir, "pilink.log");
            stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = false };
            var stdin = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));

            bool created;
            using (var mutex = new Mutex(true, @"Local\PiLinkAgent", out created))
            {
                if (!created) { Emit(W.D("ev", "error", "text", "PiLink is already running")); return 2; }
                InputCapture.RestoreCursors();
                Store store;
                try { store = Store.Load(); }
                catch (Exception e) { Log("store load failed: " + e.Message); Emit(W.D("ev", "error", "text", "Cannot load " + Store.FilePath)); return 3; }
                Log("PiLink starting, pc " + store.Name);
                var eng = new Engine(store, Emit, Log);
                var input = new InputCapture(eng, store, Log, Emit);
                eng.Start();
                input.Start();
                Emit(W.D("ev", "ready", "app", Engine.APP, "settings", SettingsObj(store)));
                eng.EmitDevices();

                string line;
                while ((line = stdin.ReadLine()) != null)
                {
                    var c = W.FromJson(line.Trim());
                    if (c == null) continue;
                    var cmd = W.Str(c, "cmd");
                    try
                    {
                        if (cmd == "quit") break;
                        Handle(cmd, c, eng, input, store);
                    }
                    catch (Exception e) { Log("command " + cmd + " failed: " + e.Message); }
                }
                Log("PiLink exiting");
                input.Stop();
                eng.Stop();
                InputCapture.RestoreCursors();
            }
            return 0;
        }

        static Dictionary<string, object> SettingsObj(Store s)
        {
            return W.D("name", s.Name, "edge", s.Settings.Edge, "speed", s.Settings.Speed, "hotkey", s.Settings.Hotkey.Cast<object>().ToArray());
        }

        static bool B(Dictionary<string, object> c, string k) { object v; return c.TryGetValue(k, out v) && v is bool && (bool)v; }

        static void Handle(string cmd, Dictionary<string, object> c, Engine eng, InputCapture input, Store store)
        {
            switch (cmd)
            {
                case "discover": eng.Discover(); break;
                case "pair": eng.PairStart(W.Str(c, "id")); break;
                case "pair_code": eng.PairCode(W.Str(c, "code")); break;
                case "pair_match": eng.PairMatch(); break;
                case "pair_cancel": eng.PairCancel(); break;
                case "devices": eng.EmitDevices(); break;
                case "remove": eng.Remove(W.Str(c, "id")); break;
                case "always_allow": eng.SetAlwaysAllow(W.Str(c, "id"), B(c, "on")); break;
                case "share_answer": eng.ShareAnswer(W.Str(c, "id"), B(c, "accept"), B(c, "always")); break;
                case "share": eng.RequestShare(W.Str(c, "id")); break;
                case "stop_share": input.Release(); eng.StopShare(); break;
                case "release": input.Release(); break;
                case "settings":
                    store.ApplySettings(c); store.Save();
                    Emit(W.D("ev", "settings", "settings", SettingsObj(store)));
                    break;
                case "get_settings": Emit(W.D("ev", "settings", "settings", SettingsObj(store))); break;
                case "reset_identity": input.Release(); eng.ResetIdentity(); break;
                case "diag": Emit(W.D("ev", "diag", "raw", input.RawCount, "hook_moves", input.HookMoveCount)); break;
            }
        }
    }
}

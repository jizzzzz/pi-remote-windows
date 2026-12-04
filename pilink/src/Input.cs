// Input capture for PiLink: low-level keyboard/mouse hooks + Raw Input on a dedicated thread,
// edge crossing, normalised Pi pointer position, evdev key mapping and the input-state sender.
// Never logs keys or key codes.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace PiLink
{
    public sealed class InputCapture : NativeWindow
    {
        readonly Engine eng; readonly Store store; readonly Action<string> log; readonly Action<Dictionary<string, object>> emit;
        readonly object S = new object();
        readonly AutoResetEvent wake = new AutoResetEvent(false);
        Thread thread;
        IntPtr kbHook, msHook;
        N.HookProc kbProc, msProc;   // keep delegates alive

        // shared state (lock S)
        bool shareOn, active;
        int piW = 1920, piH = 1080;
        double px, py;
        int wheelV, wheelH;
        byte buttons;
        readonly List<KeyEvent> recent = new List<KeyEvent>();
        readonly List<ushort> down = new List<ushort>();
        uint seq;
        bool dirty;   // set on change; the sender sends on wake
        Point park;
        long rawSeenTicks;
        bool cursorHidden;
        public int RawCount, HookMoveCount;   // diagnostics only
        // Test-only: treat injected (SendInput) events as real, for automated tests.
        static readonly bool AcceptInjected = Environment.GetEnvironmentVariable("PILINK_ACCEPT_INJECTED") == "1";

        const int WM_APP_SHARE = 0x8001, WM_APP_QUIT = 0x8002;

        public InputCapture(Engine eng, Store store, Action<string> log, Action<Dictionary<string, object>> emit)
        { this.eng = eng; this.store = store; this.log = log; this.emit = emit; }

        public void Start()
        {
            var ready = new ManualResetEvent(false);
            thread = new Thread(() =>
            {
                CreateHandle(new CreateParams { Caption = "PiLinkInput", Parent = (IntPtr)(-3) /* HWND_MESSAGE */ });
                var rid = new N.RAWINPUTDEVICE { usUsagePage = 1, usUsage = 2, dwFlags = 0x100 /* RIDEV_INPUTSINK */, hwndTarget = Handle };
                if (!N.RegisterRawInputDevices(new[] { rid }, 1, Marshal.SizeOf(typeof(N.RAWINPUTDEVICE)))) log("raw input registration failed");
                kbProc = KbHook; msProc = MsHook;
                var hmod = N.GetModuleHandle(null);
                kbHook = N.SetWindowsHookEx(13 /* WH_KEYBOARD_LL */, kbProc, hmod, 0);
                msHook = N.SetWindowsHookEx(14 /* WH_MOUSE_LL */, msProc, hmod, 0);
                if (kbHook == IntPtr.Zero || msHook == IntPtr.Zero) log("hook install failed: " + Marshal.GetLastWin32Error());
                ready.Set();
                Application.Run();
                N.UnhookWindowsHookEx(kbHook); N.UnhookWindowsHookEx(msHook);
                ShowCursor(true);
                DestroyHandle();
            }) { IsBackground = true, Name = "pilink-input" };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Priority = ThreadPriority.AboveNormal;
            thread.Start();
            ready.WaitOne(3000);
            new Thread(SendLoop) { IsBackground = true, Name = "pilink-send", Priority = ThreadPriority.AboveNormal }.Start();
            eng.ShareChanged = (on, w, h) =>
            {
                lock (S) { pendingOn = on; if (w > 0) { pendingW = w; pendingH = h; } }
                N.PostMessage(Handle, WM_APP_SHARE, IntPtr.Zero, IntPtr.Zero);
            };
        }

        bool pendingOn; int pendingW = 1920, pendingH = 1080;

        public void Stop()
        {
            if (Handle != IntPtr.Zero) N.PostMessage(Handle, WM_APP_QUIT, IntPtr.Zero, IntPtr.Zero);
            if (thread != null) thread.Join(2000);
            ShowCursor(true);
        }

        /// Release the Pi pointer (tray "release" / stop sharing).
        public void Release() { if (Handle != IntPtr.Zero) N.PostMessage(Handle, WM_APP_SHARE, (IntPtr)1, IntPtr.Zero); }

        protected override void WndProc(ref Message m)
        {
            switch (m.Msg)
            {
                case 0x00FF: OnRawInput(m.LParam); break;   // WM_INPUT
                case WM_APP_SHARE:
                    bool forceLeave = m.WParam == (IntPtr)1;
                    bool leave = false;
                    lock (S)
                    {
                        if (forceLeave) leave = active;          // release hotkey-like: sharing stays on
                        else
                        {
                            shareOn = pendingOn; piW = pendingW; piH = pendingH;
                            leave = !shareOn && active;
                        }
                    }
                    if (leave) Leave();
                    break;
                case WM_APP_QUIT:
                    if (active) Leave();
                    Application.ExitThread();
                    break;
            }
            base.WndProc(ref m);
        }

        // ================================================================= edges

        string Edge { get { return store.Settings.Edge; } }

        static Rectangle Vs { get { return SystemInformation.VirtualScreen; } }

        bool AtEdge(Point p)
        {
            var v = Vs;
            switch (Edge)
            {
                case "left": return p.X <= v.Left;
                case "top": return p.Y <= v.Top;
                case "bottom": return p.Y >= v.Bottom - 1;
                default: return p.X >= v.Right - 1;
            }
        }

        bool Outward(int dx, int dy)
        {
            switch (Edge) { case "left": return dx < 0; case "top": return dy < 0; case "bottom": return dy > 0; default: return dx > 0; }
        }

        void Enter(Point p)
        {
            var v = Vs;
            lock (S)
            {
                if (active || !shareOn) return;
                double fx = Math.Max(0, Math.Min(1, (p.X - v.Left) / (double)Math.Max(1, v.Width - 1)));
                double fy = Math.Max(0, Math.Min(1, (p.Y - v.Top) / (double)Math.Max(1, v.Height - 1)));
                switch (Edge)
                {
                    case "left": px = 65535; py = fy * 65535; break;
                    case "top": py = 65535; px = fx * 65535; break;
                    case "bottom": py = 0; px = fx * 65535; break;
                    default: px = 0; py = fy * 65535; break;
                }
                park = new Point(Math.Max(v.Left, Math.Min(v.Right - 1, p.X)), Math.Max(v.Top, Math.Min(v.Bottom - 1, p.Y)));
                active = true; dirty = true;
                buttons = 0; down.Clear();
                recent.Clear();   // already delivered: a new share on the Pi would replay them
            }
            ShowCursor(false);
            wake.Set();
            emit(W.D("ev", "pointer", "on_pi", true));
        }

        void Leave()
        {
            double lx, ly;
            lock (S)
            {
                if (!active) return;
                active = false;
                buttons = 0; down.Clear();
                var pkt = Build(false).Pack();
                eng.SendInput(pkt); eng.SendInput(pkt);   // one final "nothing held" packet (sent twice for loss)
                lx = px; ly = py;
            }
            ShowCursor(true);
            var v = Vs;
            int x, y;
            switch (Edge)
            {
                case "left": x = v.Left + 2; y = v.Top + (int)(ly / 65535 * (v.Height - 1)); break;
                case "top": y = v.Top + 2; x = v.Left + (int)(lx / 65535 * (v.Width - 1)); break;
                case "bottom": y = v.Bottom - 3; x = v.Left + (int)(lx / 65535 * (v.Width - 1)); break;
                default: x = v.Right - 3; y = v.Top + (int)(ly / 65535 * (v.Height - 1)); break;
            }
            N.SetCursorPos(x, y);
            emit(W.D("ev", "pointer", "on_pi", false));
        }

        /// Moves the Pi pointer; returns true when the move pushes back out of the Pi (leave).
        bool Apply(int dx, int dy)
        {
            lock (S)
            {
                if (!active) return false;
                double sp = store.Settings.Speed;
                double nx = px + dx * sp * 65535.0 / piW, ny = py + dy * sp * 65535.0 / piH;
                bool back;
                switch (Edge)
                {
                    case "left": back = nx > 65535 && dx > 0; break;
                    case "top": back = ny > 65535 && dy > 0; break;
                    case "bottom": back = ny < 0 && dy < 0; break;
                    default: back = nx < 0 && dx < 0; break;
                }
                px = Math.Max(0, Math.Min(65535, nx)); py = Math.Max(0, Math.Min(65535, ny));
                dirty = true;
                if (back) return true;
            }
            wake.Set();
            return false;
        }

        // ============================================================= raw input

        void OnRawInput(IntPtr hRaw)
        {
            int size = 0, hdr = Marshal.SizeOf(typeof(N.RAWINPUTHEADER));
            N.GetRawInputData(hRaw, 0x10000003, IntPtr.Zero, ref size, hdr);
            if (size <= 0 || size > 1024) return;
            var buf = Marshal.AllocHGlobal(size);
            try
            {
                if (N.GetRawInputData(hRaw, 0x10000003, buf, ref size, hdr) != size) return;
                if (Marshal.ReadInt32(buf, 0) != 0) return;       // RIM_TYPEMOUSE
                int off = hdr;
                ushort flags = (ushort)Marshal.ReadInt16(buf, off);
                if ((flags & 1) != 0) return;                     // absolute device: use hook deltas instead
                int dx = Marshal.ReadInt32(buf, off + 12), dy = Marshal.ReadInt32(buf, off + 16);
                if (dx == 0 && dy == 0) return;
                Interlocked.Exchange(ref rawSeenTicks, Stopwatch.GetTimestamp());
                bool act; lock (S) act = active;
                if (act)
                {
                    RawCount++;
                    if (Apply(dx, dy)) Leave();
                }
                else
                {
                    bool on; lock (S) on = shareOn;
                    if (!on || !Outward(dx, dy)) return;
                    Point p; N.GetCursorPos(out p);
                    if (AtEdge(p)) Enter(p);
                }
            }
            finally { Marshal.FreeHGlobal(buf); }
        }

        bool RawRecent { get { return Stopwatch.GetTimestamp() - Interlocked.Read(ref rawSeenTicks) < Stopwatch.Frequency / 2; } }

        // ================================================================= hooks

        IntPtr MsHook(int code, IntPtr wp, IntPtr lp)
        {
            if (code < 0) return N.CallNextHookEx(IntPtr.Zero, code, wp, lp);
            var ms = (N.MSLLHOOKSTRUCT)Marshal.PtrToStructure(lp, typeof(N.MSLLHOOKSTRUCT));
            if ((ms.flags & 1) != 0 && !AcceptInjected) return N.CallNextHookEx(IntPtr.Zero, code, wp, lp);   // injected
            bool act, on; lock (S) { act = active; on = shareOn; }
            int msg = (int)wp;
            if (!act)
            {
                // Fallback edge entry for devices without relative raw input.
                if (msg == 0x200 && on && !RawRecent && AtEdge(ms.pt)) Enter(ms.pt);
                return N.CallNextHookEx(IntPtr.Zero, code, wp, lp);
            }
            short hi = (short)(ms.mouseData >> 16);
            byte bit = 0; bool press = false;
            switch (msg)
            {
                case 0x200:   // move
                    HookMoveCount++;
                    if (!RawRecent)
                    {
                        int dx = ms.pt.X - park.X, dy = ms.pt.Y - park.Y;
                        if ((dx != 0 || dy != 0) && Apply(dx, dy)) { Leave(); return (IntPtr)1; }
                    }
                    return (IntPtr)1;
                case 0x201: bit = 1; press = true; break;  case 0x202: bit = 1; break;
                case 0x204: bit = 2; press = true; break;  case 0x205: bit = 2; break;
                case 0x207: bit = 4; press = true; break;  case 0x208: bit = 4; break;
                case 0x20B: bit = (byte)(hi == 1 ? 8 : 16); press = true; break;
                case 0x20C: bit = (byte)(hi == 1 ? 8 : 16); break;
                case 0x20A: lock (S) { wheelV += hi; dirty = true; } wake.Set(); return (IntPtr)1;
                case 0x20E: lock (S) { wheelH += hi; dirty = true; } wake.Set(); return (IntPtr)1;
                default: return (IntPtr)1;
            }
            lock (S) { if (press) buttons |= bit; else buttons &= (byte)~bit; dirty = true; }
            wake.Set();
            return (IntPtr)1;
        }

        /// Touchpad scrolling from PiTouch (1/120-notch units, Windows sign: +v = up, +h = right). Only while on the Pi.
        public void AddWheel(int v, int h)
        {
            if (v == 0 && h == 0) return;
            lock (S) { if (!active) return; wheelV += v; wheelH += h; dirty = true; }
            wake.Set();
        }

        IntPtr KbHook(int code, IntPtr wp, IntPtr lp)
        {
            if (code < 0) return N.CallNextHookEx(IntPtr.Zero, code, wp, lp);
            var k = (N.KBDLLHOOKSTRUCT)Marshal.PtrToStructure(lp, typeof(N.KBDLLHOOKSTRUCT));
            bool act; lock (S) act = active;
            if (!act || ((k.flags & 0x10) != 0 && !AcceptInjected)) return N.CallNextHookEx(IntPtr.Zero, code, wp, lp);   // inactive or injected
            bool up = (k.flags & 0x80) != 0;
            ushort ev = KeyMap.ToEvdev(k.vkCode, k.scanCode, (k.flags & 1) != 0);
            if (ev == 0) return (IntPtr)1;   // unknown or fake (AltGr Ctrl / extended Shift): swallow, don't send
            bool leave = false;
            lock (S)
            {
                if (!up)
                {
                    if (down.Contains(ev)) return (IntPtr)1;     // Windows auto-repeat
                    if (down.Count >= W.MAX_DOWN) return (IntPtr)1;
                    down.Add(ev);
                    recent.Add(new KeyEvent(++seq, ev, 1));
                    var hk = store.Settings.Hotkey;
                    if (hk.Count > 0 && hk.All(c => down.Contains((ushort)c))) leave = true;
                }
                else
                {
                    if (!down.Remove(ev)) return N.CallNextHookEx(IntPtr.Zero, code, wp, lp);   // pressed before entering: let Windows see the release
                    recent.Add(new KeyEvent(++seq, ev, 0));
                }
                if (recent.Count > W.MAX_EVENTS) recent.RemoveRange(0, recent.Count - W.MAX_EVENTS);
                dirty = true;
            }
            if (leave) Leave(); else SendNow();   // keys go out at once (the rate cap is for mouse moves)
            return (IntPtr)1;
        }

        // ================================================================ sender

        InputState Build(bool act)
        {
            var st = new InputState { Active = act, X = (ushort)Math.Round(px), Y = (ushort)Math.Round(py), WheelV = wheelV, WheelH = wheelH, Buttons = buttons };
            st.Events.AddRange(recent); st.Down.AddRange(down);
            return st;
        }

        long lastSend;   // Stopwatch ticks of the last input packet

        /// Builds and sends the current state. Packing and sending under one lock keeps packets in order.
        void SendNow()
        {
            lock (S)
            {
                if (!active) { dirty = false; return; }
                eng.SendInput(Build(true).Pack());
                dirty = false;
                lastSend = Stopwatch.GetTimestamp();
            }
        }

        void SendLoop()
        {
            N.timeBeginPeriod(1);                              // 1 ms sleeps for the mouse cadence
            long minGap = Stopwatch.Frequency / 250;           // mouse moves: at most 250 packets/s
            while (true)
            {
                wake.WaitOne(250);                             // a change, or the 250 ms keepalive
                long wait = minGap - (Stopwatch.GetTimestamp() - Interlocked.Read(ref lastSend));
                if (wait > 0) Thread.Sleep((int)Math.Ceiling(wait * 1000.0 / Stopwatch.Frequency));
                SendNow();
            }
        }

        // ================================================================ cursor

        void ShowCursor(bool show)
        {
            if (show)
            {
                if (!cursorHidden) return;
                N.SystemParametersInfo(0x57 /* SPI_SETCURSORS */, 0, IntPtr.Zero, 0);
                cursorHidden = false;
                N.SetCursorPos(park.X, park.Y);
                return;
            }
            if (cursorHidden) return;
            var and = Enumerable.Repeat((byte)0xFF, 128).ToArray(); var xor = new byte[128];
            foreach (uint id in new uint[] { 32512, 32513, 32514, 32515, 32516, 32642, 32643, 32644, 32645, 32646, 32648, 32649, 32650, 32651 })
            {
                var cur = N.CreateCursor(IntPtr.Zero, 0, 0, 32, 32, and, xor);
                N.SetSystemCursor(cur, id);
            }
            cursorHidden = true;
        }

        /// Called at startup: undoes a hidden cursor left behind by a crashed instance.
        public static void RestoreCursors() { N.SystemParametersInfo(0x57, 0, IntPtr.Zero, 0); }
    }

    public static class KeyMap
    {
        static readonly Dictionary<int, ushort> Ext = new Dictionary<int, ushort>
        {
            {0x1C,96},{0x1D,97},{0x35,98},{0x37,99},{0x38,100},{0x47,102},{0x48,103},{0x49,104},{0x4B,105},{0x4D,106},
            {0x4F,107},{0x50,108},{0x51,109},{0x52,110},{0x53,111},{0x5B,125},{0x5C,126},{0x5D,127},{0x20,113},{0x2E,114},
            {0x30,115},{0x22,164},{0x24,166},{0x10,165},{0x19,163},
            {0x46,119},   // Ctrl+Break arrives as E0 46: send Pause
            // browser / app keys (laptop Fn rows). Not Sleep/Power/Wake (would suspend the Pi) or Favorites (364 > 255).
            {0x6A,158},{0x69,159},{0x67,173},{0x68,128},{0x65,217},{0x32,172},{0x6C,155},{0x6D,226},{0x6B,157},{0x21,140},
        };

        public static ushort ToEvdev(uint vk, uint scan, bool extended)
        {
            if ((scan & 0x200) != 0) return 0;          // fake LCtrl Windows sends before AltGr
            if (vk == 0x13) return 119;                 // Pause (E1 1D 45)
            if (vk == 0x90) return 69;                  // NumLock (reported as extended 0x45)
            int sc = (int)(scan & 0xFF);
            // The low-level hook reports the real Right Shift as extended (E0 36, VK_RSHIFT), so it must not be
            // dropped as a fake shift. Fake shifts (NumLock + nav keys on PS/2 keyboards) are E0 2A / E0 AA;
            // a fake E0 36 only appears while Right Shift is already held, and passing it through is harmless.
            if (sc == 0x36 && (vk == 0xA1 || vk == 0x10)) return 54;
            if (extended)
            {
                ushort v; return Ext.TryGetValue(sc, out v) ? v : (ushort)0;   // fake E0 2A shifts drop here
            }
            if (sc == 0x54) return 99;                  // Alt+PrintScreen (SysRq)
            if (sc >= 0x01 && sc <= 0x58) return (ushort)sc;
            if (sc >= 0x64 && sc <= 0x6E) return (ushort)(183 + sc - 0x64);
            if (sc == 0x76) return 194;
            ushort o; return Other.TryGetValue(sc, out o) ? o : (ushort)0;
        }

        /// Non-extended scan codes outside 0x01-0x58: keypad = and , and the JIS / Korean keys.
        static readonly Dictionary<int, ushort> Other = new Dictionary<int, ushort>
        {
            {0x59,117},   // KP =
            {0x63,138},   // Help
            {0x7E,121},   // KP , (Brazilian)
            {0x70,93},    // Katakana/Hiragana
            {0x73,89},    // Ro
            {0x79,92},    // Henkan
            {0x7B,94},    // Muhenkan
            {0x7D,124},   // Yen
            {0xF1,122},   // Hanja
            {0xF2,123},   // Hangul
        };
    }

    static class N
    {
        public delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)] public struct KBDLLHOOKSTRUCT { public uint vkCode, scanCode, flags, time; public IntPtr extra; }
        [StructLayout(LayoutKind.Sequential)] public struct MSLLHOOKSTRUCT { public Point pt; public uint mouseData, flags, time; public IntPtr extra; }
        [StructLayout(LayoutKind.Sequential)] public struct RAWINPUTDEVICE { public ushort usUsagePage, usUsage; public uint dwFlags; public IntPtr hwndTarget; }
        [StructLayout(LayoutKind.Sequential)] public struct RAWINPUTHEADER { public uint dwType, dwSize; public IntPtr hDevice, wParam; }

        [DllImport("user32.dll", SetLastError = true)] public static extern IntPtr SetWindowsHookEx(int id, HookProc fn, IntPtr hMod, uint thread);
        [DllImport("user32.dll")] public static extern bool UnhookWindowsHookEx(IntPtr h);
        [DllImport("user32.dll")] public static extern IntPtr CallNextHookEx(IntPtr h, int code, IntPtr wp, IntPtr lp);
        [DllImport("kernel32.dll")] public static extern IntPtr GetModuleHandle(string name);
        [DllImport("user32.dll", SetLastError = true)] public static extern bool RegisterRawInputDevices(RAWINPUTDEVICE[] d, uint n, int size);
        [DllImport("user32.dll")] public static extern int GetRawInputData(IntPtr h, uint cmd, IntPtr data, ref int size, int hdrSize);
        [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
        [DllImport("user32.dll")] public static extern bool GetCursorPos(out Point p);
        [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, int msg, IntPtr wp, IntPtr lp);
        [DllImport("user32.dll")] public static extern IntPtr CreateCursor(IntPtr inst, int x, int y, int w, int h, byte[] and, byte[] xor);
        [DllImport("user32.dll")] public static extern bool SetSystemCursor(IntPtr cur, uint id);
        [DllImport("user32.dll")] public static extern bool SystemParametersInfo(uint action, uint param, IntPtr pv, uint winIni);
        [DllImport("user32.dll")] public static extern IntPtr SetProcessDpiAwarenessContext(IntPtr ctx);
        [DllImport("winmm.dll")] public static extern uint timeBeginPeriod(uint ms);
    }
}

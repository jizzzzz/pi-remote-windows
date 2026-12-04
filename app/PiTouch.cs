// Pi Remote touchpad reader: reads a Windows Precision Touchpad through Raw Input (works in the
// background) and turns finger contacts into 2-finger scroll, pinch, 3/4-finger swipes and a
// 3-finger tap. Loaded by PiRemote.ps1 with Add-Type.
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows.Forms;

public class PiTouch : NativeWindow, IDisposable
{
    public event Action<string> Log;
    public event Action<double, double> Scroll;      // millimetres of finger travel (x right, y down)
    public event Action<string> Gesture;              // swipe3_up, swipe4_left, tap3, pinch_in, ...
    public bool Verbose;

    const int WM_INPUT = 0x00FF;
    const uint RID_INPUT = 0x10000003, RIDI_PREPARSEDDATA = 0x20000005, RIDEV_INPUTSINK = 0x100;
    const int HIDP_STATUS_SUCCESS = 0x00110000;

    [StructLayout(LayoutKind.Sequential)]
    struct RAWINPUTDEVICE { public ushort UsagePage, Usage; public uint Flags; public IntPtr Target; }

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool RegisterRawInputDevices(RAWINPUTDEVICE[] d, uint n, uint size);
    [DllImport("user32.dll")]
    static extern uint GetRawInputData(IntPtr h, uint cmd, IntPtr data, ref uint size, uint headerSize);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern uint GetRawInputDeviceInfoW(IntPtr dev, uint cmd, IntPtr data, ref uint size);
    [DllImport("hid.dll")]
    static extern int HidP_GetCaps(IntPtr pp, byte[] caps);
    [DllImport("hid.dll")]
    static extern int HidP_GetValueCaps(int type, byte[] caps, ref ushort len, IntPtr pp);
    [DllImport("hid.dll")]
    static extern int HidP_GetUsageValue(int type, ushort page, ushort link, ushort usage, out uint value,
                                         IntPtr pp, byte[] report, uint len);
    [DllImport("hid.dll")]
    static extern int HidP_GetUsages(int type, ushort page, ushort link, ushort[] list, ref uint len,
                                     IntPtr pp, byte[] report, uint len2);

    class Axis { public int LMin, LMax; public double Mm; }
    class Dev
    {
        public IntPtr PP;
        public List<ushort> Fingers = new List<ushort>();          // link collections with X/Y
        public Dictionary<ushort, Axis> X = new Dictionary<ushort, Axis>(), Y = new Dictionary<ushort, Axis>();
        public ushort CountLink = 0xFFFF;
    }
    struct Contact { public uint Id; public double X, Y; }

    readonly Dictionary<IntPtr, Dev> devs = new Dictionary<IntPtr, Dev>();
    readonly Dictionary<uint, Contact> frame = new Dictionary<uint, Contact>();
    int expected, got;

    public PiTouch()
    {
        CreateHandle(new CreateParams());
        var d = new[] { new RAWINPUTDEVICE { UsagePage = 0x0D, Usage = 0x05, Flags = RIDEV_INPUTSINK, Target = Handle } };
        if (!RegisterRawInputDevices(d, 1, (uint)Marshal.SizeOf(typeof(RAWINPUTDEVICE))))
            throw new InvalidOperationException("RegisterRawInputDevices failed: " + Marshal.GetLastWin32Error());
    }

    public void Dispose()
    {
        foreach (var d in devs.Values) Marshal.FreeHGlobal(d.PP);
        devs.Clear();
        DestroyHandle();
    }

    void Say(string s) { var l = Log; if (l != null) l(s); }

    const int WM_APP_QUIT = 0x8000 + 0x51;
    [DllImport("user32.dll")]
    static extern bool PostMessageW(IntPtr h, int msg, IntPtr w, IntPtr l);
    public void PostQuit() { PostMessageW(Handle, WM_APP_QUIT, IntPtr.Zero, IntPtr.Zero); }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_APP_QUIT) { Application.ExitThread(); return; }
        if (m.Msg == WM_INPUT)
        {
            try { OnInput(m.LParam); } catch (Exception e) { Say("touch error: " + e.Message); }
        }
        base.WndProc(ref m);
    }

    void OnInput(IntPtr h)
    {
        uint hdr = (uint)(8 + 2 * IntPtr.Size), size = 0;
        GetRawInputData(h, RID_INPUT, IntPtr.Zero, ref size, hdr);
        if (size == 0) return;
        IntPtr buf = Marshal.AllocHGlobal((int)size);
        try
        {
            if (GetRawInputData(h, RID_INPUT, buf, ref size, hdr) != size) return;
            if (Marshal.ReadInt32(buf, 0) != 2) return;                 // RIM_TYPEHID
            IntPtr dev = Marshal.ReadIntPtr(buf, 8);
            int sizeHid = Marshal.ReadInt32(buf, (int)hdr), count = Marshal.ReadInt32(buf, (int)hdr + 4);
            Dev d = GetDev(dev);
            if (d == null) return;
            for (int i = 0; i < count; i++)
            {
                var report = new byte[sizeHid];
                Marshal.Copy(buf + (int)hdr + 8 + i * sizeHid, report, 0, sizeHid);
                OnReport(d, report);
            }
        }
        finally { Marshal.FreeHGlobal(buf); }
    }

    Dev GetDev(IntPtr h)
    {
        Dev d;
        if (devs.TryGetValue(h, out d)) return d;
        uint size = 0;
        GetRawInputDeviceInfoW(h, RIDI_PREPARSEDDATA, IntPtr.Zero, ref size);
        if (size == 0) return null;
        d = new Dev { PP = Marshal.AllocHGlobal((int)size) };
        GetRawInputDeviceInfoW(h, RIDI_PREPARSEDDATA, d.PP, ref size);
        var caps = new byte[64];
        HidP_GetCaps(d.PP, caps);
        ushort n = BitConverter.ToUInt16(caps, 48);
        var vc = new byte[72 * Math.Max(1, (int)n)];
        HidP_GetValueCaps(0, vc, ref n, d.PP);
        for (int i = 0; i < n; i++)
        {
            int o = i * 72;
            ushort page = BitConverter.ToUInt16(vc, o), link = BitConverter.ToUInt16(vc, o + 6);
            ushort usage = BitConverter.ToUInt16(vc, o + 56);
            if (vc[o + 12] != 0) usage = BitConverter.ToUInt16(vc, o + 56);   // range: UsageMin
            if (page == 0x0D && usage == 0x54) d.CountLink = link;
            if (page == 0x01 && (usage == 0x30 || usage == 0x31))
            {
                var a = new Axis { LMin = BitConverter.ToInt32(vc, o + 40), LMax = BitConverter.ToInt32(vc, o + 44) };
                int pMin = BitConverter.ToInt32(vc, o + 48), pMax = BitConverter.ToInt32(vc, o + 52);
                uint units = BitConverter.ToUInt32(vc, o + 36), exp = BitConverter.ToUInt32(vc, o + 32);
                int e = (int)(exp & 0xF); if (e > 7) e -= 16;
                double unitMm = (units & 0xFF) == 0x11 ? 10 : (units & 0xFF) == 0x13 ? 25.4 : 0;
                a.Mm = unitMm > 0 && pMax > pMin ? (pMax - pMin) * Math.Pow(10, e) * unitMm
                                                 : (usage == 0x30 ? 105 : 65);
                if (usage == 0x30) { d.X[link] = a; if (!d.Fingers.Contains(link)) d.Fingers.Add(link); }
                else d.Y[link] = a;
            }
        }
        d.Fingers.Sort();
        devs[h] = d;
        if (d.Fingers.Count > 0 && d.X.ContainsKey(d.Fingers[0]) && d.Y.ContainsKey(d.Fingers[0]))
            Say(string.Format("touchpad: {0} finger slots, {1:0}x{2:0} mm", d.Fingers.Count,
                              d.X[d.Fingers[0]].Mm, d.Y[d.Fingers[0]].Mm));
        return d;
    }

    bool Value(Dev d, byte[] r, ushort page, ushort link, ushort usage, out uint v)
    {
        return HidP_GetUsageValue(0, page, link, usage, out v, d.PP, r, (uint)r.Length) == HIDP_STATUS_SUCCESS;
    }

    bool Tip(Dev d, byte[] r, ushort link)
    {
        var list = new ushort[16]; uint len = 16;
        if (HidP_GetUsages(0, 0x0D, link, list, ref len, d.PP, r, (uint)r.Length) != HIDP_STATUS_SUCCESS) return false;
        for (int i = 0; i < len; i++) if (list[i] == 0x42) return true;
        return false;
    }

    void OnReport(Dev d, byte[] r)
    {
        uint cc;
        if (d.CountLink != 0xFFFF && Value(d, r, 0x0D, d.CountLink, 0x54, out cc) && cc > 0)
        {
            expected = (int)cc; got = 0; frame.Clear();
        }
        foreach (ushort link in d.Fingers)
        {
            if (got >= expected) break;
            uint id, x, y;
            if (!Value(d, r, 0x01, link, 0x30, out x) || !Value(d, r, 0x01, link, 0x31, out y)) continue;
            if (!Value(d, r, 0x0D, link, 0x51, out id)) id = link;
            got++;
            if (Tip(d, r, link))
            {
                Axis ax = d.X[link], ay = d.Y.ContainsKey(link) ? d.Y[link] : ax;
                frame[id] = new Contact {
                    Id = id,
                    X = (double)((int)x - ax.LMin) / Math.Max(1, ax.LMax - ax.LMin) * ax.Mm,
                    Y = (double)((int)y - ay.LMin) / Math.Max(1, ay.LMax - ay.LMin) * ay.Mm };
            }
        }
        if (got >= expected && expected > 0) { OnFrame(new List<Contact>(frame.Values)); expected = 0; }
    }

    // ---------------------------------------------------------------- gestures
    int fingers, maxFingers;
    double sx, sy, lx, ly, startDist, lastDist, travel;
    DateTime start;
    bool fired;
    string mode;                                   // null, "scroll", "pinch"

    void OnFrame(List<Contact> c)
    {
        int n = c.Count;
        if (Verbose) Say("frame " + n + (n > 0 ? string.Format(" {0:0.0},{1:0.0}", c[0].X, c[0].Y) : ""));
        if (n == 0)
        {
            if (maxFingers == 3 && !fired && travel < 3 && (DateTime.Now - start).TotalMilliseconds < 300) Fire("tap3");
            fingers = maxFingers = 0; fired = false; mode = null; travel = 0;
            return;
        }
        double cx = 0, cy = 0;
        foreach (var k in c) { cx += k.X; cy += k.Y; }
        cx /= n; cy /= n;
        double dist = n == 2 ? Math.Sqrt(Math.Pow(c[0].X - c[1].X, 2) + Math.Pow(c[0].Y - c[1].Y, 2)) : 0;
        if (maxFingers == 0) start = DateTime.Now;
        if (n != fingers)
        {
            fingers = n; sx = lx = cx; sy = ly = cy; startDist = lastDist = dist; mode = null;
            if (n > maxFingers) maxFingers = n;
            return;
        }
        double dx = cx - lx, dy = cy - ly;
        travel += Math.Abs(dx) + Math.Abs(dy);
        lx = cx; ly = cy;
        if (n == 2)
        {
            if (mode == null)
            {
                double moved = Math.Abs(cx - sx) + Math.Abs(cy - sy), spread = Math.Abs(dist - startDist);
                if (spread > 4 && spread > moved) mode = "pinch";
                else if (moved > 1.5) mode = "scroll";
            }
            if (mode == "scroll") { var s = Scroll; if (s != null) s(dx, dy); }
            else if (mode == "pinch" && lastDist > 0)
            {
                if (dist / lastDist > 1.3) { Fire("pinch_out"); lastDist = dist; }
                else if (dist / lastDist < 0.77) { Fire("pinch_in"); lastDist = dist; }
            }
        }
        else if ((n == 3 || n == 4) && !fired)
        {
            double tx = cx - sx, ty = cy - sy;
            if (Math.Max(Math.Abs(tx), Math.Abs(ty)) > 14)
            {
                string dir = Math.Abs(tx) > Math.Abs(ty) ? (tx > 0 ? "right" : "left") : (ty > 0 ? "down" : "up");
                Fire("swipe" + n + "_" + dir);
                fired = true;
            }
        }
    }

    void Fire(string g) { Say("gesture " + g); var e = Gesture; if (e != null) e(g); }
}

// Runs PiTouch on its own thread and hands what it sees to PiLink while OnPi is set (spec 7.4):
// two-finger scrolling as PiLink "scroll" commands (1/120-notch wheel units, 14 per mm of finger
// travel, natural direction by default) and gestures as "gesture" commands. Sink is a plain .NET
// delegate (PiLinkAgent.Send), never a PowerShell script block: it is called on the touch thread.
// While OnPi, Windows' own touchpad scroll/zoom and 3/4-finger gestures are paused so the
// laptop doesn't react too; they are restored when OnPi is cleared or on Stop(). PowerShell
// never gets callbacks from this thread: it reads Logs instead.
public class PiTouchBridge
{
    public readonly System.Collections.Concurrent.ConcurrentQueue<string> Logs =
        new System.Collections.Concurrent.ConcurrentQueue<string>();
    public volatile Action<string> Sink;            // one JSON command line to PiLink.exe
    public volatile bool Natural = true;            // fingers up = content up
    const double UnitsPerMm = 14.0;
    double remV, remH;                              // fractions of a wheel unit not sent yet
    readonly string restoreFile;
    System.Threading.Thread thread;
    PiTouch touch;
    volatile bool onPi;
    bool paused;

    const uint SPI_GETTOUCHPADPARAMETERS = 0x00AE, SPI_SETTOUCHPADPARAMETERS = 0x00AF;
    const int TP_SIZE = 44;
    [DllImport("user32.dll", SetLastError = true)]
    static extern bool SystemParametersInfoW(uint action, uint param, byte[] data, uint winIni);
    const string PTP = @"Software\Microsoft\Windows\CurrentVersion\PrecisionTouchPad";
    static readonly string[] GestureKeys = { "ThreeFingerSlideEnabled", "FourFingerSlideEnabled",
                                             "ThreeFingerTapEnabled", "FourFingerTapEnabled" };

    public PiTouchBridge(string restoreFile)
    {
        this.restoreFile = restoreFile;
        RestoreAfterCrash();
    }

    public void Start()
    {
        thread = new System.Threading.Thread(() =>
        {
            try
            {
                touch = new PiTouch();
                touch.Log += s => Logs.Enqueue(s);
                touch.Scroll += (dx, dy) => { if (onPi) SendScroll(dx, dy); };
                touch.Gesture += g => { if (onPi) Send("{\"cmd\":\"gesture\",\"g\":\"" + g + "\"}"); };   // names are [a-z0-9_]
                Application.Run();
                touch.Dispose();
            }
            catch (Exception e) { Logs.Enqueue("touch thread stopped: " + e.Message); }
        });
        thread.IsBackground = true;
        thread.SetApartmentState(System.Threading.ApartmentState.STA);
        thread.Start();
    }

    public bool OnPi
    {
        get { return onPi; }
        set { if (value == onPi) return; onPi = value; Pause(value); }
    }

    public void Stop()
    {
        OnPi = false;
        if (thread != null && thread.IsAlive)
        {
            try { touch.PostQuit(); } catch { }
            thread.Join(2000);
        }
    }

    void Send(string line)
    {
        var s = Sink;
        if (s != null) { try { s(line); } catch { } }
    }

    // dx right, dy down, in mm of finger travel. Wheel sign as Windows: +v = up, +h = right.
    // Natural: fingers up (dy < 0) move the content up = scroll down = negative v.
    void SendScroll(double dx, double dy)
    {
        double k = Natural ? 1 : -1;
        remV += dy * UnitsPerMm * k;
        remH += -dx * UnitsPerMm * k;
        int v = (int)Math.Truncate(remV), h = (int)Math.Truncate(remH);
        if (v == 0 && h == 0) return;
        remV -= v; remH -= h;
        Send("{\"cmd\":\"scroll\",\"v\":" + v + ",\"h\":" + h + "}");
    }

    // ---------------------------------------------------------------- pause Windows gestures
    void Pause(bool pause)
    {
        if (pause == paused) return;
        try
        {
            // Only 2-finger scroll/zoom are paused: they apply live and are never saved. The 3/4-finger
            // gesture registry values are NOT touched: Windows only reads them at sign-in, so
            // flipping them would just risk leaving the user's gestures off.
            if (pause) SetPanZoom(false);
            else
            {
                RestoreRegistry();
                SetPanZoom(true);
            }
            paused = pause;
        }
        catch (Exception e) { Logs.Enqueue("gesture pause failed: " + e.Message); }
    }

    void RestoreAfterCrash()
    {
        if (!System.IO.File.Exists(restoreFile)) return;
        try { RestoreRegistry(); SetPanZoom(true); Logs.Enqueue("restored touchpad settings from last run"); }
        catch (Exception e) { Logs.Enqueue("restore failed: " + e.Message); }
    }

    void RestoreRegistry()
    {
        if (!System.IO.File.Exists(restoreFile)) return;
        using (var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(PTP))
            foreach (var line in System.IO.File.ReadAllLines(restoreFile))
            {
                int eq = line.IndexOf('=');
                if (eq < 1) continue;
                string name = line.Substring(0, eq), val = line.Substring(eq + 1);
                if (val == "") k.DeleteValue(name, false);
                else k.SetValue(name, int.Parse(val), Microsoft.Win32.RegistryValueKind.DWord);
            }
        System.IO.File.Delete(restoreFile);
    }

    // panEnabled = bit 7, zoomEnabled = bit 8 of the second flags word (offset 16). Not saved to
    // the registry (winIni 0), so a reboot always brings the user's own setting back.
    public string ReadFlags()
    {
        var tp = new byte[TP_SIZE];
        BitConverter.GetBytes(1u).CopyTo(tp, 0);
        if (!SystemParametersInfoW(SPI_GETTOUCHPADPARAMETERS, TP_SIZE, tp, 0)) return "get failed " + Marshal.GetLastWin32Error();
        return Convert.ToString(BitConverter.ToUInt32(tp, 12), 2) + " / " + Convert.ToString(BitConverter.ToUInt32(tp, 16), 2);
    }

    void SetPanZoom(bool restore)
    {
        bool pan = false, zoom = false;
        if (restore)                                   // back to the user's own settings
            using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(PTP))
            {
                pan = k == null || Convert.ToInt32(k.GetValue("PanEnabled", 1)) != 0;
                zoom = k == null || Convert.ToInt32(k.GetValue("ZoomEnabled", 1)) != 0;
            }
        SetBits(pan, zoom);
    }

    void SetBits(bool pan, bool zoom)
    {
        bool on = pan;
        var tp = new byte[TP_SIZE];
        BitConverter.GetBytes(1u).CopyTo(tp, 0);                       // versionNumber
        if (!SystemParametersInfoW(SPI_GETTOUCHPADPARAMETERS, TP_SIZE, tp, 0))
        { Logs.Enqueue("touchpad params: get failed " + Marshal.GetLastWin32Error()); return; }
        uint flags = BitConverter.ToUInt32(tp, 16);
        flags = on ? flags | (1u << 7) : flags & ~(1u << 7);
        flags = zoom ? flags | (1u << 8) : flags & ~(1u << 8);
        BitConverter.GetBytes(flags).CopyTo(tp, 16);
        if (!SystemParametersInfoW(SPI_SETTOUCHPADPARAMETERS, TP_SIZE, tp, 0))
            Logs.Enqueue("touchpad params: set failed " + Marshal.GetLastWin32Error());
    }
}

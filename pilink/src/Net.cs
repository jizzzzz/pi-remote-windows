// PiLink network engine: discovery, pairing, handshake, sessions, rekey, reconnect, control messages.
// Single lock (L); two receive threads (IPv4 + IPv6 sockets) and one 20 ms tick thread.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;

namespace PiLink
{
    public sealed partial class Engine
    {
        public const int PORT = 4260;
        public const string APP = "PiRemote PiLink 0.2";

        readonly Store store;
        readonly Action<Dictionary<string, object>> emit;
        readonly Action<string> log;
        readonly object L = new object();
        Socket s4, s6;
        volatile bool running = true;
        public readonly string Boot = W.B64(C.Rand(8));
        long ctrlNext;

        public Action<bool, int, int> ShareChanged;   // on, pi_w, pi_h  (called outside the lock)
        Conn sharing;

        public Engine(Store store, Action<Dictionary<string, object>> emit, Action<string> log)
        {
            this.store = store; this.emit = emit; this.log = log;
            // Control ids must keep going up across app restarts (the receiver de-duplicates by id).
            ctrlNext = (long)(DateTime.UtcNow - new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds * 100;
        }

        static DateTime Now { get { return DateTime.UtcNow; } }

        // ================================================================ sockets

        public void Start()
        {
            s4 = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { EnableBroadcast = true };
            s4.Bind(new IPEndPoint(IPAddress.Any, 0));
            s6 = new Socket(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp);
            s6.Bind(new IPEndPoint(IPAddress.IPv6Any, 0));
            foreach (var s in new[] { s4, s6 })
            {
                try { s.IOControl(-1744830452 /* SIO_UDP_CONNRESET */, new byte[] { 0 }, null); } catch { }
                var t = new Thread(RecvLoop) { IsBackground = true, Name = "pilink-rx" }; t.Start(s);
            }
            new Thread(TickLoop) { IsBackground = true, Name = "pilink-tick" }.Start();
            lock (L) foreach (var p in store.Snapshot()) EnsureConn(p);
            log("engine started, udp4 :" + ((IPEndPoint)s4.LocalEndPoint).Port + " udp6 :" + ((IPEndPoint)s6.LocalEndPoint).Port);
        }

        public void Stop()
        {
            running = false;
            lock (L) foreach (var c in conns.Values) if (c.Live && c.ShareOn) SendCtrl(c, W.D("t", "share_stop"));
            Thread.Sleep(100);
            try { s4.Close(); s6.Close(); } catch { }
        }

        void Send(byte[] data, IPEndPoint ep)
        {
            if (ep == null || data.Length > W.MAX_DATAGRAM) return;
            try { (ep.AddressFamily == AddressFamily.InterNetworkV6 ? s6 : s4).SendTo(data, ep); }
            catch (SocketException) { } catch (ObjectDisposedException) { }
        }

        void RecvLoop(object o)
        {
            var s = (Socket)o; var buf = new byte[2048];
            while (running)
            {
                EndPoint ep = s.AddressFamily == AddressFamily.InterNetworkV6 ? (EndPoint)new IPEndPoint(IPAddress.IPv6Any, 0) : new IPEndPoint(IPAddress.Any, 0);
                int n;
                try { n = s.ReceiveFrom(buf, ref ep); }
                catch (SocketException) { continue; }
                catch (ObjectDisposedException) { return; }
                List<Action> after = null;
                try
                {
                    lock (L) after = OnPacket(buf, n, (IPEndPoint)ep);
                }
                catch (Exception e) { log("packet error: " + e.GetType().Name + " " + e.Message); }
                RunAfter(after);
            }
        }

        void TickLoop()
        {
            while (running)
            {
                Thread.Sleep(20);
                List<Action> after = null;
                try { lock (L) after = Tick(); }
                catch (Exception e) { log("tick error: " + e); }
                RunAfter(after);
            }
        }

        // Callbacks into the input layer run outside the lock (avoids lock-order deadlocks).
        List<Action> pendingAfter = new List<Action>();
        void Later(Action a) { pendingAfter.Add(a); }
        List<Action> TakeAfter() { var a = pendingAfter; pendingAfter = new List<Action>(); return a; }
        static void RunAfter(List<Action> a) { if (a != null) foreach (var x in a) x(); }

        List<Action> OnPacket(byte[] buf, int n, IPEndPoint src)
        {
            Dictionary<string, object> obj;
            var kind = W.Classify(buf, n, out obj);
            if (kind == "json")
            {
                switch ((string)obj["t"])
                {
                    case "here": OnHere(obj, src); break;
                    case "hs_resp": OnHsResp(obj, src); break;
                    case "pair_keys": case "pair_reveal_ok": case "pair_proof_ok": case "pair_confirm":
                    case "pair_confirm_ack": case "pair_abort": case "pair_busy":
                        OnPair(obj, src); break;
                }
            }
            else if (kind == "sealed") OnSealed(buf, n, src);
            return TakeAfter();
        }

        // ============================================================== discovery

        sealed class Found
        {
            public string Key, Name; public byte[] Id; public bool Pairing; public Peer Peer;
            public List<IPEndPoint> Addrs = new List<IPEndPoint>();
        }

        sealed class Scan
        {
            public byte[] Nonce; public DateTime Start, NextSend; public bool Ui;
            public Dictionary<string, Found> Found = new Dictionary<string, Found>();
            public List<Peer> Tagged = new List<Peer>();
        }

        Scan scan;

        static int DefaultRouteIfIndex()
        {
            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    var ip = ni.GetIPProperties();
                    if (!ip.GatewayAddresses.Any(g => !g.Address.Equals(IPAddress.Any) && !g.Address.Equals(IPAddress.IPv6Any))) continue;
                    try { return ip.GetIPv6Properties().Index; } catch { }
                }
            }
            catch { }
            return -1;
        }

        void StartScan(bool ui)
        {
            if (ui) lastFound.Clear();
            if (scan != null) { scan.Ui |= ui; if (ui) { scan.Start = Now; } return; }
            scan = new Scan { Nonce = C.Rand(16), Start = Now, NextSend = Now, Ui = ui, Tagged = store.Snapshot() };
        }

        void SendDiscover()
        {
            var msg = W.PackJson(W.D("t", "discover", "nonce", W.B64(scan.Nonce),
                "tags", scan.Tagged.Select(p => (object)W.B64(C.DiscTag(p.Dk, scan.Nonce))).ToArray()));
            Send(msg, new IPEndPoint(IPAddress.Broadcast, PORT));
            NetworkInterface[] nis;
            try { nis = NetworkInterface.GetAllNetworkInterfaces(); } catch { return; }
            foreach (var ni in nis)
            {
                if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                IPInterfaceProperties ip; try { ip = ni.GetIPProperties(); } catch { continue; }
                foreach (var ua in ip.UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork || ua.IPv4Mask == null) continue;
                    var a = ua.Address.GetAddressBytes(); var m = ua.IPv4Mask.GetAddressBytes();
                    if (m.All(b => b == 0)) continue;
                    var bc = new byte[4]; for (int i = 0; i < 4; i++) bc[i] = (byte)(a[i] | ~m[i]);
                    Send(msg, new IPEndPoint(new IPAddress(bc), PORT));
                }
                if (!ni.SupportsMulticast) continue;
                int idx; try { idx = ip.GetIPv6Properties().Index; } catch { continue; }
                try
                {
                    s6.SetSocketOption(SocketOptionLevel.IPv6, SocketOptionName.MulticastInterface, idx);
                    s6.SendTo(msg, new IPEndPoint(new IPAddress(IPAddress.Parse("ff02::1").GetAddressBytes(), idx), PORT));
                }
                catch (SocketException) { }
            }
        }

        void OnHere(Dictionary<string, object> o, IPEndPoint src)
        {
            if (scan == null || !C.MacOk(scan.Nonce, W.D64(o.ContainsKey("nonce") ? o["nonce"] : null, 16))) return;
            Found f = null;
            var rtag = W.D64(o.ContainsKey("rtag") ? o["rtag"] : null, 16);
            Peer matched = null;
            if (rtag != null)
                foreach (var p in scan.Tagged)
                    if (C.MacOk(C.DiscRtag(p.Dk, scan.Nonce), rtag)) { matched = p; break; }
            bool pairing = o.ContainsKey("pairing") && o["pairing"] is bool && (bool)o["pairing"];
            var id = W.D64(o.ContainsKey("id") ? o["id"] : null, 16);
            if (matched != null) id = matched.Id;
            if (id == null) return;
            if (matched == null) matched = store.Find(id);   // a paired Pi with its pairing window open
            var key = BitConverter.ToString(id).Replace("-", "").ToLowerInvariant();
            if (!scan.Found.TryGetValue(key, out f)) scan.Found[key] = f = new Found { Key = key, Id = id };
            f.Pairing |= pairing;
            if (matched != null) { f.Peer = matched; f.Name = matched.Name; }
            else if (pairing) f.Name = W.CleanName(o.ContainsKey("name") ? o["name"] : null, "Pi");
            if (!f.Addrs.Any(a => a.Equals(src))) { f.Addrs.Add(src); SortAddrs(f.Addrs); }
            if (scan.Ui) EmitScan(false);
            if (f.Peer != null)
            {
                Conn c; if (conns.TryGetValue(f.Key, out c)) { c.LastAnswer = Now; c.OnFound(f.Addrs); }
            }
        }

        static void SortAddrs(List<IPEndPoint> a)
        {
            int dr = DefaultRouteIfIndex();
            Func<IPEndPoint, int> rank = e =>
            {
                if (e.AddressFamily == AddressFamily.InterNetworkV6 && e.Address.IsIPv6LinkLocal) return e.Address.ScopeId == dr ? 0 : 2;
                if (e.AddressFamily == AddressFamily.InterNetwork) return 1;
                return 3;
            };
            var sorted = a.OrderBy(rank).ToList(); a.Clear(); a.AddRange(sorted);
        }

        void EmitScan(bool done)
        {
            emit(W.D("ev", "scan", "done", done, "devices", scan.Found.Values.Select(f => (object)W.D(
                "id", f.Key, "name", f.Name ?? "Pi", "pairing", f.Pairing, "paired", f.Peer != null,
                "addr", f.Addrs.Count > 0 ? f.Addrs[0].ToString() : "")).ToArray()));
        }

        void TickScan()
        {
            if (scan == null) return;
            var age = (Now - scan.Start).TotalSeconds;
            bool allKnown = !scan.Ui && conns.Values.Where(c => c.NeedsAddr).All(c => c.Cands.Count > 0);
            if (age >= 5 || (allKnown && age >= 1.2))
            {
                if (scan.Ui) EmitScan(true);
                foreach (var kv in scan.Found) lastFound[kv.Key] = kv.Value;
                scan = null; return;
            }
            if (Now >= scan.NextSend && age < 4.5) { SendDiscover(); scan.NextSend = Now.AddSeconds(1); }
        }

        public void Discover() { lock (L) StartScan(true); }

        // ================================================================ pairing

        sealed class Pairing
        {
            public byte[] Pid, EphPriv, EphPub, Rand, Commit, T, Kc, Dk, PiPub, PiEph, PiRand;
            public string PiName, Stage, Fp, Code;   // hello -> reveal -> code -> proof -> fingerprint -> done
            public IPEndPoint Addr; public List<IPEndPoint> Addrs;
            public byte[] Msg; public int Tries; public DateTime Next, Started;
            public bool LocalOk, PeerOk, Acked;
        }

        Pairing pairing;

        public void PairStart(string idHex)
        {
            lock (L)
            {
                Found f = null;
                if (scan != null) scan.Found.TryGetValue(idHex, out f);
                if (f == null) f = lastFound.ContainsKey(idHex) ? lastFound[idHex] : null;
                if (f == null || !f.Pairing || f.Addrs.Count == 0) { PairEvent("failed", "not_found"); return; }
                if (pairing != null) { if (pairing.Stage == "done") { Wipe(pairing); pairing = null; } else PairAbort("cancel"); }
                var p = pairing = new Pairing { Pid = C.Rand(8), EphPriv = C.XNewPriv(), Rand = C.Rand(16), Started = Now, Addrs = f.Addrs.ToList() };
                p.Addr = p.Addrs[0];
                p.EphPub = C.XPub(p.EphPriv);
                p.Commit = C.PairCommit(store.IdPub, p.EphPub, p.Rand);
                p.Stage = "hello";
                PairSend(W.PackJson(W.D("t", "pair_hello", "pid", W.B64(p.Pid), "name", store.Name, "commit", W.B64(p.Commit))));
                PairEvent("connecting");
                log("pairing: hello sent to " + p.Addr);
            }
        }

        readonly Dictionary<string, Found> lastFound = new Dictionary<string, Found>();

        void PairSend(byte[] msg) { var p = pairing; p.Msg = msg; p.Tries = 1; p.Next = Now.AddSeconds(1); Send(msg, p.Addr); }

        void PairEvent(string stage, string reason = null)
        {
            var d = W.D("ev", "pair", "stage", stage);
            if (pairing != null) { d["name"] = pairing.PiName ?? ""; if (pairing.Fp != null && stage == "fingerprint") d["fp"] = pairing.Fp; }
            if (reason != null) d["reason"] = reason;
            emit(d);
        }

        void PairAbort(string reason, bool notify = true)
        {
            var p = pairing; if (p == null) return;
            if (notify) Send(W.PackJson(W.D("t", "pair_abort", "pid", W.B64(p.Pid), "reason", reason)), p.Addr);
            pairing = null;
            Wipe(p);
            PairEvent("failed", reason);
            log("pairing ended: " + reason);
        }

        static void Wipe(Pairing p)
        {
            foreach (var b in new[] { p.EphPriv, p.Kc, p.Dk }) if (b != null) Array.Clear(b, 0, b.Length);
        }

        public void PairCode(string code)
        {
            lock (L)
            {
                var p = pairing;
                if (p == null || p.Stage != "code" || code == null || code.Length != 4 || !code.All(char.IsDigit)) return;
                p.Code = code; p.Stage = "proof";
                PairSend(W.PackJson(W.D("t", "pair_proof", "pid", W.B64(p.Pid), "mac", W.B64(C.PairProof(p.Kc, "PC", p.T, code)))));
                PairEvent("verifying");
            }
        }

        public void PairMatch()
        {
            lock (L)
            {
                var p = pairing;
                if (p == null || p.Stage != "fingerprint" || p.LocalOk) return;
                p.LocalOk = true;
                PairSend(W.PackJson(W.D("t", "pair_confirm", "pid", W.B64(p.Pid), "mac", W.B64(C.PairConfirm(p.Kc, "OK-PC", p.T)))));
                PairEvent("waiting");
                PairMaybeFinish();
            }
        }

        public void PairCancel() { lock (L) if (pairing != null && pairing.Stage != "done") PairAbort("cancel"); }

        void PairMaybeFinish()
        {
            var p = pairing;
            if (p == null || !p.LocalOk || !p.PeerOk) return;
            var peer = new Peer { IdPub = p.PiPub, Id = C.DeviceId(p.PiPub), Dk = (byte[])p.Dk.Clone(), Name = p.PiName, Fp = p.Fp,
                                  PairedAt = (DateTime.UtcNow - new DateTime(1970, 1, 1)).TotalSeconds };
            store.AddPeer(peer);
            p.Stage = "done";
            PairEvent("done");
            log("paired with " + peer.Name + " (" + peer.Fp + ")");
            // Linger until our confirm is acked (or the retransmits run out), then clear.
            var c = EnsureConn(peer);
            c.Peer = peer; c.Live = false; c.Cur = null; c.Old = null; c.Hs = null; c.Pending.Clear(); c.Seen.Clear(); c.PeerBoot = null;
            c.Cands = p.Addrs.ToList(); c.Kick();
            EmitDevices();
        }

        void OnPair(Dictionary<string, object> o, IPEndPoint src)
        {
            var p = pairing; if (p == null) return;
            var t = (string)o["t"];
            if (t == "pair_busy") { if (p.Stage == "hello") PairAbort("busy", false); return; }
            if (!C.MacOk(p.Pid, W.D64(o.ContainsKey("pid") ? o["pid"] : null, 8))) return;
            p.Addr = src;
            switch (t)
            {
                case "pair_abort":
                    if (p.Stage == "done") return;
                    var r = W.Str(o, "reason") ?? "cancel";
                    PairAbort(r.Length > 20 ? r.Substring(0, 20) : r, false); return;
                case "pair_keys":
                    if (p.Stage != "hello") return;
                    p.PiPub = W.D64(o.ContainsKey("id_pub") ? o["id_pub"] : null, 32);
                    p.PiEph = W.D64(o.ContainsKey("eph_pub") ? o["eph_pub"] : null, 32);
                    p.PiRand = W.D64(o.ContainsKey("rand") ? o["rand"] : null, 16);
                    if (p.PiPub == null || p.PiEph == null || p.PiRand == null || p.PiPub.SequenceEqual(store.IdPub)) { PairAbort("bad_keys"); return; }
                    p.PiName = W.CleanName(o.ContainsKey("name") ? o["name"] : null, "Pi");
                    p.T = C.PairTranscript(store.IdPub, p.EphPub, p.Rand, p.PiPub, p.PiEph, p.PiRand);
                    try { C.PairKeys(C.X25519(p.EphPriv, p.PiEph), p.T, out p.Kc, out p.Dk); }
                    catch { PairAbort("bad_keys"); return; }
                    p.Stage = "reveal";
                    PairSend(W.PackJson(W.D("t", "pair_reveal", "pid", W.B64(p.Pid), "id_pub", W.B64(store.IdPub), "eph_pub", W.B64(p.EphPub), "rand", W.B64(p.Rand))));
                    return;
                case "pair_reveal_ok":
                    if (p.Stage != "reveal") return;
                    p.Stage = "code"; p.Msg = null;
                    PairEvent("code");
                    return;
                case "pair_proof_ok":
                    if (p.Stage != "proof") return;
                    if (!C.MacOk(C.PairProof(p.Kc, "PI", p.T, p.Code), W.D64(o.ContainsKey("mac") ? o["mac"] : null, 32))) { PairAbort("bad_code"); return; }
                    p.Stage = "fingerprint"; p.Msg = null;
                    p.Fp = C.Fingerprint(p.T);
                    PairEvent("fingerprint");
                    return;
                case "pair_confirm":
                    if (p.Stage != "fingerprint" && p.Stage != "done") return;
                    if (!C.MacOk(C.PairConfirm(p.Kc, "OK-PI", p.T), W.D64(o.ContainsKey("mac") ? o["mac"] : null, 32))) return;
                    Send(W.PackJson(W.D("t", "pair_confirm_ack", "pid", W.B64(p.Pid))), src);
                    if (!p.PeerOk) { p.PeerOk = true; PairMaybeFinish(); }
                    return;
                case "pair_confirm_ack":
                    if (!p.LocalOk) return;
                    p.Acked = true; p.Msg = null;
                    return;
            }
        }

        void TickPair()
        {
            var p = pairing; if (p == null) return;
            if (p.Stage != "done" && (Now - p.Started).TotalSeconds > 120) { PairAbort("timeout"); return; }
            // A finished pairing keeps answering the Pi's P6 until 120 s from P1.
            if (p.Stage == "done" && (Now - p.Started).TotalSeconds > 120) { pairing = null; Wipe(p); return; }
            if (p.Msg == null || Now < p.Next) return;
            if (p.Tries >= 5 && !p.LocalOk)   // P1/P3/P4: 5 tries. P6: every 1 s until acked (120 s cap above).
            {
                if (p.Stage == "hello" && p.Addrs.Count > 1) { p.Addrs.RemoveAt(0); p.Addr = p.Addrs[0]; p.Tries = 0; }
                else { PairAbort("no_answer", false); return; }
            }
            p.Tries++; p.Next = Now.AddSeconds(1); Send(p.Msg, p.Addr);
        }

        // ============================================================ connections

        sealed class Hs
        {
            public byte[] EphPriv, N, Init, Msg; public IPEndPoint Addr; public int Tries; public DateTime Next; public bool Rekey;
        }

        sealed class PendingCtrl { public byte[] Inner; public int Tries; public DateTime Next; }

        sealed class Conn
        {
            public Peer Peer; public string State = "searching";   // searching | connecting | connected | reconnecting
            public List<IPEndPoint> Cands = new List<IPEndPoint>();
            public IPEndPoint Addr;
            public Session Cur, Old; public DateTime OldUntil, LastPong, NextPing, NextRekey, NextAttempt, FoundAt;
            public double Backoff = 2;
            public Hs Hs;
            public bool Live, ShareOn, EverLive;
            public int PiW = 1920, PiH = 1080;
            public readonly Dictionary<long, PendingCtrl> Pending = new Dictionary<long, PendingCtrl>();
            public readonly Dictionary<long, DateTime> Seen = new Dictionary<long, DateTime>();
            public bool NeedsAddr { get { return !Live && Hs == null; } }
            public string PeerBoot;
            public DateTime LastAnswer = DateTime.UtcNow;   // last discovery reply or session packet
            public void OnFound(List<IPEndPoint> addrs) { if (NeedsAddr) { Cands = addrs.ToList(); if (FoundAt == default(DateTime)) FoundAt = DateTime.UtcNow; } }
            public void Kick() { NextAttempt = DateTime.UtcNow; Backoff = 2; }
        }

        readonly Dictionary<string, Conn> conns = new Dictionary<string, Conn>();

        Conn EnsureConn(Peer p)
        {
            Conn c;
            if (!conns.TryGetValue(p.IdHex, out c)) { conns[p.IdHex] = c = new Conn { Peer = p, NextAttempt = Now }; ConnEvent(c); }
            return c;
        }

        void ConnEvent(Conn c)
        {
            emit(W.D("ev", "conn", "id", c.Peer.IdHex, "name", c.Peer.Name, "state", c.State,
                     "addr", c.Addr != null ? c.Addr.ToString() : "", "sharing", c.ShareOn));
        }

        void SetState(Conn c, string s) { if (c.State != s) { c.State = s; log(c.Peer.Name + ": " + s); ConnEvent(c); } }

        void StartHs(Conn c, IPEndPoint addr, bool rekey)
        {
            var h = new Hs { EphPriv = C.XNewPriv(), N = C.Rand(16), Addr = addr, Rekey = rekey };
            var eph = C.XPub(h.EphPriv);
            h.Init = C.HsInitBytes(store.Id, c.Peer.Id, eph, h.N);
            h.Msg = W.PackJson(W.D("t", "hs_init", "from", W.B64(store.Id), "to", W.B64(c.Peer.Id), "eph", W.B64(eph), "n", W.B64(h.N),
                                   "sig", W.B64(C.EdSign(store.IdPriv, h.Init))));
            h.Tries = 1; h.Next = Now.AddSeconds(1);
            c.Hs = h;
            if (!rekey && c.State != "offline") SetState(c, c.EverLive ? "reconnecting" : "connecting");
            Send(h.Msg, addr);
        }

        void OnHsResp(Dictionary<string, object> o, IPEndPoint src)
        {
            var from = W.D64(o.ContainsKey("from") ? o["from"] : null, 16);
            if (from == null) return;
            Conn c = conns.Values.FirstOrDefault(x => x.Hs != null && x.Peer.Id.SequenceEqual(from));
            if (c == null) return;
            var h = c.Hs;
            var eph = W.D64(o.ContainsKey("eph") ? o["eph"] : null, 32); var n = W.D64(o.ContainsKey("n") ? o["n"] : null, 16);
            var sid = W.D64(o.ContainsKey("sid") ? o["sid"] : null, 8); var sig = W.D64(o.ContainsKey("sig") ? o["sig"] : null, 64);
            if (eph == null || n == null || sid == null || sig == null) return;
            if (!C.EdVerify(c.Peer.IdPub, sig, C.HsRespBytes(h.Init, c.Peer.Id, eph, n, sid))) { log(c.Peer.Name + ": bad handshake signature from " + src); return; }
            byte[] k1, k2;
            try { C.SessionKeys(C.X25519(h.EphPriv, eph), h.N, n, store.Id, c.Peer.Id, sid, out k1, out k2); }
            catch { return; }
            Array.Clear(h.EphPriv, 0, 32);
            c.Hs = null;
            if (c.Cur != null) { c.Old = c.Cur; c.OldUntil = Now.AddSeconds(10); }
            c.Cur = new Session(sid, k1, k2);
            c.Addr = src;
            c.Live = true; c.EverLive = true; c.Backoff = 2;
            c.LastPong = Now; c.NextRekey = Now.AddSeconds(120);
            Seal(c, new[] { W.IN_PING }); c.NextPing = Now.AddSeconds(2);
            SendCtrl(c, W.D("t", "hello", "name", store.Name, "app", APP, "caps", new object[] { "input-v1" }, "boot", Boot));
            if (!h.Rekey) log(c.Peer.Name + ": session up via " + src);
            SetState(c, "connected");
            ConnEvent(c);
        }

        void Seal(Conn c, byte[] inner) { if (c.Cur != null) Send(c.Cur.Seal(inner), c.Addr); }

        void SendCtrl(Conn c, Dictionary<string, object> obj)
        {
            long id = ++ctrlNext;
            obj["id"] = id;
            var inner = W.Control(obj);
            c.Pending[id] = new PendingCtrl { Inner = inner, Tries = 1, Next = Now.AddMilliseconds(500) };
            Seal(c, inner);
        }

        void OnSealed(byte[] buf, int n, IPEndPoint src)
        {
            foreach (var c in conns.Values)
            {
                Session s = null;
                if (c.Cur != null && Same(c.Cur.Sid, buf, 4)) s = c.Cur;
                else if (c.Old != null && Same(c.Old.Sid, buf, 4)) s = c.Old;
                if (s == null) continue;
                var inner = s.Open(buf, n);
                if (inner == null || inner.Length == 0) return;
                if (s == c.Cur) c.Addr = src;   // roaming: follow the last authenticated packet
                c.LastAnswer = Now;
                switch (inner[0])
                {
                    case W.IN_PONG: c.LastPong = Now; break;
                    case W.IN_CONTROL: OnControl(c, W.ParseControl(inner)); break;
                }
                return;
            }
        }

        static bool Same(byte[] sid, byte[] buf, int off) { for (int i = 0; i < 8; i++) if (sid[i] != buf[off + i]) return false; return true; }

        void OnControl(Conn c, Dictionary<string, object> o)
        {
            if (o == null) return;
            var t = (string)o["t"];
            long id; object idv;
            if (!o.TryGetValue("id", out idv) || idv == null || !(idv is int || idv is long)) return;
            id = Convert.ToInt64(idv);
            if (t == "ack") { c.Pending.Remove(id); return; }
            Seal(c, W.Control(W.D("t", "ack", "id", id)));
            if (t == "hello")
            {
                // The receiver restarts its ids at 1 with a new boot: forget the ids already handled.
                var boot = W.Str(o, "boot");
                if (boot != null && c.PeerBoot != null && boot != c.PeerBoot) { c.Seen.Clear(); log(c.Peer.Name + ": receiver restarted"); }
                if (boot != null) c.PeerBoot = boot;
            }
            if (c.Seen.ContainsKey(id)) return;
            c.Seen[id] = Now;
            switch (t)
            {
                case "share_request":
                    log(c.Peer.Name + ": share requested");
                    if (c.Peer.AlwaysAllow) { log(c.Peer.Name + ": accepted without asking (always allow is on)"); SendCtrl(c, W.D("t", "share_accept")); emit(W.D("ev", "notice", "text", "Sharing with " + c.Peer.Name + " (always allowed)")); }
                    else emit(W.D("ev", "share_request", "id", c.Peer.IdHex, "name", c.Peer.Name));
                    break;
                case "share_state":
                    bool on = o.ContainsKey("on") && o["on"] is bool && (bool)o["on"];
                    SetShare(c, on);
                    break;
                case "share_stop":
                    SetShare(c, false);
                    break;
                case "screen":
                    int w = ToInt(o, "w"), hh = ToInt(o, "h");
                    if (w >= 100 && w <= 32768 && hh >= 100 && hh <= 32768)
                    {
                        c.PiW = w; c.PiH = hh;
                        if (c == sharing) { var cw = w; var ch = hh; Later(() => { var f = ShareChanged; if (f != null) f(true, cw, ch); }); }
                    }
                    break;
                case "hello":
                    break;
                case "clip": OnClip(c, o); break;               // Extras.cs
                case "file_offer": OnFileOffer(c, o); break;
                case "file_cancel": OnFileCancel(c, o); break;
            }
        }

        static int ToInt(Dictionary<string, object> o, string k) { object v; if (!o.TryGetValue(k, out v)) return 0; try { return Convert.ToInt32(v); } catch { return 0; } }

        void SetShare(Conn c, bool on)
        {
            if (c.ShareOn == on && (!on || sharing == c)) return;
            if (on && sharing != null && sharing != c)
            {
                // One Pi at a time: stop the other one.
                SendCtrl(sharing, W.D("t", "share_stop")); sharing.ShareOn = false; ConnEvent(sharing);
            }
            c.ShareOn = on;
            if (on) sharing = c; else if (sharing == c) sharing = null;
            log(c.Peer.Name + ": sharing " + (on ? "on" : "off"));
            emit(W.D("ev", "share", "id", c.Peer.IdHex, "name", c.Peer.Name, "on", on));
            ConnEvent(c);
            int pw = c.PiW, ph = c.PiH;
            Later(() => { var f = ShareChanged; if (f != null) f(on, pw, ph); });
        }

        List<Action> Tick()
        {
            TickScan();
            TickPair();
            var now = Now;
            foreach (var c in conns.Values.ToList())
            {
                foreach (var k in c.Seen.Where(kv => (now - kv.Value).TotalSeconds > 120).Select(kv => kv.Key).ToList()) c.Seen.Remove(k);
                if (c.Old != null && now > c.OldUntil) c.Old = null;

                if (c.Live)
                {
                    if ((now - c.LastPong).TotalSeconds > 6)
                    {
                        log(c.Peer.Name + ": no pong for 6 s, reconnecting");
                        c.Live = false; c.Cur = null; c.Old = null; c.Hs = null; c.Pending.Clear();
                        c.Cands.Clear(); c.FoundAt = default(DateTime);
                        if (c.ShareOn) SetShareLost(c);
                        c.Backoff = 2; c.NextAttempt = now;
                        SetState(c, "reconnecting");
                        continue;
                    }
                    if (now >= c.NextPing) { Seal(c, new[] { W.IN_PING }); c.NextPing = now.AddSeconds(2); }
                    foreach (var kv in c.Pending.ToList())
                    {
                        if (now < kv.Value.Next) continue;
                        if (kv.Value.Tries >= 10) { c.Pending.Remove(kv.Key); continue; }
                        kv.Value.Tries++; kv.Value.Next = now.AddMilliseconds(500); Seal(c, kv.Value.Inner);
                    }
                    if (c.Hs == null && (now >= c.NextRekey || (c.Cur != null && c.Cur.SendCtr >= C.REKEY_PACKETS - 64)))
                        StartHs(c, c.Addr, true);
                }

                if (c.Hs != null && now >= c.Hs.Next)
                {
                    if (c.Hs.Tries >= 3)
                    {
                        var failed = c.Hs.Addr; var wasRekey = c.Hs.Rekey; c.Hs = null;
                        if (wasRekey) { c.NextRekey = now.AddSeconds(2); }
                        else
                        {
                            c.Cands.Remove(failed);
                            if (c.Cands.Count > 0) StartHs(c, c.Cands[0], false);
                            else { c.NextAttempt = now.AddSeconds(c.Backoff); c.Backoff = Math.Min(30, c.Backoff * 2); }
                        }
                    }
                    else { c.Hs.Tries++; c.Hs.Next = now.AddSeconds(1); Send(c.Hs.Msg, c.Hs.Addr); }
                }

                if (!c.Live && c.State != "offline" && (now - c.LastAnswer).TotalSeconds > 30)
                    SetState(c, "offline");   // the Pi may have forgotten this PC: UI offers "Pair again"
                if (!c.Live && c.Hs == null)
                {
                    // Wait briefly after the first reply so a preferred fe80:: answer can arrive too.
                    if (c.Cands.Count > 0 && (c.FoundAt == default(DateTime) || (now - c.FoundAt).TotalMilliseconds > 300))
                    { c.FoundAt = default(DateTime); StartHs(c, c.Cands[0], false); }
                    else if (c.Cands.Count == 0 && now >= c.NextAttempt && scan == null)
                    {
                        StartScan(false);
                        c.NextAttempt = now.AddSeconds(c.Backoff); c.Backoff = Math.Min(30, c.Backoff * 2);
                        if (c.State == "connected") SetState(c, "reconnecting");
                    }
                }
            }
            return TakeAfter();
        }

        void SetShareLost(Conn c)
        {
            // Session lost: input returns to Windows. The Pi keeps sharing for 30 s and re-sends
            // share_state on:true after the reconnect, which turns capture back on.
            c.ShareOn = false;
            if (sharing == c) sharing = null;
            emit(W.D("ev", "share", "id", c.Peer.IdHex, "name", c.Peer.Name, "on", false, "lost", true));
            Later(() => { var f = ShareChanged; if (f != null) f(false, 0, 0); });
        }

        // ============================================================== public API

        // Test-only: PILINK_TEST_DROP=0.1 drops 10% of outgoing input packets (loss testing).
        static readonly double TestDrop = ParseDrop(Environment.GetEnvironmentVariable("PILINK_TEST_DROP"));
        static double ParseDrop(string s) { double d; return double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out d) && d > 0 && d < 1 ? d : 0; }
        readonly Random dropRng = new Random();

        public bool SendInput(byte[] inner)
        {
            lock (L)
            {
                var c = sharing;
                if (c == null || !c.Live || c.Cur == null) return false;
                if (TestDrop > 0 && dropRng.NextDouble() < TestDrop) { c.Cur.Seal(inner); return true; }   // burn the counter, drop the packet
                Seal(c, inner);
                return true;
            }
        }

        public void ShareAnswer(string idHex, bool accept, bool always)
        {
            lock (L)
            {
                Conn c; if (!conns.TryGetValue(idHex, out c) || !c.Live) return;
                if (accept && always && !c.Peer.AlwaysAllow) { c.Peer.AlwaysAllow = true; store.Save(); }
                SendCtrl(c, W.D("t", accept ? "share_accept" : "share_decline"));
            }
        }

        /// The PC user starts sharing from the tray. The Pi answers share_state on (or off if busy).
        public void RequestShare(string idHex)
        {
            lock (L)
            {
                Conn c = idHex != null && conns.ContainsKey(idHex) ? conns[idHex] : conns.Values.FirstOrDefault(x => x.Live);
                if (c == null || !c.Live) { emit(W.D("ev", "notice", "text", "Pi not connected")); return; }
                SendCtrl(c, W.D("t", "share_request"));
            }
        }

        public void StopShare()
        {
            lock (L)
            {
                var c = sharing; if (c == null) return;
                if (c.Live) SendCtrl(c, W.D("t", "share_stop"));
                SetShare(c, false);
            }
            RunAfter(TakeAfterLocked());
        }

        List<Action> TakeAfterLocked() { lock (L) return TakeAfter(); }

        public void Remove(string idHex)
        {
            lock (L)
            {
                Conn c;
                if (conns.TryGetValue(idHex, out c))
                {
                    if (c.ShareOn && c.Live) SendCtrl(c, W.D("t", "share_stop"));
                    if (sharing == c) { sharing = null; Later(() => { var f = ShareChanged; if (f != null) f(false, 0, 0); }); }
                    conns.Remove(idHex);
                }
                store.Remove(idHex);
                EmitDevices();
            }
            RunAfter(TakeAfterLocked());
        }

        public void SetAlwaysAllow(string idHex, bool v)
        {
            lock (L)
            {
                var p = store.Snapshot().FirstOrDefault(x => x.IdHex == idHex);
                if (p == null || p.AlwaysAllow == v) return;
                p.AlwaysAllow = v; store.Save(); EmitDevices();
                log(p.Name + ": always allow " + (v ? "on (share requests are accepted without asking)" : "off (share requests ask first)"));
            }
        }

        public void ResetIdentity()
        {
            lock (L)
            {
                foreach (var c in conns.Values) if (c.ShareOn && c.Live) SendCtrl(c, W.D("t", "share_stop"));
                conns.Clear(); sharing = null;
                store.ResetIdentity();
                EmitDevices();
                Later(() => { var f = ShareChanged; if (f != null) f(false, 0, 0); });
            }
            RunAfter(TakeAfterLocked());
        }

        public void EmitDevices()
        {
            lock (L)
            {
                emit(W.D("ev", "devices", "pc_name", store.Name, "pc_id", BitConverter.ToString(store.Id).Replace("-", "").ToLowerInvariant(),
                    "devices", store.Snapshot().Select(p =>
                    {
                        Conn c; conns.TryGetValue(p.IdHex, out c);
                        return (object)W.D("id", p.IdHex, "name", p.Name, "fp", p.Fp, "paired_at", p.PairedAt, "always_allow", p.AlwaysAllow,
                                           "state", c != null ? c.State : "offline", "sharing", c != null && c.ShareOn,
                                           "addr", c != null && c.Addr != null ? c.Addr.ToString() : "");
                    }).ToArray()));
            }
        }

    }
}

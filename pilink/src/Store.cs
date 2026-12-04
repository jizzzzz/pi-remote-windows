// Identity key, paired Pis and PiLink settings in %APPDATA%\PiRemote\pilink.json.
// The identity private key and every discovery key are protected with DPAPI (CurrentUser).
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace PiLink
{
    public sealed class Peer
    {
        public byte[] IdPub, Id, Dk;
        public string Name, Fp;
        public double PairedAt;       // unix seconds
        public bool AlwaysAllow;
        public string IdHex { get { return BitConverter.ToString(Id).Replace("-", "").ToLowerInvariant(); } }
    }

    public sealed class Settings
    {
        public string Edge = "right";              // where the Pi is: left | right | top | bottom
        public double Speed = 1.0;
        public List<int> Hotkey = new List<int> { 29, 42, 56, 125 };   // evdev: LCtrl+LShift+LAlt+LWin
    }

    public sealed class Store
    {
        public static readonly string Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PiRemote");
        public static readonly string FilePath = Path.Combine(Dir, "pilink.json");
        static readonly byte[] Entropy = Encoding.ASCII.GetBytes("PiLink identity v1");

        public byte[] IdPriv, IdPub, Id;
        public string Name;
        public readonly List<Peer> Peers = new List<Peer>();
        public Settings Settings = new Settings();
        readonly object gate = new object();

        static byte[] Protect(byte[] b) { return ProtectedData.Protect(b, Entropy, DataProtectionScope.CurrentUser); }
        static byte[] Unprotect(string s) { try { return ProtectedData.Unprotect(Convert.FromBase64String(s), Entropy, DataProtectionScope.CurrentUser); } catch { return null; } }

        public static Store Load()
        {
            var st = new Store();
            Dictionary<string, object> j = null;
            if (File.Exists(FilePath)) j = W.FromJson(File.ReadAllText(FilePath, Encoding.UTF8));
            if (j != null)
            {
                st.IdPriv = Unprotect(W.Str(j, "identity"));
                st.Name = W.Str(j, "name");
                object o;
                if (j.TryGetValue("peers", out o) && o is object[])
                    foreach (Dictionary<string, object> p in ((object[])o).OfType<Dictionary<string, object>>())
                    {
                        var pub = W.D64(p.ContainsKey("id_pub") ? p["id_pub"] : null, 32);
                        var dk = Unprotect(W.Str(p, "dk"));
                        if (pub == null || dk == null || dk.Length != 32) continue;
                        st.Peers.Add(new Peer
                        {
                            IdPub = pub, Id = C.DeviceId(pub), Dk = dk, Name = W.CleanName(W.Str(p, "name"), "Pi"),
                            Fp = W.Str(p, "fp") ?? "", PairedAt = Num(p, "paired_at", 0),
                            AlwaysAllow = p.ContainsKey("always_allow") && p["always_allow"] is bool && (bool)p["always_allow"]
                        });
                    }
                if (j.TryGetValue("settings", out o) && o is Dictionary<string, object>) st.ApplySettings((Dictionary<string, object>)o);
            }
            if (st.IdPriv == null || st.IdPriv.Length != 32)
            {
                // First run, or the key can't be decrypted (different Windows user): new identity, no pairings.
                st.IdPriv = C.EdNewPriv();
                st.Peers.Clear();
            }
            if (string.IsNullOrEmpty(st.Name)) st.Name = W.CleanName(Environment.MachineName, "PC");
            st.IdPub = C.EdPub(st.IdPriv);
            st.Id = C.DeviceId(st.IdPub);
            st.Save();
            return st;
        }

        static double Num(Dictionary<string, object> d, string k, double def)
        {
            object v; if (!d.TryGetValue(k, out v) || v == null) return def;
            try { return Convert.ToDouble(v, System.Globalization.CultureInfo.InvariantCulture); } catch { return def; }
        }

        public void ApplySettings(Dictionary<string, object> s)
        {
            lock (gate)
            {
                var e = W.Str(s, "edge");
                if (e == "left" || e == "right" || e == "top" || e == "bottom") Settings.Edge = e;
                var sp = Num(s, "speed", Settings.Speed);
                if (sp >= 0.1 && sp <= 5) Settings.Speed = sp;
                object hk;
                if (s.TryGetValue("hotkey", out hk) && hk is object[])
                {
                    var codes = ((object[])hk).Select(x => { try { return Convert.ToInt32(x); } catch { return -1; } }).Where(x => x > 0 && x < 768).Distinct().ToList();
                    if (codes.Count > 0 && codes.Count <= 4) Settings.Hotkey = codes;
                }
                var n = W.Str(s, "name");
                if (n != null) Name = W.CleanName(n, Name);
            }
        }

        public void Save()
        {
            lock (gate)
            {
                var j = W.D(
                    "version", 1,
                    "name", Name,
                    "identity", Convert.ToBase64String(Protect(IdPriv)),
                    "peers", Peers.Select(p => (object)W.D("id_pub", W.B64(p.IdPub), "name", p.Name, "dk", Convert.ToBase64String(Protect(p.Dk)),
                                                           "fp", p.Fp, "paired_at", p.PairedAt, "always_allow", p.AlwaysAllow)).ToArray(),
                    "settings", W.D("edge", Settings.Edge, "speed", Settings.Speed, "hotkey", Settings.Hotkey.Cast<object>().ToArray()));
                Directory.CreateDirectory(Dir);
                var tmp = FilePath + ".tmp";
                File.WriteAllText(tmp, W.ToJson(j), new UTF8Encoding(false));
                if (File.Exists(FilePath)) File.Replace(tmp, FilePath, null); else File.Move(tmp, FilePath);
            }
        }

        public Peer Find(byte[] id) { lock (gate) return Peers.FirstOrDefault(p => p.Id.SequenceEqual(id)); }

        public void AddPeer(Peer p)
        {
            lock (gate) { Peers.RemoveAll(x => x.Id.SequenceEqual(p.Id)); Peers.Add(p); }
            Save();
        }

        public bool Remove(string idHex)
        {
            int n; lock (gate) n = Peers.RemoveAll(x => x.IdHex == idHex);
            if (n > 0) Save();
            return n > 0;
        }

        public void ResetIdentity()
        {
            lock (gate) { IdPriv = C.EdNewPriv(); IdPub = C.EdPub(IdPriv); Id = C.DeviceId(IdPub); Peers.Clear(); }
            Save();
        }

        public List<Peer> Snapshot() { lock (gate) return Peers.ToList(); }
    }
}

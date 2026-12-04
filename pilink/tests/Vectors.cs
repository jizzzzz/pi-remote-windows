// Reproduces every value in docs/test-vectors.json. Usage: Vectors.exe path\to\test-vectors.json
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using PiLink;

static class Vectors
{
    static int fails, passes;
    static Dictionary<string, object> V;

    static byte[] Hx(string s) { var b = new byte[s.Length / 2]; for (int i = 0; i < b.Length; i++) b[i] = Convert.ToByte(s.Substring(i * 2, 2), 16); return b; }
    static string Hex(byte[] b) { return BitConverter.ToString(b).Replace("-", "").ToLowerInvariant(); }
    static string G(string sec, string k) { return (string)((Dictionary<string, object>)V[sec])[k]; }
    static byte[] Gb(string sec, string k) { return Hx(G(sec, k)); }

    static void Check(string name, string expected, string got)
    {
        if (expected == got) { passes++; Console.WriteLine("ok   " + name); }
        else { fails++; Console.WriteLine("FAIL " + name + "\n  want " + expected + "\n  got  " + got); }
    }
    static void Check(string sec, string k, byte[] got) { Check(sec + "." + k, G(sec, k), Hex(got)); }

    static int Main(string[] args)
    {
        V = W.FromJson(File.ReadAllText(args[0]));
        Func<string, byte[]> I = k => Gb("inputs", k);

        var pcPriv = I("pc_identity_ed25519_private"); var piPriv = I("pi_identity_ed25519_private");
        var pcPub = C.EdPub(pcPriv); var piPub = C.EdPub(piPriv);
        Check("identity", "pc_id_pub", pcPub); Check("identity", "pi_id_pub", piPub);
        var pcId = C.DeviceId(pcPub); var piId = C.DeviceId(piPub);
        Check("identity", "pc_device_id", pcId); Check("identity", "pi_device_id", piId);

        var pcEphPriv = I("pc_pair_x25519_private"); var piEphPriv = I("pi_pair_x25519_private");
        var pcEph = C.XPub(pcEphPriv); var piEph = C.XPub(piEphPriv);
        Check("pairing", "pc_eph_pub", pcEph); Check("pairing", "pi_eph_pub", piEph);
        var randPc = I("rand_pc"); var randPi = I("rand_pi"); var code = G("inputs", "code");
        Check("pairing", "commit", C.PairCommit(pcPub, pcEph, randPc));
        var T = C.PairTranscript(pcPub, pcEph, randPc, piPub, piEph, randPi);
        Check("pairing", "T", T);
        var shared = C.X25519(pcEphPriv, piEph);
        Check("pairing", "shared", shared);
        Check("pairing.shared(pi side)", G("pairing", "shared"), Hex(C.X25519(piEphPriv, pcEph)));
        byte[] kc, dk; C.PairKeys(shared, T, out kc, out dk);
        Check("pairing", "k_confirm", kc); Check("pairing", "dk", dk);
        Check("pairing", "proof_pc", C.PairProof(kc, "PC", T, code));
        Check("pairing", "proof_pi", C.PairProof(kc, "PI", T, code));
        Check("pairing", "confirm_pc", C.PairConfirm(kc, "OK-PC", T));
        Check("pairing", "confirm_pi", C.PairConfirm(kc, "OK-PI", T));
        Check("pairing.fingerprint", G("pairing", "fingerprint"), C.Fingerprint(T));

        var nonce = I("discover_nonce");
        Check("discovery", "tag", C.DiscTag(dk, nonce)); Check("discovery", "rtag", C.DiscRtag(dk, nonce));

        var hsPcPriv = I("hs_pc_x25519_private"); var hsPiPriv = I("hs_pi_x25519_private");
        var hsPc = C.XPub(hsPcPriv); var hsPi = C.XPub(hsPiPriv);
        Check("handshake", "hs_pc_eph_pub", hsPc); Check("handshake", "hs_pi_eph_pub", hsPi);
        var nPc = I("n_pc"); var nPi = I("n_pi"); var sid = I("sid");
        var init = C.HsInitBytes(pcId, piId, hsPc, nPc);
        Check("handshake", "init_signed_bytes", init);
        var initSig = C.EdSign(pcPriv, init);
        Check("handshake", "init_sig", initSig);
        var resp = C.HsRespBytes(init, piId, hsPi, nPi, sid);
        Check("handshake", "resp_signed_bytes", resp);
        Check("handshake", "resp_sig", C.EdSign(piPriv, resp));
        Check("handshake.verify(resp_sig)", "True", C.EdVerify(piPub, Gb("handshake", "resp_sig"), resp).ToString());
        var bad = (byte[])resp.Clone(); bad[0] ^= 1;
        Check("handshake.verify(tampered)", "False", C.EdVerify(piPub, Gb("handshake", "resp_sig"), bad).ToString());
        var hsShared = C.X25519(hsPcPriv, hsPi);
        Check("handshake", "shared", hsShared);
        byte[] k1, k2; C.SessionKeys(hsShared, nPc, nPi, pcId, piId, sid, out k1, out k2);
        Check("handshake", "k_pc2pi", k1); Check("handshake", "k_pi2pc", k2);

        var st = new InputState { Active = true, X = 32768, Y = 16384, WheelV = 120, WheelH = -240, Buttons = 1 };
        st.Events.Add(new KeyEvent(7, 30, 1)); st.Events.Add(new KeyEvent(8, 30, 0)); st.Down.Add(42);
        var inputPt = st.Pack();
        Check("packets", "input_plaintext", inputPt);

        var tx = new Session(sid, k1, k2);
        Check("packets", "pc_to_pi_ctr0_ping", tx.Seal(new[] { W.IN_PING }));
        Check("packets", "pc_to_pi_ctr1_input", tx.Seal(inputPt));
        var ctrlPt = W.Control(W.D("t", "share_accept", "id", 1));
        Check("packets", "control_ctr2_plaintext", ctrlPt);
        Check("packets", "pc_to_pi_ctr2_control", tx.Seal(ctrlPt));

        // Receive side + replay window: the Pi's view of the same packets.
        var p0 = Gb("packets", "pc_to_pi_ctr0_ping"); var p2 = Gb("packets", "pc_to_pi_ctr2_control"); var p1 = Gb("packets", "pc_to_pi_ctr1_input");
        var rx2 = new Session(sid, k2, k1);
        var o2 = rx2.Open(p2, p2.Length);
        Check("rx.open ctr2", Hex(ctrlPt), o2 == null ? "null" : Hex(o2));
        Check("rx.replay ctr2", "null", rx2.Open(p2, p2.Length) == null ? "null" : "accepted");
        var o0 = rx2.Open(p0, p0.Length);
        Check("rx.out-of-order ctr0", "02", o0 == null ? "null" : Hex(o0));
        var o1 = rx2.Open(p1, p1.Length);
        Check("rx.out-of-order ctr1", Hex(inputPt), o1 == null ? "null" : Hex(o1));
        var t1 = (byte[])p1.Clone(); t1[t1.Length - 1] ^= 1;
        Check("rx.tampered", "null", new Session(sid, k2, k1).Open(t1, t1.Length) == null ? "null" : "accepted");
        // window: accept ctr 5000, then 3977 (inside) ok, 3976 (outside) rejected
        var a = new Session(sid, k1, k2); var b = new Session(sid, k2, k1);
        var pk = new Dictionary<long, byte[]>();
        for (long i = 0; i <= 5000; i++) { var p = a.Seal(new[] { W.IN_PING }); if (i == 3976 || i == 3977 || i == 5000 || i == 4999) pk[i] = p; }
        b.Open(pk[5000], pk[5000].Length);
        Check("rx.window inside", "ok", b.Open(pk[3977], pk[3977].Length) != null ? "ok" : "null");
        Check("rx.window outside", "null", b.Open(pk[3976], pk[3976].Length) != null ? "ok" : "null");
        Check("rx.window 4999", "ok", b.Open(pk[4999], pk[4999].Length) != null ? "ok" : "null");
        Check("rx.window 4999 replay", "null", b.Open(pk[4999], pk[4999].Length) != null ? "ok" : "null");

        // stream channel (spec 7.1)
        Func<string, byte[]> S = k => Gb("stream", k);
        var stPcPriv = S("st_pc_x25519_private"); var stPiPriv = S("st_pi_x25519_private");
        var stPc = C.XPub(stPcPriv); var stPi = C.XPub(stPiPriv);
        var stInit = C.StInitBytes(pcId, piId, stPc, S("n_pc"));
        Check("stream", "init_signed_bytes", stInit);
        Check("stream", "init_sig", C.EdSign(pcPriv, stInit));
        var stResp = C.StRespBytes(stInit, piId, stPi, S("n_pi"), S("sid"));
        Check("stream", "resp_signed_bytes", stResp);
        Check("stream", "resp_sig", C.EdSign(piPriv, stResp));
        Check("stream.resp_sig verifies", "ok", C.EdVerify(piPub, S("resp_sig"), stResp) ? "ok" : "bad");
        byte[] sk1, sk2; C.StKeys(C.X25519(stPcPriv, stPi), S("n_pc"), S("n_pi"), pcId, piId, S("sid"), out sk1, out sk2);
        Check("stream", "k_pc2pi", sk1); Check("stream", "k_pi2pc", sk2);
        byte[] sk1b, sk2b; C.StKeys(C.X25519(stPiPriv, stPc), S("n_pc"), S("n_pi"), pcId, piId, S("sid"), out sk1b, out sk2b);
        Check("stream.k_pc2pi (Pi side)", Hex(sk1), Hex(sk1b));
        var ct0 = C.StreamAead(sk1, true, 0, S("frame0_plaintext"));
        var wire0 = new byte[4 + ct0.Length]; wire0[3] = (byte)ct0.Length; wire0[2] = (byte)(ct0.Length >> 8); Buffer.BlockCopy(ct0, 0, wire0, 4, ct0.Length);
        Check("stream", "frame0_on_wire", wire0);
        Check("stream.frame0 decrypts", Hex(S("frame0_plaintext")), Hex(C.StreamAead(sk1, false, 0, ct0)));

        Console.WriteLine("\n{0} passed, {1} failed", passes, fails);
        return fails == 0 ? 0 : 1;
    }
}

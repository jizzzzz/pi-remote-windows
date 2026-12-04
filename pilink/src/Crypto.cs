// PiLink cryptography: every derivation from the protocol spec (docs/PROTOCOL.md) in one place.
// Primitives come from BouncyCastle (Ed25519, X25519, HKDF, ChaCha20-Poly1305) and .NET (SHA-256, HMAC).
using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Crypto.Digests;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Modes;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Math.EC.Rfc8032;

namespace PiLink
{
    public static class C
    {
        public static readonly byte[] MAGIC = { (byte)'P', (byte)'L', (byte)'1' };
        public const byte T_JSON = 0x01, T_SEALED = 0x10;
        public const int HEADER_LEN = 20, REPLAY_WINDOW = 1024;
        public const long REKEY_PACKETS = 1L << 20;

        static readonly RandomNumberGenerator Rng = RandomNumberGenerator.Create();

        public static byte[] Rand(int n) { var b = new byte[n]; lock (Rng) Rng.GetBytes(b); return b; }
        public static byte[] A(string s) { return Encoding.ASCII.GetBytes(s); }

        public static byte[] Cat(params byte[][] parts)
        {
            var o = new byte[parts.Sum(p => p.Length)]; int i = 0;
            foreach (var p in parts) { Buffer.BlockCopy(p, 0, o, i, p.Length); i += p.Length; }
            return o;
        }

        public static byte[] Slice(byte[] b, int off, int len) { var o = new byte[len]; Buffer.BlockCopy(b, off, o, 0, len); return o; }

        public static byte[] H(params byte[][] parts) { using (var s = SHA256.Create()) return s.ComputeHash(Cat(parts)); }

        public static byte[] Mac(byte[] key, params byte[][] parts) { using (var h = new HMACSHA256(key)) return h.ComputeHash(Cat(parts)); }

        /// Constant-time comparison; false for null or wrong length.
        public static bool MacOk(byte[] expected, byte[] got)
        {
            if (expected == null || got == null || expected.Length != got.Length) return false;
            int d = 0;
            for (int i = 0; i < expected.Length; i++) d |= expected[i] ^ got[i];
            return d == 0;
        }

        public static byte[] Hkdf(byte[] ikm, byte[] salt, byte[] info, int len)
        {
            var g = new HkdfBytesGenerator(new Sha256Digest());
            g.Init(new HkdfParameters(ikm, salt, info));
            var o = new byte[len]; g.GenerateBytes(o, 0, len); return o;
        }

        // ---- keys ----
        public static byte[] EdPub(byte[] priv) { return new Ed25519PrivateKeyParameters(priv, 0).GeneratePublicKey().GetEncoded(); }

        public static byte[] EdSign(byte[] priv, byte[] data)
        {
            var k = new Ed25519PrivateKeyParameters(priv, 0); var sig = new byte[64];
            k.Sign(Ed25519.Algorithm.Ed25519, null, data, 0, data.Length, sig, 0); return sig;
        }

        public static bool EdVerify(byte[] pub, byte[] sig, byte[] data)
        {
            if (pub == null || pub.Length != 32 || sig == null || sig.Length != 64) return false;
            try { return new Ed25519PublicKeyParameters(pub, 0).Verify(Ed25519.Algorithm.Ed25519, null, data, 0, data.Length, sig, 0); }
            catch { return false; }
        }

        public static byte[] XNewPriv() { return Rand(32); }   // X25519 clamps on use
        public static byte[] EdNewPriv() { return Rand(32); }

        public static byte[] XPub(byte[] priv) { return new X25519PrivateKeyParameters(priv, 0).GeneratePublicKey().GetEncoded(); }

        /// Throws for low-order peer keys (all-zero shared secret).
        public static byte[] X25519(byte[] priv, byte[] peerPub)
        {
            var o = new byte[32];
            new X25519PrivateKeyParameters(priv, 0).GenerateSecret(new X25519PublicKeyParameters(peerPub, 0), o, 0);
            if (o.All(b => b == 0)) throw new CryptographicException("low-order X25519 point");
            return o;
        }

        public static byte[] DeviceId(byte[] idPub) { return Slice(H(idPub), 0, 16); }

        // ---- discovery ----
        public static byte[] DiscTag(byte[] dk, byte[] nonce) { return Slice(Mac(dk, A("PILINK-DISC1"), nonce), 0, 16); }
        public static byte[] DiscRtag(byte[] dk, byte[] nonce) { return Slice(Mac(dk, A("PILINK-DISC1-R"), nonce), 0, 16); }

        // ---- pairing ----
        public static byte[] PairCommit(byte[] idPc, byte[] ephPc, byte[] randPc) { return H(A("PILINK-COMMIT1"), idPc, ephPc, randPc); }

        public static byte[] PairTranscript(byte[] idPc, byte[] ephPc, byte[] randPc, byte[] idPi, byte[] ephPi, byte[] randPi)
        { return H(A("PILINK-PAIR1"), idPc, ephPc, randPc, idPi, ephPi, randPi); }

        public static void PairKeys(byte[] shared, byte[] T, out byte[] kConfirm, out byte[] dk)
        {
            var okm = Hkdf(shared, T, A("PILINK pair keys"), 64);
            kConfirm = Slice(okm, 0, 32); dk = Slice(okm, 32, 32);
        }

        public static byte[] PairProof(byte[] kConfirm, string side, byte[] T, string code) { return Mac(kConfirm, A(side), T, A(code)); }
        public static byte[] PairConfirm(byte[] kConfirm, string side, byte[] T) { return Mac(kConfirm, A(side), T); }

        public static string Fingerprint(byte[] T)
        {
            var h = BitConverter.ToString(Slice(H(A("PILINK-FP1"), T), 0, 8)).Replace("-", "");
            return h.Substring(0, 4) + "-" + h.Substring(4, 4) + "-" + h.Substring(8, 4) + "-" + h.Substring(12, 4);
        }

        // ---- handshake ----
        public static byte[] HsInitBytes(byte[] pcId, byte[] piId, byte[] ephPc, byte[] nPc) { return Cat(A("PILINK-HS1-INIT"), pcId, piId, ephPc, nPc); }

        public static byte[] HsRespBytes(byte[] init, byte[] piId, byte[] ephPi, byte[] nPi, byte[] sid) { return Cat(A("PILINK-HS1-RESP"), H(init), piId, ephPi, nPi, sid); }

        public static void SessionKeys(byte[] shared, byte[] nPc, byte[] nPi, byte[] pcId, byte[] piId, byte[] sid, out byte[] kPc2Pi, out byte[] kPi2Pc)
        {
            var okm = Hkdf(shared, Cat(nPc, nPi), Cat(A("PILINK session v1"), pcId, piId, sid), 64);
            kPc2Pi = Slice(okm, 0, 32); kPi2Pc = Slice(okm, 32, 32);
        }

        // ---- stream channel (TCP 4260), spec section 7.1
        public static byte[] StInitBytes(byte[] pcId, byte[] piId, byte[] ephPc, byte[] nPc) { return Cat(A("PILINK-ST1-INIT"), pcId, piId, ephPc, nPc); }
        public static byte[] StRespBytes(byte[] init, byte[] piId, byte[] ephPi, byte[] nPi, byte[] sid) { return Cat(A("PILINK-ST1-RESP"), H(init), piId, ephPi, nPi, sid); }
        public static void StKeys(byte[] shared, byte[] nPc, byte[] nPi, byte[] pcId, byte[] piId, byte[] sid, out byte[] kPc2Pi, out byte[] kPi2Pc)
        {
            var okm = Hkdf(shared, Cat(nPc, nPi), Cat(A("PILINK stream v1"), pcId, piId, sid), 64);
            kPc2Pi = Slice(okm, 0, 32); kPi2Pc = Slice(okm, 32, 32);
        }
        /// ChaCha20-Poly1305 with nonce = 4 zero bytes || u64 counter and no AAD (stream frames).
        public static byte[] StreamAead(byte[] key, bool enc, ulong ctr, byte[] input)
        {
            var nonce = new byte[12]; PutU64(nonce, 4, ctr);
            var c = new Org.BouncyCastle.Crypto.Modes.ChaCha20Poly1305();
            c.Init(enc, new Org.BouncyCastle.Crypto.Parameters.AeadParameters(new Org.BouncyCastle.Crypto.Parameters.KeyParameter(key), 128, nonce, null));
            var o = new byte[c.GetOutputSize(input.Length)];
            int n = c.ProcessBytes(input, 0, input.Length, o, 0);
            n += c.DoFinal(o, n);   // throws InvalidCipherTextException on a bad tag
            return n == o.Length ? o : Slice(o, 0, n);
        }

        public static void PutU64(byte[] b, int off, ulong v) { for (int i = 7; i >= 0; i--) { b[off + i] = (byte)v; v >>= 8; } }
        public static ulong GetU64(byte[] b, int off) { ulong v = 0; for (int i = 0; i < 8; i++) v = (v << 8) | b[off + i]; return v; }
    }

    /// One ChaCha20-Poly1305 key pair with counters and a 1024-packet replay window. Thread-safe.
    public sealed class Session
    {
        public readonly byte[] Sid;
        readonly byte[] tx, rx;
        long sendCtr;
        long rxTop = -1;
        readonly ulong[] rxBits = new ulong[C.REPLAY_WINDOW / 64];   // bit i => (rxTop - i) seen
        public DateTime Created = DateTime.UtcNow;

        public Session(byte[] sid, byte[] sendKey, byte[] recvKey) { Sid = sid; tx = sendKey; rx = recvKey; }

        public long SendCtr { get { return System.Threading.Interlocked.Read(ref sendCtr); } }

        static byte[] Aead(byte[] key, bool enc, byte[] header, byte[] input, int off, int len)
        {
            var nonce = new byte[12]; Buffer.BlockCopy(header, 12, nonce, 4, 8);
            var c = new ChaCha20Poly1305();
            c.Init(enc, new AeadParameters(new KeyParameter(key), 128, nonce, header));
            var o = new byte[c.GetOutputSize(len)];
            int n = c.ProcessBytes(input, off, len, o, 0);
            n += c.DoFinal(o, n);
            return n == o.Length ? o : C.Slice(o, 0, n);
        }

        public byte[] Seal(byte[] inner)
        {
            long ctr = System.Threading.Interlocked.Increment(ref sendCtr) - 1;
            var header = new byte[C.HEADER_LEN];
            Buffer.BlockCopy(C.MAGIC, 0, header, 0, 3); header[3] = C.T_SEALED;
            Buffer.BlockCopy(Sid, 0, header, 4, 8); C.PutU64(header, 12, (ulong)ctr);
            return C.Cat(header, Aead(tx, true, header, inner, 0, inner.Length));
        }

        bool Seen(long ctr) { long d = rxTop - ctr; return (rxBits[d >> 6] >> (int)(d & 63) & 1) != 0; }
        void Mark(long d) { rxBits[d >> 6] |= 1UL << (int)(d & 63); }

        void Shift(long s)
        {
            if (s >= C.REPLAY_WINDOW) { Array.Clear(rxBits, 0, rxBits.Length); return; }
            int words = (int)(s >> 6), bits = (int)(s & 63);
            for (int i = rxBits.Length - 1; i >= 0; i--)
            {
                ulong v = 0; int src = i - words;
                if (src >= 0) { v = rxBits[src] << bits; if (bits != 0 && src - 1 >= 0) v |= rxBits[src - 1] >> (64 - bits); }
                rxBits[i] = v;
            }
        }

        /// Inner plaintext, or null if it fails authentication or is a replay.
        public byte[] Open(byte[] dg, int len)
        {
            if (len < C.HEADER_LEN + 16) return null;
            var header = C.Slice(dg, 0, C.HEADER_LEN);
            ulong uctr = C.GetU64(header, 12);
            if (uctr > long.MaxValue) return null;
            long ctr = (long)uctr;
            lock (rxBits)
            {
                if (ctr <= rxTop - C.REPLAY_WINDOW) return null;
                if (ctr <= rxTop && Seen(ctr)) return null;
            }
            byte[] inner;
            try { inner = Aead(rx, false, header, dg, C.HEADER_LEN, len - C.HEADER_LEN); }
            catch (InvalidCipherTextException) { return null; }
            lock (rxBits)
            {
                if (ctr > rxTop) { Shift(ctr - rxTop); rxTop = ctr; Mark(0); }
                else { if (ctr <= rxTop - C.REPLAY_WINDOW || Seen(ctr)) return null; Mark(rxTop - ctr); }
            }
            return inner;
        }
    }
}

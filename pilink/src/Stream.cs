// PiLink stream channel (spec section 7.1): an encrypted TCP connection to the Pi's port 4260 for data too big for one
// datagram (clipboard text, files). The PC always opens it; one request per connection. Blocking: use it on a worker
// thread, never under the engine lock.
//
// Framing: u32 big-endian length + bytes. Frames 1-2 are plaintext "PL1" 0x01 JSON (st_init / st_resp, signed);
// then ChaCha20-Poly1305 frames, key per direction, nonce = 4 zero bytes || u64 counter, no AAD.
// Plaintext = 1 kind byte (0x01 JSON, 0x02 data <= 64 KiB, 0x03 end of data) + payload.
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace PiLink
{
    public sealed class StreamClient : IDisposable
    {
        public const byte K_JSON = 0x01, K_DATA = 0x02, K_END = 0x03;
        public const int CHUNK = 65536;
        const int MAX_FRAME = 65536 + 64;

        readonly TcpClient tcp;
        readonly NetworkStream ns;
        byte[] tx, rx;
        ulong txCtr, rxCtr;

        StreamClient(TcpClient tcp) { this.tcp = tcp; ns = tcp.GetStream(); }

        /// Connects to the Pi and runs the ST1/ST2 handshake. Throws IOException on any failure.
        public static StreamClient Open(Store store, Peer peer, IPAddress addr, int port = Engine.PORT)
        {
            var tcp = new TcpClient(addr.AddressFamily) { NoDelay = true };
            try
            {
                var ar = tcp.BeginConnect(addr, port, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(10000)) throw new IOException("connect timed out");
                tcp.EndConnect(ar);
                var sc = new StreamClient(tcp);
                sc.ns.ReadTimeout = 10000; sc.ns.WriteTimeout = 30000;   // handshake: 10 s
                sc.Handshake(store, peer);
                sc.ns.ReadTimeout = 30000;                                // between frames: 30 s
                return sc;
            }
            catch (SocketException e) { tcp.Close(); throw new IOException(e.Message, e); }
            catch { tcp.Close(); throw; }
        }

        void Handshake(Store store, Peer peer)
        {
            var ephPriv = C.XNewPriv();
            try
            {
                var eph = C.XPub(ephPriv);
                var n = C.Rand(16);
                var init = C.StInitBytes(store.Id, peer.Id, eph, n);
                WriteFrame(W.PackJson(W.D("t", "st_init", "from", W.B64(store.Id), "to", W.B64(peer.Id), "eph", W.B64(eph),
                                          "n", W.B64(n), "sig", W.B64(C.EdSign(store.IdPriv, init)))));
                var f = ReadFrame();
                if (f.Length < 5 || f[0] != C.MAGIC[0] || f[1] != C.MAGIC[1] || f[2] != C.MAGIC[2] || f[3] != C.T_JSON) throw new IOException("not a PiLink stream");
                var o = W.FromJson(Encoding.UTF8.GetString(f, 4, f.Length - 4));
                if (o == null || W.Str(o, "t") != "st_resp") throw new IOException("bad stream response");
                var from = W.D64(Get(o, "from"), 16);
                var ephPi = W.D64(Get(o, "eph"), 32); var nPi = W.D64(Get(o, "n"), 16);
                var sid = W.D64(Get(o, "sid"), 8); var sig = W.D64(Get(o, "sig"), 64);
                if (from == null || !C.MacOk(peer.Id, from) || ephPi == null || nPi == null || sid == null || sig == null)
                    throw new IOException("bad stream response");
                if (!C.EdVerify(peer.IdPub, sig, C.StRespBytes(init, peer.Id, ephPi, nPi, sid))) throw new IOException("bad Pi signature on stream");
                C.StKeys(C.X25519(ephPriv, ephPi), n, nPi, store.Id, peer.Id, sid, out tx, out rx);
            }
            finally { Array.Clear(ephPriv, 0, ephPriv.Length); }
        }

        static object Get(Dictionary<string, object> o, string k) { object v; return o.TryGetValue(k, out v) ? v : null; }

        // ------------------------------------------------------------------ frames

        void WriteFrame(byte[] b)
        {
            var head = new byte[4];
            head[0] = (byte)(b.Length >> 24); head[1] = (byte)(b.Length >> 16); head[2] = (byte)(b.Length >> 8); head[3] = (byte)b.Length;
            ns.Write(head, 0, 4); ns.Write(b, 0, b.Length);
        }

        byte[] ReadFrame()
        {
            var head = ReadExact(4);
            int n = (head[0] << 24) | (head[1] << 16) | (head[2] << 8) | head[3];
            if (n <= 0 || n > MAX_FRAME) throw new IOException("bad frame length");
            return ReadExact(n);
        }

        byte[] ReadExact(int n)
        {
            var b = new byte[n]; int got = 0;
            while (got < n)
            {
                int r;
                try { r = ns.Read(b, got, n - got); }
                catch (IOException e) { throw new IOException("the Pi stopped answering (" + e.Message + ")", e); }
                if (r <= 0) throw new IOException("the Pi closed the connection");
                got += r;
            }
            return b;
        }

        public void Send(byte kind, byte[] payload, int off = 0, int len = -1)
        {
            if (len < 0) len = payload == null ? 0 : payload.Length - off;
            var pt = new byte[1 + len]; pt[0] = kind;
            if (len > 0) Buffer.BlockCopy(payload, off, pt, 1, len);
            WriteFrame(C.StreamAead(tx, true, txCtr++, pt));
        }

        public void Recv(out byte kind, out byte[] payload)
        {
            var ct = ReadFrame();
            byte[] pt;
            try { pt = C.StreamAead(rx, false, rxCtr++, ct); }
            catch (Exception) { throw new IOException("bad frame from the Pi"); }
            if (pt.Length == 0) throw new IOException("empty frame");
            kind = pt[0]; payload = C.Slice(pt, 1, pt.Length - 1);
        }

        public void SendJson(Dictionary<string, object> o) { Send(K_JSON, Encoding.UTF8.GetBytes(W.ToJson(o))); }

        public Dictionary<string, object> RecvJson()
        {
            byte kind; byte[] p; Recv(out kind, out p);
            if (kind != K_JSON) throw new IOException("unexpected frame from the Pi");
            var o = W.FromJson(Encoding.UTF8.GetString(p));
            if (o == null) throw new IOException("bad JSON from the Pi");
            return o;
        }

        /// Sends src as data frames, then end of data.
        public void SendData(Stream src, Action<long> progress = null)
        {
            var buf = new byte[CHUNK]; long total = 0; int n;
            while ((n = src.Read(buf, 0, buf.Length)) > 0) { Send(K_DATA, buf, 0, n); total += n; if (progress != null) progress(total); }
            Send(K_END, null);
        }

        /// Receives data frames until end of data into sink. Returns the byte count; throws past limit.
        public long RecvData(Stream sink, long limit, Action<long> progress = null)
        {
            long total = 0;
            while (true)
            {
                byte kind; byte[] p; Recv(out kind, out p);
                if (kind == K_END) return total;
                if (kind != K_DATA) throw new IOException("unexpected frame from the Pi");
                total += p.Length;
                if (total > limit) throw new IOException("the Pi sent more data than announced");
                sink.Write(p, 0, p.Length);
                if (progress != null) progress(total);
            }
        }

        public void Dispose() { try { ns.Close(); } catch { } try { tcp.Close(); } catch { } }
    }
}

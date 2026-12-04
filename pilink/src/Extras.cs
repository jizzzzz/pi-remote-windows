// PiLink extras (spec section 7): clipboard, files and gestures over the session's control messages and the
// stream channel (Stream.cs). Part of Engine: control messages arrive in Net.cs OnControl under the engine lock L;
// stream work runs on worker threads, never under L.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace PiLink
{
    public sealed partial class Engine
    {
        public const int CLIP_INLINE = 700;          // bytes of UTF-8 sent inside a control message
        public const int CLIP_MAX = 1 << 20;         // bigger copies stay local
        long clipSeq;
        readonly SemaphoreSlim streamSlots = new SemaphoreSlim(3);   // the Pi accepts 4 at once

        static readonly Regex GestureName = new Regex("^[a-z0-9_]{1,24}$");
        static readonly Regex FidRx = new Regex("^[A-Za-z0-9_-]{1,64}$");

        sealed class Offer
        {
            public string Fid, Name, PiId, PiName, State;   // asked | pulling | done | declined | failed | cancelled
            public long Size; public DateTime At = DateTime.UtcNow;
            public Dictionary<string, object> Result;       // our file_result, re-sent if the Pi offers again
        }
        readonly Dictionary<string, Offer> offers = new Dictionary<string, Offer>();

        static long ToLong(Dictionary<string, object> o, string k) { object v; if (o == null || !o.TryGetValue(k, out v) || v == null) return -1; try { return Convert.ToInt64(v); } catch { return -1; } }
        static bool Ok(Dictionary<string, object> r) { object v; return r != null && r.TryGetValue("ok", out v) && v is bool && (bool)v; }

        void Background(string what, Action work)
        {
            new Thread(() =>
            {
                streamSlots.Wait();
                try { work(); }
                catch (Exception e) { log(what + " failed: " + e.Message); }
                finally { streamSlots.Release(); }
            }) { IsBackground = true, Name = "pilink-" + what }.Start();
        }

        Conn LiveConn() { return sharing != null && sharing.Live ? sharing : conns.Values.FirstOrDefault(x => x.Live); }

        // ================================================================ clipboard (7.2)

        void OnClip(Conn c, Dictionary<string, object> o)
        {
            if (c != sharing || !c.ShareOn) return;           // only while sharing with this Pi
            var text = W.Str(o, "text");
            if (text != null) { emit(W.D("ev", "clip", "text", text)); return; }
            var cid = W.Str(o, "cid"); long len = ToLong(o, "len");
            if (cid == null || len <= 0 || len > CLIP_MAX || c.Addr == null) return;
            var peer = c.Peer; var addr = c.Addr.Address;
            Background("clip_pull", () =>
            {
                using (var s = StreamClient.Open(store, peer, addr))
                {
                    s.SendJson(W.D("op", "clip_pull", "cid", cid));
                    if (!Ok(s.RecvJson())) return;            // "gone": a newer copy replaced it
                    var ms = new MemoryStream();
                    s.RecvData(ms, CLIP_MAX);
                    var t = new UTF8Encoding(false, true).GetString(ms.ToArray());
                    bool still; lock (L) still = sharing != null && sharing.Peer.IdHex == peer.IdHex;
                    if (still) emit(W.D("ev", "clip", "text", t));
                }
            });
        }

        /// A copy made on this PC while sharing: inline if it fits one datagram, else by clip_push.
        public void SendClip(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            var data = Encoding.UTF8.GetBytes(text);
            if (data.Length > CLIP_MAX) return;
            lock (L)
            {
                var c = sharing;
                if (c == null || !c.Live || !c.ShareOn || c.Addr == null) return;
                if (data.Length <= CLIP_INLINE)
                {
                    var obj = W.D("t", "clip", "cid", "pc:" + (++clipSeq), "text", text);
                    // JSON escaping can grow the text: the id (<= 20 digits) is added by SendCtrl.
                    if (W.Control(obj).Length + 32 + C.HEADER_LEN + 16 <= W.MAX_DATAGRAM) { SendCtrl(c, obj); return; }
                }
                var peer = c.Peer; var addr = c.Addr.Address;
                Background("clip_push", () =>
                {
                    using (var s = StreamClient.Open(store, peer, addr))
                    {
                        s.SendJson(W.D("op", "clip_push", "len", data.Length));
                        var r = s.RecvJson();
                        if (!Ok(r)) { log("clip_push refused: " + W.Str(r, "error")); return; }
                        s.SendData(new MemoryStream(data));
                        r = s.RecvJson();
                        if (!Ok(r)) log("clip_push failed: " + W.Str(r, "error"));
                    }
                });
            }
        }

        // ================================================================ gestures (7.4)

        public void Gesture(string g)
        {
            if (g == null || !GestureName.IsMatch(g)) return;
            lock (L)
            {
                var c = LiveConn();
                if (c == null) { if (g.StartsWith("monitor_")) emit(W.D("ev", "notice", "text", "Pi not connected: the monitor was not switched")); return; }
                SendCtrl(c, W.D("t", "gesture", "g", g));
            }
        }

        // ================================================================ files from the Pi (7.3)

        void OnFileOffer(Conn c, Dictionary<string, object> o)
        {
            var fid = W.Str(o, "fid");
            if (fid == null || !FidRx.IsMatch(fid)) return;
            foreach (var k in offers.Where(kv => (Now - kv.Value.At).TotalHours > 24).Select(kv => kv.Key).ToList()) offers.Remove(k);
            Offer f;
            if (offers.TryGetValue(fid, out f))
            {
                // Offers repeat every 30 s and after reconnects. Already answered: say it again (ours may be lost).
                if (f.Result != null) SendCtrl(c, new Dictionary<string, object>(f.Result));
                return;
            }
            long size = ToLong(o, "size");
            offers[fid] = f = new Offer { Fid = fid, Name = SafeName(W.Str(o, "name")), Size = size, PiId = c.Peer.IdHex, PiName = c.Peer.Name, State = "asked" };
            log(c.Peer.Name + ": file offered (" + size + " bytes)");
            emit(W.D("ev", "file_offer", "fid", fid, "name", f.Name, "size", size, "pi", c.Peer.Name, "pi_id", c.Peer.IdHex));
        }

        void OnFileCancel(Conn c, Dictionary<string, object> o)
        {
            var fid = W.Str(o, "fid"); Offer f;
            if (fid == null || !offers.TryGetValue(fid, out f) || f.State != "asked") return;
            f.State = "cancelled";
            emit(W.D("ev", "file_cancel", "fid", fid));
        }

        void FileResult(Offer f, string status, params object[] extra)
        {
            var r = W.D("t", "file_result", "fid", f.Fid, "status", status);
            for (int i = 0; i + 1 < extra.Length; i += 2) r[(string)extra[i]] = extra[i + 1];
            if (status != "accepted") f.Result = r;
            Conn c; if (conns.TryGetValue(f.PiId, out c) && c.Live) SendCtrl(c, new Dictionary<string, object>(r));
        }

        /// The user's answer to a file_offer. dir = folder to save into.
        public void FileAnswer(string fid, bool accept, string dir)
        {
            lock (L)
            {
                Offer f;
                if (fid == null || !offers.TryGetValue(fid, out f) || f.State != "asked") return;
                if (!accept) { f.State = "declined"; FileResult(f, "declined"); return; }
                Conn c;
                if (!conns.TryGetValue(f.PiId, out c) || !c.Live || c.Addr == null)
                {
                    offers.Remove(fid);   // the Pi offers again after it reconnects
                    emit(W.D("ev", "file_failed", "fid", fid, "name", f.Name, "error", "the Pi is not connected; it will offer the file again"));
                    return;
                }
                f.State = "pulling";
                FileResult(f, "accepted");
                var peer = c.Peer; var addr = c.Addr.Address;
                if (string.IsNullOrEmpty(dir)) dir = DefaultDownloads();
                Background("file_pull", () => Pull(f, peer, addr, dir));
            }
        }

        void Pull(Offer f, Peer peer, IPAddress addr, string dir)
        {
            string part = null;
            try
            {
                Directory.CreateDirectory(dir);
                string saved;
                using (var s = StreamClient.Open(store, peer, addr))
                {
                    s.SendJson(W.D("op", "file_pull", "fid", f.Fid));
                    var r = s.RecvJson();
                    if (!Ok(r))
                    {
                        lock (L) { offers.Remove(f.Fid); }
                        emit(W.D("ev", "file_cancel", "fid", f.Fid));   // "gone": another PC took it, or it was withdrawn
                        return;
                    }
                    long size = ToLong(r, "size"); if (size < 0) throw new IOException("the Pi did not say how big the file is");
                    var name = SafeName(W.Str(r, "name") ?? f.Name);
                    part = UniquePath(dir, "." + name + ".pilink-part");
                    long got; long lastEmit = 0; var started = DateTime.UtcNow;
                    using (var fs = new FileStream(part, FileMode.CreateNew, FileAccess.Write))
                        got = s.RecvData(fs, size, n =>
                        {
                            long ms = (long)(DateTime.UtcNow - started).TotalMilliseconds;
                            if (ms - lastEmit >= 500) { lastEmit = ms; emit(W.D("ev", "file_progress", "fid", f.Fid, "done", n, "size", size)); }
                        });
                    if (got != size) throw new IOException("the file arrived incomplete (" + got + " of " + size + " bytes)");
                    saved = UniquePath(dir, name);
                    File.Move(part, saved); part = null;
                }
                lock (L) { f.State = "done"; FileResult(f, "done", "saved_as", saved); }
                log("file received (" + f.Size + " bytes)");
                emit(W.D("ev", "file_done", "fid", f.Fid, "name", Path.GetFileName(saved), "path", saved, "pi", peer.Name));
            }
            catch (Exception e)
            {
                if (part != null) { try { File.Delete(part); } catch { } }
                var msg = e.Message.Length > 200 ? e.Message.Substring(0, 200) : e.Message;
                lock (L) { f.State = "failed"; FileResult(f, "failed", "detail", msg); }
                log("file receive failed: " + msg);
                emit(W.D("ev", "file_failed", "fid", f.Fid, "name", f.Name, "error", msg));
            }
        }

        // ================================================================ files to the Pi (7.3)

        public void SendFiles(IList<string> paths)
        {
            Peer peer; IPAddress addr;
            lock (L)
            {
                var c = LiveConn();
                if (c == null || c.Addr == null) { emit(W.D("ev", "notice", "text", "Pi not connected: no files were sent")); return; }
                peer = c.Peer; addr = c.Addr.Address;
            }
            foreach (var p in paths.Take(64))
            {
                var path = p;
                Background("file_push", () => Push(path, peer, addr));
            }
        }

        void Push(string path, Peer peer, IPAddress addr)
        {
            try
            {
                var fi = new FileInfo(path);
                if (!fi.Exists) throw new IOException("file not found");
                using (var s = StreamClient.Open(store, peer, addr))
                using (var fs = new FileStream(fi.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    long size = fs.Length;
                    s.SendJson(W.D("op", "file_push", "name", fi.Name, "size", size));
                    var r = s.RecvJson();
                    if (!Ok(r)) throw new IOException(W.Str(r, "error") ?? "the Pi refused the file");
                    long lastEmit = 0; var started = DateTime.UtcNow;
                    s.SendData(new LimitedStream(fs, size), n =>
                    {
                        long ms = (long)(DateTime.UtcNow - started).TotalMilliseconds;
                        if (ms - lastEmit >= 500) { lastEmit = ms; emit(W.D("ev", "send_progress", "path", path, "done", n, "size", size)); }
                    });
                    r = s.RecvJson();
                    if (!Ok(r)) throw new IOException(W.Str(r, "error") ?? "the Pi could not save the file");
                    log("file sent (" + size + " bytes)");
                    emit(W.D("ev", "file_sent", "path", path, "name", fi.Name, "saved_as", W.Str(r, "saved_as") ?? fi.Name, "pi", peer.Name));
                }
            }
            catch (Exception e)
            {
                log("file send failed: " + e.Message);
                emit(W.D("ev", "send_failed", "path", path, "name", Path.GetFileName(path), "error", e.Message));
            }
        }

        /// Reads at most n bytes (the size announced in file_push), even if the file grows meanwhile.
        sealed class LimitedStream : Stream
        {
            readonly Stream s; long left;
            public LimitedStream(Stream s, long n) { this.s = s; left = n; }
            public override int Read(byte[] b, int o, int c) { if (left <= 0) return 0; int r = s.Read(b, o, (int)Math.Min(c, left)); left -= r; return r; }
            public override bool CanRead { get { return true; } }
            public override bool CanSeek { get { return false; } }
            public override bool CanWrite { get { return false; } }
            public override long Length { get { throw new NotSupportedException(); } }
            public override long Position { get { throw new NotSupportedException(); } set { throw new NotSupportedException(); } }
            public override void Flush() { }
            public override long Seek(long a, SeekOrigin b) { throw new NotSupportedException(); }
            public override void SetLength(long v) { throw new NotSupportedException(); }
            public override void Write(byte[] b, int o, int c) { throw new NotSupportedException(); }
        }

        // ================================================================ names

        static readonly HashSet<string> Reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
              "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9" };

        /// A plain file name: no folders, no characters Windows forbids, no reserved device names.
        public static string SafeName(string name)
        {
            name = (name ?? "").Replace('\\', '/');
            name = name.Substring(name.LastIndexOf('/') + 1);
            var bad = Path.GetInvalidFileNameChars();
            var sb = new StringBuilder();
            foreach (var ch in name) sb.Append(ch < 32 || bad.Contains(ch) ? '_' : ch);
            name = sb.ToString().Trim().TrimEnd('.', ' ').TrimStart('.');
            if (name.Length > 150) { var ext = Path.GetExtension(name); if (ext.Length > 20) ext = ""; name = name.Substring(0, 150 - ext.Length) + ext; }
            if (name.Length == 0) name = "file";
            if (Reserved.Contains(Path.GetFileNameWithoutExtension(name))) name = "_" + name;
            return name;
        }

        /// dir\name, or "name (2).ext", "name (3).ext" ... if taken. Never overwrites.
        public static string UniquePath(string dir, string name)
        {
            var p = Path.Combine(dir, name);
            if (!File.Exists(p) && !Directory.Exists(p)) return p;
            var stem = Path.GetFileNameWithoutExtension(name); var ext = Path.GetExtension(name);
            for (int i = 2; ; i++)
            {
                p = Path.Combine(dir, stem + " (" + i + ")" + ext);
                if (!File.Exists(p) && !Directory.Exists(p)) return p;
            }
        }

        public static string DefaultDownloads()
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "Pi Remote");
        }
    }
}

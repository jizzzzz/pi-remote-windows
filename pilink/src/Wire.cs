// PiLink wire format: datagram framing, JSON messages and the input-state packet.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;

namespace PiLink
{
    public static class W
    {
        public const int MAX_DATAGRAM = 1200;
        public const byte IN_CONTROL = 0x01, IN_PING = 0x02, IN_PONG = 0x03, IN_INPUT = 0x20;
        public const int MAX_EVENTS = 8, MAX_DOWN = 16;

        static readonly JavaScriptSerializer Js = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };   // clipboard text up to 1 MiB

        public static string B64(byte[] b) { return Convert.ToBase64String(b); }

        /// Standard Base64 -> bytes; null if malformed or not the expected length (-1 = any).
        public static byte[] D64(object o, int len = -1)
        {
            var s = o as string; if (s == null) return null;
            try { var b = Convert.FromBase64String(s); return (len < 0 || b.Length == len) ? b : null; }
            catch (FormatException) { return null; }
        }

        public static string ToJson(Dictionary<string, object> o) { return Js.Serialize(o); }

        public static Dictionary<string, object> FromJson(string s)
        {
            try { return Js.DeserializeObject(s) as Dictionary<string, object>; } catch { return null; }
        }

        public static byte[] PackJson(Dictionary<string, object> o) { return C.Cat(C.MAGIC, new[] { C.T_JSON }, Encoding.UTF8.GetBytes(ToJson(o))); }

        /// Returns "json" (obj set), "sealed", or null for anything to ignore.
        public static string Classify(byte[] dg, int len, out Dictionary<string, object> obj)
        {
            obj = null;
            if (len < 4 || len > MAX_DATAGRAM || dg[0] != 'P' || dg[1] != 'L' || dg[2] != '1') return null;
            if (dg[3] == C.T_JSON)
            {
                string s; try { s = new UTF8Encoding(false, true).GetString(dg, 4, len - 4); } catch { return null; }
                obj = FromJson(s);
                return (obj != null && obj.ContainsKey("t") && obj["t"] is string) ? "json" : null;
            }
            return dg[3] == C.T_SEALED ? "sealed" : null;
        }

        public static string Str(Dictionary<string, object> o, string k) { object v; return o != null && o.TryGetValue(k, out v) ? v as string : null; }

        public static string CleanName(object n, string def = "device")
        {
            var s = n as string; if (s == null) return def;
            s = new string(s.Where(ch => !char.IsControl(ch)).ToArray()).Trim();
            if (s.Length > 32) s = s.Substring(0, 32);
            return s.Length > 0 ? s : def;
        }

        public static byte[] Control(Dictionary<string, object> o) { return C.Cat(new[] { IN_CONTROL }, Encoding.UTF8.GetBytes(ToJson(o))); }

        public static Dictionary<string, object> ParseControl(byte[] inner)
        {
            string s; try { s = new UTF8Encoding(false, true).GetString(inner, 1, inner.Length - 1); } catch { return null; }
            var o = FromJson(s);
            return (o != null && o.ContainsKey("t") && o["t"] is string) ? o : null;
        }

        public static Dictionary<string, object> D(params object[] kv)
        {
            var d = new Dictionary<string, object>();
            for (int i = 0; i + 1 < kv.Length; i += 2) d[(string)kv[i]] = kv[i + 1];
            return d;
        }
    }

    public struct KeyEvent { public uint Seq; public ushort Code; public byte Value; public KeyEvent(uint s, ushort c, byte v) { Seq = s; Code = c; Value = v; } }

    public sealed class InputState
    {
        public bool Active;
        public ushort X, Y;
        public int WheelV, WheelH;
        public byte Buttons;
        public List<KeyEvent> Events = new List<KeyEvent>();
        public List<ushort> Down = new List<ushort>();

        public byte[] Pack()
        {
            var ev = Events.Skip(Math.Max(0, Events.Count - W.MAX_EVENTS)).ToList();
            var dn = Down.Take(W.MAX_DOWN).ToList();
            var b = new List<byte>(16 + ev.Count * 7 + dn.Count * 2);
            b.Add(W.IN_INPUT); b.Add((byte)(Active ? 1 : 0));
            U16(b, X); U16(b, Y); U32(b, (uint)WheelV); U32(b, (uint)WheelH);
            b.Add((byte)(Buttons & 0x1F)); b.Add((byte)ev.Count);
            foreach (var e in ev) { U32(b, e.Seq); U16(b, e.Code); b.Add(e.Value); }
            b.Add((byte)dn.Count);
            foreach (var c in dn) U16(b, c);
            return b.ToArray();
        }

        static void U16(List<byte> b, ushort v) { b.Add((byte)(v >> 8)); b.Add((byte)v); }
        static void U32(List<byte> b, uint v) { b.Add((byte)(v >> 24)); b.Add((byte)(v >> 16)); b.Add((byte)(v >> 8)); b.Add((byte)v); }
    }
}

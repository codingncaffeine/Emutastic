using System;
using System.Collections.Concurrent;
using System.IO;
using System.Text;

namespace Emutastic.Services.Triforce
{
    /// <summary>
    /// Whether a Dolphin libretro core can run Triforce discs: builds from 2026-02 on carry the AM
    /// baseboard ("Triforce Baseboard", its serial device name). An older core would boot a Triforce
    /// disc as a plain GameCube game and stall. Reads the core file once per path + size + time;
    /// run it off the UI thread (the game host does, before loading the disc).
    /// </summary>
    public static class TriforceCoreSupport
    {
        private static readonly byte[] Needle = Encoding.ASCII.GetBytes("Triforce Baseboard");
        private static readonly ConcurrentDictionary<string, (long len, DateTime stamp, bool ok)> Cache = new();

        public const string UpdateMessage =
            "This Dolphin core is too old for Triforce arcade games. Update Dolphin in Preferences → Cores / Extras.";

        /// <summary>True when the core has Triforce support; also true when the file cannot be read
        /// (never block a launch on a failed check).</summary>
        public static bool Supports(string corePath)
        {
            try
            {
                var fi = new FileInfo(corePath);
                if (!fi.Exists) return true;
                if (Cache.TryGetValue(corePath, out var c) && c.len == fi.Length && c.stamp == fi.LastWriteTimeUtc) return c.ok;
                bool ok = Contains(corePath);
                Cache[corePath] = (fi.Length, fi.LastWriteTimeUtc, ok);
                return ok;
            }
            catch { return true; }
        }

        private static bool Contains(string path)
        {
            using var fs = File.OpenRead(path);
            var buf = new byte[1 << 20];
            int carry = 0, n;
            while ((n = fs.Read(buf, carry, buf.Length - carry)) > 0)
            {
                int len = carry + n;
                if (buf.AsSpan(0, len).IndexOf(Needle) >= 0) return true;
                carry = Math.Min(Needle.Length - 1, len);
                Buffer.BlockCopy(buf, len - carry, buf, 0, carry);
            }
            return false;
        }
    }
}

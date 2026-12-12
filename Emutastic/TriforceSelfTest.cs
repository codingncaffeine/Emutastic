using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using Emutastic.Services.Triforce;

namespace Emutastic
{
    /// <summary>
    /// `Emutastic.exe --selftest-triforce [report.log]`: Triforce disc detection against synthetic
    /// images built here (plain, CISO, GCZ; with and without boot.id; boot.id nested in a
    /// subfolder; wrong magic), the file-name sign for RVZ/WIA, and SegaBoot recognition in System
    /// Files. Exit 0 and a report ending "=== PASS ===" = every check passed. No window, no profile.
    /// </summary>
    public static class TriforceSelfTest
    {
        private static int _fail, _pass;
        private static readonly List<string> _lines = new();

        public static int Run(string? reportPath)
        {
            _lines.Add("=== Triforce self-test ===");
            string dir = Path.Combine(Path.GetTempPath(), "emutastic-triforce-selftest-" + Environment.ProcessId);
            Directory.CreateDirectory(dir);
            try
            {
                byte[] tri = BuildDisc(bootIdAtRoot: true, code: "SBGG", magicOk: true, btidOk: true);
                byte[] gc = BuildDisc(bootIdAtRoot: false, code: null, magicOk: true, btidOk: true);
                byte[] nested = BuildDisc(bootIdAtRoot: false, code: "SBGG", magicOk: true, btidOk: true);
                byte[] badBtid = BuildDisc(bootIdAtRoot: true, code: "SBGG", magicOk: true, btidOk: false);
                byte[] notGc = BuildDisc(bootIdAtRoot: true, code: "SBGG", magicOk: false, btidOk: true);
                byte[] mk2 = BuildDisc(bootIdAtRoot: true, code: "SBNL", magicOk: true, btidOk: true);
                byte[] touch = BuildDisc(bootIdAtRoot: true, code: "SBFX", magicOk: true, btidOk: true);
                byte[] unknown = BuildDisc(bootIdAtRoot: true, code: "SBQQ", magicOk: true, btidOk: true);

                Expect("plain Triforce .iso", Write(dir, "a.iso", tri), "GG", TriforceKind.SingleCoreEngine);
                Expect("plain GameCube .iso (no boot.id)", Write(dir, "b.iso", gc), null, default);
                Expect("boot.id only in a subfolder", Write(dir, "c.gcm", nested), null, default);
                Expect("boot.id without BTID magic", Write(dir, "d.iso", badBtid), null, default);
                Expect("not a GameCube disc", Write(dir, "e.iso", notGc), null, default);
                Expect("a playable board code", Write(dir, "f.iso", mk2), "NL", TriforceKind.Playable);
                Expect("a touch-screen board code", Write(dir, "f2.iso", touch), "FX", TriforceKind.TouchScreen);
                Expect("unknown code still Triforce, plays with the defaults", Write(dir, "g.iso", unknown), "QQ", TriforceKind.Playable);
                Expect("CISO Triforce", Write(dir, "h.ciso", ToCiso(tri)), "GG", TriforceKind.SingleCoreEngine);
                Expect("CISO GameCube", Write(dir, "i.ciso", ToCiso(gc)), null, default);
                Expect("GCZ Triforce", Write(dir, "j.gcz", ToGcz(tri)), "GG", TriforceKind.SingleCoreEngine);
                Expect("GCZ GameCube", Write(dir, "k.gcz", ToGcz(gc)), null, default);

                // RVZ/WIA: the file name is the only sign read.
                ExpectName(Write(dir, "Some Game (Triforce) (Japan).rvz", new byte[16]), true);
                ExpectName(Write(dir, "Some Game [Sega Triforce].wia", new byte[16]), true);
                ExpectName(Write(dir, "Some Game (USA).rvz", new byte[16]), false);

                var sb = new byte[2097152];
                BinaryPrimitives.WriteUInt32BigEndian(sb.AsSpan(0x1C), 0xC2339F3D);
                Encoding.ASCII.GetBytes("SegaBoot").CopyTo(sb, 0x20);
                string sbPath = Write(dir, "renamed-firmware.bin", sb);
                var sbMatch = Emutastic.Views.KnownBios.MatchKnownBios("renamed-firmware.bin", sb.Length, null, () => File.OpenRead(sbPath));
                Check($"SegaBoot recognized by content under another name (got {sbMatch?.Filename ?? "none"})", sbMatch?.Filename == "Triforce/segaboot.gcm");
                var blank = new byte[2097152];
                BinaryPrimitives.WriteUInt32BigEndian(blank.AsSpan(0x1C), 0xC2339F3D);
                Encoding.ASCII.GetBytes("Sample G").CopyTo(blank, 0x20);
                string blankPath = Write(dir, "other.bin", blank);
                var blankMatch = Emutastic.Views.KnownBios.MatchKnownBios("other.bin", blank.Length, null, () => File.OpenRead(blankPath));
                Check($"a 2 MB disc-format file without the SegaBoot name is not SegaBoot (got {blankMatch?.Filename ?? "none"})", blankMatch == null);

                Check("GameCube magic seen on a plain .iso", TriforceDisc.IsGameCubeDiscImage(Path.Combine(dir, "b.iso")));
                Check("GameCube magic absent on a non-GC .iso", !TriforceDisc.IsGameCubeDiscImage(Path.Combine(dir, "e.iso")));

                // A cabinet switch is left out of the button map, so no console's ordinary button may
                // count as one (the Arcade controls have a Coin row of their own).
                var taken = new List<string>();
                foreach (var (console, def) in Configuration.ControllerDefinitions.AllControllers)
                    foreach (var button in def.Buttons)
                        if (TriforceControls.IsRow(console, button.Name)) taken.Add($"{console}/{button.Name}");
                Check($"no console's button row is taken for a cabinet switch (got {(taken.Count == 0 ? "none" : string.Join(", ", taken))})", taken.Count == 0);
                foreach (string row in TriforceControls.Rows)
                    Check($"GameCube {row} is a cabinet switch", TriforceControls.IsRow("GameCube", row));
            }
            finally
            {
                try { Directory.Delete(dir, recursive: true); } catch { }
            }

            _lines.Add(_fail == 0 ? "=== PASS ===" : $"=== FAIL ({_fail} of {_pass + _fail}) ===");
            if (reportPath != null)
            {
                try { File.WriteAllLines(reportPath, _lines); } catch { }
            }
            foreach (var l in _lines) Console.WriteLine(l);
            return _fail == 0 ? 0 : 1;
        }

        private static void Expect(string label, string path, string? code, TriforceKind kind)
        {
            var info = TriforceDisc.Detect(path);
            bool ok = code == null ? info == null
                : info != null && info.Code == code && info.Kind == kind && !info.FromNameOnly;
            Check($"{label} (got {(info == null ? "none" : info.Code + "/" + info.Kind)})", ok);
        }

        private static void ExpectName(string path, bool triforce)
        {
            var info = TriforceDisc.Detect(path);
            Check($"name '{Path.GetFileName(path)}' -> {(info == null ? "not Triforce" : "Triforce")}",
                  (info != null && info.FromNameOnly) == triforce);
        }

        private static void Check(string label, bool ok)
        {
            if (ok) _pass++; else _fail++;
            _lines.Add($"{(ok ? "PASS" : "FAIL")}  {label}");
        }

        private static string Write(string dir, string name, byte[] data)
        {
            string p = Path.Combine(dir, name);
            File.WriteAllBytes(p, data);
            return p;
        }

        // A 1 MiB GameCube-format image: header magic, an FST at 0x10000 holding
        // root → [opening.bnr, sub/ → (boot.id?)] or root → [opening.bnr, boot.id?].
        private static byte[] BuildDisc(bool bootIdAtRoot, string? code, bool magicOk, bool btidOk)
        {
            var disc = new byte[1 << 20];
            Encoding.ASCII.GetBytes("RELSAB").CopyTo(disc, 0);
            if (magicOk) BinaryPrimitives.WriteUInt32BigEndian(disc.AsSpan(0x1C), 0xC2339F3D);

            const int fstAt = 0x10000, bootAt = 0x20000;
            var names = new List<string> { "opening.bnr" };
            bool nested = !bootIdAtRoot && code != null;
            if (nested) names.Add("sub");
            if (code != null) names.Add("boot.id");

            var strings = new MemoryStream();
            var nameOffsets = new List<int>();
            foreach (var n in names) { nameOffsets.Add((int)strings.Length); strings.Write(Encoding.ASCII.GetBytes(n + "\0")); }

            int count = 1 + names.Count;
            var fst = new byte[count * 12 + strings.Length];
            BinaryPrimitives.WriteUInt32BigEndian(fst.AsSpan(8), (uint)count);   // root: dir, next = count
            fst[0] = 1;
            int e = 1;
            void File_(int nameIdx, uint off, uint len)
            {
                fst[e * 12] = 0; WriteName(fst, e, nameOffsets[nameIdx]);
                BinaryPrimitives.WriteUInt32BigEndian(fst.AsSpan(e * 12 + 4), off);
                BinaryPrimitives.WriteUInt32BigEndian(fst.AsSpan(e * 12 + 8), len);
                e++;
            }
            File_(0, 0x30000, 16);
            if (nested)
            {
                fst[e * 12] = 1; WriteName(fst, e, nameOffsets[1]);
                BinaryPrimitives.WriteUInt32BigEndian(fst.AsSpan(e * 12 + 4), 0);
                BinaryPrimitives.WriteUInt32BigEndian(fst.AsSpan(e * 12 + 8), (uint)count);   // subtree ends at count
                e++;
                File_(2, bootAt, 0x100);
            }
            else if (code != null)
            {
                File_(1, bootAt, 0x100);
            }
            strings.ToArray().CopyTo(fst, count * 12);
            fst.CopyTo(disc, fstAt);
            BinaryPrimitives.WriteUInt32BigEndian(disc.AsSpan(0x424), fstAt);
            BinaryPrimitives.WriteUInt32BigEndian(disc.AsSpan(0x428), (uint)fst.Length);

            if (code != null)
            {
                Encoding.ASCII.GetBytes(btidOk ? "BTID" : "XXXX").CopyTo(disc, bootAt);
                Encoding.ASCII.GetBytes("GCAM").CopyTo(disc, bootAt + 0x20);
                Encoding.ASCII.GetBytes(code).CopyTo(disc, bootAt + 0x30);
                Encoding.ASCII.GetBytes("SELFTEST GAME").CopyTo(disc, bootAt + 0x80);
            }
            return disc;
        }

        private static void WriteName(byte[] fst, int entry, int nameOff)
        {
            fst[entry * 12 + 1] = (byte)(nameOff >> 16);
            fst[entry * 12 + 2] = (byte)(nameOff >> 8);
            fst[entry * 12 + 3] = (byte)nameOff;
        }

        private static byte[] ToCiso(byte[] disc)
        {
            const int block = 0x8000;
            int blocks = disc.Length / block;
            var outS = new MemoryStream();
            var hdr = new byte[0x8000];
            Encoding.ASCII.GetBytes("CISO").CopyTo(hdr, 0);
            BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(4), block);
            var stored = new List<int>();
            for (int i = 0; i < blocks; i++)
            {
                bool any = false;
                for (int k = 0; k < block && !any; k++) any = disc[i * block + k] != 0;
                if (any) { hdr[8 + i] = 1; stored.Add(i); }
            }
            outS.Write(hdr);
            foreach (int i in stored) outS.Write(disc, i * block, block);
            return outS.ToArray();
        }

        private static byte[] ToGcz(byte[] disc)
        {
            const int block = 0x4000;
            int blocks = disc.Length / block;
            var data = new MemoryStream();
            var ptrs = new ulong[blocks];
            for (int i = 0; i < blocks; i++)
            {
                ptrs[i] = (ulong)data.Length;
                if (i % 3 == 2)
                {   // every third block stored raw, to exercise the uncompressed flag
                    ptrs[i] |= 1UL << 63;
                    data.Write(disc, i * block, block);
                    continue;
                }
                var c = new MemoryStream();
                using (var z = new ZLibStream(c, CompressionLevel.Fastest, leaveOpen: true)) z.Write(disc, i * block, block);
                data.Write(c.ToArray());
            }
            var outS = new MemoryStream();
            var hdr = new byte[32];
            BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(0), 0xB10BC001);
            BinaryPrimitives.WriteUInt64LittleEndian(hdr.AsSpan(8), (ulong)data.Length);
            BinaryPrimitives.WriteUInt64LittleEndian(hdr.AsSpan(16), (ulong)disc.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(24), block);
            BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(28), (uint)blocks);
            outS.Write(hdr);
            var b8 = new byte[8];
            foreach (ulong p in ptrs) { BinaryPrimitives.WriteUInt64LittleEndian(b8, p); outS.Write(b8); }
            outS.Write(new byte[blocks * 4]);   // hashes (unchecked)
            data.Position = 0; data.CopyTo(outS);
            return outS.ToArray();
        }
    }
}

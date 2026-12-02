using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace Emutastic.Services.Triforce
{
    /// <summary>What a GameCube-format disc image turned out to be.</summary>
    public sealed record TriforceDiscInfo(
        string Code,            // the two characters Dolphin keys the game on
        string BootId,          // the full boot.id game id
        string BoardName,       // the game name stored in boot.id (shown by the board)
        TriforceKind Kind,
        bool FromNameOnly);     // true = taken from the file name (RVZ/WIA), not read from the disc

    /// <summary>
    /// Tells a Triforce arcade disc from a GameCube disc the way Dolphin does
    /// (DiscIO/VolumeGC.cpp): a Triforce disc has a "boot.id" file whose first four
    /// bytes are "BTID". The disc header cannot be used: these discs carry placeholder
    /// or borrowed game ids there.
    ///
    /// Reads plain .iso/.gcm, CISO and GCZ images directly (a few KB each). RVZ and
    /// WIA store the filesystem compressed with codecs .NET lacks (zstd, LZMA), so for
    /// those a file name that says "Triforce" is taken as the sign (FromNameOnly).
    /// </summary>
    public static class TriforceDisc
    {
        private const uint GcDiscMagic = 0xC2339F3D;   // header offset 0x1C, big-endian
        private const int BootIdReadSize = 0xA0;       // through game_name (0x80..0x9F)

        private static readonly ConcurrentDictionary<string, (DateTime stamp, long len, TriforceDiscInfo? info)> Cache = new();

        /// <summary>Triforce details for a disc image, or null when it is not a Triforce disc
        /// (or cannot be read). Cached per path + size + write time.</summary>
        public static TriforceDiscInfo? Detect(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return null;
            try
            {
                var fi = new FileInfo(path);
                if (!fi.Exists) return null;
                if (Cache.TryGetValue(path, out var hit) && hit.stamp == fi.LastWriteTimeUtc && hit.len == fi.Length)
                    return hit.info;
                var info = DetectUncached(path);
                Cache[path] = (fi.LastWriteTimeUtc, fi.Length, info);
                return info;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.WriteLine($"[Triforce] detect failed for {path}: {ex.Message}");
                return null;
            }
        }

        public static bool IsTriforce(string? path) => Detect(path) != null;

        /// <summary>True when a plain .iso/.gcm carries the GameCube disc magic (Triforce discs do too).</summary>
        public static bool IsGameCubeDiscImage(string path)
        {
            try
            {
                using var fs = File.OpenRead(path);
                var r = ReaderFor(fs, path);
                var head = r?.Invoke(0x1C, 4);
                return head != null && BinaryPrimitives.ReadUInt32BigEndian(head) == GcDiscMagic;
            }
            catch { return false; }
        }

        private static TriforceDiscInfo? DetectUncached(string path)
        {
            string ext = Path.GetExtension(path).ToLowerInvariant();
            if (ext is ".rvz" or ".wia")
            {
                bool named = Path.GetFileNameWithoutExtension(path).Contains("triforce", StringComparison.OrdinalIgnoreCase);
                return named ? new TriforceDiscInfo("", "", "", TriforceKind.Playable, FromNameOnly: true) : null;
            }

            using var fs = File.OpenRead(path);
            var read = ReaderFor(fs, path);
            if (read == null) return null;

            byte[]? head = read(0x1C, 4);
            if (head == null || BinaryPrimitives.ReadUInt32BigEndian(head) != GcDiscMagic) return null;

            byte[]? fstPos = read(0x424, 8);
            if (fstPos == null) return null;
            long fstOffset = BinaryPrimitives.ReadUInt32BigEndian(fstPos.AsSpan(0));
            int fstSize = (int)BinaryPrimitives.ReadUInt32BigEndian(fstPos.AsSpan(4));
            if (fstSize < 12 || fstSize > 16 * 1024 * 1024) return null;

            byte[]? fst = read(fstOffset, fstSize);
            if (fst == null) return null;
            int count = (int)BinaryPrimitives.ReadUInt32BigEndian(fst.AsSpan(8));
            if (count < 1 || (long)count * 12 > fst.Length) return null;
            int strings = count * 12;

            // boot.id sits in the root directory; walk the root's direct children only.
            for (int i = 1; i < count; )
            {
                int e = i * 12;
                bool isDir = fst[e] != 0;
                int nameOff = (fst[e + 1] << 16) | (fst[e + 2] << 8) | fst[e + 3];
                uint a = BinaryPrimitives.ReadUInt32BigEndian(fst.AsSpan(e + 4));
                uint b = BinaryPrimitives.ReadUInt32BigEndian(fst.AsSpan(e + 8));
                if (!isDir && NameIs(fst, strings + nameOff, "boot.id"))
                {
                    byte[]? boot = read(a, (int)Math.Min(b, BootIdReadSize));
                    return boot == null ? null : ParseBootId(boot);
                }
                i = isDir ? Math.Max((int)b, i + 1) : i + 1;   // a directory's 'b' = index past its subtree
            }
            return null;
        }

        private static TriforceDiscInfo? ParseBootId(byte[] b)
        {
            if (b.Length < 0x38 || b[0] != 'B' || b[1] != 'T' || b[2] != 'I' || b[3] != 'D') return null;
            string bootId = AsciiZ(b, 0x30, 8);
            string code = bootId.Length >= 4 ? bootId.Substring(2, 2) : "";
            string boardName = b.Length >= 0xA0 ? AsciiZ(b, 0x80, 0x20) : "";
            return new TriforceDiscInfo(code, bootId, boardName, TriforceCatalog.KindOf(code), FromNameOnly: false);
        }

        private static bool NameIs(byte[] fst, int at, string name)
        {
            if (at < 0 || at + name.Length >= fst.Length) return false;
            for (int k = 0; k < name.Length; k++)
                if (char.ToLowerInvariant((char)fst[at + k]) != name[k]) return false;
            return fst[at + name.Length] == 0;
        }

        private static string AsciiZ(byte[] b, int off, int len)
        {
            int end = off;
            while (end < off + len && end < b.Length && b[end] != 0) end++;
            return Encoding.ASCII.GetString(b, off, end - off).Trim();
        }

        // ── Container readers: (offset, length) in DISC space → bytes, or null ──

        private static Func<long, int, byte[]?>? ReaderFor(FileStream fs, string path)
        {
            var magic = new byte[4];
            if (ReadAt(fs, 0, magic) != 4) return null;
            if (magic[0] == 'C' && magic[1] == 'I' && magic[2] == 'S' && magic[3] == 'O') return CisoReader(fs);
            if (BinaryPrimitives.ReadUInt32LittleEndian(magic) == 0xB10BC001) return GczReader(fs);
            return (off, len) =>
            {
                var buf = new byte[len];
                return ReadAt(fs, off, buf) == len ? buf : null;
            };
        }

        // CISO: "CISO", u32 LE block size, then a 0x7FF8-byte map (1 = block stored);
        // stored blocks follow the 0x8000-byte header in disc order.
        private static Func<long, int, byte[]?>? CisoReader(FileStream fs)
        {
            var hdr = new byte[0x8000];
            if (ReadAt(fs, 0, hdr) != hdr.Length) return null;
            uint blockSize = BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(4));
            if (blockSize == 0 || blockSize > 64 * 1024 * 1024) return null;
            const int mapLen = 0x8000 - 8;
            var physical = new long[mapLen];
            long next = 0;
            for (int i = 0; i < mapLen; i++)
                physical[i] = hdr[8 + i] != 0 ? next++ : -1;

            return (off, len) =>
            {
                var outBuf = new byte[len];
                int done = 0;
                while (done < len)
                {
                    long pos = off + done;
                    long block = pos / blockSize;
                    if (block >= mapLen) return null;
                    int inBlock = (int)(pos % blockSize);
                    int take = (int)Math.Min(len - done, blockSize - inBlock);
                    if (physical[block] >= 0)
                    {
                        long src = 0x8000 + physical[block] * blockSize + inBlock;
                        if (ReadAt(fs, src, outBuf.AsSpan(done, take)) != take) return null;
                    }
                    done += take;   // an absent block reads as zeros
                }
                return outBuf;
            };
        }

        // GCZ (Dolphin CompressedBlob): 32-byte header (magic, subtype, u64 compressed size,
        // u64 data size, u32 block size, u32 block count), u64 block pointers, u32 hashes,
        // then the blocks. Pointer bit 63 set = block stored uncompressed; else zlib.
        private static Func<long, int, byte[]?>? GczReader(FileStream fs)
        {
            var hdr = new byte[32];
            if (ReadAt(fs, 0, hdr) != 32) return null;
            long compressedSize = (long)BinaryPrimitives.ReadUInt64LittleEndian(hdr.AsSpan(8));
            uint blockSize = BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(24));
            uint numBlocks = BinaryPrimitives.ReadUInt32LittleEndian(hdr.AsSpan(28));
            if (blockSize == 0 || blockSize > 64 * 1024 * 1024 || numBlocks == 0 || numBlocks > 4_000_000) return null;
            var ptrBytes = new byte[numBlocks * 8];
            if (ReadAt(fs, 32, ptrBytes) != ptrBytes.Length) return null;
            long dataStart = 32 + numBlocks * 12L;
            const ulong Uncompressed = 1UL << 63;

            byte[]? Block(long i)
            {
                if (i < 0 || i >= numBlocks) return null;
                ulong p = BinaryPrimitives.ReadUInt64LittleEndian(ptrBytes.AsSpan((int)(i * 8)));
                long start = (long)(p & ~Uncompressed);
                long end = i + 1 < numBlocks
                    ? (long)(BinaryPrimitives.ReadUInt64LittleEndian(ptrBytes.AsSpan((int)((i + 1) * 8))) & ~Uncompressed)
                    : compressedSize;
                int size = (int)(end - start);
                if (size <= 0 || size > blockSize + 1024) return null;
                var raw = new byte[size];
                if (ReadAt(fs, dataStart + start, raw) != size) return null;
                if ((p & Uncompressed) != 0) return raw;
                var outBuf = new byte[blockSize];
                using var z = new ZLibStream(new MemoryStream(raw), CompressionMode.Decompress);
                int got = 0, n;
                while (got < outBuf.Length && (n = z.Read(outBuf, got, outBuf.Length - got)) > 0) got += n;
                return outBuf;
            }

            return (off, len) =>
            {
                var outBuf = new byte[len];
                int done = 0;
                while (done < len)
                {
                    long pos = off + done;
                    var blk = Block(pos / blockSize);
                    if (blk == null) return null;
                    int inBlock = (int)(pos % blockSize);
                    int take = Math.Min(len - done, blk.Length - inBlock);
                    if (take <= 0) return null;
                    Buffer.BlockCopy(blk, inBlock, outBuf, done, take);
                    done += take;
                }
                return outBuf;
            };
        }

        private static int ReadAt(FileStream fs, long offset, Span<byte> buf)
        {
            if (offset < 0 || offset >= fs.Length) return 0;
            fs.Seek(offset, SeekOrigin.Begin);
            int total = 0, n;
            while (total < buf.Length && (n = fs.Read(buf[total..])) > 0) total += n;
            return total;
        }
    }
}

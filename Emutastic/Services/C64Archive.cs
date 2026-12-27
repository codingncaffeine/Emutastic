using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Emutastic.Services.Archives;

namespace Emutastic.Services
{
    /// <summary>
    /// Unpacks a zipped Commodore 64 game. Preservation sets keep every side of a game's disks in one archive, so
    /// an archive with several disk images is one game: the images go into a folder of their own with an .m3u that
    /// lists them, and the core swaps between them. The playlist takes the archive's name, region tag included,
    /// because the core picks an NTSC or a PAL machine from it.
    /// </summary>
    public static class C64Archive
    {
        // In order of preference when an archive holds the same number of images in two formats.
        private static readonly string[] DiskExtensions = { ".g64", ".nib", ".d64" };

        public static bool IsDiskImage(string path) =>
            DiskExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// The archives that C64 games in the library came from. A game whose own file is gone doesn't count, so
        /// importing its archive again brings it back.
        /// </summary>
        public static HashSet<string> InLibrary(IEnumerable<Models.Game> games) =>
            games.Where(g => g.Console == "C64" && File.Exists(g.RomPath))
                .SelectMany(g => new[] { g.RomPath, g.OriginalSourcePath })
                .Where(p => !string.IsNullOrEmpty(p) && ZipRomExtractor.IsArchiveExtension(Path.GetExtension(p)))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// The file to launch (the only medium in the archive, or the playlist of its disks), unpacked under
        /// <paramref name="outputRoot"/>; null when the archive holds no C64 medium, or several that are not disks.
        /// </summary>
        public static string? Extract(string archivePath, string outputRoot)
        {
            using var archive = RomArchive.Open(archivePath);
            var media = archive.Entries
                .Where(e => !e.IsDirectory && RomService.DetectConsole(EntryName(e)) == "C64").ToList();
            var disks = media.Where(e => IsDiskImage(e.Key))
                .GroupBy(e => Path.GetExtension(e.Key).ToLowerInvariant())
                .OrderByDescending(g => g.Count()).ThenBy(g => Array.IndexOf(DiskExtensions, g.Key))
                .FirstOrDefault()?.ToList() ?? new List<IRomArchiveEntry>();

            if (disks.Count == 0 && media.Count != 1) return null;
            if (disks.Count <= 1)
            {
                var only = disks.Count == 1 ? disks[0] : media[0];
                string single = Path.Combine(outputRoot, EntryName(only));
                ExtractEntry(only, single);
                return single;
            }

            string stem = Path.GetFileNameWithoutExtension(archivePath);
            string folder = Path.Combine(outputRoot, stem);
            Directory.CreateDirectory(folder);
            var names = new List<string>();
            foreach (var disk in disks.OrderBy(e => StartsTheProgram(EntryName(e)) ? 0 : 1)
                                      .ThenBy(e => NaturalKey(EntryName(e)), StringComparer.Ordinal))
            {
                string name = EntryName(disk);
                for (int n = 2; names.Contains(name, StringComparer.OrdinalIgnoreCase); n++)
                    name = $"{Path.GetFileNameWithoutExtension(EntryName(disk))} [{n}]{Path.GetExtension(name)}";
                ExtractEntry(disk, Path.Combine(folder, name));
                names.Add(name);
            }
            string playlist = Path.Combine(folder, stem + ".m3u");
            if (!File.Exists(playlist))   // one the user has reordered stays as it is
            {
                // "#" starts a comment in a playlist.
                File.WriteAllLines(playlist + ".tmp", names.Select(n => n.StartsWith('#') ? "./" + n : n));
                File.Move(playlist + ".tmp", playlist);
            }
            return playlist;
        }

        // The disk to start from when the disks are named instead of numbered.
        private static bool StartsTheProgram(string name) =>
            name.Contains("(System)", StringComparison.OrdinalIgnoreCase) || name.Contains("(Boot)", StringComparison.OrdinalIgnoreCase);

        /// <summary>Sorts "Side 2" before "Side 10" and "Side 09" before "Side 10".</summary>
        internal static string NaturalKey(string name) =>
            Regex.Replace(name.ToLowerInvariant(), @"\d+", m => m.Value.TrimStart('0').PadLeft(10, '0'));

        private static string EntryName(IRomArchiveEntry e) => Path.GetFileName((e.Key ?? "").Replace('\\', '/'));

        private static void ExtractEntry(IRomArchiveEntry entry, string path)
        {
            if (entry.Size > 0 && File.Exists(path) && new FileInfo(path).Length == entry.Size) return;
            string tmp = path + ".tmp";
            using (var output = File.Create(tmp)) entry.ExtractTo(output);
            File.Move(tmp, path, overwrite: true);
        }
    }
}

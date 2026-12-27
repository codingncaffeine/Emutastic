using System;
using System.IO;
using System.IO.Compression;
using System.Linq;

namespace Emutastic.Services
{
    /// <summary>
    /// `Emutastic.exe --selftest-c64-archives [report.log]`: zipped C64 games and loose disk sides become one game,
    /// and a game's NTSC or PAL choice wins over the shared option. Works on made-up archives in a temporary folder.
    /// Exit 0 and a report ending "=== PASS ===" = every check passed. No window, no profile.
    /// </summary>
    public static class C64ArchiveSelfTest
    {
        public static int Run(string? reportPath)
        {
            var lines = new System.Collections.Generic.List<string>();
            int fails = 0;
            void Check(bool ok, string what) { lines.Add($"  [{(ok ? "PASS" : "FAIL")}] {what}"); if (!ok) fails++; }
            string root = Path.Combine(Path.GetTempPath(), $"emutastic-c64-archives-{Environment.ProcessId}");
            string output = Path.Combine(root, "out");
            Directory.CreateDirectory(output);
            string Zip(string name, params string[] entries)
            {
                string path = Path.Combine(root, name + ".zip");
                using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
                foreach (string e in entries)
                {
                    using var s = zip.CreateEntry(e).Open();
                    s.Write(System.Text.Encoding.UTF8.GetBytes("content of " + e));
                }
                return path;
            }
            string[] Listed(string? m3u) => m3u == null ? Array.Empty<string>() : M3uBundler.GetReferencedAbsolutePaths(m3u).ToArray();
            try
            {
                lines.Add("=== C64 archives self-test ===");
                string? one = C64Archive.Extract(Zip("One (USA)", "One (USA).nib", "readme.txt"), output);
                Check(one != null && Path.GetFileName(one) == "One (USA).nib" && File.ReadAllText(one) == "content of One (USA).nib", "one disk: the disk itself");

                string sidesZip = Zip("Many (USA)", Enumerable.Range(1, 10).Reverse().Select(i => $"Many (USA) (Side {i}).nib").ToArray());
                string? many = C64Archive.Extract(sidesZip, output);
                Check(Path.GetFileName(many) == "Many (USA).m3u", "ten sides: one playlist, named after the archive with its region");
                Check(Listed(many).Select(Path.GetFileName).SequenceEqual(Enumerable.Range(1, 10).Select(i => $"Many (USA) (Side {i}).nib")), "the sides are in order, 2 before 10");
                Check(Listed(many).All(File.Exists), "every side is there");
                File.WriteAllText(many!, "Many (USA) (Side 2).nib\n");
                Check(C64Archive.Extract(sidesZip, output) == many && Listed(many).Length == 1, "a playlist the user changed is kept");

                string? named = C64Archive.Extract(Zip("Sys", "Sys (Apps).nib", "Sys (System).nib"), output);
                Check(Path.GetFileName(Listed(named).FirstOrDefault() ?? "") == "Sys (System).nib", "named disks: the system disk first");
                Check(C64Archive.Extract(Zip("Tapes", "a.tap", "b.tap"), output) == null, "two tapes: refused");
                Check(C64Archive.Extract(Zip("Nothing", "readme.txt"), output) == null, "nothing for a C64: refused");
                Check(Path.GetFileName(C64Archive.Extract(Zip("Climb", "../../Climb.d64"), output)) == "Climb.d64"
                      && File.Exists(Path.Combine(output, "Climb.d64")), "an entry that points outside stays inside the folder");

                string[] Bundle(params string[] names) =>
                    M3uBundler.FindBundles(names.Select(n => Path.Combine(root, n)))
                        .Select(b => b.BaseTitle + ": " + string.Join(", ", b.Discs.Select(d => Path.GetFileName(d.Path)))).ToArray();
                Check(Bundle("Demo (2008)(Side B).d64", "Demo (2008)(Side A).d64").SequenceEqual(new[] { "Demo (2008): Demo (2008)(Side A).d64, Demo (2008)(Side B).d64" }), "loose files: Side A and Side B");
                Check(Bundle("G (Disk 2 Side A).g64", "G (Disk 1 Side B).g64", "G (Disk 1 Side A).g64").SequenceEqual(new[] { "G: G (Disk 1 Side A).g64, G (Disk 1 Side B).g64, G (Disk 2 Side A).g64" }), "loose files: disks with sides");
                Check(Bundle("G (Disk 1 of 2)(Side A).d64", "G (Disk 2 of 2)(Side A).d64").Length == 1, "loose files: Disk 1 of 2 (Side A)");
                Check(Bundle("G (Side 2).nib", "G (Side 3).nib").Length == 0, "side 1 missing: not one game");
                Check(Bundle("G (Side 1).nib", "H (Side 2).nib").Length == 0, "different games stay apart");
                var options = new System.Collections.Generic.Dictionary<string, string> { [C64VideoStandard.OptionKey] = "auto" };
                C64VideoStandard.Apply("C64", "", options);
                Check(options[C64VideoStandard.OptionKey] == "auto", "video standard automatic: the shared option stays");
                C64VideoStandard.Apply("C64", "nonsense", options);
                Check(options[C64VideoStandard.OptionKey] == "auto", "video standard unknown: the shared option stays");
                C64VideoStandard.Apply("C64", "ntsc", options);
                Check(options[C64VideoStandard.OptionKey] == "ntsc", "video standard NTSC wins over the shared option");
                Check(Bundle("Game (Disc 1).cue", "Game (Disc 2).cue").Length == 1, "CDs are still bundled");
                string gone = Path.Combine(root, "gone.nib");
                var known = C64Archive.InLibrary(new[]
                {
                    new Models.Game { Console = "C64", RomPath = sidesZip, OriginalSourcePath = "" },
                    new Models.Game { Console = "C64", RomPath = one!, OriginalSourcePath = "launched.zip" },
                    new Models.Game { Console = "C64", RomPath = gone, OriginalSourcePath = "gone.zip" },
                    new Models.Game { Console = "NES", RomPath = one!, OriginalSourcePath = "other.zip" },
                });
                Check(known.SetEquals(new[] { sidesZip, "launched.zip" }), "archives already in the library are known, except when the game's file is gone");
            }
            catch (Exception ex) { Check(false, "threw " + ex); }
            finally { try { Directory.Delete(root, true); } catch { } }
            lines.Add(fails == 0 ? "=== PASS ===" : $"=== FAIL ({fails}) ===");
            if (reportPath != null) File.WriteAllLines(reportPath, lines);
            return fails == 0 ? 0 : 1;
        }
    }
}

using Microsoft.Data.Sqlite;
using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Threading.Tasks;

namespace Emutastic.Services
{
    public class ArtworkResult
    {
        public string Title { get; set; } = "";
        public string BoxFrontUrl { get; set; } = "";
        public string Developer { get; set; } = "";
        public string Publisher { get; set; } = "";
        public string ReleaseDate { get; set; } = "";
        public string Genre { get; set; } = "";
        public string Description { get; set; } = "";
    }

    public class ArtworkService
    {
        private readonly string _vgdbPath;
        private readonly string _cacheFolder;
        private readonly Dictionary<string, string> _cacheIndex;
        private readonly DatMatchService _datMatcher = new();
        // Session-level cache: "{systemFolder}/{category}" → decoded filenames (no extension)
        private readonly Dictionary<string, List<string>> _thumbnailIndex = new();

        /// <summary>
        /// If this game's artwork file is already on disk but the DB path was never saved,
        /// returns the local path so the caller can update the DB without an HTTP request.
        /// </summary>
        public string? FindCachedArtwork(string romHash, string? console = null)
        {
            if (string.IsNullOrWhiteSpace(romHash)) return null;
            EnsureCacheBuilt();
            // Check console subfolder first for a direct hit
            if (!string.IsNullOrWhiteSpace(console))
            {
                string consoleFolder = AppPaths.GetFolder("Artwork", console);
                foreach (string ext in new[] { ".png", ".jpg", ".jpeg" })
                {
                    string path = Path.Combine(consoleFolder, romHash + ext);
                    if (File.Exists(path)) return path;
                }
            }
            return _cacheIndex.TryGetValue(romHash.ToLowerInvariant(), out var cached) ? cached : null;
        }
        private readonly HttpClient _http;

        private static readonly Dictionary<string, string> LibretroSystemMap = new()
        {
            { "NES",          "Nintendo - Nintendo Entertainment System"       },
            { "FDS",          "Nintendo - Family Computer Disk System"         },
            { "SNES",         "Nintendo - Super Nintendo Entertainment System" },
            { "N64",          "Nintendo - Nintendo 64"                         },
            { "GameCube",     "Nintendo - GameCube"                            },
            { "GB",           "Nintendo - Game Boy"                            },
            { "GBC",          "Nintendo - Game Boy Color"                      },
            { "GBA",          "Nintendo - Game Boy Advance"                    },
            { "NDS",          "Nintendo - Nintendo DS"                         },
            { "3DS",          "Nintendo - Nintendo 3DS"                        },
            { "VirtualBoy",   "Nintendo - Virtual Boy"                         },
            { "Genesis",      "Sega - Mega Drive - Genesis"                    },
            { "SegaCD",       "Sega - Mega-CD - Sega CD"                       },
            { "Sega32X",      "Sega - 32X"                                     },
            { "Saturn",       "Sega - Saturn"                                  },
            { "SMS",          "Sega - Master System - Mark III"                },
            { "GameGear",     "Sega - Game Gear"                               },
            { "SG1000",       "Sega - SG-1000"                                 },
            { "Dreamcast",    "Sega - Dreamcast"                               },
            { "PS1",          "Sony - PlayStation"                             },
            { "PS2",          "Sony - PlayStation 2"                           },
            { "PS3",          "Sony - PlayStation 3"                           },
            { "PSP",          "Sony - PlayStation Portable"                    },
            { "TG16",         "NEC - PC Engine - TurboGrafx 16"               },
            { "TGCD",         "NEC - PC Engine CD - TurboGrafx-CD"            },
            { "NGP",          "SNK - Neo Geo Pocket"                           },
            { "NGPC",         "SNK - Neo Geo Pocket Color"                      },
            { "Atari2600",    "Atari - 2600"                                   },

            { "Atari7800",    "Atari - 7800"                                   },
            { "Jaguar",       "Atari - Jaguar"                                 },
            { "ColecoVision", "Coleco - ColecoVision"                          },

            { "Vectrex",      "GCE - Vectrex"                                  },
            { "3DO",          "The 3DO Company - 3DO"                          },
            { "C64",          "Commodore - 64"                                 },
            { "CDi",          "Philips - CD-i"                                 },
            { "GameCom",      "Tiger - Game.com"                               },
            { "NeoGeo",       "SNK - Neo Geo"                                  },
            { "NeoCD",        "SNK - Neo Geo CD"                               },
            { "Arcade",       "FBNeo - Arcade Games"                           },
        };

        // Consoles whose thumbnails may live in more than one libretro folder.
        // The primary entry in LibretroSystemMap is tried first; fallbacks come after.
        private static readonly Dictionary<string, string[]> SystemFolderFallbacks = new()
        {
            { "NGP", new[] { "SNK - Neo Geo Pocket Color" } },
            // Arcade: thumbnails may live in FBNeo's repo (primary), the older
            // generic MAME repo, or the MAME 2003-Plus repo — pull from any.
            { "Arcade", new[] { "MAME 2003-Plus", "MAME" } },
        };

        private IEnumerable<string> GetSystemFolders(string console)
        {
            if (LibretroSystemMap.TryGetValue(console, out string? primary))
                yield return primary;
            if (SystemFolderFallbacks.TryGetValue(console, out string[]? extras))
                foreach (string f in extras)
                    yield return f;
        }

        public ArtworkService()
        {
            string exeFolder = AppDomain.CurrentDomain.BaseDirectory;
            _vgdbPath = Path.Combine(exeFolder, "Assets", "openvgdb.sqlite");

            _cacheFolder = AppPaths.GetFolder("Artwork");
            // Cache index is built lazily on first access (off the UI thread)
            // to avoid blocking startup with a potentially large disk scan.
            _cacheIndex = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            _http = new HttpClient();
            _http.DefaultRequestHeaders.Add("User-Agent", "Emutastic/1.0");
            _http.Timeout = TimeSpan.FromSeconds(5);

            System.Diagnostics.Debug.WriteLine(
                File.Exists(_vgdbPath)
                    ? $"OpenVGDB found at: {_vgdbPath}"
                    : $"OpenVGDB NOT FOUND at: {_vgdbPath}");
        }

        private volatile bool _cacheBuilt;
        private readonly object _cacheBuildLock = new();

        /// <summary>
        /// Builds the hash→path cache index on first call. Thread-safe.
        /// </summary>
        private void EnsureCacheBuilt()
        {
            if (_cacheBuilt) return;
            lock (_cacheBuildLock)
            {
                if (_cacheBuilt) return;
                foreach (string f in Directory.EnumerateFiles(_cacheFolder, "*.*", SearchOption.AllDirectories))
                {
                    string key = Path.GetFileNameWithoutExtension(f).ToLowerInvariant();
                    _cacheIndex.TryAdd(key, f);
                }
                _cacheBuilt = true;
            }
        }

        public async Task<ArtworkResult?> LookupByHashAsync(string md5Hash)
        {
            if (!File.Exists(_vgdbPath)) return null;

            try
            {
                using var connection = new SqliteConnection(
                    $"Data Source={_vgdbPath};Mode=ReadOnly");
                connection.Open();

                var romCmd = connection.CreateCommand();
                romCmd.CommandText = @"
                    SELECT romID, romExtensionlessFileName
                    FROM ROMs
                    WHERE romHashMD5 = $hash
                    LIMIT 1;";
                romCmd.Parameters.AddWithValue("$hash", md5Hash.ToUpperInvariant());

                int romId = -1;
                string title = "";

                using (var reader = romCmd.ExecuteReader())
                {
                    if (reader.Read())
                    {
                        romId = reader.GetInt32(0);
                        title = reader.IsDBNull(1) ? "" : reader.GetString(1);
                        System.Diagnostics.Debug.WriteLine(
                            $"OpenVGDB: hash match romID={romId} title={title}");
                    }
                }

                if (romId == -1)
                {
                    System.Diagnostics.Debug.WriteLine(
                        $"OpenVGDB: no match for hash {md5Hash}");
                    return null;
                }

                return await GetReleaseByRomIdAsync(connection, romId, title);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(
                    $"OpenVGDB hash lookup failed: {ex.Message}");
                return null;
            }
        }

        public async Task<ArtworkResult?> LookupByFilenameAsync(string romPath)
        {
            if (!File.Exists(_vgdbPath)) return null;

            try
            {
                string fileName = Path.GetFileNameWithoutExtension(romPath);
                string cleaned = System.Text.RegularExpressions.Regex.Replace(
                    fileName, @"\(.*?\)|\[.*?\]", "").Trim();

                System.Diagnostics.Debug.WriteLine(
                    $"OpenVGDB: trying filename lookup for '{cleaned}'");

                using var connection = new SqliteConnection(
                    $"Data Source={_vgdbPath};Mode=ReadOnly");
                connection.Open();

                int romId = -1;
                string title = "";

                // Exact match first
                var exactCmd = connection.CreateCommand();
                exactCmd.CommandText = @"
                    SELECT romID, romExtensionlessFileName
                    FROM ROMs
                    WHERE romExtensionlessFileName = $name
                    LIMIT 1;";
                exactCmd.Parameters.AddWithValue("$name", fileName);

                using (var reader = exactCmd.ExecuteReader())
                {
                    if (reader.Read())
                    {
                        romId = reader.GetInt32(0);
                        title = reader.IsDBNull(1) ? "" : reader.GetString(1);
                        System.Diagnostics.Debug.WriteLine(
                            $"OpenVGDB: exact filename match romID={romId}");
                    }
                }

                // LIKE match with cleaned name
                if (romId == -1)
                {
                    var likeCmd = connection.CreateCommand();
                    likeCmd.CommandText = @"
                        SELECT romID, romExtensionlessFileName
                        FROM ROMs
                        WHERE romExtensionlessFileName LIKE $name
                        LIMIT 1;";
                    likeCmd.Parameters.AddWithValue("$name", $"%{cleaned}%");

                    using var likeReader = likeCmd.ExecuteReader();
                    if (likeReader.Read())
                    {
                        romId = likeReader.GetInt32(0);
                        title = likeReader.IsDBNull(1) ? "" : likeReader.GetString(1);
                        System.Diagnostics.Debug.WriteLine(
                            $"OpenVGDB: LIKE match romID={romId} title={title}");
                    }
                }

                if (romId == -1)
                {
                    System.Diagnostics.Debug.WriteLine(
                        $"OpenVGDB: no filename match for '{fileName}'");
                    return null;
                }

                return await GetReleaseByRomIdAsync(connection, romId, title);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(
                    $"OpenVGDB filename lookup failed: {ex.Message}");
                return null;
            }
        }

        private async Task<ArtworkResult?> GetReleaseByRomIdAsync(
            SqliteConnection connection, int romId, string fallbackTitle)
        {
            var releaseCmd = connection.CreateCommand();
            releaseCmd.CommandText = @"
                SELECT releaseTitleName,
                       releaseDeveloper,
                       releasePublisher,
                       releaseDate,
                       releaseGenre,
                       releaseDescription,
                       releaseCoverFront
                FROM RELEASES
                WHERE romID = $romId
                LIMIT 1;";
            releaseCmd.Parameters.AddWithValue("$romId", romId);

            using var releaseReader = releaseCmd.ExecuteReader();
            if (!releaseReader.Read())
            {
                System.Diagnostics.Debug.WriteLine(
                    $"OpenVGDB: no release for romID={romId}");
                await Task.CompletedTask;
                return new ArtworkResult { Title = fallbackTitle };
            }

            var result = new ArtworkResult
            {
                Title = releaseReader.IsDBNull(0) ? fallbackTitle : releaseReader.GetString(0),
                Developer = releaseReader.IsDBNull(1) ? "" : releaseReader.GetString(1),
                Publisher = releaseReader.IsDBNull(2) ? "" : releaseReader.GetString(2),
                ReleaseDate = releaseReader.IsDBNull(3) ? "" : releaseReader.GetString(3),
                Genre = releaseReader.IsDBNull(4) ? "" : releaseReader.GetString(4),
                Description = releaseReader.IsDBNull(5) ? "" : releaseReader.GetString(5),
                BoxFrontUrl = releaseReader.IsDBNull(6) ? "" : releaseReader.GetString(6),
            };

            System.Diagnostics.Debug.WriteLine(
                $"OpenVGDB: release found title={result.Title}");

            await Task.CompletedTask;
            return result;
        }

        // GoodTools single-letter region codes → No-Intro region strings.
        private static readonly Dictionary<string, string> GoodToolsRegions =
            new(StringComparer.OrdinalIgnoreCase)
        {
            { "U",   "USA"           },
            { "E",   "Europe"        },
            { "J",   "Japan"         },
            { "UE",  "USA, Europe"   },
            { "JU",  "Japan, USA"    },
            { "JUE", "Japan, USA, Europe" },
            { "A",   "Australia"     },
            { "G",   "Germany"       },
            { "F",   "France"        },
            { "S",   "Spain"         },
            { "I",   "Italy"         },
            { "C",   "China"         },
            { "K",   "Korea"         },
            { "B",   "Brazil"        },
            { "Nl",  "Netherlands"   },
            { "W",   "World"         },
        };

        // Regex that matches GoodTools noise tags to strip: (M3), (!), [!], [b], etc.
        private static readonly System.Text.RegularExpressions.Regex GoodToolsNoise =
            new(@"\s*(\(M\d+\)|\(!?\)|\[!?\]|\[b\]|\[T[^\]]*\]|\[h[^\]]*\])",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        // Regex that matches a GoodTools region tag like (U), (E), (JUE) etc.
        private static readonly System.Text.RegularExpressions.Regex GoodToolsRegionTag =
            new(@"\(([A-Za-z]{1,3})\)");

        // Matches possessive publisher prefixes at start of title: "Disney's ", "Warner's ", etc.
        private static readonly System.Text.RegularExpressions.Regex PossessivePrefixRx =
            new(@"^\w+'s\s+", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        /// <summary>
        /// Converts a GoodTools-named filename stem to No-Intro style:
        ///   "Backyard Sports Football 2007 (U)" → "Backyard Sports Football 2007 (USA)"
        ///   "Bratz (U) (M3)"                   → "Bratz (USA)"
        /// Returns null if no GoodTools region tag is found.
        /// </summary>
        private static string? ConvertGoodToolsToNoIntro(string stem)
        {
            // Strip noise tags first
            string cleaned = GoodToolsNoise.Replace(stem, "").Trim();

            // Find and replace first GoodTools region tag
            var match = GoodToolsRegionTag.Match(cleaned);
            if (!match.Success) return null;

            string code = match.Groups[1].Value;
            if (!GoodToolsRegions.TryGetValue(code, out string? region)) return null;

            // Replace (U) with (USA), strip any remaining GoodTools tags after it
            string before = cleaned[..match.Index].TrimEnd();
            return $"{before} ({region})";
        }

        /// <summary>
        /// Strips a possessive publisher prefix ("Disney's ", "Warner's ") from the start
        /// of a title. Returns null if no such prefix is found.
        /// </summary>
        // Folder names commonly found in DOS backups that shadow drive letters or
        // bulk-dirs — never the actual game name. Single-letter names (C, D, etc.)
        // are always treated as shadow folders.
        private static readonly HashSet<string> DosShadowFolderNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "dos", "dos games", "doslib", "games", "game", "pc", "pcgames",
            "bin", "program files", "programs",
        };

        private static bool IsDosShadowFolderName(string folder)
        {
            if (folder.Length <= 1) return true;
            if (DosShadowFolderNames.Contains(folder)) return true;
            return false;
        }

        private static string? StripPossessivePrefix(string title)
        {
            var m = PossessivePrefixRx.Match(title);
            if (!m.Success) return null;
            string stripped = title[m.Length..].Trim();
            return stripped.Length > 3 ? stripped : null;
        }

        /// <summary>
        /// For every candidate in the list, if it starts with a possessive prefix,
        /// appends a version without that prefix so we catch thumbnails stored either way.
        /// </summary>
        /// <summary>
        /// No-Intro uses "~" for alternate titles (e.g. "Chaotix ~ Knuckles' Chaotix (Japan, USA)").
        /// Splits on "~" and adds each side as a separate candidate so we match whichever
        /// name libretro uses for its thumbnail.
        /// </summary>
        private static void InjectTildeAlternates(List<string> candidates, string rawStem)
        {
            if (!rawStem.Contains('~')) return;
            foreach (string part in rawStem.Split('~'))
            {
                string trimmed = part.Trim();
                if (string.IsNullOrWhiteSpace(trimmed)) continue;
                if (!candidates.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
                    candidates.Add(trimmed);
                // Also add the cleaned version (strips region tags etc.)
                string cleaned = RomService.CleanTitle(trimmed + ".dummy");
                if (!string.IsNullOrWhiteSpace(cleaned) &&
                    !candidates.Contains(cleaned, StringComparer.OrdinalIgnoreCase))
                    candidates.Add(cleaned);
            }
        }

        private static void InjectPossessiveVariants(List<string> candidates)
        {
            int count = candidates.Count; // only iterate originals
            for (int i = 0; i < count; i++)
            {
                string? stripped = StripPossessivePrefix(candidates[i]);
                if (stripped != null && !candidates.Contains(stripped, StringComparer.OrdinalIgnoreCase))
                    candidates.Add(stripped);
            }
        }

        private string SanitizeLibretroTitle(string title)
        {
            return title
                .Replace("&", "_")
                .Replace("*", "_")
                .Replace("/", "_")
                .Replace(":", "_")
                .Replace("`", "_")
                .Replace("<", "_")
                .Replace(">", "_")
                .Replace("?", "_")
                .Replace("\\", "_")
                .Replace("|", "_")
                .Trim();
        }

        private static readonly string[] ThumbnailCategories =
            ["Named_Boxarts", "Named_Titles", "Named_Snaps"];

        // Known title mismatches between common ROM naming and libretro thumbnail naming.
        // Key = normalized user-facing name (lowercase), Value = libretro base title to search instead.
        private static readonly Dictionary<string, string> TitleAliases = new(StringComparer.OrdinalIgnoreCase)
        {
            { "neo twenty one", "Neo 21" },
            { "neo 21",         "Neo 21" },
            { "brutal unleashed - above the claw", "Brutal - Above the Claw" },
            { "brutal unleashed",                  "Brutal - Above the Claw" },
        };

        /// <summary>
        /// Fetches the directory listing for a libretro thumbnail folder and caches it
        /// for the session. Returns decoded filenames without extensions.
        /// </summary>
        private async Task<List<string>> GetThumbnailIndexAsync(string systemFolder, string category)
        {
            string key = $"{systemFolder}/{category}";
            if (_thumbnailIndex.TryGetValue(key, out var cached))
                return cached;

            string url = $"https://thumbnails.libretro.com/{Uri.EscapeDataString(systemFolder)}/{category}/";
            try
            {
                string html = await _http.GetStringAsync(url);
                var names = new List<string>();
                var rx = new System.Text.RegularExpressions.Regex(@"href=""([^""]+\.png)""");
                foreach (System.Text.RegularExpressions.Match m in rx.Matches(html))
                {
                    string decoded = Uri.UnescapeDataString(m.Groups[1].Value);
                    names.Add(Path.GetFileNameWithoutExtension(decoded));
                }
                _thumbnailIndex[key] = names;
                return names;
            }
            catch
            {
                _thumbnailIndex[key] = new List<string>();
                return _thumbnailIndex[key];
            }
        }

        /// <summary>
        /// If the title matches a known alias, inserts the canonical libretro name
        /// at the front of the candidate list so it's tried first.
        /// </summary>
        private static void InjectAliases(List<string> candidates)
        {
            for (int i = candidates.Count - 1; i >= 0; i--)
            {
                string cleaned = System.Text.RegularExpressions.Regex.Replace(
                    candidates[i].ToLowerInvariant(), @"\s*\(.*", "").Trim();
                if (TitleAliases.TryGetValue(cleaned, out string? alias) &&
                    !candidates.Contains(alias, StringComparer.OrdinalIgnoreCase))
                    candidates.Insert(0, alias);
            }
        }

        private static readonly Dictionary<string, string> RomanToArabic = new(StringComparer.OrdinalIgnoreCase)
        {
            ["i"] = "1", ["ii"] = "2", ["iii"] = "3", ["iv"] = "4", ["v"] = "5",
            ["vi"] = "6", ["vii"] = "7", ["viii"] = "8", ["ix"] = "9", ["x"] = "10",
        };

        /// <summary>
        /// Normalizes a title for fuzzy comparison: lowercase, collapse whitespace,
        /// strip trailing punctuation variants (vs. → vs, etc.), convert standalone
        /// Roman numerals to Arabic so "Dungeon Master II" matches "Dungeon Master 2".
        /// </summary>
        private static string NormalizeForFuzzy(string s)
        {
            string step1 = System.Text.RegularExpressions.Regex.Replace(
                s.ToLowerInvariant().Trim(), @"\.\s*", " ")   // "vs." → "vs "
                .Replace("  ", " ").Trim();

            return System.Text.RegularExpressions.Regex.Replace(
                step1, @"\b(viii|vii|iii|ix|iv|vi|ii|x|v|i)\b",
                m => RomanToArabic.TryGetValue(m.Value, out var a) ? a : m.Value);
        }

        /// <summary>
        /// Finds the best libretro thumbnail filename for a given title.
        /// Tries case-insensitive exact match, then punctuation-normalized prefix match
        /// (handles subtitle differences and "vs" vs "vs." discrepancies).
        /// </summary>
        private static string? FindBestThumbnailTitle(string title, List<string> index)
        {
            if (index.Count == 0 || string.IsNullOrWhiteSpace(title)) return null;

            // Exact match (case-insensitive)
            string? exact = index.FirstOrDefault(n => n.Equals(title, StringComparison.OrdinalIgnoreCase));
            if (exact != null) return exact;

            // Short titles (Doom, Myst, Abuse, Hexen...) are common for DOS/arcade
            // games. Allow them in the fuzzy pass but require a word boundary after
            // the prefix so "Myst" doesn't latch onto "Mystaria".
            if (title.Length < 4) return null;

            // Normalized prefix match — strips punctuation differences so
            // "SNK vs Capcom" matches "SNK vs. Capcom - The Match of the Millennium (...)"
            string normTitle = NormalizeForFuzzy(title);
            string? prefix = index.FirstOrDefault(n =>
            {
                string normIndex = NormalizeForFuzzy(n);
                if (!normIndex.StartsWith(normTitle)) return false;
                if (normIndex.Length == normTitle.Length) return true;
                char next = normIndex[normTitle.Length];
                return next == ' ' || next == '(' || next == '-' || next == ':' || next == ',';
            });
            return prefix;
        }

        public List<string> BuildLibretroUrlVariants(string console, string gameTitle,
            string category = "Named_Boxarts")
        {
            var urls = new List<string>();
            if (!LibretroSystemMap.TryGetValue(console, out string? systemFolder))
                return urls;
            return BuildLibretroUrlVariantsForFolder(systemFolder, gameTitle, category);
        }

        private List<string> BuildLibretroUrlVariantsForFolder(string systemFolder, string gameTitle,
            string category)
        {
            var urls = new List<string>();
            string encodedSystem = Uri.EscapeDataString(systemFolder);
            string baseUrl = $"https://thumbnails.libretro.com/{encodedSystem}/{category}/";
            string sanitized = SanitizeLibretroTitle(gameTitle);

            var variants = new[]
            {
                sanitized,
                $"{sanitized} (USA)",
                $"{sanitized} (World)",
                $"{sanitized} (Japan)",
                $"{sanitized} (Europe)",
                $"{sanitized} (USA, Europe)",
                $"{sanitized} (Japan, USA)",
                $"{sanitized} (Japan, USA) (En)",
                $"{sanitized} (World) (En,Ja)",
                $"{sanitized} (Japan, Europe) (En,Ja)",
                $"{sanitized} (Japan) (En,Ja)",
                $"{sanitized} (En,Ja)",
                $"{sanitized} (USA, Europe) (En,Ja)",
                $"{sanitized} (USA) (En)",
                $"{sanitized} (Europe) (En)",
            };

            foreach (string v in variants)
                urls.Add($"{baseUrl}{Uri.EscapeDataString(v)}.png");

            return urls;
        }

        public async Task<string?> DownloadArtworkAsync(string imageUrl, string cacheKey, string? console = null)
        {
            if (string.IsNullOrWhiteSpace(imageUrl)) return null;

            // Guard against empty hash being used as a cache key — all hashless games
            // would collide on the same file and get each other's artwork.
            if (string.IsNullOrWhiteSpace(cacheKey))
                cacheKey = Convert.ToHexString(System.Security.Cryptography.MD5.HashData(
                    System.Text.Encoding.UTF8.GetBytes(imageUrl)));

            try
            {
                string ext = Path.GetExtension(imageUrl);
                if (string.IsNullOrWhiteSpace(ext)) ext = ".png";
                string folder = !string.IsNullOrWhiteSpace(console)
                    ? AppPaths.GetFolder("Artwork", console)
                    : _cacheFolder;
                string localPath = Path.Combine(folder, $"{cacheKey}{ext}");

                if (File.Exists(localPath))
                {
                    System.Diagnostics.Debug.WriteLine($"Artwork cache hit: {localPath}");
                    return localPath;
                }

                // Check cache index for files from a previous library (may be in flat folder
                // or a different subfolder). If found, move to the correct console subfolder.
                string keyLower = cacheKey.ToLowerInvariant();
                if (_cacheIndex.TryGetValue(keyLower, out string? existingPath) && File.Exists(existingPath))
                {
                    if (!string.Equals(existingPath, localPath, StringComparison.OrdinalIgnoreCase))
                    {
                        try { File.Move(existingPath, localPath, overwrite: false); }
                        catch
                        {
                            // Destination already exists — delete the orphan
                            try { File.Delete(existingPath); } catch { }
                        }
                    }
                    _cacheIndex[keyLower] = localPath;
                    System.Diagnostics.Debug.WriteLine($"Artwork cache hit (reused from previous library): {localPath}");
                    return localPath;
                }

                System.Diagnostics.Debug.WriteLine($"Downloading artwork: {imageUrl}");
                var response = await _http.GetAsync(imageUrl);

                if (!response.IsSuccessStatusCode)
                {
                    System.Diagnostics.Debug.WriteLine(
                        $"Artwork download failed: {response.StatusCode}");
                    return null;
                }

                byte[] imageBytes = await response.Content.ReadAsByteArrayAsync();
                await File.WriteAllBytesAsync(localPath, imageBytes);
                System.Diagnostics.Debug.WriteLine($"Artwork saved: {localPath}");

                return localPath;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Artwork download failed: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// Fetches a landscape-friendly image for the game detail header.
        /// Tries Named_Snaps first (gameplay screenshots), then Named_Titles (title screens).
        /// Box art is intentionally skipped — it's portrait and doesn't fit the header area.
        /// </summary>
        public async Task<string?> FetchSnapAsync(string romHash, string? romPath, string console)
        {
            // libretro's thumbnail sets carry no Triforce games; searching the GameCube set
            // for one only finds a home game by a near name.
            if (IsTriforceDisc(console, romPath)) return null;
            if (WindowsApps.IsWindows(console))
                return await FetchWindowsSnapAsync(romHash, romPath);

            var titleCandidates = new List<string>();

            if (!string.IsNullOrWhiteSpace(romPath))
            {
                // For Arcade, Libretro snaps use full titles (not short ROM names), so resolve first.
                if (console == "Arcade")
                {
                    string romName = Path.GetFileNameWithoutExtension(romPath);
                    string? arcadeTitle = _datMatcher.LookupArcadeTitle(romName);
                    if (!string.IsNullOrWhiteSpace(arcadeTitle))
                        titleCandidates.Add(arcadeTitle);
                }

                // NeoGeo (.neo) filenames are short names — resolve via DAT for thumbnail matching.
                if (console == "NeoGeo")
                {
                    string romName = Path.GetFileNameWithoutExtension(romPath);
                    string? neoTitle = _datMatcher.LookupNeoGeoTitle(romName);
                    if (!string.IsNullOrWhiteSpace(neoTitle))
                        titleCandidates.Add(neoTitle);
                }

                {
                    string rawStem = Path.GetFileNameWithoutExtension(romPath);
                    titleCandidates.Add(rawStem);
                    string cleaned = RomService.CleanTitle(Path.GetFileName(romPath));
                    if (!titleCandidates.Contains(cleaned))
                        titleCandidates.Add(cleaned);

                    // No-Intro "~" alternate titles
                    InjectTildeAlternates(titleCandidates, rawStem);

                    // Convert GoodTools region codes to No-Intro style
                    string? noIntroSnap = ConvertGoodToolsToNoIntro(rawStem);
                    if (noIntroSnap != null && !titleCandidates.Contains(noIntroSnap))
                        titleCandidates.Insert(0, noIntroSnap);
                }
            }

            if (titleCandidates.Count == 0) return null;
            InjectAliases(titleCandidates);
            InjectPossessiveVariants(titleCandidates);

            foreach (string category in new[] { "Named_Snaps", "Named_Titles" })
            {
                foreach (string systemFolder in GetSystemFolders(console))
                {
                    // Pass 1: exact URL variants
                    foreach (string title in titleCandidates)
                    {
                        var urls = BuildLibretroUrlVariantsForFolder(systemFolder, title, category);
                        foreach (string url in urls)
                        {
                            string urlHash = Convert.ToHexString(
                                System.Security.Cryptography.MD5.HashData(
                                    System.Text.Encoding.UTF8.GetBytes(url)));
                            string cacheKey = string.IsNullOrWhiteSpace(romHash)
                                ? urlHash
                                : $"{romHash}_{urlHash[..8]}";
                            string? path = await DownloadArtworkAsync(url, cacheKey, console);
                            if (path != null) return path;
                        }
                    }

                    // Pass 2: fuzzy match via directory listing (handles subtitle mismatches)
                    var index = await GetThumbnailIndexAsync(systemFolder, category);
                    foreach (string title in titleCandidates)
                    {
                        string? matched = FindBestThumbnailTitle(title, index);
                        if (matched == null) continue;
                        string matchUrl = $"https://thumbnails.libretro.com/{Uri.EscapeDataString(systemFolder)}/{category}/{Uri.EscapeDataString(matched)}.png";
                        string matchHash = Convert.ToHexString(
                            System.Security.Cryptography.MD5.HashData(
                                System.Text.Encoding.UTF8.GetBytes(matchUrl)));
                        string matchKey = string.IsNullOrWhiteSpace(romHash) ? matchHash : $"{romHash}_{matchHash[..8]}";
                        string? fuzzyPath = await DownloadArtworkAsync(matchUrl, matchKey, console);
                        if (fuzzyPath != null) return fuzzyPath;
                    }
                }
            }

            return null;
        }

        /// <param name="titleHint">The library title, used by platforms that look up by name
        /// rather than by file (Windows). Others ignore it.</param>
        private static bool IsTriforceDisc(string? console, string? romPath)
            => console == "GameCube" && Triforce.TriforceDisc.Detect(romPath) != null;

        public async Task<(string? artworkPath, string? screenScraperArtPath, ArtworkResult? metadata)> FetchArtworkAsync(
            string md5Hash, string? romPath = null, string? console = null, string? titleHint = null)
        {
            if (WindowsApps.IsWindows(console))
                return await FetchWindowsArtworkAsync(md5Hash, romPath, titleHint);

            // Source priority for the metadata fields (Title, Year, Developer,
            // Publisher, Genre, Description):
            //   1. ScreenScraper jeuInfos — when the user has SS credentials
            //      configured and SS's daily quota hasn't been exhausted.
            //      ScreenScraper is community-edited, region-aware, and richer
            //      than OpenVGDB for most consoles (especially disc-era and
            //      post-2010 systems where OpenVGDB has thin or no coverage).
            //   2. OpenVGDB — local SQLite, fast and always available, but
            //      coverage skews to cartridge-era consoles. Used as primary
            //      when SS isn't an option, and as fallback when SS misses.
            //   3. Cleaned filename — last resort, just sets a sensible Title.
            //
            // ArcadeDatabase (further below in the enrichment block) is a
            // third-tier fallback specifically for arcade/neogeo when both
            // above miss.
            ArtworkResult? result = null;

            // ── Tier 1: ScreenScraper ─────────────────────────────────────
            if (!string.IsNullOrWhiteSpace(console) && !string.IsNullOrWhiteSpace(romPath))
            {
                try
                {
                    var snapConfig = App.Configuration?.GetSnapConfiguration();
                    if (snapConfig is { ScreenScraperEnabled: true }
                        && !string.IsNullOrWhiteSpace(snapConfig.ScreenScraperUser)
                        && !ScreenScraperService.QuotaExhausted)
                    {
                        var ss = new ScreenScraperService();
                        var ssMeta = await ss.FetchMetadataAsync(
                            snapConfig.ScreenScraperUser, snapConfig.ScreenScraperPassword,
                            console, md5Hash, romPath);
                        if (ssMeta != null)
                        {
                            result = new ArtworkResult
                            {
                                Title       = ssMeta.Title       ?? "",
                                Developer   = ssMeta.Developer   ?? "",
                                Publisher   = ssMeta.Publisher   ?? "",
                                ReleaseDate = ssMeta.Year        ?? "",
                                Genre       = ssMeta.Genre       ?? "",
                                Description = ssMeta.Description ?? "",
                            };
                        }
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[Meta] SS primary fetch failed: {ex.Message}");
                }
            }

            // ── Tier 2: OpenVGDB (primary if SS unavailable; fallback if SS missed) ──
            if (result == null)
                result = await LookupByHashAsync(md5Hash);
            bool triforce = IsTriforceDisc(console, romPath);
            // OpenVGDB has no Game.com games: a match by name would be another console's game.
            if (result == null && !string.IsNullOrWhiteSpace(romPath) && !triforce && console != "GameCom")
                result = await LookupByFilenameAsync(romPath);   // GameCube names only: wrong for Triforce

            // ── Tier 3: cleaned filename last resort. Arcade/NeoGeo get the
            // DAT title here so libretro thumbnail lookup matches downstream.
            if (result == null && !string.IsNullOrWhiteSpace(romPath))
            {
                string fallbackTitle = RomService.CleanTitle(Path.GetFileName(romPath));
                string romStem = Path.GetFileNameWithoutExtension(romPath);
                if (console == "Arcade")
                {
                    string? datTitle = _datMatcher.LookupArcadeTitle(romStem);
                    if (!string.IsNullOrWhiteSpace(datTitle)) fallbackTitle = datTitle;
                }
                else if (console == "NeoGeo")
                {
                    string? datTitle = _datMatcher.LookupNeoGeoTitle(romStem);
                    if (!string.IsNullOrWhiteSpace(datTitle)) fallbackTitle = datTitle;
                }
                result = new ArtworkResult { Title = fallbackTitle };
            }

            if (result == null) return (null, null, null);

            // Step 4 — try libretro thumbnail variants (none exist for Triforce games, and the
            // GameCube set's fuzzy match would hand one a home game's box)
            string? artworkPath = null;

            if (!string.IsNullOrWhiteSpace(console) && !IsTriforceDisc(console, romPath))
            {
                // Build list of title candidates to try
                var titleCandidates = new List<string>();

                // For Arcade, Libretro requires the full game title (not short ROM name).
                // Resolve via FBNeo DAT first so we don't waste requests on guaranteed 404s.
                if (console == "Arcade" && !string.IsNullOrWhiteSpace(romPath))
                {
                    string romName = Path.GetFileNameWithoutExtension(romPath);
                    string? arcadeTitle = _datMatcher.LookupArcadeTitle(romName);
                    if (!string.IsNullOrWhiteSpace(arcadeTitle))
                        titleCandidates.Add(arcadeTitle);
                }

                // NeoGeo (.neo) — resolve short ROM name to full title via DAT.
                if (console == "NeoGeo" && !string.IsNullOrWhiteSpace(romPath))
                {
                    string romName = Path.GetFileNameWithoutExtension(romPath);
                    string? neoTitle = _datMatcher.LookupNeoGeoTitle(romName);
                    if (!string.IsNullOrWhiteSpace(neoTitle))
                        titleCandidates.Add(neoTitle);
                }

                // DOS games live in per-game install folders; the executable stem
                // ("DHACK", "ABUSE", "EP8", "SKULL") is usually not the game name,
                // and often matches the wrong libretro thumbnail by prefix
                // (SKULL.EXE → "Skull and Crossbones"). Try parent+grandparent
                // (handles "Epic Pinball\C\EP8.EXE" shadow folders) and skip the
                // exe-stem fallback entirely when a non-shadow folder is present.
                titleCandidates.Add(result.Title);

                if (!string.IsNullOrWhiteSpace(romPath))
                {
                    string raw = RomService.CleanTitle(Path.GetFileName(romPath));
                    if (!titleCandidates.Contains(raw))
                        titleCandidates.Add(raw);

                    string rawNoClean = Path.GetFileNameWithoutExtension(romPath);
                    if (!titleCandidates.Contains(rawNoClean))
                        titleCandidates.Add(rawNoClean);

                    // No-Intro uses "~" for alternate titles (e.g. "Chaotix ~ Knuckles' Chaotix").
                    // Split and try each side so we match whichever name libretro uses.
                    InjectTildeAlternates(titleCandidates, rawNoClean);

                    // Convert GoodTools region codes to No-Intro style so (U) matches (USA) etc.
                    string? noIntro = ConvertGoodToolsToNoIntro(rawNoClean);
                    if (noIntro != null && !titleCandidates.Contains(noIntro))
                        titleCandidates.Insert(0, noIntro); // try first — most likely to match
                }

                InjectAliases(titleCandidates);
                InjectPossessiveVariants(titleCandidates);

                foreach (string category in ThumbnailCategories)
                {
                    if (artworkPath != null) break;

                    foreach (string systemFolder in GetSystemFolders(console))
                    {
                        if (artworkPath != null) break;

                        // Pass 1: exact URL variants
                        foreach (string titleCandidate in titleCandidates)
                        {
                            if (artworkPath != null) break;

                            var urls = BuildLibretroUrlVariantsForFolder(systemFolder, titleCandidate, category);
                            foreach (string url in urls)
                            {
                                artworkPath = await DownloadArtworkAsync(url, md5Hash, console);
                                if (artworkPath != null)
                                {
                                    System.Diagnostics.Debug.WriteLine($"Artwork found ({category}): {url}");
                                    break;
                                }
                            }
                        }

                        if (artworkPath != null) break;

                        // Pass 2: fuzzy match via directory listing (handles subtitle mismatches)
                        var index = await GetThumbnailIndexAsync(systemFolder, category);
                        foreach (string titleCandidate in titleCandidates)
                        {
                            string? matched = FindBestThumbnailTitle(titleCandidate, index);
                            if (matched == null) continue;
                            string matchUrl = $"https://thumbnails.libretro.com/{Uri.EscapeDataString(systemFolder)}/{category}/{Uri.EscapeDataString(matched)}.png";
                            artworkPath = await DownloadArtworkAsync(matchUrl, md5Hash, console);
                            if (artworkPath != null)
                            {
                                System.Diagnostics.Debug.WriteLine($"Artwork found fuzzy ({category}): {matchUrl}");
                                break;
                            }
                        }
                    }
                }
            }

            // Step 4.5 — OpenVGDB cover URL fallback. libretro-thumbnails is the primary
            // image source but its coverage is patchy for some consoles and post-2010
            // releases. When it misses, OpenVGDB's releaseCoverFront column has a CDN
            // URL we can pull from. Skipped if libretro already produced an image.
            if (artworkPath == null && !string.IsNullOrWhiteSpace(result.BoxFrontUrl))
            {
                try
                {
                    artworkPath = await DownloadArtworkAsync(result.BoxFrontUrl, md5Hash, console ?? "");
                    if (artworkPath != null)
                        System.Diagnostics.Debug.WriteLine($"Artwork found (OpenVGDB cover): {result.BoxFrontUrl}");
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"OpenVGDB cover download failed: {ex.Message}");
                }
            }

            // Step 4.6 — SteamGridDB cover fallback. When libretro thumbnails and OpenVGDB both miss
            // and the user configured a SteamGridDB token (Preferences → EmuTV), pull a high-res cover
            // from SteamGridDB — community-curated with a generous free quota, so it's a good backup
            // when ScreenScraper is exhausted or a game simply isn't in the other sources.
            if (artworkPath == null && !string.IsNullOrWhiteSpace(result.Title))
            {
                try
                {
                    var emuTv = App.Configuration?.GetEmuTvConfiguration();
                    if (emuTv is { SteamGridDbEnabled: true } && !string.IsNullOrWhiteSpace(emuTv.SteamGridDbToken))
                    {
                        string? sgdbUrl = triforce
                            ? await new SteamGridDbService().FetchCoverUrlAsync(emuTv.SteamGridDbToken,
                                RomService.CleanTitle(Path.GetFileName(romPath!)), exactName: true)
                            : await new SteamGridDbService().FetchCoverUrlAsync(emuTv.SteamGridDbToken, result.Title);
                        if (!string.IsNullOrWhiteSpace(sgdbUrl))
                        {
                            artworkPath = await DownloadArtworkAsync(sgdbUrl, md5Hash, console ?? "");
                            if (artworkPath != null)
                                System.Diagnostics.Debug.WriteLine($"Artwork found (SteamGridDB): {sgdbUrl}");
                        }
                    }
                }
                catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"SteamGridDB cover failed: {ex.Message}"); }
            }

            // Step 5 — ScreenScraper 2D box art (always fetched when enabled, stored separately)
            string? screenScraperArtPath = null;
            if (!string.IsNullOrWhiteSpace(console))
            {
                try
                {
                    var snapConfig = App.Configuration?.GetSnapConfiguration();
                    if (snapConfig is { ScreenScraperEnabled: true }
                        && !string.IsNullOrWhiteSpace(snapConfig.ScreenScraperUser))
                    {
                        var ss = new ScreenScraperService();
                        screenScraperArtPath = await ss.FetchBoxArt2DAsync(
                            snapConfig.ScreenScraperUser, snapConfig.ScreenScraperPassword,
                            console, md5Hash, romPath ?? "");
                        if (screenScraperArtPath != null)
                            System.Diagnostics.Debug.WriteLine($"Artwork found (ScreenScraper 2D): {screenScraperArtPath}");
                    }
                }
                catch { /* non-fatal — SS unavailable shouldn't block artwork flow */ }
            }

            // ── Final-tier ArcadeDatabase fallback (Arcade / NeoGeo only) ──
            // SS was already tried as primary at the top. If we still have
            // missing fields AND this is an arcade-family ROM, hit ADB. Free,
            // no-auth, MAME-shortname-keyed.
            if (!string.IsNullOrWhiteSpace(console)
                && !string.IsNullOrWhiteSpace(romPath)
                && (console == "Arcade" || console == "NeoGeo"))
            {
                bool stillMissing = string.IsNullOrWhiteSpace(result.Developer)
                                 || string.IsNullOrWhiteSpace(result.Genre)
                                 || string.IsNullOrWhiteSpace(result.Description)
                                 || string.IsNullOrWhiteSpace(result.ReleaseDate);
                if (stillMissing)
                {
                    try
                    {
                        string romName = Path.GetFileNameWithoutExtension(romPath);
                        var adb = new ArcadeDatabaseService();
                        var adbResult = await adb.FetchAsync(romName);
                        if (adbResult != null)
                        {
                            if (string.IsNullOrWhiteSpace(result.Developer)   && !string.IsNullOrWhiteSpace(adbResult.Manufacturer)) result.Developer   = adbResult.Manufacturer!;
                            if (string.IsNullOrWhiteSpace(result.Publisher)   && !string.IsNullOrWhiteSpace(adbResult.Manufacturer)) result.Publisher   = adbResult.Manufacturer!;
                            if (string.IsNullOrWhiteSpace(result.Genre)       && !string.IsNullOrWhiteSpace(adbResult.Genre))        result.Genre       = adbResult.Genre!;
                            if (string.IsNullOrWhiteSpace(result.Description) && !string.IsNullOrWhiteSpace(adbResult.History))      result.Description = adbResult.History!;
                            if (string.IsNullOrWhiteSpace(result.ReleaseDate) && !string.IsNullOrWhiteSpace(adbResult.Year))         result.ReleaseDate = adbResult.Year!;
                        }
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"[Meta] ADB fetch failed: {ex.Message}");
                    }
                }
            }

            return (artworkPath, screenScraperArtPath, result);
        }

        /// <summary>
        /// Windows apps aren't in the console databases (OpenVGDB, libretro thumbnails), and
        /// their file-name matching would pin another game's details on them. Instead: Steam's
        /// store for Steam shortcuts, then ScreenScraper's PC Windows catalogue and SteamGridDB
        /// by title. The returned title is the library title unchanged — lookups only borrow
        /// details and a cover, never rename the user's app.
        /// </summary>
        private async Task<(string? artworkPath, string? screenScraperArtPath, ArtworkResult? metadata)> FetchWindowsArtworkAsync(
            string md5Hash, string? appPath, string? titleHint)
        {
            if (string.IsNullOrWhiteSpace(appPath)) return (null, null, null);
            string console = WindowsApps.ConsoleTag;
            string title = !string.IsNullOrWhiteSpace(titleHint) ? titleHint! : WindowsApps.TitleFor(appPath);
            string lookupPath = WindowsApps.LookupPath(appPath, title);
            var result = new ArtworkResult { Title = title };
            string? artworkPath = null;

            // 1 — a Steam game's shortcut: the store's details and Steam's own library cover.
            if (WindowsApps.TryGetSteamAppId(appPath, out int appId))
            {
                var steam = await SteamStoreService.FetchDetailsAsync(appId);
                if (steam != null) FillMissingDetails(result, steam);
                foreach (string url in SteamStoreService.CoverUrls(appId))
                {
                    artworkPath = await DownloadArtworkAsync(url, md5Hash, console);
                    if (artworkPath != null) break;
                }
            }

            var snapConfig = App.Configuration?.GetSnapConfiguration();
            bool ssReady = snapConfig is { ScreenScraperEnabled: true }
                           && !string.IsNullOrWhiteSpace(snapConfig.ScreenScraperUser);

            // 2 — ScreenScraper's PC Windows catalogue, for details still missing.
            if (ssReady && !ScreenScraperService.QuotaExhausted && MissingDetails(result))
            {
                try
                {
                    var ssMeta = await new ScreenScraperService().FetchMetadataAsync(
                        snapConfig!.ScreenScraperUser, snapConfig.ScreenScraperPassword, console, md5Hash, lookupPath);
                    if (ssMeta != null)
                        FillMissingDetails(result, new ArtworkResult
                        {
                            Developer   = ssMeta.Developer   ?? "",
                            Publisher   = ssMeta.Publisher   ?? "",
                            ReleaseDate = ssMeta.Year        ?? "",
                            Genre       = ssMeta.Genre       ?? "",
                            Description = ssMeta.Description ?? "",
                        });
                }
                catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[Meta] SS Windows fetch failed: {ex.Message}"); }
            }

            // 3 — SteamGridDB cover by title, when the user set up a token.
            if (artworkPath == null)
            {
                try
                {
                    var emuTv = App.Configuration?.GetEmuTvConfiguration();
                    if (emuTv is { SteamGridDbEnabled: true } && !string.IsNullOrWhiteSpace(emuTv.SteamGridDbToken))
                    {
                        string? sgdbUrl = await new SteamGridDbService().FetchCoverUrlAsync(emuTv.SteamGridDbToken, title);
                        if (!string.IsNullOrWhiteSpace(sgdbUrl))
                            artworkPath = await DownloadArtworkAsync(sgdbUrl, md5Hash, console);
                    }
                }
                catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"SteamGridDB cover failed: {ex.Message}"); }
            }

            // 4 — ScreenScraper 2D box art, stored separately as for every platform.
            string? screenScraperArtPath = null;
            if (ssReady)
            {
                try
                {
                    screenScraperArtPath = await new ScreenScraperService().FetchBoxArt2DAsync(
                        snapConfig!.ScreenScraperUser, snapConfig.ScreenScraperPassword, console, md5Hash, lookupPath);
                }
                catch { /* non-fatal — SS unavailable shouldn't block artwork flow */ }
            }

            return (artworkPath, screenScraperArtPath, result);
        }

        private static bool MissingDetails(ArtworkResult r)
            => string.IsNullOrWhiteSpace(r.Developer) || string.IsNullOrWhiteSpace(r.Genre)
               || string.IsNullOrWhiteSpace(r.Description) || string.IsNullOrWhiteSpace(r.ReleaseDate);

        private static void FillMissingDetails(ArtworkResult into, ArtworkResult from)
        {
            if (string.IsNullOrWhiteSpace(into.Developer))   into.Developer   = from.Developer;
            if (string.IsNullOrWhiteSpace(into.Publisher))   into.Publisher   = from.Publisher;
            if (string.IsNullOrWhiteSpace(into.Genre))       into.Genre       = from.Genre;
            if (string.IsNullOrWhiteSpace(into.Description)) into.Description = from.Description;
            if (string.IsNullOrWhiteSpace(into.ReleaseDate)) into.ReleaseDate = from.ReleaseDate;
        }

        /// <summary>
        /// A wide header image for a Windows entry's detail card: a Steam game's library hero.
        /// Null for anything else.
        /// </summary>
        private async Task<string?> FetchWindowsSnapAsync(string romHash, string? appPath)
        {
            if (string.IsNullOrWhiteSpace(appPath) || !WindowsApps.TryGetSteamAppId(appPath, out int appId))
                return null;
            string url = $"https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/{appId}/library_hero.jpg";
            string key = string.IsNullOrWhiteSpace(romHash) ? $"steam_{appId}_hero" : $"{romHash}_hero";
            return await DownloadArtworkAsync(url, key, WindowsApps.ConsoleTag);
        }
    }
}
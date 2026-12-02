using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Emutastic.Models;

namespace Emutastic.Services.Triforce
{
    /// <summary>
    /// One pass over Triforce discs imported before Emutastic told them apart from GameCube
    /// games. Those were looked up as GameCube games, so they can carry a home game's name, box,
    /// video and details. For each one: the title from its file unless the user renamed it, the
    /// looked-up art, video and details cleared, then the lookup run again the way new imports
    /// do it. A cover the user chose (a "_custom" file) is kept. Guarded by a marker file so it
    /// runs once.
    /// </summary>
    public static class TriforceLibraryRepair
    {
        private const string MarkerName = ".triforce-repair-v1";

        public static async Task RunOnceAsync(DatabaseService db, ArtworkService artwork, Action<Game> onUpdated)
        {
            string marker = Path.Combine(AppPaths.GetFolder("Artwork"), MarkerName);
            try
            {
                if (File.Exists(marker)) return;
                var fixedGames = new List<string>();
                foreach (var game in db.GetAllGames())
                {
                    if (game.Console != "GameCube") continue;
                    if (TriforceDisc.Detect(game.RomPath) == null) continue;
                    await RepairAsync(db, artwork, game);
                    fixedGames.Add(game.Id.ToString());
                    onUpdated(game);
                }
                File.WriteAllText(marker, $"{DateTime.Now:O} {string.Join(", ", fixedGames)}\n");
                System.Diagnostics.Trace.WriteLine($"[Triforce] library repair done: {fixedGames.Count} game(s)");
            }
            catch (Exception ex)
            {
                // No marker on failure: the pass runs again next start.
                System.Diagnostics.Trace.WriteLine($"[Triforce] library repair failed: {ex.Message}");
            }
        }

        private static async Task RepairAsync(DatabaseService db, ArtworkService artwork, Game game)
        {
            string fileTitle = RomService.CleanTitle(Path.GetFileName(game.RomPath));
            if (!game.TitleLocked && !game.HasPatch && fileTitle.Length > 0 && game.Title != fileTitle)
            {
                db.UpdateTitle(game.Id, fileTitle);
                game.Title = fileTitle;
            }

            // Details from the home-game match go; the lookup below fills them again.
            db.UpdateMetadata(game.Id, "", "", "", "");
            game.Developer = ""; game.Publisher = ""; game.Genre = ""; game.Description = "";
            db.UpdateYear(game.Id, 0);
            game.Year = 0;

            string hash = game.RomHash ?? "";
            if (hash.Length > 0)
            {
                DeleteCached(Path.Combine(AppPaths.GetFolder("Snaps", game.Console), hash + ".mp4"));
                DeleteCached(Path.Combine(AppPaths.GetFolder("BoxArt3D", game.Console), hash + ".png"));
                foreach (string ext in new[] { ".png", ".jpg", ".jpeg" })
                    DeleteCached(Path.Combine(AppPaths.GetFolder("ss2d", game.Console), hash + ext));
            }
            if (!string.IsNullOrEmpty(game.ScreenScraperArtPath)) { db.UpdateScreenScraperArt(game.Id, ""); game.ScreenScraperArtPath = ""; }
            if (!string.IsNullOrEmpty(game.BoxArt3DPath)) { db.UpdateBoxArt3D(game.Id, ""); game.BoxArt3DPath = ""; }
            bool customCover = IsCustom(game.CoverArtPath);
            if (!customCover && !string.IsNullOrEmpty(game.CoverArtPath))
            {
                DeleteCached(game.CoverArtPath);
                db.UpdateCoverArt(game.Id, "");
                game.CoverArtPath = "";
            }

            if (hash.Length == 0) return;   // the import's hash pass has not run; it will look the game up itself
            var (cover, ssArt, meta) = await artwork.FetchArtworkAsync(hash, game.RomPath, game.Console);
            if (ssArt != null) { db.UpdateScreenScraperArt(game.Id, ssArt); game.ScreenScraperArtPath = ssArt; }
            if (cover != null && !customCover) { db.UpdateCoverArt(game.Id, cover); game.CoverArtPath = cover; }
            if (meta != null)
            {
                db.UpdateMetadata(game.Id, meta.Developer ?? "", meta.Publisher ?? "", meta.Genre ?? "", meta.Description ?? "");
                game.Developer = meta.Developer ?? ""; game.Publisher = meta.Publisher ?? ""; game.Genre = meta.Genre ?? ""; game.Description = meta.Description ?? "";
                if (meta.ReleaseDate is { Length: >= 4 } rd && int.TryParse(rd[..4], out int year))
                {
                    db.UpdateYear(game.Id, year);
                    game.Year = year;
                }
            }
        }

        private static bool IsCustom(string? path)
            => !string.IsNullOrEmpty(path)
               && Path.GetFileNameWithoutExtension(path).EndsWith("_custom", StringComparison.OrdinalIgnoreCase);

        // Only files inside Emutastic's own data folder (looked-up art caches), one by name.
        private static void DeleteCached(string? path)
        {
            if (string.IsNullOrEmpty(path) || IsCustom(path)) return;
            try
            {
                string full = Path.GetFullPath(path);
                string root = Path.GetFullPath(AppPaths.GetFolder("Artwork")).TrimEnd('/');
                string dataRoot = Path.GetDirectoryName(root)!;
                if (!full.StartsWith(dataRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal)) return;
                if (File.Exists(full)) File.Delete(full);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.WriteLine($"[Triforce] could not remove {path}: {ex.Message}");
            }
        }
    }
}

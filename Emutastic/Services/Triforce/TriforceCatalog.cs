using System;
using System.Collections.Generic;

namespace Emutastic.Services.Triforce
{
    /// <summary>What Emutastic does with a Triforce disc, by its board code.</summary>
    public enum TriforceKind
    {
        /// <summary>Plays with the defaults.</summary>
        Playable,
        /// <summary>Plays, but on a GameCube game's engine that Dolphin runs single-core with CPU
        /// reads of the frame buffer (GameCubeHandler.ApplyPerGameCoreOptions).</summary>
        SingleCoreEngine,
        /// <summary>Needs the cabinet's touch screen, which Dolphin does not emulate.</summary>
        TouchScreen,
        /// <summary>A firmware update disc for the board, not a game.</summary>
        Firmware,
    }

    /// <summary>
    /// Triforce board codes, keyed the way Dolphin keys them: the two characters at offsets 2-3 of
    /// the 8-byte game id in the disc's boot.id file. The set of codes comes from Dolphin's own
    /// table (Core/HW/DVD/AMMediaboard.cpp, s_game_map), so a disc Dolphin can run has an entry.
    /// A game's title is never stored here: it comes from the file, as for every console.
    /// </summary>
    public static class TriforceCatalog
    {
        private static readonly Dictionary<string, TriforceKind> ByCode = new(StringComparer.Ordinal)
        {
            ["GG"] = TriforceKind.SingleCoreEngine, ["HA"] = TriforceKind.SingleCoreEngine,
            ["KP"] = TriforceKind.Playable, ["KZ"] = TriforceKind.Playable,
            ["NJ"] = TriforceKind.Playable, ["NL"] = TriforceKind.Playable,
            ["EJ"] = TriforceKind.Playable, ["EY"] = TriforceKind.Playable, ["SB"] = TriforceKind.Playable,
            ["12"] = TriforceKind.Playable, ["EL"] = TriforceKind.Playable,
            ["LJ"] = TriforceKind.Playable, ["LK"] = TriforceKind.Playable, ["LL"] = TriforceKind.Playable,
            ["HJ"] = TriforceKind.Playable, ["HN"] = TriforceKind.Playable, ["HZ"] = TriforceKind.Playable,
            ["JA"] = TriforceKind.Playable, ["JJ"] = TriforceKind.Playable,
            ["GX"] = TriforceKind.Playable,
            ["FX"] = TriforceKind.TouchScreen, ["JN"] = TriforceKind.TouchScreen,
            ["00"] = TriforceKind.Firmware,
        };

        /// <summary>The kind for a board code; a code Dolphin does not list plays with the defaults
        /// (Dolphin falls back to its default controls for it).</summary>
        public static TriforceKind KindOf(string? code)
            => code != null && ByCode.TryGetValue(code, out var k) ? k : TriforceKind.Playable;

        public static bool IsKnown(string? code) => code != null && ByCode.ContainsKey(code);

        /// <summary>Why a disc of this kind is not imported, or null when it plays.</summary>
        public static string? UnplayableReason(TriforceKind kind) => kind switch
        {
            TriforceKind.TouchScreen => "needs the Triforce touch screen, which Dolphin does not emulate yet",
            TriforceKind.Firmware => "is a firmware update disc for the arcade board, not a game",
            _ => null,
        };
    }
}

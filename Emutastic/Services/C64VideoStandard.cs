using System;
using System.Collections.Generic;
using Emutastic.Models;

namespace Emutastic.Services
{
    /// <summary>
    /// The machine one Commodore 64 game runs on: NTSC (North America, Japan), PAL (Europe) or automatic, which
    /// leaves the choice to the Video chip core option (and through it to Kernal64). Kept per game in the
    /// configuration and read when the game starts.
    /// </summary>
    public static class C64VideoStandard
    {
        public const string OptionKey = "kernal64_model";

        /// <summary>Value and menu label; "" is automatic.</summary>
        public static readonly (string Value, string Label)[] Choices =
            { ("", "Automatic"), ("ntsc", "NTSC (North America)"), ("pal", "PAL (Europe)") };

        private static string KeyFor(int gameId) => $"c64Video_{gameId}";

        public static string Get(int gameId) => Valid(App.Configuration?.GetValue(KeyFor(gameId), "") ?? "");

        public static void Set(int gameId, string value)
        {
            if (App.Configuration == null) return;
            App.Configuration.SetValue(KeyFor(gameId), Valid(value));
            _ = App.Configuration.SaveAsync();
        }

        public static string Valid(string value) => value is "ntsc" or "pal" ? value : "";

        /// <summary>What a game's choice adds to the core options of its session.</summary>
        public static void Apply(string console, string value, IDictionary<string, string> options)
        {
            if (console == "C64" && Valid(value).Length > 0) options[OptionKey] = value;
        }
    }
}

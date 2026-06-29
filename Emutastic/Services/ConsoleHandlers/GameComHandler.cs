using System.Collections.Generic;

namespace Emutastic.Services.ConsoleHandlers
{
    public class GameComHandler : ConsoleHandlerBase
    {
        public override string ConsoleName => "GameCom";

        // The core's system clock, as a live slider in the cog: the core reads the option
        // again every frame, so the game's speed changes while it is played.
        public override List<(string key, string label)> GetVisualOptions() => new()
        {
            ("tigerbyte_clock", "CPU Clock (MHz)"),
        };

        public override (double Min, double Max, double Step, string Format, string Suffix)? GetNumericOption(string key)
            => key == "tigerbyte_clock" ? (4.90, 6.60, 0.01, "0.00", " MHz") : null;
    }
}

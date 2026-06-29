using Emutastic.Models;

namespace Emutastic.Services.ConsoleHandlers
{
    /// <summary>
    /// Creates the appropriate <see cref="IConsoleHandler"/> for a given console name.
    /// Add a new case here when adding a console that needs custom behaviour;
    /// the rest of the emulator stays unchanged.
    /// </summary>
    public static class ConsoleHandlerFactory
    {
        // The game is optional so callers that only need console-level behaviour
        // (and tests) can omit it. PS1 uses it to pick digital vs DualShock per title.
        public static IConsoleHandler Create(string console, Game? game = null) => console switch
        {
            "NES"  or "FDS"  => new NesHandler(console),
            "SNES"           => new SnesHandler(),
            "C64"            => new C64Handler(),
            "N64"            => new N64Handler(),
            "GameCube"       => new GameCubeHandler(),
            "PS1"            => new Ps1Handler(game),
            "PS2"            => new Ps2Handler(),
            "TG16" or "TGCD" => new Tg16Handler(console),
            "Dreamcast"      => new DreamcastHandler(),
            "Vectrex"        => new VectrexHandler(),
            "CDi"            => new CdiHandler(),
            "Arcade"         => new ArcadeHandler(),
            "PSP"            => new PspHandler(),
            "Saturn"         => new SaturnHandler(),
            "3DS"            => new ThreeDsHandler(),
            "NDS"            => new NdsHandler(),
            "GameCom"        => new GameComHandler(),
            _                => new GenericHandler(console),
        };
    }
}

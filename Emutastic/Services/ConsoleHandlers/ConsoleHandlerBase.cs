using System.Collections.Generic;

namespace Emutastic.Services.ConsoleHandlers
{
    /// <summary>
    /// Default implementation. Suitable for any console that doesn't need special handling.
    /// Override only the methods that differ from these generic defaults.
    /// </summary>
    public abstract class ConsoleHandlerBase : IConsoleHandler
    {
        private const uint RETRO_DEVICE_JOYPAD = 1;

        public abstract string ConsoleName { get; }
        public virtual bool UsesAnalogStick => false;
        public virtual bool PromoteAnalogStickToDpad => false;

        public virtual Dictionary<string, string> GetDefaultCoreOptions()
            => new Dictionary<string, string>();

        public virtual void ConfigureControllerPorts(LibretroCore core)
        {
            for (uint port = 0; port < 4; port++)
                core.SetControllerPortDevice(port, RETRO_DEVICE_JOYPAD);
        }

        public virtual void OnVariableAnnounced(string key, string[] validValues,
            Dictionary<string, string> coreOptions)
        { }

        public virtual double GetDisplayAspectRatio(uint baseWidth, uint baseHeight, float coreAspectRatio)
        {
            if (coreAspectRatio > 0.01f) return coreAspectRatio;
            if (baseHeight > 0) return (double)baseWidth / baseHeight;
            return 0;
        }

        public virtual double HardwareTargetFps => -1;

        public virtual void OnBeforeContextReset() { }
        public virtual void OnAfterContextReset() { }

        public virtual int PreferredHwContext => -1;
        public virtual bool AllowHwSharedContext => false;
        public virtual bool UseEmbeddedWindow => false;

        public virtual string ResolveSystemDirectory(string defaultDir, string coreDllDir)
            => defaultDir;

        public virtual void PrepareSaveDirectory(string saveDir) { }
        public virtual bool UseFullFboReadback => false;
        public virtual bool UseGLOverlay => false;
        public virtual bool UseDefaultFramebuffer => false;
        public virtual string[] FilterCoreOptionValues(string key, string[] values) => values;
        public virtual void ApplyPerGameCoreOptions(string romPath, Dictionary<string, string> coreOptions) { }

        public virtual string[] FilterOverlayValues(string key, string[] values) => values;

        public virtual List<(string key, string label)> GetVisualOptions() => new();

        // Renderer/option-aware variant. Defaults to the static list; handlers whose
        // visible options depend on a selected option (PS2's renderer) override this.
        public virtual List<(string key, string label)> GetVisualOptions(IReadOnlyDictionary<string, string> coreOptions)
            => GetVisualOptions();

        public virtual (double Min, double Max, double Step, string Format, string Suffix)? GetNumericOption(string key)
            => null;
    }
}

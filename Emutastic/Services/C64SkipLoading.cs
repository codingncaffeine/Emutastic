using System;
using System.Runtime.InteropServices;

namespace Emutastic.Services
{
    /// <summary>
    /// The cog's Skip Loading row for Commodore 64 games. Kernal64 does the work (its kernal64_skip_loading export, not
    /// part of libretro): it runs fast only while the disk or the tape does, and goes back to normal speed when the load
    /// ends or the player presses anything, so it can't be used to speed up play. The core reports what it does in messages.
    /// </summary>
    public static class C64SkipLoading
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int SkipFn();

        /// <summary>False with a Kernal64 too old to skip loading.</summary>
        public static bool Supported(IntPtr core) =>
            core != IntPtr.Zero && NativeLibrary.TryGetExport(core, "kernal64_skip_loading", out _);

        /// <summary>Starts skipping the load, or stops when it is skipping one. Emulation thread only.</summary>
        public static void Toggle(IntPtr core)
        {
            if (core != IntPtr.Zero && NativeLibrary.TryGetExport(core, "kernal64_skip_loading", out IntPtr fn))
                Marshal.GetDelegateForFunctionPointer<SkipFn>(fn)();
        }
    }
}

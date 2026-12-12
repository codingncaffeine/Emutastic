using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Linq;
using Emutastic.Configuration;
using Microsoft.Extensions.Logging;

namespace Emutastic.Services
{
    public class ControllerManager : IDisposable
    {
        // XInput constants
        private const uint XINPUT_GAMEPAD_LEFT_THUMB_DEADZONE  = 7849;
        private const uint XINPUT_GAMEPAD_RIGHT_THUMB_DEADZONE = 8689;
        private const uint XINPUT_GAMEPAD_TRIGGER_THRESHOLD    = 30;

        [StructLayout(LayoutKind.Sequential)]
        public struct XINPUT_GAMEPAD
        {
            public ushort wButtons;
            public byte   bLeftTrigger;
            public byte   bRightTrigger;
            public short  sThumbLX;
            public short  sThumbLY;
            public short  sThumbRX;
            public short  sThumbRY;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct XINPUT_STATE
        {
            public uint          dwPacketNumber;
            public XINPUT_GAMEPAD Gamepad;
        }

        // Button masks
        private const ushort XINPUT_GAMEPAD_DPAD_UP        = 0x0001;
        private const ushort XINPUT_GAMEPAD_DPAD_DOWN      = 0x0002;
        private const ushort XINPUT_GAMEPAD_DPAD_LEFT      = 0x0004;
        private const ushort XINPUT_GAMEPAD_DPAD_RIGHT     = 0x0008;
        private const ushort XINPUT_GAMEPAD_START          = 0x0010;
        private const ushort XINPUT_GAMEPAD_BACK           = 0x0020;
        private const ushort XINPUT_GAMEPAD_LEFT_THUMB     = 0x0040;
        private const ushort XINPUT_GAMEPAD_RIGHT_THUMB    = 0x0080;
        private const ushort XINPUT_GAMEPAD_LEFT_SHOULDER  = 0x0100;
        private const ushort XINPUT_GAMEPAD_RIGHT_SHOULDER = 0x0200;
        private const ushort XINPUT_GAMEPAD_A              = 0x1000;
        private const ushort XINPUT_GAMEPAD_B              = 0x2000;
        private const ushort XINPUT_GAMEPAD_X              = 0x4000;
        private const ushort XINPUT_GAMEPAD_Y              = 0x8000;

        private delegate uint XInputGetStateDelegate(uint dwUserIndex, out XINPUT_STATE pState);
        private delegate uint XInputSetStateDelegate(uint dwUserIndex, ref XINPUT_VIBRATION pVibration);

        [StructLayout(LayoutKind.Sequential)]
        public struct XINPUT_VIBRATION
        {
            public ushort wLeftMotorSpeed;
            public ushort wRightMotorSpeed;
        }

        private static XInputGetStateDelegate? _xInputGetState;
        private static XInputSetStateDelegate? _xInputSetState;
        private static bool _xInputInitialized;

        // Serializes XInputGetState calls across the per-player PollController
        // timer thread(s) and any off-thread enumeration via
        // GetConnectedControllers / PreferencesCache.GetControllerDevicesAsync.
        // XInput is not documented as thread-safe; we previously relied on every
        // call running on the dispatcher.
        private static readonly object _xInputLock = new();

        private readonly Timer _pollTimer;
        private bool[] _buttonStates     = new bool[16];
        private bool[] _prevButtonStates = new bool[16];
        private bool _isConnected = false;
        private volatile InputConfiguration? _inputConfig;
        private readonly IConfigurationService _configService;
        private readonly ILogger<ControllerManager>? _logger;
        private readonly string _consoleName;
        private readonly uint _playerNumber; // 0-based player/port index
        private volatile int _xInputIndex;   // which XInput slot to poll while SDL3 is unavailable (config can override)

        // Stable id of the controller this player is bound to (see
        // ControllerManager.ControllerDevice). Null/empty means "no explicit
        // device chosen" — the port table then hands this player the next
        // unclaimed pad in enumeration order, or, while SDL3 is unavailable,
        // polling uses the XInput slot above as it always did.
        private volatile string? _deviceId;

        // Transient device binding that outranks _deviceId, used by Preferences
        // while the user is picking a pad. See OverrideBoundDevice.
        private volatile string? _deviceIdOverride;

        // Which SDL device each player of this session reads — shared by the
        // four managers of a game window so a pad is never read twice and a
        // disconnect frees only the port that lost it. See ControllerPortTable.
        private readonly ControllerPortTable _ports;

        // The SDL device id the most recent poll read from, or null when it
        // read an XInput slot (or nothing). Rumble targets this, so an unbound
        // player's pad rumbles too, not only an explicitly bound one.
        private volatile string? _activeDeviceId;

        // Human-readable source recorded when a source connects, for the
        // DISCONNECTED diagnostic. Poll thread only.
        private string _connectedSource = "";

        // Raw XInput wButtons bitmask from the most recent poll. Bypasses the per-
        // console mapping table so callers (e.g. frontend chords like Disk Swap)
        // can read physical button state without depending on whether the user has
        // mapped it for this game.
        private volatile ushort _lastRawButtons;

        /// <summary>
        /// Returns true if the given raw XInput button bit (e.g. XINPUT_GAMEPAD_LEFT_THUMB
        /// = 0x0040) is currently held. Snapshot from the most recent XInput poll.
        /// </summary>
        public bool IsRawXInputButtonDown(ushort mask) => (_lastRawButtons & mask) != 0;

        // Public aliases of the raw XInput masks for frontend chord / couch-nav
        // detection (use with IsRawXInputButtonDown; bypasses per-console mapping).
        public const ushort RAW_A          = XINPUT_GAMEPAD_A;
        public const ushort RAW_B          = XINPUT_GAMEPAD_B;
        public const ushort RAW_BACK       = XINPUT_GAMEPAD_BACK;
        public const ushort RAW_START      = XINPUT_GAMEPAD_START;
        public const ushort RAW_DPAD_UP    = XINPUT_GAMEPAD_DPAD_UP;
        public const ushort RAW_DPAD_DOWN  = XINPUT_GAMEPAD_DPAD_DOWN;
        public const ushort RAW_DPAD_LEFT  = XINPUT_GAMEPAD_DPAD_LEFT;
        public const ushort RAW_DPAD_RIGHT = XINPUT_GAMEPAD_DPAD_RIGHT;
        public const ushort RAW_LB         = XINPUT_GAMEPAD_LEFT_SHOULDER;
        public const ushort RAW_RB         = XINPUT_GAMEPAD_RIGHT_SHOULDER;
        public const ushort RAW_X          = XINPUT_GAMEPAD_X;
        public const ushort RAW_Y          = XINPUT_GAMEPAD_Y;

        /// <summary>
        /// Returns true if the named trigger (false = left/L2, true = right/R2) is
        /// held past the XInput activation threshold. Snapshot from the most recent
        /// poll; bypasses the mapping table so frontend chords (e.g. the TV-mode
        /// launch combo) can read physical trigger state directly.
        /// </summary>
        public bool IsRawTriggerDown(bool rightTrigger) =>
            (rightTrigger ? _rightTrigger : _leftTrigger) > XINPUT_GAMEPAD_TRIGGER_THRESHOLD;

        /// <summary>
        /// True while the EmuTV launch chord — L3 + R3 + L2 + R2 (both stick clicks
        /// plus both triggers) — is physically held. Reads the raw poll snapshot,
        /// ignoring per-console button mappings. The caller owns the hold-duration
        /// debounce. Chosen to avoid colliding with Windows / Xbox Game Bar gestures
        /// that grab Select / Start / Guide.
        /// </summary>
        public bool IsTvModeChordHeld =>
            IsRawTriggerDown(false) && IsRawTriggerDown(true) &&
            (_lastRawButtons & XINPUT_GAMEPAD_LEFT_THUMB)  != 0 &&
            (_lastRawButtons & XINPUT_GAMEPAD_RIGHT_THUMB) != 0;

        public event Action<uint, bool>? ButtonChanged;

        /// <summary>
        /// Fires when the controller's connection state changes — true when the
        /// XInput slot starts responding (controller plugged in or powered on),
        /// false when it stops (unplugged, battery died, USB reset). Raised on
        /// the polling Timer thread, so subscribers that touch UI state must
        /// marshal to the Dispatcher themselves.
        /// </summary>
        public event Action<bool>? ConnectionChanged;

        // -------------------------------------------------------------------------
        // Raw analog axis storage
        //
        // These hold the raw XInput thumb values (-32768..32767) after deadzone
        // clamping.  They are read on the poll thread and consumed on the emulation
        // thread; both accesses are reads/writes of 16-bit values which are atomic
        // on x86/x64, so no lock is needed.
        //
        // Libretro Y-axis convention: up = NEGATIVE.
        // XInput Y-axis convention:   up = POSITIVE (sThumbLY > 0 when pushing up).
        // We store raw XInput values here and negate Y at the call site in
        // EmulatorWindow.OnInputState so that every consumer gets correct values.
        // -------------------------------------------------------------------------
        private volatile short _leftStickX;   // raw XInput, -32768..32767
        private volatile short _leftStickY;   // raw XInput, up=positive
        private volatile short _rightStickX;
        private volatile short _rightStickY;

        // Trigger axes — stored as 0..255, exposed as 0..32767
        private volatile byte _leftTrigger;
        private volatile byte _rightTrigger;

        // Deadzone applied before storing; below this the axis reads zero
        private readonly int _analogDeadzone = 8000;

        // Extended button IDs for analog directions (beyond standard 16 buttons).
        // Aliased to LibretroInput so callers like PreferencesWindow that reference
        // ControllerManager.ANALOG_LEFT_UP keep compiling without churn — the canonical
        // values live in LibretroInput.
        public const uint ANALOG_LEFT_UP     = LibretroInput.ANALOG_LEFT_UP;
        public const uint ANALOG_LEFT_DOWN   = LibretroInput.ANALOG_LEFT_DOWN;
        public const uint ANALOG_LEFT_LEFT   = LibretroInput.ANALOG_LEFT_LEFT;
        public const uint ANALOG_LEFT_RIGHT  = LibretroInput.ANALOG_LEFT_RIGHT;
        public const uint ANALOG_RIGHT_UP    = LibretroInput.ANALOG_RIGHT_UP;
        public const uint ANALOG_RIGHT_DOWN  = LibretroInput.ANALOG_RIGHT_DOWN;
        public const uint ANALOG_RIGHT_LEFT  = LibretroInput.ANALOG_RIGHT_LEFT;
        public const uint ANALOG_RIGHT_RIGHT = LibretroInput.ANALOG_RIGHT_RIGHT;

        // -------------------------------------------------------------------------
        // Static initialiser — load XInput DLL once for the process lifetime
        // -------------------------------------------------------------------------
        static ControllerManager()
        {
            InitializeXInput();
        }

        private static void InitializeXInput()
        {
            // Try XInput 1.4 first (Windows 8+)
            try
            {
                var xinput14 = LoadLibrary("xinput1_4.dll");
                if (xinput14 != IntPtr.Zero)
                {
                    var getAddr = GetProcAddress(xinput14, "XInputGetState");
                    var setAddr = GetProcAddress(xinput14, "XInputSetState");
                    if (getAddr != IntPtr.Zero && setAddr != IntPtr.Zero)
                    {
                        _xInputGetState    = Marshal.GetDelegateForFunctionPointer<XInputGetStateDelegate>(getAddr);
                        _xInputSetState    = Marshal.GetDelegateForFunctionPointer<XInputSetStateDelegate>(setAddr);
                        _xInputInitialized = true;
                        return;
                    }
                }
            }
            catch { }

            // Fall back to XInput 1.3
            try
            {
                var xinput13 = LoadLibrary("xinput1_3.dll");
                if (xinput13 != IntPtr.Zero)
                {
                    var getAddr = GetProcAddress(xinput13, "XInputGetState");
                    var setAddr = GetProcAddress(xinput13, "XInputSetState");
                    if (getAddr != IntPtr.Zero && setAddr != IntPtr.Zero)
                    {
                        _xInputGetState    = Marshal.GetDelegateForFunctionPointer<XInputGetStateDelegate>(getAddr);
                        _xInputSetState    = Marshal.GetDelegateForFunctionPointer<XInputSetStateDelegate>(setAddr);
                        _xInputInitialized = true;
                        return;
                    }
                }
            }
            catch { }

            _xInputInitialized = false;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr LoadLibrary(string lpFileName);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GetProcAddress(IntPtr hModule, string lpProcName);

        // -------------------------------------------------------------------------
        // Constructors
        // -------------------------------------------------------------------------
        /// <param name="ports">The port table this manager resolves its pad through. A
        /// game window passes ONE table to all four of its managers; null creates a
        /// private single-player table (the library window's manager).</param>
        public ControllerManager(IConfigurationService configService, ILogger<ControllerManager>? logger = null, string consoleName = "NES", uint playerNumber = 0, ControllerPortTable? ports = null)
        {
            _configService = configService ?? throw new ArgumentNullException(nameof(configService));
            _logger        = logger;
            _consoleName   = consoleName;
            _playerNumber  = playerNumber;
            _xInputIndex   = (int)playerNumber; // default: player N polls XInput slot N (the SDL3-less fallback)
            _ports         = ports ?? new ControllerPortTable("solo");

            LoadInputConfiguration();

            if (!_xInputInitialized)
                _logger?.LogWarning("XInput not available — controller support disabled");

            _pollTimer = new Timer(PollController, null, 0, 16); // ~60 Hz
        }

        public ControllerManager() : this(App.Configuration ?? throw new InvalidOperationException("Configuration not initialized"))
        {
        }

        public ControllerManager(DatabaseService db, string consoleName = "NES")
            : this(App.Configuration ?? throw new InvalidOperationException("Configuration not initialized"), null, consoleName)
        {
            MigrateDatabaseMappings(db);
        }

        // -------------------------------------------------------------------------
        // Configuration helpers
        // -------------------------------------------------------------------------
        public void ReloadInputConfiguration() => LoadInputConfiguration();

        /// <summary>
        /// Poll <paramref name="deviceId"/> instead of whatever configuration
        /// says, until called again with null.
        ///
        /// Preferences needs this because the manager it holds was built for
        /// ONE console — MainWindow constructs it with the default "NES" — so
        /// asking it to reload configuration re-reads "NES_P1" no matter which
        /// console the user is actually editing, and the mapping capture then
        /// listens to the wrong pad (or to none). The console is irrelevant
        /// while capturing anyway: RawMode bypasses the mapping table, so the
        /// only thing that has to be right is WHICH DEVICE is read.
        ///
        /// Cleared when the Preferences window closes, which drops polling back
        /// to the configured binding.
        /// </summary>
        public void OverrideBoundDevice(string? deviceId)
        {
            string? id = string.IsNullOrWhiteSpace(deviceId) ? null : deviceId;
            // Preferences re-syncs this on every populate and player switch;
            // only a change is worth a log line.
            if (string.Equals(id, _deviceIdOverride, StringComparison.Ordinal)) return;
            _deviceIdOverride = id;
            CtrlLog($"P{_playerNumber + 1} {_consoleName}: device override -> " +
                    $"{(_deviceIdOverride != null ? $"'{_deviceIdOverride}'" : "(cleared)")}");
        }

        private void LoadInputConfiguration()
        {
            try
            {
                // Preferences saves per-player keys as "{Console}_P{N}"; load mappings for this player.
                var playerKey = $"{_consoleName}_P{_playerNumber + 1}";
                var playerConfig = _configService.GetInputConfiguration(playerKey);
                _inputConfig = playerConfig.ControllerMappings.Count > 0
                    ? playerConfig
                    : _playerNumber == 0
                        ? _configService.GetInputConfiguration(_consoleName) // fallback for legacy P1 saves
                        : new InputConfiguration { ConsoleName = _consoleName };

                // The slot and the device binding are authored per player, under
                // the "_P{N}" key, and must be read from there regardless of
                // which config won the mappings selection above.
                //
                // That selection keys off ControllerMappings.Count, which was a
                // fair proxy for "this player has a config" back when mappings
                // were the only per-player data. They no longer are: a player
                // who picks a pad but keeps the DEFAULT button mappings has an
                // empty mappings list, so playerConfig loses, and reading the
                // binding off the legacy/blank config silently discards it —
                // "I selected my controller and nothing happened", which is the
                // whole report this binding exists to fix. Falling back to
                // _inputConfig keeps legacy P1 saves working.
                int slot = playerConfig.ControllerSlot >= 0
                    ? playerConfig.ControllerSlot
                    : _inputConfig.ControllerSlot;
                if (slot >= 0 && slot <= 3)
                    _xInputIndex = slot;
                else
                    _xInputIndex = (int)_playerNumber;

                // An explicit device binding takes precedence over the XInput
                // slot — it is the only way to address a pad XInput cannot see.
                string boundDeviceId = !string.IsNullOrWhiteSpace(playerConfig.ControllerDeviceId)
                    ? playerConfig.ControllerDeviceId
                    : _inputConfig.ControllerDeviceId;
                _deviceId = string.IsNullOrWhiteSpace(boundDeviceId) ? null : boundDeviceId;
                _ports.SetBinding((int)_playerNumber, _deviceId);

                _logger?.LogInformation($"Loaded input config for {_consoleName}: {_inputConfig.ControllerMappings.Count} mappings");
                CtrlLog($"P{_playerNumber + 1} {_consoleName}: source={(_deviceId != null ? $"bound device '{_deviceId}'" : $"unbound (next unclaimed SDL pad; XInput slot {_xInputIndex} without SDL3)")}, mappings={_inputConfig.ControllerMappings.Count}");
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, $"Failed to load input config for {_consoleName}");
                CtrlLog($"P{_playerNumber + 1} {_consoleName}: LoadInputConfiguration THREW " +
                        $"{ex.GetType().Name}: {ex.Message} — falling back to an empty config");
                _inputConfig = new InputConfiguration { ConsoleName = _consoleName };
            }
        }

        private void MigrateDatabaseMappings(DatabaseService db)
        {
            try
            {
                var dbMappings = db.GetInputMappings()
                    .Where(m => m.ConsoleName == _consoleName && m.InputType == InputType.Controller)
                    .ToList();

                if (!dbMappings.Any()) return;

                _inputConfig = _configService.GetInputConfiguration(_consoleName);
                foreach (var dbMapping in dbMappings)
                {
                    _inputConfig.ControllerMappings.Add(new ButtonMapping
                    {
                        ButtonName      = dbMapping.ButtonName,
                        InputIdentifier = dbMapping.ControllerButtonId.ToString(),
                        InputType       = dbMapping.InputType == Services.InputType.Keyboard
                            ? Configuration.InputType.Keyboard
                            : Configuration.InputType.Controller,
                        DisplayName = dbMapping.DisplayText
                    });
                }

                _configService.SetInputConfiguration(_consoleName, _inputConfig);
                _configService.SaveAsync().Wait();
                _logger?.LogInformation($"Migrated {dbMappings.Count} controller mappings from database for {_consoleName}");
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, $"Failed to migrate database mappings for {_consoleName}");
            }
        }

        // -------------------------------------------------------------------------
        // Poll
        // -------------------------------------------------------------------------
        /// <summary>
        /// Clears all held state and raises ConnectionChanged(false) on the
        /// transition. Shared by both acquisition paths.
        /// </summary>
        private void HandleDisconnected()
        {
            bool wasConnected = _isConnected;
            _isConnected      = false;
            if (!wasConnected) return;

            Array.Clear(_buttonStates, 0, _buttonStates.Length);
            Array.Clear(_prevButtonStates, 0, _prevButtonStates.Length);
            _leftStickX = _leftStickY = _rightStickX = _rightStickY = 0;
            _leftTrigger = _rightTrigger = 0;
            // Also drop the raw mask: frontend chords read it directly, and a
            // stale non-zero value would leave a chord looking held after the
            // pad drops out.
            _lastRawButtons = 0;
            _logger?.LogInformation("Controller disconnected");
            // Also to controller-diag.log: every construction site passes a null
            // logger, so the line above reaches nothing. Connect/disconnect
            // transitions are the first thing worth knowing when a bug report
            // says the controller does nothing.
            CtrlLog($"P{_playerNumber + 1} {_consoleName}: DISCONNECTED (source={_connectedSource})");
            try { ConnectionChanged?.Invoke(false); } catch { }
        }

        private void PollController(object? state)
        {
            try
            {
                // ------------------------------------------------------------------
                // Acquire this tick's state. Two sources, one shape: SdlJoystickHub
                // publishes in XINPUT_GAMEPAD shape precisely so everything below
                // this point — the mapping table, the analog helpers, the chord
                // readers — stays source-agnostic.
                //
                // Which source, in priority order:
                //   1. A Preferences capture override (OverrideBoundDevice): that
                //      device, directly.
                //   2. SDL3 up and publishing: whatever the port table resolves
                //      for this player — its bound device, or the next unclaimed
                //      pad — so no pad is ever read by two players, and a pad
                //      XInput cannot see is playable without a binding.
                //   3. Bound, but SDL3 absent or still warming up: nothing. A
                //      bound player must never be quietly handed some other pad
                //      through an XInput slot.
                //   4. Otherwise (no SDL3.dll, or not yet initialised): the XInput
                //      slot, exactly as this class always polled it.
                // ------------------------------------------------------------------
                XINPUT_GAMEPAD gamepad;
                string? prevActive = _activeDeviceId;
                string? deviceId   = _deviceIdOverride;
                SdlJoystickHub.SnapshotSet? set = null;
                bool sdlPath = deviceId != null;
                if (!sdlPath)
                {
                    if (_sdl3Available && SdlJoystickHub.HasPublished)
                    {
                        set      = SdlJoystickHub.Current;
                        deviceId = _ports.DeviceFor((int)_playerNumber, set);
                        sdlPath  = true;
                    }
                    else if (_deviceId != null)
                    {
                        deviceId = _deviceId;   // resolves to "nothing" below until SDL3 is up
                        sdlPath  = true;
                    }
                }

                if (sdlPath)
                {
                    set ??= SdlJoystickHub.Current;
                    var snap = set.Get(deviceId);
                    if (snap == null || !snap.Connected)
                    {
                        // Nothing to read: the bound pad is absent, no unclaimed
                        // pad is left for an unbound player, or SDL3 is not up
                        // yet. Never an XInput slot — see the rules above.
                        _activeDeviceId = null;
                        HandleDisconnected();
                        return;
                    }
                    _activeDeviceId = deviceId;

                    gamepad = new XINPUT_GAMEPAD
                    {
                        wButtons      = snap.Buttons,
                        bLeftTrigger  = snap.LeftTrigger,
                        bRightTrigger = snap.RightTrigger,
                        sThumbLX      = snap.LeftX,
                        sThumbLY      = snap.LeftY,
                        sThumbRX      = snap.RightX,
                        sThumbRY      = snap.RightY,
                    };
                }
                else
                {
                    _activeDeviceId = null;
                    if (!_xInputInitialized || _xInputGetState == null)
                    {
                        _isConnected = false;
                        return;
                    }

                    uint result;
                    XINPUT_STATE xinputState;
                    lock (_xInputLock)
                    {
                        result = _xInputGetState((uint)_xInputIndex, out xinputState);
                    }
                    if (result != 0)
                    {
                        HandleDisconnected();
                        return;
                    }
                    gamepad = xinputState.Gamepad;
                }

                bool wasConnected = _isConnected;
                _isConnected      = true;

                // Log a connect, and a source change while connected (SDL3
                // coming up mid-session, or the port table re-homing an unbound
                // player after a hot-plug) — the first things worth knowing when
                // a report says "my controller does nothing".
                if (!wasConnected || !string.Equals(prevActive, deviceId, StringComparison.Ordinal))
                {
                    _connectedSource = deviceId != null
                        ? $"device '{deviceId}'{(_deviceIdOverride != null ? " (Preferences override)" : _deviceId != null ? " (bound)" : " (default)")}"
                        : $"XInput slot {_xInputIndex}";
                    CtrlLog($"P{_playerNumber + 1} {_consoleName}: {(wasConnected ? "SOURCE CHANGED" : "CONNECTED")} (source={_connectedSource})");
                    if (!wasConnected)
                    {
                        _logger?.LogInformation("Controller connected");
                        try { ConnectionChanged?.Invoke(true); } catch { }
                    }
                }

                _lastRawButtons      = gamepad.wButtons;
                // Triggers must land BEFORE the mapping loop below. Binding ids
                // 12 and 13 go through IsXboxButtonPressed, which tests these
                // FIELDS rather than the gamepad struct, so assigning them
                // afterwards made a mapped L2/R2 press register — and release —
                // one poll (16 ms) late. That was unobservable while raw HID
                // pads pinned both triggers to zero; it is reachable now that
                // spare buttons drive them.
                _leftTrigger         = gamepad.bLeftTrigger;
                _rightTrigger        = gamepad.bRightTrigger;
                _prevButtonStates    = (bool[])_buttonStates.Clone();
                Array.Clear(_buttonStates, 0, _buttonStates.Length);

                // ------------------------------------------------------------------
                // Digital buttons
                // ------------------------------------------------------------------
                if (!RawMode && _inputConfig?.ControllerMappings != null && _inputConfig.ControllerMappings.Count > 0)
                {
                    foreach (var mapping in _inputConfig.ControllerMappings)
                    {
                        // The Triforce cabinet switches are read raw by the game window, not mapped here.
                        if (Triforce.TriforceControls.IsRow(_consoleName, mapping.ButtonName)) continue;
                        if (!uint.TryParse(mapping.InputIdentifier, out var controllerButtonId)) continue;
                        uint libretroId = LibretroInput.GetButtonId(mapping.ButtonName, _consoleName);
                        if (libretroId < 16 && controllerButtonId < 16)
                            _buttonStates[libretroId] = IsXboxButtonPressed(gamepad.wButtons, controllerButtonId);
                        else if (libretroId == uint.MaxValue)
                        {
                            // A saved binding whose name the translator doesn't know
                            // is a BUG (definition/translator drift — NeoGeo, CDi and
                            // NDS "Tap Stylus" have all hit this). Surface it instead
                            // of silently ignoring the user's binding. Once per name.
                            if (_unknownButtonNamesLogged.Add($"{_consoleName}:{mapping.ButtonName}"))
                                CtrlLog($"UNKNOWN BUTTON NAME '{mapping.ButtonName}' (console={_consoleName}) — binding ignored! LibretroInput.GetButtonId needs a case for it.");
                        }
                    }
                }
                else
                {
                    // Default mapping
                    _buttonStates[0]  = (gamepad.wButtons & XINPUT_GAMEPAD_B) != 0;
                    _buttonStates[1]  = (gamepad.wButtons & XINPUT_GAMEPAD_Y) != 0;
                    _buttonStates[2]  = (gamepad.wButtons & XINPUT_GAMEPAD_BACK) != 0;
                    _buttonStates[3]  = (gamepad.wButtons & XINPUT_GAMEPAD_START) != 0;
                    _buttonStates[4]  = (gamepad.wButtons & XINPUT_GAMEPAD_DPAD_UP) != 0;
                    _buttonStates[5]  = (gamepad.wButtons & XINPUT_GAMEPAD_DPAD_DOWN) != 0;
                    _buttonStates[6]  = (gamepad.wButtons & XINPUT_GAMEPAD_DPAD_LEFT) != 0;
                    _buttonStates[7]  = (gamepad.wButtons & XINPUT_GAMEPAD_DPAD_RIGHT) != 0;
                    _buttonStates[8]  = (gamepad.wButtons & XINPUT_GAMEPAD_A) != 0;
                    _buttonStates[9]  = (gamepad.wButtons & XINPUT_GAMEPAD_X) != 0;
                    _buttonStates[10] = (gamepad.wButtons & XINPUT_GAMEPAD_LEFT_SHOULDER) != 0;
                    _buttonStates[11] = (gamepad.wButtons & XINPUT_GAMEPAD_RIGHT_SHOULDER) != 0;
                    // L2/R2 — map triggers to digital (threshold = 128)
                    _buttonStates[12] = gamepad.bLeftTrigger  > 128;
                    _buttonStates[13] = gamepad.bRightTrigger > 128;
                    _buttonStates[14] = (gamepad.wButtons & XINPUT_GAMEPAD_LEFT_THUMB) != 0;
                    _buttonStates[15] = (gamepad.wButtons & XINPUT_GAMEPAD_RIGHT_THUMB) != 0;
                }

                if (_buttonStates[0] != _prevButtonStates[0] || _buttonStates[8] != _prevButtonStates[8])
                    _logger?.LogDebug($"ControllerManager: Xbox A={_buttonStates[8]}, B={_buttonStates[0]}, Raw={gamepad.wButtons:X4}");

                // ------------------------------------------------------------------
                // Raw analog axes — apply deadzone, store raw values.
                // Callers that need smooth axis data use GetAnalogAxisValue().
                // Callers that need on/off thresholds use GetButtonState() with
                // the ANALOG_* constants, which are derived from these raw values.
                // ------------------------------------------------------------------
                _leftStickX  = ApplyDeadzone(gamepad.sThumbLX, (short)_analogDeadzone);
                _leftStickY  = ApplyDeadzone(gamepad.sThumbLY, (short)_analogDeadzone);
                _rightStickX = ApplyDeadzone(gamepad.sThumbRX, (short)_analogDeadzone);
                _rightStickY = ApplyDeadzone(gamepad.sThumbRY, (short)_analogDeadzone);

                // (_leftTrigger / _rightTrigger were assigned above, before the
                // mapping loop that reads them.)

                // Analog direction booleans (for GetButtonState with ANALOG_* ids)
                bool leftUp    = _leftStickY  >  _analogDeadzone;
                bool leftDown  = _leftStickY  < -_analogDeadzone;
                bool leftLeft  = _leftStickX  < -_analogDeadzone;
                bool leftRight = _leftStickX  >  _analogDeadzone;
                bool rightUp   = _rightStickY >  _analogDeadzone;
                bool rightDown = _rightStickY < -_analogDeadzone;
                bool rightLeft = _rightStickX < -_analogDeadzone;
                bool rightRight= _rightStickX >  _analogDeadzone;

                // ------------------------------------------------------------------
                // Fire digital button events
                // ------------------------------------------------------------------
                for (int i = 0; i < _buttonStates.Length; i++)
                {
                    if (_buttonStates[i] != _prevButtonStates[i])
                        ButtonChanged?.Invoke((uint)i, _buttonStates[i]);
                }

                // Analog direction events
                bool prevLeftUp    = _prevLeftStickY >  _analogDeadzone;
                bool prevLeftDown  = _prevLeftStickY < -_analogDeadzone;
                bool prevLeftLeft  = _prevLeftStickX < -_analogDeadzone;
                bool prevLeftRight = _prevLeftStickX >  _analogDeadzone;
                bool prevRightUp   = _prevRightStickY >  _analogDeadzone;
                bool prevRightDown = _prevRightStickY < -_analogDeadzone;
                bool prevRightLeft = _prevRightStickX < -_analogDeadzone;
                bool prevRightRight= _prevRightStickX >  _analogDeadzone;

                if (leftUp    != prevLeftUp)    ButtonChanged?.Invoke(ANALOG_LEFT_UP,    leftUp);
                if (leftDown  != prevLeftDown)  ButtonChanged?.Invoke(ANALOG_LEFT_DOWN,  leftDown);
                if (leftLeft  != prevLeftLeft)  ButtonChanged?.Invoke(ANALOG_LEFT_LEFT,  leftLeft);
                if (leftRight != prevLeftRight) ButtonChanged?.Invoke(ANALOG_LEFT_RIGHT, leftRight);
                if (rightUp   != prevRightUp)   ButtonChanged?.Invoke(ANALOG_RIGHT_UP,   rightUp);
                if (rightDown != prevRightDown) ButtonChanged?.Invoke(ANALOG_RIGHT_DOWN, rightDown);
                if (rightLeft != prevRightLeft) ButtonChanged?.Invoke(ANALOG_RIGHT_LEFT, rightLeft);
                if (rightRight!= prevRightRight)ButtonChanged?.Invoke(ANALOG_RIGHT_RIGHT,rightRight);

                // Advance prev-frame stick values so edge detection fires correctly on release.
                _prevLeftStickX  = _leftStickX;
                _prevLeftStickY  = _leftStickY;
                _prevRightStickX = _rightStickX;
                _prevRightStickY = _rightStickY;
            }
            catch
            {
                _isConnected = false;
            }
        }

        // Prev-frame values needed for analog direction edge detection
        private short _prevLeftStickX, _prevLeftStickY, _prevRightStickX, _prevRightStickY;

        private static short ApplyDeadzone(short value, short deadzone)
        {
            if (value > -deadzone && value < deadzone) return 0;
            if (value == short.MinValue) return -short.MaxValue;
            return value;
        }

        // -------------------------------------------------------------------------
        // Public API
        // -------------------------------------------------------------------------

        /// <summary>
        /// Returns the state of a digital button (0-15) or an analog direction
        /// threshold (ANALOG_* constants 16-23).
        /// </summary>
        public bool GetButtonState(uint button)
        {
            if (button < (uint)_buttonStates.Length)
                return _buttonStates[button];

            // Analog direction thresholds
            return button switch
            {
                ANALOG_LEFT_UP    => _leftStickY  >  _analogDeadzone,
                ANALOG_LEFT_DOWN  => _leftStickY  < -_analogDeadzone,
                ANALOG_LEFT_LEFT  => _leftStickX  < -_analogDeadzone,
                ANALOG_LEFT_RIGHT => _leftStickX  >  _analogDeadzone,
                ANALOG_RIGHT_UP   => _rightStickY >  _analogDeadzone,
                ANALOG_RIGHT_DOWN => _rightStickY < -_analogDeadzone,
                ANALOG_RIGHT_LEFT => _rightStickX < -_analogDeadzone,
                ANALOG_RIGHT_RIGHT=> _rightStickX >  _analogDeadzone,
                _ => false
            };
        }

        /// <summary>
        /// Returns the raw analog axis value in the range -32768..32767.
        ///
        /// Parameters follow the libretro RETRO_DEVICE_ANALOG convention:
        ///   stickIndex — 0 = left stick, 1 = right stick
        ///   axisId     — 0 = X axis, 1 = Y axis
        ///
        /// IMPORTANT: Y values are returned in XInput convention (up = positive).
        /// The caller (OnInputState) must negate Y before passing to the core
        /// because libretro uses the opposite convention (up = negative).
        ///
        /// Returns 0 when the controller is disconnected or below deadzone.
        /// </summary>
        public short GetAnalogAxisValue(uint stickIndex, uint axisId)
        {
            if (!_isConnected) return 0;

            return (stickIndex, axisId) switch
            {
                (0, 0) => _leftStickX,
                (0, 1) => _leftStickY,
                (1, 0) => _rightStickX,
                (1, 1) => _rightStickY,
                _      => 0
            };
        }

        /// <summary>
        /// Returns left trigger (0) or right trigger (1) as a libretro axis value
        /// (0..32767).  Triggers have no negative range.
        /// </summary>
        public short GetTriggerValue(uint triggerIndex)
        {
            if (!_isConnected) return 0;
            byte raw = triggerIndex == 0 ? _leftTrigger : _rightTrigger;
            return (short)((raw / 255.0f) * 32767);
        }

        public bool IsConnected => _isConnected;

        /// <summary>
        /// When true the polling loop ignores stored input mappings and always
        /// fires raw physical button IDs (0-15). Used by PreferencesWindow while
        /// capturing new mappings so unmapped buttons still produce events.
        /// </summary>
        public bool RawMode { get; set; } = false;

        // Safety cap for the SDL rumble path. XInput vibration is level-based
        // and holds until changed, but SDL_Rumble* takes a duration, so a
        // "start" with no matching "stop" would otherwise buzz forever if a
        // core died mid-effect. Cores send an explicit 0 to stop, which cancels
        // this early; the cap is only the backstop.
        private const uint SdlRumbleDurationMs = 10_000;

        public void SetVibration(ushort leftSpeed, ushort rightSpeed)
        {
            if (!_isConnected) return;

            // Whatever the last poll actually read: a bound pad, an unbound
            // player's default pad, or null on the XInput path.
            string? deviceId = _activeDeviceId;
            if (!string.IsNullOrEmpty(deviceId))
            {
                // SDL handles must be touched on the SDL thread. Fire-and-forget
                // so the emulation thread never waits on it — that thread can
                // stall for many seconds during a hot-plug.
                try
                {
                    // Priority-first overload: BeginInvoke(DispatcherPriority, Delegate).
                    // The delegate-first overloads take a params object[], so
                    // passing the priority after the delegate would bind it as
                    // an *argument* to the callback instead of as a priority.
                    _sdlDispatcher?.BeginInvoke(
                        System.Windows.Threading.DispatcherPriority.Normal,
                        new Action(() =>
                        {
                            try
                            {
                                SdlJoystickHub.RumbleOnSdlThread(
                                    deviceId, leftSpeed, rightSpeed,
                                    (leftSpeed == 0 && rightSpeed == 0) ? 0 : SdlRumbleDurationMs);
                            }
                            catch { }
                        }));
                }
                catch { }
                return;
            }

            if (_xInputSetState == null) return;
            try
            {
                var vib = new XINPUT_VIBRATION { wLeftMotorSpeed = leftSpeed, wRightMotorSpeed = rightSpeed };
                lock (_xInputLock)
                {
                    _xInputSetState((uint)_xInputIndex, ref vib);
                }
            }
            catch { }
        }

        public void Dispose()
        {
            _pollTimer?.Dispose();
        }

        // GetLibretroButtonId moved to Services/LibretroInput.GetButtonId.

        private bool IsXboxButtonPressed(ushort wButtons, uint controllerButtonId) =>
            controllerButtonId switch
            {
                0  => (wButtons & XINPUT_GAMEPAD_B) != 0,
                1  => (wButtons & XINPUT_GAMEPAD_Y) != 0,
                2  => (wButtons & XINPUT_GAMEPAD_BACK) != 0,
                3  => (wButtons & XINPUT_GAMEPAD_START) != 0,
                4  => (wButtons & XINPUT_GAMEPAD_DPAD_UP) != 0,
                5  => (wButtons & XINPUT_GAMEPAD_DPAD_DOWN) != 0,
                6  => (wButtons & XINPUT_GAMEPAD_DPAD_LEFT) != 0,
                7  => (wButtons & XINPUT_GAMEPAD_DPAD_RIGHT) != 0,
                8  => (wButtons & XINPUT_GAMEPAD_A) != 0,
                9  => (wButtons & XINPUT_GAMEPAD_X) != 0,
                10 => (wButtons & XINPUT_GAMEPAD_LEFT_SHOULDER) != 0,
                11 => (wButtons & XINPUT_GAMEPAD_RIGHT_SHOULDER) != 0,
                12 => _leftTrigger  > 64,
                13 => _rightTrigger > 64,
                14 => (wButtons & XINPUT_GAMEPAD_LEFT_THUMB) != 0,
                15 => (wButtons & XINPUT_GAMEPAD_RIGHT_THUMB) != 0,
                _  => false
            };

        // ── SDL3 P/Invoke for controller name enumeration ────────────────────
        // SDL3 has a huge built-in controller database and handles USB, Bluetooth,
        // and Xbox wireless correctly — the right tool for getting real device names.
        // SDL3 changed from index-based to instance-ID-based joystick enumeration.

        private const string SDL3Dll = "SDL3.dll";
        private const uint SDL_INIT_JOYSTICK = 0x00000200u;
        private const uint SDL_INIT_GAMEPAD  = 0x00002000u;  // was SDL_INIT_GAMECONTROLLER

        // SDL3 returns a 1-byte C99 bool. .NET's DEFAULT marshalling for a bool
        // return is the 4-byte Win32 BOOL, which reads undefined upper bits of
        // EAX — so every bool-returning SDL entry point below is pinned to
        // UnmanagedType.U1. (SDL2 returned int here; SDL3 changed to bool.)
        [DllImport(SDL3Dll, CallingConvention = CallingConvention.Cdecl)]
        [return: MarshalAs(UnmanagedType.U1)]
        private static extern bool SDL_Init(uint flags);

        [DllImport(SDL3Dll, CallingConvention = CallingConvention.Cdecl)]
        private static extern uint SDL_WasInit(uint flags);

        // Joystick enumeration itself lives in SdlJoystickHub.EnumerateOnSdlThread,
        // shared with the --selftest-input harness.

        private static volatile bool _sdl3Available;

        private static void InitSdl3()
        {
            if (_sdl3Available) return;
            try
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                uint needed = SDL_INIT_JOYSTICK | SDL_INIT_GAMEPAD;
                if ((SDL_WasInit(needed) & needed) != needed)
                    SDL_Init(needed);
                _sdl3Available = true;
                sw.Stop();
                CtrlLog($"SDL3 InitSdl3 completed in {sw.ElapsedMilliseconds}ms (ready)");
            }
            catch (DllNotFoundException ex)
            {
                CtrlLog($"SDL3 init failed — DLL not found: {ex.Message}");
            }
            catch (Exception ex)
            {
                CtrlLog($"SDL3 init failed: {ex.GetType().Name}: {ex.Message}");
            }
        }

        // Dedicated SDL thread: SDL3 hot-plug requires WM_DEVICECHANGE on the
        // thread that called SDL_Init. We give SDL its own thread with its
        // own WPF dispatcher (= message loop), keeping the WPF UI dispatcher
        // free of any SDL cost. Init can take 10 s on some Windows systems
        // (Bluetooth / USB enumeration), but the UI never blocks.
        private static System.Windows.Threading.Dispatcher? _sdlDispatcher;
        private static readonly object _sdlThreadStartLock = new();
        private static bool _sdlThreadStarted;

        /// <summary>
        /// Spin up the dedicated SDL3 thread (with its own dispatcher /
        /// message loop), run SDL_Init on it, then leave the dispatcher
        /// pumping forever so SDL3 receives WM_DEVICECHANGE for hot-plug.
        /// Returns immediately; init runs in the background. Safe to call
        /// repeatedly — second + later calls no-op.
        /// </summary>
        public static void EnsureSdl3InitInBackground()
        {
            if (_sdl3Available || _sdlThreadStarted) return;
            lock (_sdlThreadStartLock)
            {
                if (_sdl3Available || _sdlThreadStarted) return;
                _sdlThreadStarted = true;

                var ready = new System.Threading.ManualResetEventSlim(false);
                var thread = new System.Threading.Thread(() =>
                {
                    try
                    {
                        _sdlDispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
                        ready.Set();              // dispatcher captured (instant)
                        InitSdl3();               // 10 s on slow machines; on THIS thread only

                        // Once SDL is up, run a periodic refresh of the device-name
                        // cache on THIS thread (not the UI thread). SDL_PumpEvents
                        // can stall for 10–20 seconds when a complex controller hot-plugs
                        // (e.g. Xbox Elite 2 fires 3 WM_DEVICECHANGE events and each
                        // takes ~18 s to process with Steam Input active). Doing it
                        // here keeps the UI thread free; the UI just reads _cachedDevices.
                        if (_sdl3Available)
                        {
                            // Initial snapshot so the cache isn't empty before the first tick.
                            try { RefreshDevicesCacheOnSdlThread(); } catch { }

                            var poll = new System.Windows.Threading.DispatcherTimer(
                                System.Windows.Threading.DispatcherPriority.Background)
                            {
                                Interval = TimeSpan.FromSeconds(1)
                            };
                            poll.Tick += (_, _) =>
                            {
                                try { RefreshDevicesCacheOnSdlThread(); } catch { }
                            };
                            poll.Start();
                            CtrlLog("SDL thread periodic device-cache refresh timer started (1 s)");

                            // Second, faster timer: reads live button/axis state
                            // for every open device (once SDL3 is up, every player
                            // reads through it) and publishes a snapshot set the
                            // per-player poll threads read lock-free.
                            //
                            // Runs at Normal priority, above the Background
                            // enumeration timer above — a late name refresh is
                            // cosmetic, late input is not. Both share this thread,
                            // so a 10–20 s hot-plug stall in SDL_PumpEvents pauses
                            // this timer too; that freezes the last snapshot rather
                            // than blocking any player's 60 Hz poll timer.
                            var statePoll = new System.Windows.Threading.DispatcherTimer(
                                System.Windows.Threading.DispatcherPriority.Normal)
                            {
                                Interval = TimeSpan.FromMilliseconds(16) // ~60 Hz
                            };
                            statePoll.Tick += (_, _) =>
                            {
                                try { SdlJoystickHub.PollOnSdlThread(); } catch { }
                            };
                            statePoll.Start();
                            CtrlLog("SDL thread joystick state poll timer started (16 ms)");
                        }

                        System.Windows.Threading.Dispatcher.Run(); // pump WM_DEVICECHANGE + run the timer
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Trace.WriteLine($"[SDL thread] exited with {ex}");
                        CtrlLog($"SDL thread exited with: {ex.GetType().Name}: {ex.Message}");
                        ready.Set();
                    }
                })
                {
                    IsBackground = true,
                    Name = "SDL3 hot-plug dispatcher",
                };
                thread.SetApartmentState(System.Threading.ApartmentState.STA);
                thread.Start();
                ready.Wait();                     // wait only for dispatcher capture, not SDL_Init
            }
        }

        // Thread-safe cache of the most recent SDL device name list, refreshed
        // on the SDL thread itself by the periodic timer above. UI thread reads
        // this cache via GetConnectedControllers — instant, no Invoke, no block.
        private static readonly object _cachedDevicesLock = new();
        private static List<string> _cachedDevices = new();
        private static List<ControllerDevice> _cachedDeviceRecords = new();
        private static DateTime _cachedDevicesAt = DateTime.MinValue;

        /// <summary>
        /// One connected controller, as offered to the user in Preferences →
        /// Input and as persisted in InputConfiguration.ControllerDeviceId.
        ///
        /// <see cref="Id"/> is the stable binding key ("name#occurrence").
        /// <see cref="DisplayName"/> is what the dropdown shows — suffixed
        /// "(2)", "(3)" … when several identical pads are attached, so two
        /// units of the same model are distinguishable. A bug report of exactly
        /// that case ("Retrolink SNES controller" listed twice, no way to tell
        /// them apart) is what prompted the suffix.
        /// </summary>
        public sealed class ControllerDevice
        {
            public string Id          { get; init; } = "";
            public string Name        { get; init; } = "";
            public string DisplayName { get; init; } = "";
        }

        /// <summary>
        /// Assigns each enumerated device its stable id and a display name that
        /// disambiguates duplicate models by occurrence: the second "Retrolink
        /// SNES controller" is "Retrolink SNES controller#1", shown as
        /// "Retrolink SNES controller (2)". Pure; the self-test calls it too.
        /// </summary>
        internal static List<ControllerDevice> BuildDeviceRecords(IReadOnlyList<(uint InstanceId, string Name)> raw)
        {
            var records = new List<ControllerDevice>(raw.Count);
            var seen    = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var (_, name) in raw)
            {
                seen.TryGetValue(name, out int n);
                seen[name] = n + 1;
                records.Add(new ControllerDevice
                {
                    Id          = SdlJoystickHub.MakeDeviceId(name, n),
                    Name        = name,
                    DisplayName = n == 0 ? name : $"{name} ({n + 1})",
                });
            }
            return records;
        }

        /// <summary>
        /// Runs ON the SDL thread (inside the periodic DispatcherTimer). Pumps
        /// WM_DEVICECHANGE events, enumerates joysticks, and updates the cache.
        /// Slow pumps (10–20 s for Elite 2 + Steam Input) stay on this thread;
        /// the UI thread never sees them.
        /// </summary>
        private static void RefreshDevicesCacheOnSdlThread()
        {
            var raw     = EnumerateOnSdlThread();
            var records = BuildDeviceRecords(raw);

            // Open/close SDL handles to match what is attached, then read this
            // tick's state. Both must happen on this thread — see SdlJoystickHub.
            try { SdlJoystickHub.ReconcileOnSdlThread(raw); }
            catch (Exception ex) { CtrlLog($"SdlJoystickHub reconcile THREW: {ex.GetType().Name}: {ex.Message}"); }

            var fresh = records.Select(r => r.DisplayName).ToList();
            lock (_cachedDevicesLock)
            {
                _cachedDevices       = fresh;
                _cachedDeviceRecords = records;
                _cachedDevicesAt = DateTime.UtcNow;
            }
        }

        /// <summary>
        /// True once SDL3 has finished initializing on the dedicated thread.
        /// While false, enumeration falls back to XInput (instant, generic
        /// names). Once true, callers marshal SDL calls to <see cref="_sdlDispatcher"/>.
        /// </summary>
        public static bool IsSdl3Ready => _sdl3Available;

        /// <summary>
        /// Cleanly shut down the SDL3 dispatcher thread on app exit so it
        /// isn't terminated abruptly mid-message-pump (which can leave HID
        /// hidden-window handles dangling). Safe to call from app shutdown.
        /// </summary>
        public static void ShutdownSdl3Thread()
        {
            // Release SDL joystick handles on the thread that opened them,
            // before the dispatcher stops. Bounded wait: that thread may be
            // mid-stall inside a hot-plug pump, and app shutdown must not hang
            // on it — leaking the handles to process exit beats a hung close.
            try
            {
                _sdlDispatcher?.Invoke(
                    () => { try { SdlJoystickHub.ShutdownOnSdlThread(); } catch { } },
                    System.Windows.Threading.DispatcherPriority.Send,
                    System.Threading.CancellationToken.None,
                    TimeSpan.FromSeconds(2));
            }
            catch { }

            try { _sdlDispatcher?.InvokeShutdown(); } catch { }
        }

        /// <summary>
        /// Returns a display name for each connected controller.
        /// Uses SDL3's controller database for real names (Xbox, DualSense, Logitech, etc.)
        /// across USB, Bluetooth and Xbox wireless. Falls back to XInput slot count
        /// with generic labels if SDL3.dll is not present.
        /// </summary>
        // Dedicated controller-diagnostic log file at a hardcoded path next to
        // the running exe. Direct File.AppendAllText — no TraceListener
        // indirection, nothing to misconfigure or fail silently.
        private static readonly string _ctrlDiagLogPath =
            System.IO.Path.Combine(AppContext.BaseDirectory, "controller-diag.log");
        private static readonly object _ctrlDiagLogLock = new();

        // De-dupes the unknown-button-name diagnostic (logged once per
        // console+name pair, not once per poll tick at 60Hz).
        private static readonly System.Collections.Generic.HashSet<string> _unknownButtonNamesLogged = new();
        // internal so SdlJoystickHub logs to the same controller-diag.log — one
        // file to ask a bug reporter for, covering both the XInput and the SDL
        // read paths.
        internal static void CtrlLog(string msg)
        {
            try
            {
                lock (_ctrlDiagLogLock)
                {
                    LogRotation.RotateIfLarge(_ctrlDiagLogPath);
                    System.IO.File.AppendAllText(_ctrlDiagLogPath,
                        $"{DateTime.Now:HH:mm:ss.fff} {msg}{Environment.NewLine}");
                }
            }
            catch { /* never throw from logging */ }
        }

        public static List<string> GetConnectedControllers()
        {
            // SDL3 is up: return the cache that the SDL thread is keeping fresh
            // (refresh timer ticks every 1 s on that thread). This is a copy of
            // a small list under a tiny lock — instant, never blocks the UI even
            // when SDL_PumpEvents is mid-stall during a hot-plug event.
            if (_sdl3Available)
            {
                lock (_cachedDevicesLock)
                {
                    return new List<string>(_cachedDevices);
                }
            }
            // SDL not initialised yet: fall back to a synchronous XInput poll.
            // Generic "Controller N" names, valid until SDL warms up and the
            // next 1-second cache refresh upgrades them to friendly names.
            return EnumerateXInputFallback();
        }

        /// <summary>
        /// Connected controllers with their stable binding ids — the list
        /// Preferences → Input offers, and the ids it persists into
        /// InputConfiguration.ControllerDeviceId.
        ///
        /// Empty while SDL3 is still warming up (or if SDL3.dll is absent), in
        /// which case device binding is unavailable and polling stays on the
        /// XInput-slot path. Never blocks.
        /// </summary>
        public static List<ControllerDevice> GetConnectedControllerDevices()
        {
            if (!_sdl3Available) return new List<ControllerDevice>();
            lock (_cachedDevicesLock)
            {
                return new List<ControllerDevice>(_cachedDeviceRecords);
            }
        }

        // Returns (SDL instance id, product name) in SDL enumeration order — see
        // SdlJoystickHub.EnumerateOnSdlThread. Empty until SDL3 is up.
        private static List<(uint InstanceId, string Name)> EnumerateOnSdlThread()
            => _sdl3Available
                ? SdlJoystickHub.EnumerateOnSdlThread()
                : new List<(uint InstanceId, string Name)>();

        // XInput-only fallback. Used until the SDL thread finishes initializing
        // (or if SDL is unavailable). Returns generic names because XInput
        // doesn't expose device-specific friendly names.
        /// <summary>
        /// Recognises a name minted by <see cref="EnumerateXInputFallback"/>
        /// ("Controller 1".."Controller 4") and yields the XInput slot it stands
        /// for.
        ///
        /// Those names reach the device dropdown only while SDL3 has not warmed
        /// up, or is absent — and they can NEVER be resolved to a device id.
        /// Names and ids come from the same _sdl3Available gate, so by the time
        /// ids exist these placeholders have already been replaced by real
        /// product names; holding the pick and retrying the lookup later just
        /// repeats a lookup that cannot succeed. A selection made against one
        /// has to be honoured as what it literally means — an XInput slot —
        /// or it is silently thrown away.
        ///
        /// A real SDL device can share this shape (EnumerateOnSdlThread falls
        /// back to "Controller {i+1}" when a name can't be read), but such a
        /// device HAS an id, so the caller resolves it before ever asking here.
        /// </summary>
        public static bool TryParseFallbackDeviceName(string displayName, out int slot)
        {
            slot = -1;
            const string prefix = "Controller ";
            if (string.IsNullOrEmpty(displayName)) return false;
            if (!displayName.StartsWith(prefix, StringComparison.Ordinal)) return false;
            if (!int.TryParse(displayName.AsSpan(prefix.Length), out int n)) return false;
            if (n < 1 || n > 4) return false;
            slot = n - 1;
            return true;
        }

        private static List<string> EnumerateXInputFallback()
        {
            var result = new List<string>();
            if (!_xInputInitialized || _xInputGetState == null)
                return result;

            var sw = System.Diagnostics.Stopwatch.StartNew();
            for (uint slot = 0; slot < 4; slot++)
            {
                try
                {
                    uint code;
                    lock (_xInputLock)
                    {
                        code = _xInputGetState(slot, out XINPUT_STATE _);
                    }
                    if (code != 0) continue;
                    result.Add($"Controller {slot + 1}");
                }
                catch { }
            }
            sw.Stop();
            if (sw.ElapsedMilliseconds > 25)
                CtrlLog($"EnumerateXInputFallback took {sw.ElapsedMilliseconds}ms count={result.Count} — XInput lock contention?");
            return result;
        }
    }
}
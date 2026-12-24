# NovaSonics Technical Architecture

**NovaSonics** is a .NET 10 WPF tray application for the **SteelSeries Arctis Nova 7** family. It uses Windows Core Audio (`NAudio.Wasapi 3.3`, MMDevice, IPolicyConfig and AudioPolicyConfig WinRT) for session and endpoint control, and USB HID (`HidSharp 2.6`) for the transceiver. See the [December 2026 audit](AUDIT_2026-12-24.md) for measurements and verification limits.

---

## 1. High-Level System Overview & Data Flow

```mermaid
flowchart TD
    subgraph Hardware["USB Hardware & OS Audio Subsystem"]
        Dongle["SteelSeries Nova 7 USB-C Dongle\nVID: 0x1038 | PIDs: 0x2202..0x22A7"]
        WASAPI["Windows Core Audio (WASAPI / MMDevice)\nPer-App AudioSessionControl2 & Endpoints"]
        Policy["Undocumented COM PolicyConfigClient\nCLSID: 870af99c-171d-4f9e-af0d-e63df40c2bc9"]
        WinRT["Windows Media AudioPolicyConfig (WinRT / COM)\nIAudioPolicyConfigFactory Pure Native Interop"]
    end

    subgraph Services["Core Services Layer (NovaSonics.Services)"]
        HID["ArctisNova7Device\n• Command Stream (MI_03 / 0xFFC0)\n• Interrupt Stream (MI_05 / 0xFF00)\n• Coalesced Volatile Writes (60ms / 35ms spacing) + Debounced 0x09 Commit\n• Shared SystemPowerMonitor S3/S0ix Settle (2.5s)"]
        Mixer["WasapiSessionMixer\n• Incremental Session Reconciliation (GetSessionInstanceIdentifier)\n• Non-Destructive ChatMix Attenuation Multiplier\n• Cached Endpoint Meters & Active-Only Peak Polling (33ms / Paused in Tray)\n• Deferred Tray UI Sync & 15s Tray Backoff (Event-Driven + Safety Net)\n• SessionEventClient OnStateChanged & OnSessionDisconnected"]
        Switch["DeviceSwitchService\n• MMDeviceNotificationClient Topology Watcher (MTA)\n• 300ms Coalescing Debounce + 10s Watchdog\n• Wireless Power-State Aware Priority Fallback\n• Shared SystemPowerMonitor Settle (2.5s) & Registry Sanitizer"]
        Router["AudioRoutingService & AudioPolicyConfigInterop\n• Ordered FIFO Routing Queue + Validated MMDevice IDs\n• Synchronized Native WinRT Interop\n• Linked Master Changes and Mixer Reset"]
        Config["ConfigService\n• System.Threading.Lock SyncRoot & Source-Gen JSON\n• Shared Save Timer (150ms, 1150ms for Mixer) + Atomic .tmp Swap\n• %APPDATA%\\NovaSonics\\config.json"]
        Updater["UpdateService\n• Dual-Mode (Installed/Portable) GitHub Release Updater\n• HTTPS Origin + SHA256SUMS.txt Verification & Obsolete DLL Pruning\n• Isolated Per-Run Temp Scripts + .NET 10 Runtime Prerequisite Check"]
    end

    subgraph ViewModels["MVVM Presentation Layer (NovaSonics.ViewModels)"]
        MainVM["MainViewModel\n• Navigation & Header Telemetry\n• Active Mixer Tab and Window Visibility (SetUiActive)"]
        MixerVM["MixerViewModel\n• Master/Game/Chat/Media/Mic Faders\n• Authentic Hardware Mic Card & Session Drag-Drop"]
        DeviceVM["DeviceManagerViewModel\n• Output/Input Priority Ordering & Offline Memory\n• Volume Mixer Cache Cleanup (PropertyStore + WinRT Reset)"]
        EqVM["EqualizerViewModel\n• Persisted Profile Slots (Game, Media, Voice, Custom) + Named Custom Presets\n• Gen 2 Hardware EQ Targets (2.4 GHz, Bluetooth, Mic) & AutoEQ .txt Import\n• Real-Time Volatile 0x33 Write & Debounced EEPROM Commit"]
        HwVM["HardwareViewModel\n• Sidetone, Mic Gain, Sleep Timer, LEDs & Read-Only BT Telemetry\n• Customizable Global Hotkeys, Per-Device Volume & Switch Feedback\n• In-App One-Click GitHub Release Updater"]
    end

    subgraph UI["WPF Views & Win32 Shell Integration"]
        Window["MainWindow + HwndSource Hook\n• Customizable Global Hotkeys (Incl. Mic Mute) & Dynamic Tray Quick Menu\n• Window Visibility and Battery Icon"]
        Views["Tab Views\n• MixerView (Authentic Hardware Mic Card)\n• DeviceManagerView (Priority & Status Badges)\n• EqualizerView (Hardware DAC Profile Slots & 10-Band Sliders)\n• HardwareView (Headset Flash Config, Updates & Battery Gauge)"]
        Crash["App.xaml.cs Global Fault Tolerance\n• Rolling 1 MB %APPDATA%\\NovaSonics\\crash.log\n• DispatcherUnhandledException & UnobservedTaskException"]
    end

    Dongle <-->|"65-byte HID Reports\nOpcodes 0xB0, 0x20, 0xA0, 0x33..0xAE, 0x09"| HID
    WASAPI <-->|"IAudioSessionControl2\nISimpleAudioVolume\nIAudioMeterInformation"| Mixer
    WASAPI -->|"MMDeviceNotificationClient (300ms Debounce)\nDeviceStateChanged / Added / Removed"| Switch
    Switch -->|"SetDefaultEndpoint(id, eRole)"| Policy
    Router -->|"SetPersistedApplicationAudioEndpoint (vtable slot 25)"| WinRT

    HID -->|"StatusUpdated / ChatMixChanged\nPowerStateChanged"| MainVM
    HID -->|"PowerStateChanged (Wireless Online/Offline)"| Switch
    HID <-->|"Hardware Settings & Sidetone/Gain"| HwVM
    HID <-->|"Hardware DAC EQ (0x33 + Debounced 0x09)"| EqVM

    Mixer <-->|"AppSessionModel Lists & Cached Peak Levels"| MixerVM
    Switch <-->|"PlaybackDevices / CaptureDevices"| DeviceVM
    Switch <-->|"Per-Channel Device Lists"| MixerVM
    Router <-->|"RouteAppsToDevice"| MixerVM
    Updater <-->|"CheckForUpdate / DownloadAndApply"| HwVM

    Config <--> MainVM
    Config <--> Mixer
    Config <--> Switch
    Config <--> EqVM
    Config <--> HwVM

    MainVM --> Window
    MixerVM & DeviceVM & EqVM & HwVM --> Views
```

---

## 2. Hardened Service, ViewModel & Interop Breakdown

### 2.1 Core Services (`NovaSonics/Services/`)

#### 1. `ArctisNova7Device.cs` (USB HID Hardware Driver & Flash Wear Protection)
Manages low-level, lock-synchronized (`_ioLock`) USB HID communication with the SteelSeries Arctis Nova 7 wireless transceiver via `HidSharp`.
* **Dual-Interface Discovery (`EnsureConnected`)**:
  * Enumerates all HID devices matching Vendor ID `0x1038` and supported Nova 7 Product IDs (`SupportedPids`), falling back to product name matching (`"Arctis Nova 7"`).
  * **Command interface (`_commandStream`)**: Requires 65-byte input and output reports. Matches usage page `0xFFC0` or a suitable `mi_03` path. `ReadCommandResponse` respects the actual report length and checks the response opcode.
  * **Interrupt interface (`_syncStream`)**: Uses a separate path with usage page `0xFF00`, `mi_05` or `col02` for dial, battery, mute and power events.
* **EEPROM Flash Wear Protection (`0x09` Decoupling & Write Coalescing)**:
  * Register modifications (Hardware Mic Volume `0x37`, Sidetone `0x39`, Volume Limiter `0x3A`, Auto-Shutoff `0xA3`, Mic Mute LED `0xAE`, 10-Band EQ `0x33`) are coalesced in a `60ms` latest-value-wins queue and sent with `35ms` firmware command spacing directly into the headset's volatile RAM.
  * `HeadsetWriteQueue` owns one timer and serializes automatic writes, explicit saves and shutdown. It keeps the latest write per opcode and EQ target. Superseded, cancelled and failed writes return `false`. Its queue lock is released during HID I/O.
  * A successful volatile write schedules `0x09` after 2500 ms of inactivity. `CommitToFlashAsync()` can drain and commit immediately. A failed commit leaves changes available for retry. `SendPackets` uses monotonic time for the 35 ms command interval and the 1500 ms post-flash lockout plus 100 ms margin.
  * Shutdown stops accepting edits and requests a final flush with a 1200 ms cancellation budget. Late timers and manual saves cannot start another write after shutdown begins. A blocking driver call can take longer. Suspend and disconnect interrupt command spacing waits and invalidate outstanding results, including the final flush.
* **Sleep/Wake & USB Disconnect Resilience**:
  * Shares a singleton `SystemPowerMonitor` (Win32 `PowrProf.dll!PowerRegisterSuspendResumeNotification` + `SystemEvents.PowerModeChanged`) with `DeviceSwitchService` to detect both Modern Standby (`S0ix`) and legacy S3 sleep/resume, guarded by a resume generation counter against rapid S0ix wake/suspend bounces.
  * On Suspend: Sets `_isSuspended = true`, cancels any pending `0x09` flash commit timer, and closes all HID streams cleanly so USB hubs suspend without wedging the dongle.
  * On Resume: Waits `2500ms` for USB root hubs to settle, re-opens fresh HID streams, and performs a single `0xB0` status read.
  * Immediately tears down broken HID handles on `IOException`/`ObjectDisposedException` or 2 consecutive command timeouts, and yields `_commandStream` cleanly whenever `SteelSeriesEngine` is running.
* **Passive-First Sync & Firmware Command Pacing**:
  * Relies primarily on `_syncStream` (`0xFF00`) configured with `ReadTimeout = Timeout.Infinite` for zero-exception blocking overlapped HID reads (`0xB9` power, `0xB7` battery, `0xBB` charging, `0x45` ChatMix, `0x52` physical mic mute toggle where `payload[3] = micEnabled`, plus passive setting syncs) and `HidSharp.DeviceList.Local.Changed` / `WM_DEVICECHANGE` for instant USB arrival/removal. `CloseStreams()`/`CloseSyncStreamOnly()` immediately aborts any blocked read via `WinHidStream`'s `_closeEventHandle`, and `_syncWakeEvent` parks the reader at 0 Hz while suspended or unplugged.
  * Parses `0xB0` byte `8` (`bt_power_default`: `0=Off`, `1=On`), byte `9` (`bt_call_default`: `0=Do nothing`, `1=-12 dB`, `2=Mute game`) as read-only Bluetooth telemetry (write opcodes remain unverified), and byte `10` (`mic_mute`) into `HeadsetStatusModel.IsHardwareMicMuted` consistently with `0x52`.
  * Exposes `HeadsetStatusModel.IsGen2PeqSupported` (`!LegacyBatteryScalePids.Contains(_activePid)`) and supports per-target coalesced Gen 2 PEQ writes (`0x00` 2.4 GHz, `0x01` Bluetooth, `0x02` Microphone using Low Shelf `4` / Peaking `1` / High Shelf `5` filter types) with the same 60ms coalescing and 2.5s debounced `0x09` EEPROM commit.
  * The initial `0xB0` establishes power state without announcing a new connection. `_powerLock` deduplicates status and interrupt reports independently of `_ioLock`. `SendPackets` chooses the EQ protocol under `_ioLock` using the active receiver's PID.
  * With an interrupt stream, status polling uses `10s` online / `15s` offline (`10s` while unpaired or pairing). Allow `1500ms` for the connection to settle before `0x20`/`0xA0` readback. Connecting alone triggers no mic or flash writes. `HardwareViewModel` can restore saved positive mic gain when the online headset reports zero.

#### 2. `WasapiSessionMixer.cs` (Per-App WASAPI Mixer)
Replaces virtual audio cables by dynamically attenuating individual Windows WASAPI audio sessions (`AudioSessionControl`) on the active default render endpoint and secondary devices.
* **Channel Virtualization**:
  * Playback apps can follow `Master`, `Game`, `Chat` or `Media`. `Mic` controls the capture endpoint. Explicit assignments take precedence over process categories.
  * Default categorization heuristics assign voice clients (`discord`, `ts3client_win64`, `teamspeak`, `mumble`, `slack`, `teams`, `zoom`, `skype`) to `Chat`, dedicated media players (`spotify`, `vlc`, `mpv`, `mpc-hc64`, `foobar2000`, `musicbee`, `tidal`, `deezer`, `aimp`, `plexamp`, `audacity`) to `Media`, and games, browsers, and general apps to `Game`.
  * `RefreshSessions` serializes timer, device, route and import requests. Overlapping requests schedule another pass. `RefreshTargets` combines Windows role notifications over 150 ms. Render notifications for Console or Multimedia refresh the live multimedia output. A capture-only pass checks the first available capture role (Multimedia, Console, Communications) and skips playback enumeration.
  * `RefreshRenderEndpoint` and `RefreshCaptureEndpoint` update their own bindings independently. A playback change leaves an unchanged microphone alone. Failed session managers trigger a fresh binding even if the device ID survives. Render callbacks carry the endpoint generation so retired devices cannot update the new binding.
* **Non-Destructive ChatMix Attenuation Formula**:
  * Base channel volumes (`GameVolume`, `MediaVolume`, `ChatVolume`) are preserved intact when the ChatMix wheel moves.
  * Given `ChatMixBalance` $B \in [-1.0, +1.0]$:
    $$\text{gameAtten} = B > 0 ? \text{Clamp}(1.0 - B, 0, 1) : 1.0$$
    $$\text{chatAtten} = B < 0 ? \text{Clamp}(1.0 + B, 0, 1) : 1.0$$
  * `GetSessionLevels` computes one set of levels per pass. Master mute silences every channel. Master sessions use a scalar of 1 because the endpoint already applies Master volume. Effective volume for the remaining channels:
    * `Game`: $\text{GameMuted} ? 0 : \text{Clamp}(\text{GameVolume} \times \text{gameAtten}, 0, 1)$
    * `Media`: $\text{MediaMuted} ? 0 : \text{Clamp}(\text{MediaVolume} \times \text{gameAtten}, 0, 1)$
    * `Chat`: $\text{ChatMuted} ? 0 : \text{Clamp}(\text{ChatVolume} \times \text{chatAtten}, 0, 1)$
* **Incremental Session Reconciliation & `SessionEventClient`**:
  * `RefreshSessions()` reconciles WASAPI sessions incrementally by stable identity (`AudioSessionControl.GetSessionInstanceIdentifier`, with deterministic device/PID/SystemSounds fallback), retaining unchanged `TrackedSession` instances, their `SessionEventClient` registrations, and cached process metadata without redundant `Process.GetProcessById` lookups or COM teardown/re-registration churn. Only removed or expired sessions are disposed (preserving `GC.SuppressFinalize(Session)`).
  * `ApplyVolumes()` updates active and paused sessions. It skips scalar writes within 0.001 of the target and skips unchanged mute states.
  * Discovery takes a snapshot under `_sessionLock`, resolves process names and icons outside the lock and checks the endpoint generation and assignment revision before publishing. The unchanged path reuses the tracked session index. `ProcessRouteCache` tracks PID, process name and target across session recreation. It drops absent processes and invalidates routes on rebind, global reset or return to linked mode. The worker queues at most one route per process name per pass.
  * Each session registers an `IAudioSessionEventsHandler` (`SessionEventClient`) that tracks live `IsActive` state on `OnStateChanged` (re-applying volumes on `Active` and scheduling refresh on `Expired`/`OnSessionDisconnected`).
* **Tray backoff (`SetActive(false)`) and cached peak metering**:
  * In `PollPeaks()` (30 FPS while Mixer tab is visible), `AudioMeterInformation` references for `_defaultRenderDevice` and `_defaultCaptureDevice` are cached on bind/rebind (invalidating cleanly on error) and inactive/paused or `Master`-channel sessions are skipped.
  * Visible session snapshots are diffed before dispatching `Dispatcher.BeginInvoke`; when hidden in the tray or on another tab (`!_isActive`), UI dispatches are skipped completely, the 33ms `_peakTimer` is paused, peak properties are zeroed, and the safety-net `_sessionRefreshTimer` backs off from `1000ms` to `15000ms` (while `OnSessionCreated`, `OnSessionDisconnected`, and `OnStateChanged` stay event-driven). Restoring the Mixer performs a single pending UI sync.
* **Unmanaged GDI Leak Prevention & Process Pruning**:
  * Executable icons are converted to frozen `BitmapSource` objects outside `_sessionLock`. `Icon` owns the native handle. Each pass removes metadata for absent process names.
  * Processes listed in `default_app_categories.json`'s `"exclusions"` array (plus `audiodg`, `novasonics`, `steelseriessonar`) are filtered out; terminated processes and inactive transient console sessions (`cmd`, `powershell`, `conhost`, `wt`) are pruned cleanly, and `_inactiveSinceTracker` is pruned on every refresh.
  * Friendly name resolution strips raw executable paths and Win32 DLL resource strings (`@%SystemRoot%...`), resolving clean process titles (e.g., `cmd` $\rightarrow$ `"Command Prompt"`, `explorer` $\rightarrow$ `"Windows Explorer"`).

#### 3. `DeviceSwitchService.cs` (Endpoint Priority & Topology Engine)
Uses NAudio 3's `MMDeviceNotificationClient` (source-generated COM via `ComWrappers`) to monitor Windows audio endpoint topology changes and enforce user-defined priority lists.
* **Synchronous `RefreshDevices()` Architecture**:
  * `_topologyLock` orders enumeration, known online IDs, role changes and capture pairing. `RefreshDevices` returns the sorted list synchronously to background callers. UI collection changes are dispatched separately. `MainViewModel.StartServices` discovers Windows outputs before starting HID, then checks startup priority with the initial wireless state.
* **300ms Coalescing Debounce Timer**:
  * Windows audio endpoint notifications (`OnDeviceStateChanged`, `OnDeviceAdded`, `OnDeviceRemoved`) often arrive in bursts of 5–15 events. Rapid events are coalesced into a single 300ms debounce timer (`_topologyDebounceTimer`), eliminating thread contention and race conditions.
* **Smart Priority Auto-Switching vs. Manual Defaults**:
  * `PlaybackPriority` seeds `KnownOnlineIds` on the first scan, including an empty one. Additional picker scans update `OnlinePlaybackIds` without consuming arrival events. Completing a priority pass leaves any failed target eligible for retry.
  * Successful Next/Previous actions protect the selected output during forced priority checks. Direct selection clears that override. A newly arrived top or current output, or an unranked current output (`PriorityOrder == 999`), can still trigger promotion. A successful manual switch invalidates delayed headset work and clears pending retries.
  * `OnDefaultDeviceChanged` queues work. `ProcessExternalDefault` checks whether the notification still represents the Windows default before updating preferences. A communications-only capture notification cannot replace the multimedia microphone.
  * **Switch** in Devices and the Mixer’s Master picker both call `MixerViewModel.SwitchMasterDeviceAsync` and preserve priority order. The device list highlights the active `IsDefault` row. `AudioDeviceModel.DisplayName` and `DisplayDetail` format the rows; matching and persistence still use the original `Name` and `Id`.
  * **Make default and move to top** promotes an online output to index 0 of `PriorityDevices`, schedules a save and requests a background role switch via `IPolicyConfig` (`eConsole`, `eMultimedia`, `eCommunications`).
  * Moving a device up/down or drag-reordering in `DeviceManagerViewModel` (`MoveUp`, `MoveDown`, `ReorderPriorityDevice`) updates `PriorityOrder` across all device collections; if `AutoSwitchEnabled` is active and the top available (online and non-excluded) device is not currently active, NovaSonics automatically switches Windows default playback to that device immediately.
* **Wireless Power-State Integration & Channel Follow**:
  * The Nova 7 USB dongle remains present in Windows even when the headset is turned off. `DeviceSwitchService` correlates Windows device availability with the headset's physical wireless power state (`PowerStateChanged`).
  * With `AutoSwitchEnabled`, the headset can take over when its priority warrants it. Power-off fallback requires `AutoSwitchEnabled` and either `AutoSwitchAtBoot` or `AutoSwitchOnPowerOff`. The fallback is the highest-ranked eligible output if the current one is unavailable.
  * Windows output changes and missing capture recovery still pair microphones when playback auto-switching is disabled. Pairing uses the headset mic for Nova and the preferred or first available non-Nova mic for other outputs. Temporary substitutes preserve a saved desktop preference. Explicit microphone changes are persisted after the Windows role changes succeed.
* **Pure MTA COM Isolation & Background Topology Watchdog**:
  * Registers `IMMNotificationClient` on an MTA ThreadPool thread and creates apartment-local `MMDeviceEnumerator` instances per operation, eliminating STA/MTA COM marshaling stalls while hidden in the system tray.
  * Supplements `IMMNotificationClient` and `WM_DEVICECHANGE` with a lightweight `10s` MTA watchdog that detects missed endpoint arrivals/removals (e.g., after Modern Standby S0ix or `AudioSrv` restarts) and automatically refreshes notification registration.
  * Keeps simultaneously active endpoint IDs distinct even with identical names. Offline aliases can be merged by normalized name or hardware profile (Bluetooth MAC and service GUID, or a non-base container ID and form factor). The watchdog compares sets of active IDs.
  * Retries failed switches during Bluetooth A2DP / HDMI activation (up to three retries at `1200ms`). A `1500ms` post-connect verification checks the power generation and manual override before correcting a Windows default change.
* **Per-Device Master Volume Memory & Durable Channel Routing**:
  * `DeviceMasterVolumes` uses normalized device names. `RefreshRenderEndpoint` recalls the new output's volume before subscribing to callbacks. `RestoreMasterVolume` queues a device-specific request that the audio worker checks against its current binding. Tray activation uses `_pollingLock`, so neither operation waits for enumeration on the UI thread. Identically named outputs still share a volume entry.
  * `HealChannelDeviceGuids` prefers a saved ID. A single matching normalized name or alias can repair a missing ID. Temporary picker fallbacks keep the saved preference. On every confirmed NovaSonics Master switch, `ApplyPlaybackSwitch` moves empty, unavailable and previous-Master routes. Independent active routes and an explicit unlink survive the switch.
* **Sleep/Wake Suppression**:
  * Uses `SystemPowerMonitor` (`PowerRegisterSuspendResumeNotification` + `PowerModeChanged`) to suppress switching during S3 and Modern Standby `S0ix` suspend, then re-registers `IMMNotificationClient` and re-evaluates priority after a `2500ms` wake settle delay.
* **Registry PropertyStore Sanitizer & Application Unpinning (`PurgeStalePropertyStoreKeys`)**:
  * **Clean Windows mixer…** examines `HKCU\Software\Microsoft\Internet Explorer\LowRegistry\Audio\PolicyConfig\PropertyStore`. Removal matches `root#media` entries confirmed via `HKLM\SYSTEM\CurrentControlSet\Enum\ROOT\MEDIA` as SteelSeries Sonar or an uninstalled orphan (never active unrelated virtual devices), and absent numeric version directories under the user's existing local Discord installation across both Win32 and NT `\Device\HarddiskVolumeN\` paths.
  * While linked, `MixerViewModel` resets Windows per-app routes on first confirmed Master binding and each subsequent live Master change. `_lastLiveMasterId` prevents repeat resets on unchanged notifications and ignores unconfirmed picker fallbacks. Explicit re-linking, importing a split-to-linked change and **Clean Windows mixer…** also request a global reset.

#### 4. `AudioRoutingService.cs` & `AudioPolicyConfigInterop.cs` (WinRT Routing)
In split mode `ChannelRoutes` resolves the playback endpoint for each process. It checks the render cache against `OnlinePlaybackIds` because Windows can report a powered-off receiver as active. Apps temporarily follow Master while their saved output is unavailable. A confirmed NovaSonics Master switch can replace that saved route as described above.
* **100% Native COM / WinRT Interop**: Replaces all external helper binaries with direct Windows Runtime activation of `Windows.Media.Internal.AudioPolicyConfig` via `combase.dll!RoGetActivationFactory`.
* **Ordered queue**: `AudioRoutingService` executes route and reset requests in FIFO order. `FlushAsync` waits for earlier requests. Disposal drops pending work and releases waiters. `AudioPolicyConfigInterop` serializes the COM calls under `_syncLock`.
* **Multi-Build Compatibility**: Automatically resolves `IAudioPolicyConfigFactory` across Windows 10 and Windows 11 builds (`ab3d4648-e242-459f-b02f-541c70306324`, `2a59116d-6c4f-45e0-a74f-707e3fef9258`, `a668fb11-7e5a-40e2-830d-6835b39b8798`).
* **VTable Layout**:
  * **Slot 25**: `SetPersistedApplicationAudioEndpoint(this, pid, flow, role, hstring)`
  * **Slot 27**: `ClearAllPersistedApplicationEndpoints(this)`
* **Device ID Format**: Formats standard MMDevice IDs into Windows Software Device (`SWD`) endpoint representations:
  * Render: `\\?\SWD#MMDEVAPI#{mmDeviceId}#{e6327cad-dcec-4949-ae8a-991e976a79d2}`
  * Capture: `\\?\SWD#MMDEVAPI#{mmDeviceId}#{2eef81be-33fa-4800-9670-1cd474972c3f}`

#### 5. `ConfigService.cs` (Thread-Safe Atomic File Persistence & Validation)
* Persists configuration to `%APPDATA%\NovaSonics\config.json` with a `.bak` backup copy (`config.bak.json`) using reflection-free `System.Text.Json` source generation (`NovaSonicsJsonContext`).
* `SyncRoot` protects the config and its collections. One timer handles regular saves (150 ms) and mixer changes (1000 ms quiet period plus 150 ms). A mixer edit leaves an earlier regular save scheduled. `SaveImmediate()` serializes to UTF-8, skips identical writes, flushes `config.json.tmp` to disk, backs up a previously valid primary and moves the temporary file over `config.json`. Disposal flushes pending changes.
* Load order is `config.json`, `config.json.tmp`, `config.bak.json`, then defaults. Invalid primary files are copied to a timestamped `config.corrupt.*.json` when possible. A locked primary or inaccessible last recovery copy blocks saving and prompts the user to retry startup. A valid primary always takes precedence over leftover temporary data.
* Imports are limited to 2 MiB and must contain a recognized configuration property. JSON maps for process assignments, hotkeys and presets use case-insensitive lookup after validation. `ConfigImported` runs outside the file lock.
* Decouples `LaunchAtStartup` (per-user Windows Run key, preserving Inno Setup's choice on first run), `StartMinimizedToTray` (close-to-tray behavior), and `GlobalHotkeysEnabled` (live hotkey registration toggle).
* Runs `NovaSonicsConfig.ValidateAndSanitize()` on `Load`, `Save`, `Export`, and `Import` to clamp all volume/balance/hardware fields (`HardwareMicVolume` in `1..7`), validate 10-band EQ arrays, deduplicate normalized `PriorityDevices`/`ExcludedDevices` entries, and initialize null collections.

#### 6. `UpdateService.cs` (Dual-Mode Verified In-App GitHub Release Updater)
Provides autonomous, one-click in-place application updates for both Installed (`Inno Setup`) and Portable (`ZIP`) installations directly from the Settings tab:
* **Installation Mode Detection**:
  * Detects presence of `unins000.exe` in `AppContext.BaseDirectory` to identify `IsInstalledVersion`.
  * Exposes `CurrentVersionDisplay` (e.g. `v2.3.0 (Installed)` or `v2.3.0 (Portable)`).
* **GitHub Releases API Query, ETag Caching & Origin Validation**:
  * Queries `https://api.github.com/repos/brazaoo4/novasonics/releases/latest` with a 10s timeout, `User-Agent: NovaSonics-Updater`, and conditional `If-None-Match` ETag caching (`304 Not Modified` reuses cached metadata without consuming GitHub API rate limit).
  * Requires the named package and `SHA256SUMS.txt` under the exact GitHub repository and tag. Installed mode selects `NovaSonics-Setup-v{version}.exe`; portable mode selects `NovaSonics-v{version}-Portable-win-x64.zip`. The in-app downloader checks each redirect against the repository and GitHub release CDN allowlist. Release notes links must stay under the repository's HTTPS releases path.
  * `HardwareViewModel` schedules a lightweight one-shot `System.Threading.Timer` on startup (8s delay) and every 8 hours (with a 5m single offline boot retry and 15s `SystemPowerMonitor.Resumed` wake check when overdue) with per-version toast deduplication and persisted `DismissedUpdateVersion`.
  * Surfaces updates in-app via a dismissible top update banner (with inline `Details`, `Update now`, and live download progress), Settings tab & `Backup & updates` section dots, and release-notes preview, plus in the system tray via a top-right amber GDI icon dot, tooltip suffix, bold `Update Available` / `Check for Updates` menu items, and clickable update toasts that jump straight to `Settings → Backup & updates`.
* **Verified Download, Cleanup & Dual-Mode Apply Architecture**:
  * Each download uses `%TEMP%\NovaSonics_Update_<rand>`. The 10-minute cancellation period covers streaming. The updater rejects missing, conflicting or mismatched SHA-256 entries before applying the package. A release manifest checks integrity; the GitHub release remains the source of trust.
  * The application stages embedded scripts and passes paths using `ProcessStartInfo.ArgumentList`. After `App.ExitApplication()`, `Scripts/apply-update.ps1` waits up to 15 seconds for the parent, applies the update and relaunches on success (or after a user-cancelled UAC prompt).
  * **Installed:** Inno Setup receives the installation directory and runs silently, with elevation requested for Program Files. A missing .NET 10 Desktop Runtime aborts a silent upgrade. Setup uses Windows Restart Manager (`CloseApplications=force`) to gracefully close and, if needed, terminate only instances locking `{app}` files without blocking upgrades/uninstalls via `AppMutex`. Legacy DLL cleanup is conditional on an existing installation. Uninstall deletes the startup value only if it still points at this installation.
  * **Portable:** Before shutdown, extraction must find exactly one `NovaSonics.exe` and its sibling DLL, dependency manifest and runtime configuration. `Copy-NovaSonicsPayload` uses destination-volume backups, up to three replacement attempts and reverse-order rollback on failure. Incomplete rollback retains backups and reports the directory. Retired DLLs must appear in the previous installation's dependency manifest.
  * **Legacy updater:** Both upgrade paths check the SHA-256 of `update.ps1` against the LF and CRLF versions shipped in v1.0.3–v1.1.4. Edited or unrelated files survive. Only `update-portable.ps1` ships as a standalone script.
* **Shared script:** `Scripts/update-portable.ps1` provides the copy and rollback helpers for the in-app updater, standalone CLI and local build synchronization. Dot-sourcing loads the helpers only. The CLI checks the runtime unless `-Force` is supplied and always verifies the package. CLI and local build process stops match the installation's executable path.
* **Build:** `build-release.ps1 -SkipLocalUpdate` publishes win-x64 and creates both packages and `SHA256SUMS.txt` without synchronizing an installation. Release CI runs isolated updater and artifact checks and publishes only from a tag matching `<Version>`.

---

## 3. Threading Model

| Thread / Execution Context | Origin & Frequency | Responsibilities | Synchronization & Marshaling |
| :--- | :--- | :--- | :--- |
| **UI Dispatcher Thread (STA)** | Main WPF Thread + `MainViewModel._uiTimer` (33ms, paused in tray) | Renders XAML views (GPU `ScaleTransform` peak meters), processes user slider interactions, handles Win32 `WndProc` hotkeys (`WM_HOTKEY`), updates `ObservableCollection` bindings, draws cached GDI battery tray icons. | Uses re-entrancy guards (`_isExternalUpdate`, `_isInternalDeviceSwitch`, `_isReloadingConfig`). UI timers pause during tray minimization or non-Mixer tabs. |
| **HID Polling & Coalesced Write Threads** | `ArctisNova7Device.PollingLoop` + `60ms` write coalescer | Event-driven via `DeviceList.Local.Changed` / `WM_DEVICECHANGE` with gentle `0xB0` safety-net heartbeat, `35ms` inter-command pacing, `1500ms` post-connect `0x20`/`0xA0` sync, latest-value-wins register/EQ writes, and yield when `SteelSeriesEngine` runs. | Synchronized via `lock (_ioLock)` around `_commandStream`. Suspends via shared `SystemPowerMonitor` with resume generation guard. |
| **HID Interrupt Thread** | `ArctisNova7Device.AsyncEventReaderLoop` (Background task, `Timeout.Infinite` overlapped read) | Reads asynchronous 65-byte interrupt packets from `_syncStream` (`0x45` ChatMix dial, `0xB7` battery, `0xB9` power, `0xBB` charging, passive setting syncs) with zero 1 Hz `TimeoutException` churn and 0 Hz idle wait when suspended/unplugged. | Dedicated `volatile` handle (`_syncStream`) + `_syncWakeEvent`; `CloseStreams()` aborts blocked `Read` immediately via `WinHidStream._closeEventHandle`. |
| **WASAPI Session Timers & Volume Worker (MTA)** | `System.Threading.Timer` (`_peakTimer` @ 33ms, `_sessionRefreshTimer` @ 1000ms active / 15000ms tray) + coalesced MTA volume apply worker | Reads cached endpoint meters & active-only session peaks under `_sessionLock`; incrementally reconciles sessions by `GetSessionInstanceIdentifier`; defers hidden-tray UI dispatches; applies Master/Capture/Session volumes asynchronously on MTA threads. | Pure MTA COM apartment (`MMDeviceEnumerator` created on ThreadPool); `_peakTimer` paused when app is minimized, hidden, or off Mixer tab. |
| **CoreAudio COM Callbacks (MTA)** | OS-managed `MMDeviceNotificationClient` (`useSynchronizationContext: false`) & `IAudioSessionEventsHandler` | Intercepts `DeviceStateChanged`, `DeviceAdded`, `DeviceRemoved`, `DefaultDeviceChanged`, and `OnStateChanged`/`OnSessionDisconnected`. | Topology notifications coalesce over 300 ms. Pending switches and cooldowns use monotonic deadlines. UI changes use non-blocking `BeginInvoke`. |
| **Headset writes and flash commits** | One `HeadsetWriteQueue` timer (60 ms coalescing, 2500 ms flash delay) | Sends pending changes, then commits successful writes automatically or on explicit save. | `_writer` serializes drains and commits; `_gate` protects pending work. `_ioLock` protects the command stream. |

---

## 4. Hardware DAC Equalizer Specification

The Arctis Nova 7 wireless transceiver features a 10-band hardware digital-to-analog converter (DAC) equalizer. Equalization is processed directly on the headset DSP and applies globally to all physical audio streams:

* **Frequency Bands (10)**: `31 Hz`, `62 Hz`, `125 Hz`, `250 Hz`, `500 Hz`, `1 kHz`, `2 kHz`, `4 kHz`, `8 kHz`, `16 kHz`.
* **Gain Range**: $-10.0\text{ dB}$ to $+10.0\text{ dB}$ (in $0.5\text{ dB}$ increments).
* **Hardware Encoding**:
  $$\text{byteValue} = \text{round}(2 \times (10.0 + \text{gainDb})) \in [0..40] \quad (\text{where } 0.0\text{ dB} = 20 = \text{0x14})$$
* **Profile Slots, Named Presets, Gen 2 Targets & AutoEQ Import**:
  * `SelectedEqualizerProfile` persists the active 2.4 GHz profile (`Game`, `Media`, `Voice`, `Custom`) across restarts without sending unsolicited HID packets at startup.
  * User-defined named presets (`CustomEqualizerPresets`) can be created, recalled, and deleted in `EqualizerView` and recalled directly from the system tray **EQ Profile** menu, preserving one-step EQ `Undo`.
  * `AutoEqParser` imports `.txt` files (max `256 KB`) in either `GraphicEQ:` format (log-frequency interpolation onto the 10 Nova 7 bands) or EqualizerAPO `Filter N: ON PK/LS/HS` format (evaluating the combined biquad magnitude response at `96 kHz` reference sample rate), clamping to `[-10, +10] dB` in `0.5 dB` steps. Export headers such as `Filter Settings file` and disabled slots such as `OFF None` are ignored. Invalid enabled filter entries reject the import.
  * Gen 2 / Upgrade headsets (`IsGen2PeqSupported`) additionally expose a hardware target selector (`2.4 GHz` `0x00` / `Bluetooth` `0x01` / `Mic` `0x02`) with per-target persistence in `TargetEqualizerBands` / `TargetEqualizerPresets`.
* **Volatile vs. Non-Volatile Commits**:
  * Adjusting any slider coalesces updates (`60ms` latest-value-wins) and sends opcode `0x33` (with `35ms` command spacing) into headset volatile RAM for smooth feedback without HID queuing lag.
  * Opcode `0x09` is debounced by 2.5 seconds or triggered explicitly via `Save to Headset`. The explicit save checks both the volatile write and the flash result. Switching targets, editing the curve or disconnecting invalidates an outstanding save result.

---

## 5. Hardware & OS Constants Reference

### 5.1 USB HID Identifiers (`ArctisNova7Device.cs`)
* **Vendor ID (`VendorId`)**: `0x1038` (SteelSeries ApS)
* **Supported Product IDs (`SupportedPids`)**:
  * `0x2202`: Arctis Nova 7 (Gen 1 Default / PC)
  * `0x2206`: Arctis Nova 7X (Gen 1 Xbox/PC)
  * `0x220A`: Arctis Nova 7P (Gen 1 PlayStation/PC)
  * `0x223A`: Arctis Nova 7 Diablo IV Edition
  * `0x2258`: Arctis Nova 7 White
  * `0x227A`: Arctis Nova 7 Dota 2 Edition
  * `0x227E`: Arctis Nova 7 (Gen 2)
  * `0x2298`: Arctis Nova 7P (Gen 2)
  * `0x229E`: Arctis Nova 7X (Gen 2)
  * `0x22A1`: Arctis Nova 7 (Upgrade Edition Transceiver - Active Hardware)
  * `0x22A5`: Arctis Nova 7X (Upgrade Edition)
  * `0x22A7`: Arctis Nova 7P (Upgrade Edition)
* **Legacy 0–4 Battery Scale PIDs (`LegacyBatteryScalePids`)**:
  * `0x2202`, `0x2206`, `0x220A`, `0x223A`, `0x2258`, `0x227A`. These return `0..4` in `resp[3]` (multiplied by `25` for `0..100%`), whereas newer firmware (`0x22A1`, `0x227E`) returns direct `1..100%`.
* **HID Report Framing**:
  * Packet length: `65` bytes (`byte[0] = 0x00` Report ID, `byte[1] = Opcode`, `byte[2..64] = Payload`).
  * Command Interface (`_commandStream`): `MI_03` / `Col01` (`UsagePage: 0xFFC0`, `Usage: 0x0001`), Read/Write Timeout = `500ms`.
  * Interrupt interface (`_syncStream`): usage page `0xFF00`, `MI_05` or `Col02`, Read Timeout = `Timeout.Infinite` (interrupted on disposal or USB removal).

### 5.2 USB HID Opcodes & Byte Layouts

| Opcode | Direction | Function | Payload Layout (`byte[]` 1-indexed after Report ID `0x00`) |
| :--- | :--- | :--- | :--- |
| `0xB0` | R/W Query | Read Status, Battery, BT Telemetry & ChatMix | **Req**: `[0x00, 0xB0]`<br>**Resp**: `[2]` = ConnState (`0..2` Offline, `3` Online), `[3]` = Battery (`1..100` or `0..4`), `[4]` = Charging (`1` = Charging), `[5]` = Game Atten (`0..100`), `[6]` = Chat Atten (`0..100`), `[8]` = `bt_power_default` (`0` Off, `1` On), `[9]` = `bt_call_default` (`0` Do nothing, `1` -12 dB, `2` Mute game), `[10]` = `mic_mute` (`!= 0` Muted) |
| `0x20` | R/W Query | Read Audio Hardware Registers | **Req**: `[0x00, 0x20]`<br>**Resp**: `[2]` = Mic Gain (`0..7`), `[3]` = Sidetone (`0` Off, `1` Low, `2` Med, `3` High), `[4]` = Volume Limiter (`0` Off, `1` On) |
| `0xA0` | R/W Query | Read UX Hardware Registers | **Req**: `[0x00, 0xA0]`<br>**Resp**: `[2]` = Sleep Timer Minutes (`0..255`), `[3]` = Mic Mute LED Brightness (`0` Off, `1` Low, `2` Med, `3` High) |
| `0x33` | Write | Write Hardware DAC Equalizer | • **Gen 1 (`0x2202`)**: `[0x00, 0x33, b0..b9, 0x00]` (10 graphic bands, `round(2 * (10.0 + dB))` $\in [0..40]$).<br>• **Gen 2 / Upgrade (`0x22A1`, `0x227E`)**: 4-packet Parametric EQ sequence: (1) `0xA7` Name (`connection_type = 0x00` 2.4G, `0x01` BT, `0x02` Mic), (2) `0x33` PEQ (10 bands of `uint16 freq LE, uint8 filter_type 1, int8 gain*10, uint16 q_factor 1414 LE`), (3) `0x27` Update Complete, (4) `0x09` Flash Commit. |
| `0x37` | Write | Set Hardware Mic Gain | **Req**: `[0x00, 0x37, level]` (`level` $\in [0..7]$, default `7` = 100% hardware mic gain; `0` = silent preamp) |
| `0x39` | Write | Set Hardware Sidetone | **Req**: `[0x00, 0x39, level]` (`level` $\in [0..3]$) |
| `0x3A` | Write | Set EU Volume Limiter | **Req**: `[0x00, 0x3A, enabled]` (`0x00` or `0x01`) |
| `0xA3` | Write | Set Auto-Shutoff Timer | **Req**: `[0x00, 0xA3, minutes]` (`minutes` $\in [0..255]$) |
| `0xAE` | Write | Set Muted Mic LED Brightness | **Req**: `[0x00, 0xAE, brightness]` (`brightness` $\in [0..3]$) |
| `0x09` | Write | Commit Registers to EEPROM Flash | **Req**: `[0x00, 0x09]` (normal `35ms` command spacing; `1500ms` firmware block delay plus `100ms` margin). |
| `0x45` | Interrupt | Physical ChatMix Dial Turned | **Event (`_syncStream`)**: `[2]` = Game Atten (`0..100`), `[3]` = Chat Atten (`0..100`) |
| `0xB7` | Interrupt | Battery Level Changed | **Event (`_syncStream`)**: `[2]` = Battery Level |
| `0xB9` | Interrupt | Headset Wireless Power Changed | **Event (`_syncStream`)**: `[2]` = Connection State (`0x03` = Online, `0x02` = Offline) |
| `0xBB` | Interrupt | Charging State Changed | **Event (`_syncStream`)**: `[2]` = Charging (`0x01` = Charging) |
| `0x52` | Interrupt | Physical Mic Mute Toggled | **Event (`_syncStream`)**: `[3]` = `micEnabled` (`0x00` = Muted, non-zero = Unmuted) |

### 5.3 Windows COM, WinRT & Win32 Constants
* **Single-Instance Synchronization (`App.xaml.cs`)**:
  * Mutex: `Local\NovaSonics_SingleInstance_Mutex`
  * Wake Event: `Local\NovaSonics_ShowWindow_Event` (`EventWaitHandle`)
* **`PolicyConfigClient` CLSID**: `870af99c-171d-4f9e-af0d-e63df40c2bc9`
* **`IPolicyConfig` IID (Win10/11)**: `f8679f50-850a-41cf-9c72-430f290290c8`
* **`IPolicyConfigVista` IID (Fallback)**: `568b9108-44bf-40b4-9006-86afe5b5a620`
* **WinRT `AudioPolicyConfig` Class ID**: `"Windows.Media.Internal.AudioPolicyConfig"`
* **`IAudioPolicyConfigFactory` IIDs**:
  * `ab3d4648-e242-459f-b02f-541c70306324` (Windows 10 20H1+ / Windows 11 21H2–24H2+)
  * `2a59116d-6c4f-45e0-a74f-707e3fef9258` (Windows 10 1809–1909)
  * `a668fb11-7e5a-40e2-830d-6835b39b8798` (Windows 11 Insider / newer builds)
* **Customizable Global Hotkeys (`MainWindow.xaml.cs`, persisted in `NovaSonicsConfig.HotkeyBindings`, defaults shown)**:
  * `9001` (`PreviousDevice`, default `Ctrl+Alt+Up`): Switch to Previous Playback Device (optional toast via `ShowHotkeyNotifications`)
  * `9002` (`NextDevice`, default `Ctrl+Alt+Down`): Switch to Next Playback Device (optional toast via `ShowHotkeyNotifications`)
  * `9003` (`VolumeUp`, default `Ctrl+Alt+Plus`): Master Volume `+5%`
  * `9004` (`VolumeDown`, default `Ctrl+Alt+Minus`): Master Volume `-5%`
  * `9005` (`ToggleMasterMute`, default `Ctrl+Alt+M`): Toggle Master Mute
  * `9006` (`ToggleMicMute`, default `Ctrl+Alt+Shift+M`): Toggle Mic Mute (optional toast via `ShowHotkeyNotifications`)
* **Dynamic System Tray Quick Menu (`MainWindow.xaml.cs`)**:
  * Populated on `ContextMenuStrip.Opening` strictly from cached in-memory ViewModel state (zero COM enumeration on open, zero background timers), disposing replaced `ToolStripItem` trees on every rebuild. Includes read-only headset/output status header, **Output Device** & **Input Mic** submenus, **EQ Profile** submenu (built-in profiles + saved named custom presets), checkable **Mute Master** / **Mute Mic**, **Open NovaSonics**, and **Exit**.

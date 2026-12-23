# NovaSonics — Emergency Crash Root-Cause Analysis & Adversarial QA Bug Audit

This document records all root causes discovered during the Phase 0A emergency crash investigation and the Phase 0B adversarial QA / static code audit, along with their verification status across Phases 1–5.

---

## Part 1: Root Causes of Emergency Crashes (Phase 0A)

### 1. Startup Hang / Crash & Background Daemon Lockup (`App.xaml.cs`, `MainViewModel.cs`, `WasapiSessionMixer.cs`) — `[FIXED]`
* **Symptom**: Launching `NovaSonics` either hung indefinitely on startup, exited silently without showing a window, or crashed with `System.InvalidCastException: Specified cast is not valid at NAudio.CoreAudioApi.Interfaces.IMMDevice.GetId(String& id)`.
* **Root Causes**:
  1. **Premature Timer & HID Thread Startup (`App.xaml.cs`, `MainViewModel.cs`)**: `_mixerService.Initialize()` (which started the 33ms `_peakTimer` and 1000ms `_sessionRefreshTimer`) and `_headsetService.Start()` (which performed synchronous blocking USB HID `0xB0`/`0x20`/`0xA0` I/O and started background polling threads) were invoked **before** `new MainWindow(...)` and before the UI visual tree was initialized.
  2. **Synchronous `Dispatcher.Invoke` Deadlocks (`DeviceManagerViewModel.cs`, `MixerViewModel.cs`)**: Background threads (`PowerStateChanged`, `DefaultDeviceChanged`, `DevicesRefreshed`) invoked synchronous `Dispatcher.Invoke(...)` while the main UI thread was inside constructor initialization or COM calls, risking classic STA/MTA deadlocks.
  3. **Cross-Thread STA/MTA COM Marshaling Crash (`WasapiSessionMixer.cs:339`, `crash.log`)**: `WasapiSessionMixer` created its `MMDeviceEnumerator` on the STA UI thread during construction, then accessed `MMDevice` RCW instances (`_defaultRenderDevice`, `_cachedRenderDevices`) across both MTA COM callback threads (`OnDefaultDeviceChanged`) and the STA `DispatcherTimer` thread without thread-local enumerator isolation, causing `InvalidCastException` (`E_NOINTERFACE` / `RPC_E_WRONG_THREAD`) in `StubHelpers.GetCOMIPFromRCW`.
  4. **Orphaned Background Process Blocking Re-Launches (`App.xaml.cs`, `MainWindow.xaml.cs`)**: When the previous instance crashed or hid to tray before `SourceInitialized` registered `RegisterWindowMessage("NovaSonics_ShowMainWindow")`, `PostMessage(HWND_BROADCAST, wmShow, ...)` failed to wake the existing process, causing every subsequent launch attempt to exit at `Environment.Exit(0)` with no visible window.
* **Fix**:
  * Deferred `_mixerService.Initialize()` and `mainVm.StartServices()` until **after** `MainWindow` is constructed and shown.
  * Moved initial `_headsetService.Start()` and `EnforcePriorityDevice()` onto a non-blocking background task.
  * Added a named `EventWaitHandle` (`Global\NovaSonics_ShowWindow_Event`) listener thread alongside `Global\NovaSonics_SingleInstance_Mutex` so launching a second instance reliably wakes and focuses the main window even before `HwndHook` is active.
  * Replaced all synchronous `Dispatcher.Invoke` calls with asynchronous `Dispatcher.BeginInvoke`.

### 2. "Set Default Device" Immediate Crash (`IPolicyConfig.cs`, `DeviceSwitchService.cs`, `DeviceManagerViewModel.cs`) — `[FIXED]`
* **Symptom**: Clicking `Set Default` on an audio device in the `Devices` tab or switching devices caused an immediate crash or re-entrant freeze.
* **Root Causes**:
  1. **Unmarshaled String Parameters in `IPolicyConfig` Vtable (`IPolicyConfig.cs`)**: Preceding vtable methods (`GetMixFormat`, `GetDeviceFormat`, `ResetDeviceFormat`, etc.) omitted `[In, MarshalAs(UnmanagedType.LPWStr)]` on `pszDeviceName`, and no fallback existed for `IPolicyConfigVista` (`{568b9108-44bf-40b4-9006-86afe5b5a620}`), nor was `Marshal.ReleaseComObject` called on `PolicyConfigClient`.
  2. **Re-Entrant `IMMNotificationClient.OnDefaultDeviceChanged` Feedback Loop (`DeviceSwitchService.cs`)**: Calling `policyConfig.SetDefaultEndpoint` for `eConsole`, `eMultimedia`, and `eCommunications` immediately fires 3 synchronous/MTA `OnDefaultDeviceChanged` callbacks from Windows AudioSrv—often before `SetDefaultEndpointForAllRoles` even returns. `OnDefaultDeviceChanged` cleared `_pendingDefaultDeviceId` on the first role (`eConsole`) and then processed `eMultimedia` as an external change, firing `DefaultDeviceChanged` -> `MixerViewModel` -> `RebindEndpoint` concurrently with `SwitchToDevice`!
  3. **Cross-Thread `ObservableCollection` Mutation in `SwitchCaptureDevice` (`DeviceSwitchService.cs:461`)**: `SwitchCaptureDevice` iterated and mutated `CaptureDevices` directly on a background thread (`Task.Run` from `MixerViewModel.OnSelectedMicDeviceChanged`) without `RunOnUI`.
* **Fix**:
  * Verified all 12 methods in `IPolicyConfig` in exact Windows 10/11 vtable order with explicit `[PreserveSig]` and `[In, MarshalAs(UnmanagedType.LPWStr)]`, added `IPolicyConfigVista` fallback, and released the COM object in a `finally` block.
  * Added `_isSwitchingEndpoint` volatile guard flag and `_switchCooldownExpiry` timestamp in `DeviceSwitchService` to suppress self-triggered `OnDefaultDeviceChanged` callbacks across all 3 role switches.
  * Wrapped `CaptureDevices` mutations in `SwitchCaptureDevice` inside `RunOnUI(...)`.

---

## Part 2: Adversarial QA & Deep Static Bug Hunt Findings (Phase 0B)

### Category 1: Destructive User Input & UI Chaos (`Views/` & `ViewModels/`)
1. **BUG-QA-01: Import Config Fuzzing & Out-of-Bounds Values (`ConfigService.cs`, `NovaSonicsConfig.cs`)** — `[FIXED]`
   * **Finding**: Importing a JSON file with `MasterVolume: 99.0`, `ChatMixBalance: -50.0`, `NaN`/`Infinity` floats, `SidetoneLevel: 99`, `EqualizerBands` of length != 10, or `null` collections (`PriorityDevices: null`, `AppChannelAssignments: null`) left invalid state in `Config`, crashing sliders (`IndexOutOfRangeException` on `Bands[i]`) or sending invalid bytes over USB HID.
   * **Fix**: Implemented `NovaSonicsConfig.ValidateAndSanitize()` and invoked it on every `Load()`, `Save()`, `ExportConfig()`, and `ImportConfig()`.
2. **BUG-QA-02: Drag-and-Drop Stale Session / Same-Column Abuse (`MixerView.xaml.cs`, `MixerViewModel.cs`)** — `[FIXED]`
   * **Finding**: If an application closes while its pill is mid-drag, or if the user drops a pill onto the column it already belongs to, `MoveAppToChannel` still re-saved config, spawned `SoundVolumeView.exe`, and re-assigned volumes for a dead session. Furthermore, `DragDrop.DoDragDrop` can throw `COMException` if the clipboard/OLE drag state is busy.
   * **Fix**: Wrapped `DragDrop.DoDragDrop` in `try/catch` in both `MixerView.xaml.cs` and `DeviceManagerView.xaml.cs`. In `MixerViewModel.MoveAppToChannel`, verify the session is still present in `AllSessions` and `app.Channel != targetChannel` before executing routing.
3. **BUG-QA-03: Priority List Empty / All Devices Offline Edge Case (`DeviceManagerViewModel.cs`, `DeviceSwitchService.cs`)** — `[FIXED]`
   * **Finding**: Excluding every playback device or having all devices unplugged caused `SwitchNextDevice()` / `SwitchPreviousDevice()` or `EnforcePriorityDevice()` to operate on empty candidate lists.
   * **Fix**: Guarded all index arithmetic with `candidates.Count == 0` checks and safe fallback when `CurrentDefaultDevice` is `null`.
4. **BUG-QA-04: Two-Way Binding Feedback Loop on `ChatMixChanged` (`MainViewModel.cs`, `MixerViewModel.cs`)** — `[FIXED]`
   * **Finding**: Every 1000ms when `ArctisNova7Device` polled `0xB0`, if `ChatMixChanged` fired, `MainViewModel` set `MixerVM.ChatMixBalance = balance`, triggering `OnChatMixBalanceChanged` -> `QueueSave()` even if the balance hadn't changed.
   * **Fix**: Added `MixerViewModel.SetChatMixFromHardware(float balance)` with a `Math.Abs(ChatMixBalance - clamped) < 0.001f` deadband and `_isExternalUpdate` guard.

### Category 2: OS & Audio Subsystem Chaos (`WasapiSessionMixer.cs`, `DeviceSwitchService.cs`, `AudioRoutingService.cs`)
5. **BUG-QA-05: Cross-Thread COM `InvalidCastException` in `WasapiSessionMixer` (`WasapiSessionMixer.cs`)** — `[FIXED]`
   * **Finding**: `IMMNotificationClient.OnDefaultDeviceChanged` runs on a Windows MTA thread pool thread and called `RebindEndpoint(defaultDeviceId)` directly, which instantiated `MMDevice` COM objects on the MTA thread and stored them in `_defaultRenderDevice` / `_cachedRenderDevices`. Subsequent access on the STA `DispatcherTimer` thread threw `System.InvalidCastException: Specified cast is not valid` inside `IMMDevice.GetId`.
   * **Fix**: Marshal `WasapiSessionMixer.OnDefaultDeviceChanged` and `RebindEndpoint` to the Dispatcher thread (or synchronize COM enumeration cleanly) and catch `COMException` (`0x88890004` `AUDCLNT_E_DEVICE_INVALIDATED`, `0x80070490` `E_NOTFOUND`), `InvalidComObjectException`, and `InvalidCastException` on all COM calls.
6. **BUG-QA-06: "Zero Audio Devices" State (`WasapiSessionMixer.cs`, `DeviceSwitchService.cs`)** — `[FIXED]`
   * **Finding**: When GPU drivers update and no render/capture endpoints exist, `GetDefaultAudioEndpoint` throws `COMException` (`0x80070490` Element not found).
   * **Fix**: Safely catch `COMException` when querying default render and capture endpoints, set `_defaultRenderDevice = null` / `_defaultCaptureDevice = null`, and zero peak meters without crashing timers.
7. **BUG-QA-07: Access Denied on Elevated / Anti-Cheat Processes (`WasapiSessionMixer.cs`)** — `[FIXED]`
   * **Finding**: Inspecting `proc.MainModule` or `proc.HasExited` on an elevated Administrator game or Anti-Cheat protected process throws `Win32Exception` (Access Denied) on non-admin instances. Previously, `if (proc.HasExited)` inside `try/catch` caught `Win32Exception` and executed `continue`, **hiding elevated games from the mixer**!
   * **Fix**: Separated `Process.GetProcessById(pid)` from the `proc.HasExited` check: if `proc.HasExited` throws `Win32Exception` (Access Denied), treat the process as alive (`hasExited = false`) and fall back to `proc.ProcessName` so elevated games always appear in the mixer!

### Category 3: Hardware & USB Bus Chaos (`ArctisNova7Device.cs`)
8. **BUG-QA-08: Periodic `0x20`/`0xA0` Hardware Register Sync (`ArctisNova7Device.cs`)** — `[FIXED]`
   * **Finding**: `ReadHardwareSettingsFromDevice()` (`0x20` and `0xA0`) was only called once on initial connect, rather than once on connect and every `5000ms` thereafter as required by the spec.
   * **Fix**: Added a timestamp tracker (`_lastSettingsPollTime`) in `PollingLoop` so `0x20`/`0xA0` are polled on connect and every `5000ms` while online.
9. **BUG-QA-09: Uninitialized Telemetry & Dongle Yank Handling (`ArctisNova7Device.cs`, `MainViewModel.cs`)** — `[FIXED]`
   * **Finding**: When the USB dongle is yanked mid-write/read, `HidStream` throws `IOException` or `ObjectDisposedException`, which must immediately transition `Status.IsDeviceConnected = false` and `Status.IsHeadsetOnline = false`, dispose streams, and notify `PowerStateChanged(false)`.
   * **Fix**: Updated `PollingLoop`, `SendAndReceiveCommand`, and `SendWriteRegister` to catch `IOException`/`ObjectDisposedException`, close streams, and transition `Status.IsHeadsetOnline = false`.

### Category 4: Lifecycle & Shutdown Chaos (`MainWindow.xaml.cs`, `App.xaml.cs`)
10. **BUG-QA-10: Windows Logoff Blocking (`MainWindow.xaml.cs`, `App.xaml.cs`)** — `[FIXED]`
    * **Finding**: `MainWindow.OnClosing` unconditionally set `e.Cancel = true` when `!_isExplicitExit && _configService.Config.StartMinimizedToTray`, blocking Windows Logoff/Restart if the window was open.
    * **Fix**: Subscribed to `OnSessionEnding` in `App.xaml.cs` (`IsSessionEnding = true`) and checked `!isSessionEnding` in `MainWindow.OnClosing`.

---

## Part 3: Post-Normalization Security, Concurrency & Native Resource Audit (v1.0.0)

11. **BUG-QA-11: Cross-Thread `MMDeviceEnumerator` Access in `AudioRoutingService` (`AudioRoutingService.cs`)** — `[FIXED]`
    * **Finding**: `RouteAppToDevice` and `RouteAppsToDevice` invoked `ResolveTargetDeviceId` on the caller thread before queuing `Task.Run`, while other callers invoked `RouteAppsToDevice` inside `Task.Run`, causing concurrent unsynchronized `_enumerator.EnumerateAudioEndPoints(...)` COM calls across STA and MTA threads.
    * **Fix**: Added `_enumeratorLock` and `_disposed` guards around `_enumerator.EnumerateAudioEndPoints(...)` and moved `ResolveTargetDeviceId` inside the background `Task.Run` block.
12. **BUG-QA-12: Stale Per-Process Routing Cache Across App Restarts & Sync Mode (`WasapiSessionMixer.cs`)** — `[FIXED]`
    * **Finding**: `_lastRoutedDeviceByProcess` was keyed only by `procName` and never invalidated when an application exited and restarted with a new PID or when `ClearAllPersistedEndpoints()` was called, preventing restarted apps from being re-routed. Additionally, `SetAppChannel` routed apps even when `UseSameDeviceOnAllChannels` was `true`.
    * **Fix**: Keyed `_lastRoutedDeviceByProcess` by `$"{pid}:{procName}"`, pruned exited PIDs on every `RefreshSessions()` pass, cleared the cache on `RebindEndpoint()`, and respected `UseSameDeviceOnAllChannels` inside `SetAppChannel`.
13. **BUG-QA-13: Cross-Thread `ObservableCollection` Iteration in `MixerViewModel` (`MixerViewModel.cs`)** — `[FIXED]`
    * **Finding**: `OnSelectedMasterDeviceChanged` iterated `AllSessions` (`ObservableCollection<AppSessionModel>` owned by the UI Dispatcher) inside a background `Task.Run` block, risking `InvalidOperationException` if `RefreshSessions()` modified `ActiveSessions` concurrently.
    * **Fix**: Replaced manual `AllSessions` iteration and `RouteAppsToDevice(allApps, "DefaultRenderDevice")` with `_routingService.ClearAllPersistedEndpoints()`, which atomically clears all persisted endpoints via `IAudioPolicyConfigFactory::ClearAllPersistedApplicationEndpoints` (vtable Slot 27).
14. **BUG-QA-14: Live ViewModel Refresh After Settings Import & Tab Switching (`ConfigService.cs`, `MainViewModel.cs`, `MixerViewModel.cs`, `DeviceManagerViewModel.cs`, `EqualizerViewModel.cs`)** — `[FIXED]`
    * **Finding**: Importing a settings backup in `HardwareViewModel` updated `_configService.Config` on disk and in `HardwareViewModel`, but `MixerViewModel`, `DeviceManagerViewModel`, and `EqualizerViewModel` retained their previous in-memory values until app restart. Furthermore, toggling `"Sync all channels with default device"` in the `Devices` tab and switching back to `Mixer` did not rebind the per-channel device selectors because `MixerView` remains in the visual tree (`Visibility.Collapsed`).
    * **Fix**: Added `ConfigImported` event to `IConfigService` and `ReloadFromConfig()` methods to `MixerViewModel`, `DeviceManagerViewModel`, and `EqualizerViewModel`, plus called `MixerVM.RebindSelectedDevices()` on `SelectTab(0)`.
15. **BUG-QA-15: Native `Process` Handle & GDI+ `StringFormat` Leak in Periodic Tasks (`MainWindow.xaml.cs`)** — `[FIXED]`
    * **Finding**: `TrimMemory()` (executed every 30 seconds) called `Process.GetCurrentProcess().Handle` without disposing the returned `Process` wrapper (`SafeProcessHandle`), and `RenderTrayIcon()` created a `System.Drawing.StringFormat` (wrapping a native GDI+ `GpStringFormat` handle) without `using`.
    * **Fix**: Wrapped both `using var proc = Process.GetCurrentProcess();` and `using var sf = new StringFormat { ... };` in `using` statements.
16. **BUG-QA-16: Unbounded JSON Config Import & Single-Instance Session Scope (`ConfigService.cs`, `App.xaml.cs`)** — `[FIXED]`
    * **Finding**: `ConfigService.ImportConfig` called `File.ReadAllText(filePath)` without checking file length (allowing multi-gigabyte files to trigger OOM), and `App.xaml.cs` used `Global\` namespace for single-instance mutex/event IPC (which can collide across Windows Fast User Switching / RDP sessions). Also `_routingService` was not disposed in `App.OnExit`.
    * **Fix**: Enforced a 2 MB maximum file size check in `ImportConfig`, scoped single-instance IPC primitives to `Local\`, and disposed `_routingService` in `App.OnExit`.
17. **BUG-QA-17: Exception-Safe `MMDevice` Grouping in `DeviceSwitchService` (`DeviceSwitchService.cs`)** — `[FIXED]`
    * **Finding**: `RefreshDevices()` called `endpointList.GroupBy(e => e.FriendlyName)` outside the per-device `try/finally` disposal loop, risking leaked `MMDevice` COM wrappers if a USB audio device disconnected between initial list population and `GroupBy` evaluation.
    * **Fix**: Cached `(MMDevice Device, string FriendlyName)` tuples during the initial `try/catch` pass so `GroupBy` operates purely on managed strings.
18. **BUG-QA-18: UI Dispatcher Hang & AudioSrv Deadlock on Headset Power-Down (`WasapiSessionMixer.cs`, `DeviceSwitchService.cs`, `MixerViewModel.cs`, `MainViewModel.cs`)** — `[FIXED]`
    * **Finding**: Turning off the wireless headset triggered a cascade that froze the UI thread (`AppHang_NovaSonics.exe`): (1) `WasapiSessionMixer.RebindEndpoint()` forced itself onto the UI Dispatcher and called `IAudioEndpointVolume::UnregisterControlChangeNotify` and `Dispose()` synchronously, deadlocking against Windows `AudioSrv` locks; (2) `MixerViewModel` subscribed to `CollectionChanged` across three device collections, flooding the Dispatcher with dozens of `RebindSelectedDevices` operations during device refresh; (3) `OnSelected<Channel>DeviceChanged` lacked equality guards, re-triggering endpoint switching in an infinite loop; (4) `RefreshDevices()` had an unwanted side-effect calling `SetDefaultEndpointForAllRoles` during queries; (5) `_peakTimer` ran COM queries directly on the UI Dispatcher thread.
    * **Fix**: Migrated `_peakTimer` and `_sessionRefreshTimer` from `DispatcherTimer` to MTA `System.Threading.Timer` instances; offloaded COM device unregistration/disposal to detached background tasks outside of `_sessionLock`; removed `CollectionChanged` subscriptions from `MixerViewModel` and added equality guards on all channel device selectors; removed hardware switching side-effects from `RefreshDevices()`; and wrapped `HandleHeadsetPowerStateChanged` in `Task.Run`.

---

## Part 4: Arctis Nova 7 Microphone & Hardware PEQ Audit, Device Switching & Performance Hardening (v1.1.0)

19. **BUG-QA-19: Headset Microphone Muting & EEPROM DSP Corruption on PID 0x22A1 (`ArctisNova7Device.cs`, `MainViewModel.cs`, `EqualizerViewModel.cs`, `NovaSonicsConfig.cs`)** — `[FIXED]`
    * **Finding**: The user's microphone stopped working and required a factory reset in SteelSeries GG. Investigation revealed two compounding root causes:
      1. Live `%APPDATA%\NovaSonics\config.json` contained `"HardwareMicVolume": 0`. In `ArctisNova7Device.ReadHardwareSettingsFromDevice()`, polling `0x20` every 5 seconds read an uninitialized/waking zero response (`[0x00, 0x20, 0x00, 0x00, 0x00]`) or stale HID input buffer due to lack of response draining, which set `Status.MicVolumeLevel = 0` and persisted `HardwareMicVolume = 0` (hardware preamp gain 0 / muted).
      2. In commit `aaae153`, `SetEqualizerBandsAsync` was changed to unconditionally send the Gen 1 10-byte Graphic EQ packet (`0x33`) to `0x22A1` (Upgrade / Gen 2 firmware). On `0x22A1`, opcode `0x33` is Parametric EQ (`parametric_eq`) expecting `connection_type` at byte 2 (`0x00` = 2.4G, `0x01` = BT, `0x02` = Microphone PEQ) followed by ten 6-byte biquad filter structs. The 10-byte packet set `connection_type = b0` (where `b0 == 2` corrupts Microphone PEQ) and filled biquads with invalid `frequency = 0` and `q_factor = 0`, burned to EEPROM via `0x09` on every single power-on in `MainViewModel.OnPowerStateChanged`.
    * **Fix**:
      - Restored the 4-packet Gen 2 PEQ sequence (`0xA7` + `0x33` with `connection_type = 0x00` and valid biquad bounds + `0x27` + `0x09`) for all Gen 2/Upgrade PIDs (`0x22A1`, `0x227E`, `0x229E`, etc.), reserving 10-byte Graphic EQ strictly for `LegacyBatteryScalePids`.
      - Added `ResetMicrophoneDspAndGainAsync()` helper and wired it to `EqualizerViewModel.ResetFlat` to allow one-click reset/repair of headset microphone PEQ and gain (`0x37 = 7`).
      - In `SendAndReceiveCommand()`, drained stale unread input reports from `_commandStream` before writing and verified opcode echo.
      - In `ReadHardwareSettingsFromDevice()`, guarded against all-zero payloads and stopped running `0x20` queries every 5 seconds (reading once on connect after settle delay).
      - Auto-healed `HardwareMicVolume <= 0` to `7` in `NovaSonicsConfig.ValidateAndSanitize()`.
      - Removed redundant `AutoApplyToHeadset()` burn from `MainViewModel.OnPowerStateChanged`.

20. **BUG-QA-20: Repeated `InvalidCastException` Crashes in `TrySyncCaptureDevice` (`DeviceSwitchService.cs`, `crash.log`)** — `[FIXED]`
    * **Finding**: `%APPDATA%\NovaSonics\crash.log` logged dozens of `System.InvalidCastException: Unable to cast COM object of type 'System.__ComObject' to interface type 'NAudio.CoreAudioApi.Interfaces.IMMDevice'... E_NOINTERFACE at DeviceSwitchService.<>c__DisplayClass45_2.<TrySyncCaptureDevice>b__3()`. `RunOnUI` used `Dispatcher.BeginInvoke` (asynchronous), while `finally { cap.Dispose(); }` ran on the calling background thread before the UI thread accessed `cap.ID`.
    * **Fix**: Extracted `string capId = cap.ID;` and `string capName = cap.FriendlyName;` into local variables before calling `SetDefaultEndpointForAllRoles` and before `cap.Dispose()`, passing only the immutable `capId` string into `RunOnUI`.

21. **BUG-QA-21: Input (Capture) Device Default Changes & Hotplugs Ignored (`DeviceSwitchService.cs`, `WasapiSessionMixer.cs`)** — `[FIXED]`
    * **Finding**: `IMMNotificationClient.OnDefaultDeviceChanged` in both `DeviceSwitchService` and `WasapiSessionMixer` checked only `flow == DataFlow.Render`, ignoring `DataFlow.Capture` completely. In addition, `OnDeviceStateChanged`, `OnDeviceAdded`, and `OnDeviceRemoved` were dropped when `_isSwitchingEndpoint` was active, and `WasapiSessionMixer.RefreshSessions()` only checked if the default Render endpoint changed.
    * **Fix**: Added `DataFlow.Capture` handling to `OnDefaultDeviceChanged` in both services; checked default capture endpoint ID in `WasapiSessionMixer.RefreshSessions()`; removed `if (_isSwitchingEndpoint) return;` from device state/add/remove topology events; and queried `Role.Multimedia` first (with fallbacks to `Role.Console` and `Role.Communications`) for capture endpoints.

22. **BUG-QA-22: Smart Auto-Switch Device Hijacking (`DeviceSwitchService.cs`)** — `[FIXED]`
    * **Finding**: In `OnTopologyChangedDebounced`, `_knownOnlineDeviceIds` was not checked when evaluating `topPriority`, causing any device state change to switch back to `topPriority` even if the user deliberately selected another audio output.
    * **Fix**: Added `isNewlyConnected = topPriority != null && !_knownOnlineDeviceIds.Contains(topPriority.Id)` guard so auto-switching only triggers if the current default went offline or a higher-priority device was newly connected.

23. **BUG-QA-23: Duplicate `PowerStateChanged` Events & Broken `_syncStream` Reconnection (`ArctisNova7Device.cs`)** — `[FIXED]`
    * **Finding**: `previousOnline` was local to `PollingLoop` and not shared with `AsyncEventReaderLoop`, firing `PowerStateChanged` twice per power transition. Also `EnsureConnected()` returned `true` if `_commandStream != null` even if `_syncStream == null`, preventing real-time `0x45` ChatMix and `0xB9` power interrupts from recovering if the sync stream faulted.
    * **Fix**: Added shared `_lastNotifiedOnline` field and `NotifyPowerState(isOnline)` method under `_ioLock`; ensured `EnsureConnected()` attempts to open `_syncStream` if null even when `_commandStream` is already open; and reduced offline poll interval from 2000ms to 750ms.

24. **BUG-QA-24: 30-Second `EmptyWorkingSet` Hard Page-Fault Stalls (`MainWindow.xaml.cs`)** — `[FIXED]`
    * **Finding**: `MainWindow.xaml.cs` ran a 30-second timer calling `SetProcessWorkingSetSizeEx(-1, -1)` and `EmptyWorkingSet`, forcing the OS kernel to page out the entire process working set every 30 seconds and causing 200–800ms stalls on device switch, ChatMix dial turn, or window wake.
    * **Fix**: Removed the 30-second loop and `EmptyWorkingSet` P/Invoke calls completely. Replaced `TrimMemory` on window hide with non-blocking `GC.Collect(1, GCCollectionMode.Optimized, blocking: false)` without working-set eviction.

25. **BUG-QA-25: UI Thread Blocking on `FileStream.Flush(true)` & Synchronous Device Cycling (`ConfigService.cs`, `DeviceManagerViewModel.cs`)** — `[FIXED]`
    * **Finding**: `ConfigService.Save()` called `fs.Flush(flushToDisk: true)` synchronously on every slider tick and device switch, issuing hardware file flush syscalls that stalled calling threads. In addition, `SwitchNextDevice()` and `SwitchPreviousDevice()` ran synchronously on the UI thread.
    * **Fix**: Debounced `ConfigService.Save()` with a 150ms coalesce timer while providing `SaveImmediate()` for shutdown/export; offloaded `SwitchNextDevice()` and `SwitchPreviousDevice()` to background `Task.Run`.

26. **BUG-QA-26: Device Connect Auto-Switch Delayed Until App Window Opened (`DeviceSwitchService.cs`, `MixerViewModel.cs`)** — `[FIXED]`
    * **Finding**: When connecting an external monitor (e.g. `L29w-30`), USB headphones, or powering on the headset while NovaSonics was running in the background tray, audio routing didn't swap until the user manually clicked the tray icon to open the app window.
    * **Fix**:
      - Removed `IsDefault` spoofing inside `RefreshDevices()` so `CurrentDefaultDevice` always reflects the true Windows default endpoint.
      - In `OnDefaultDeviceChanged`, deduplicated consecutive `Role.Console`/`Role.Multimedia` events and offloaded `RefreshDevices()` to a background `Task.Run`. Guarded against Windows PnP auto-switching to excluded or lower-priority endpoints.
      - In `OnTopologyChangedDebounced`, added `isCurrentNewlyConnected` and `configOutOfSync` checks.
      - In `MixerViewModel`, hooked `_mixerService.RebindEndpoint(activeDev.Id)` into `DefaultDeviceChanged`, and gated routing enforcement/session rebinding in `RebindSelectedDevices()`.

27. **BUG-QA-27: Priority Reordering Did Not Auto-Switch to New Top Available Device (`DeviceManagerViewModel.cs`)** — `[FIXED]`
    * **Finding**: In Device Manager, when a user clicked Move Up (`^`), Move Down (`v`), or drag-and-dropped an online device so that it became the top available (online and non-excluded) device, NovaSonics saved `Config.PriorityDevices` but did not switch the active Windows audio output to it. The previous device remained active, and the newly promoted top available device retained a "Set Default" button until either the headset power state changed or the app was restarted.
    * **Fix**:
      - In `DeviceManagerViewModel.SavePriorityList()`, synchronously updated `PriorityOrder` across `PriorityDevices`, `_deviceService.PlaybackDevices`, and `_deviceService.ActivePlaybackDevices`.
      - Added an auto-switch check when `AutoSwitchEnabled` is active: evaluates the first online, non-excluded endpoint (`topAvailable`). If its endpoint ID differs from `_deviceService.CurrentDefaultDevice?.Id`, automatically invokes `_deviceService.SwitchToDevice(targetId)` and displays a toast notification.
      - Hooked `OnAutoSwitchEnabledChanged(true)` to call `SavePriorityList()`, ensuring turning on auto-switch immediately aligns the active device with the top priority available endpoint.

---

## Part 5: Headset Wireless Reliability, Modern Standby & Background Tray Auto-Switch Hardening (v1.1.4)

28. **BUG-QA-28: Headset Connect Flash-Write Contention, Aggressive `0xB0` Polling & Zombie HID Handles (`ArctisNova7Device.cs`, `MainViewModel.cs`, `HardwareViewModel.cs`, `SystemPowerMonitor.cs`)** — `[FIXED]`
    * **Finding**: Users reported the Arctis Nova 7 frequently failing to connect to laptops and requiring repeated resets in SteelSeries GG. Forensic audit against decrypted `base_arctis_nova_7_gen2_tx.edevice` revealed five compounding root causes:
      1. `MainViewModel.OnPowerStateChanged(true)` unconditionally wrote `0x37` (mic volume) at `t = 0ms` mid-RF-handshake and scheduled `0x09` (`save_to_flash`, 1500ms MCU block) on **every single headset connect/reconnect**, risking NVRAM/MCU lockups if sleep/disconnect occurred during flash erase/program.
      2. `PollingLoop` hammered `0xB0` every `750ms` offline / `1000ms` online (~115k packets/day), violating the firmware's `30ms` inter-command spacing (`time-between-commands`), interfering with pairing/RF handshakes, and contending with `SteelSeriesEngine.exe` on `0xFFC0`. SteelSeries Engine itself never polls `0xB0` in a loop and relies on passive `0xFF00` sync interrupts (`0xB9`/`0xB7`/`0xBB`/`0x45`).
      3. `SendAndReceiveCommand` swallowed `IOException`/`ObjectDisposedException` and returned `null` without closing broken `_commandStream`, and `AsyncEventReaderLoop` never closed broken `_syncStream`, leaving zombie HID handles across USB disconnects/replugs or Modern Standby wake.
      4. `SystemEvents.PowerModeChanged` does not fire reliably on Windows 11 Modern Standby (`S0ix`) laptops, so HID handles were never released across standby transitions and queued `0x09` flash commits were not cancelled on disconnect/suspend.
      5. Hardware register writes (`0x37`, `0x39`, `0x3A`, `0xA3`, `0xAE`) did not verify `Status.IsHeadsetOnline` before writing to the dongle.
    * **Fix**:
      - Added `SystemPowerMonitor` using Win32 `PowrProf.dll!PowerRegisterSuspendResumeNotification` (`DEVICE_NOTIFY_CALLBACK`) alongside `SystemEvents.PowerModeChanged` to catch both S3 and Modern Standby S0ix transitions.
      - Removed unconditional `SetMicVolumeLevelAsync` from `MainViewModel.OnPowerStateChanged`; `HardwareViewModel` now heals hardware mic gain only if `0x20` readback after 1500ms settle genuinely reports `0` while config > 0.
      - Switched `ArctisNova7Device` to passive-first `_syncStream` + `HidSharp.DeviceList.Local.Changed` + `WM_DEVICECHANGE` event handling, backing off safety-net `0xB0` heartbeats to `10s` online / `15s` offline (and `10s` quiet when unpaired/pairing `0x00`/`0x01`), and yielding `_commandStream` cleanly whenever `SteelSeriesEngine` is running.
      - Enforced strict `35ms` inter-command pacing (`WaitCommandSpacingLocked`), `1600ms` post-`0x09` lockout, `1500ms` post-connect settle before `0x20`/`0xA0` readback, immediate `CancelPendingFlashCommit()` on disconnect/suspend, and immediate stream teardown on `IOException`/`ObjectDisposedException` or 2 consecutive command timeouts.

29. **BUG-QA-29: Background Tray Device Detection Missed Until Window Opened & `AudioSessionControl.Finalize()` Crash (`DeviceSwitchService.cs`, `WasapiSessionMixer.cs`, `AudioRoutingService.cs`, `App.xaml.cs`, `MainWindow.xaml.cs`)** — `[FIXED]`
    * **Finding**: New priority devices (Bluetooth speakers, HDMI/DP monitors, USB headsets) frequently failed to trigger auto-switching while NovaSonics sat in the system tray until the user opened the window. Additionally, `crash.log` recorded an unhandled `COMException (0x80070490)` inside `NAudio.CoreAudioApi.AudioSessionControl.Finalize()`. Root causes:
      1. `DeviceSwitchService`, `WasapiSessionMixer`, and `AudioRoutingService` instantiated `MMDeviceEnumerator` on the WPF UI STA thread during `App.OnStartup`, then invoked COM calls from MTA ThreadPool threads (`OnTopologyChangedDebounced`, `OnDefaultDeviceChanged`, `_sessionRefreshTimer`), causing cross-apartment STA/MTA marshaling stalls and silently swallowed exceptions (`catch { }`).
      2. Launching with `--minimized` hid `MainWindow` before `EnsureHandle()` created its Win32 `HWND`, preventing `SourceInitialized` (hotkeys, `WM_DEVICECHANGE`) and leaving `MainViewModel._isWindowActive = true` until first open/close.
      3. Failed `SwitchToDevice()` attempts during Bluetooth A2DP / HDMI activation still inserted the device into `_knownOnlineDeviceIds`, permanently suppressing retries; `_switchCooldownExpiry` dropped non-matching external PnP snap-backs; `_pendingDefaultDeviceExpiry` masked real default checks; and `"2- "` Windows USB re-enumeration prefixes broke priority matching.
      4. `DeviceSwitchService` had no fallback if `IMMNotificationClient` callbacks were dropped across Modern Standby or `AudioSrv` restarts.
    * **Fix**:
      - Migrated all `MMDeviceEnumerator` creation and `IMMNotificationClient` registration to MTA / apartment-local instances across `DeviceSwitchService`, `WasapiSessionMixer`, and `AudioRoutingService`.
      - Added `WindowInteropHelper.EnsureHandle()` + `SetUiActive(false)` on `--minimized` startup, hooked `WM_DEVICECHANGE` in `MainWindow.HwndHook`, and added a lightweight `5s` MTA topology watchdog in `DeviceSwitchService` that detects missed endpoint changes and auto-re-registers `IMMNotificationClient`.
      - Hardened `OnTopologyChangedDebounced` with failed-switch retry (up to 3× @ 1200ms without poisoning `_knownOnlineDeviceIds`), 1500ms post-connect verification (clearing `_pendingDefaultDeviceId` first), `_userManualOverrideDeviceId` tracking, and `NormalizeDeviceName()` stripping `"2- "` USB prefixes.
      - Wrapped every `AudioSessionControl` in `WasapiSessionMixer.RefreshSessions()` with deterministic disposal + `GC.SuppressFinalize()` to prevent `AudioSessionControl.Finalize()` crashes.

---

## Part 6: Codebase Stability, Concurrency, Responsiveness & Maintainability Audit (v1.1.5)

30. **BUG-QA-30: Headless Zombie Process, `UseSameDeviceOnAllChannels` Revert & Offline Device Equality (`MainWindow.xaml.cs`, `NovaSonicsConfig.cs`, `AudioDeviceModel.cs`, `DeviceManagerViewModel.cs`)** — `[FIXED]`
    * **Finding**: (1) With `ShutdownMode="OnExplicitShutdown"`, closing `MainWindow` when `StartMinimizedToTray == false` disposed `_notifyIcon` without calling `Application.Current.Shutdown()`, stranding a headless zombie process holding the single-instance mutex; (2) `NovaSonicsConfig.ValidateAndSanitize()`, `DeviceSwitchService.SwitchToDevice()`, and `MixerViewModel` silently forced `UseSameDeviceOnAllChannels = true` whenever channel device IDs matched; (3) `AudioDeviceModel.Equals()` treated all offline devices (`Id == ""`) as equal, breaking Move/Exclude/Drag-Drop when 2+ devices were offline; (4) `DeviceManagerViewModel.ReloadFromConfig()` triggered `SavePriorityList()` and overwrote newly imported `PriorityDevices`.
    * **Fix**: Called `Application.Current.Shutdown()` when closing without tray-minimize; removed automatic `UseSameDeviceOnAllChannels` overrides and synced state via `IConfigService.UseSameDeviceOnAllChannelsChanged`; updated `AudioDeviceModel.Equals()`/`GetHashCode()` to compare offline devices by `Name`; added `_isReloadingConfig` guard in `DeviceManagerViewModel.ReloadFromConfig()`.

31. **BUG-QA-31: `HICON` Double-Free, Unlocked `MMDevice` Races, Detached `AppSessionModel` & Double Attenuation (`WasapiSessionMixer.cs`, `AudioRoutingService.cs`, `AudioPolicyConfigInterop.cs`, `ConfigService.cs`)** — `[FIXED]`
    * **Finding**: (1) `WasapiSessionMixer` called `DestroyIcon(sysIcon.Handle)` before `using var sysIcon` disposed the same handle; (2) `_defaultRenderDevice`/`_defaultCaptureDevice` were read outside `_sessionLock` while `RebindEndpoint()` disposed them asynchronously; (3) slider volume changes executed COM calls synchronously on the WPF STA thread behind `_sessionLock` (held during disk/icon extraction); (4) `_trackedSessions` referenced detached `AppSessionModel` instances and `AppChannel.Master` sessions applied `MasterVolume` twice; (5) `AudioRoutingService` launched unordered fire-and-forget WinRT calls; (6) `NovaSonicsConfig` collections were mutated concurrently with `ConfigService.SaveImmediate()` serialization.
    * **Fix**: Removed double `DestroyIcon`; guarded all endpoint accesses under `_sessionLock` and moved process/icon extraction outside `_sessionLock`; offloaded slider volume/mute writes to a coalesced MTA worker; fixed `SetAppChannel()` tracked channel updates and `AppChannel.Master` session volume (`1.0f`); serialized WinRT routing via an ordered FIFO queue with `FlushAsync()`; added `IConfigService.SyncRoot` locking and a single reused debounce timer.

32. **BUG-QA-32: Uncoalesced HID Write Storms, Modern Standby Resume Races, UI Layout Thrashing & CI Release Wizard (`ArctisNova7Device.cs`, `DeviceSwitchService.cs`, `MixerView.xaml`, `EqualizerViewModel.cs`, `UpdateService.cs`, `release.yml`)** — `[FIXED]`
    * **Finding**: (1) Rapid EQ/Mic Gain slider drags queued dozens of concurrent `Task.Run` HID writes competing non-FIFO on `_ioLock`, while `CommitToFlashInternalAsync()` held `_ioLock` across `Thread.Sleep(1500)`; (2) `OnSystemResumed()` lacked generation guards against S0ix wake/suspend bounces, `TrySyncCaptureDevice()` leaked `MMDevice`s on `break;` and lacked `_isSwitchingEndpoint`, and `_knownOnlineDeviceIds` raced outside locks; (3) 5 peak meters animated `Border.Height` at 30 FPS under software `DropShadowEffect`, tray `DoubleClick`+`Click` triple-toggled the window, and 0px drag-drop stole button clicks; (4) `.github/workflows/release.yml` omitted `-SkipLocalUpdate`.
    * **Fix**: Added 60ms latest-value-wins HID write coalescing and lock-free `0x09` lockout tracking; added `Interlocked` resume-generation guards, `_knownOnlineLock`, full `MMDevice` disposal in `TrySyncCaptureDevice`, and shared singleton `SystemPowerMonitor`; switched peak meters to GPU `ScaleTransform` without `DropShadowEffect`, fixed drag thresholds + `ButtonBase`/`ComboBox` guards, removed tray `DoubleClick`, hardened `EqualizerViewModel`/`HardwareViewModel`/`UpdateService`, consolidated repeated code into `CoreAudioHelper`, pruned dead code, and passed `-SkipLocalUpdate` in CI.

---

## Part 7: Post-.NET 10 Upgrade Safety, Integrity, Polish & Automated Test Audit (v1.2.1)

33. **BUG-QA-33: `.NET 10` Upgrade Prerequisite & Orphaned DLL Cleanup, SHA-256 Updater Hardening, Decoupled Autostart, Clean-Exit Flash Flush & Code Quality (`NovaSonics.iss`, `UpdateService.cs`, `App.xaml.cs`, `ArctisNova7Device.cs`, `DeviceManagerViewModel.cs`, `WasapiSessionMixer.cs`, `MainWindow.xaml.cs`, `HardwareView.xaml`)** — `[FIXED]`
    * **Finding**: (1) Upgrading from v1.1.x (.NET 8) to v1.2.0 (.NET 10, `SelfContained=false`) lacked a `.NET 10 Desktop Runtime` prerequisite check in `NovaSonics.iss` / `update-portable.ps1` and left ~26 MB of obsolete v1.1.x DLLs (`Microsoft.Windows.SDK.NET.dll`, `WinRT.Runtime.dll`, `Microsoft.Toolkit.Uwp.Notifications.dll`, extra `NAudio.*.dll`) stranded in install/portable folders; (2) `UpdateService` stripped `Zone.Identifier` and executed installers without verifying a `SHA256SUMS.txt` digest or HTTPS GitHub origin, using predictable `%TEMP%` paths; (3) `HardwareView.xaml` allowed `HardwareMicVolume = 0`, contradicting `ValidateAndSanitize()` (`1..7`); (4) `App.OnStartup` unconditionally wrote `StartupHelper.SetEnabled(Config.StartMinimizedToTray)`, overwriting Inno Setup's unchecked startup choice and conflating autostart with minimize-to-tray; (5) `ArctisNova7Device.Stop()` discarded dirty coalesced writes and pending `0x09` EEPROM commits on clean exit; (6) `DeviceManagerViewModel` bypassed `IAudioRoutingService` FIFO queue on `CleanVolumeMixer`/`UseSameDeviceOnAllChannels`, `SetDefault` left stale `_userManualOverrideDeviceId`, `WasapiSessionMixer` did a full render rebind on capture-only changes, `ToastNotificationService` lacked empty/length guards + click-to-focus, and `MainWindow` ignored `RegisterHotKey` conflicts; (7) no automated unit test suite or `.NET 10` recommended analyzers were enabled.
    * **Fix**: Added `.NET 10.0 Desktop Runtime (x64)` checks (`NovaSonics.iss`, `update-portable.ps1`) and obsolete v1.1.x file pruning (`[InstallDelete]` + portable/local sync cleanup); generated `SHA256SUMS.txt` in `build-release.ps1` / `release.yml` and enforced HTTPS origin + SHA-256 verification + isolated random temp workspaces in `UpdateService` and `update-portable.ps1`; set Hardware Mic Gain slider `Minimum="1"`; decoupled `LaunchAtStartup`, `StartMinimizedToTray`, and `GlobalHotkeysEnabled` (with live conflict detection in Settings); added bounded clean-exit HID flush in `ArctisNova7Device.Stop()`; routed `DeviceManagerViewModel` resets through `IAudioRoutingService` and synced `MixerViewModel` immediately; cleared manual override on `SwitchToDevice`; added lightweight `RebindCaptureEndpoint()`; hardened `ToastNotificationService` + wired `BalloonTipClicked` + added Settings update badge/toast; modernized P/Invoke (`[LibraryImport]`), `[GeneratedRegex]`, `System.Threading.Lock`, `[JsonSerializable]`, and enabled `<AnalysisLevel>latest-recommended</AnalysisLevel>` at 0 warnings; added `NovaSonics.Tests` xUnit suite covering config, HID protocol, audio helpers, updater/toast sanitization, and ViewModels.

---

## Part 8: Post-Review Upgrade Safety, HID Exit Concurrency & Updater Hardening (v1.2.2)

34. **BUG-QA-34: Review Follow-Up Hardening — Silent `.NET 10` Upgrade Abort, `HKLM32` Detection, Race-Free Exit HID Flush, Redirect Validation & Script Fixes (`NovaSonics.iss`, `ArctisNova7Device.cs`, `UpdateService.cs`, `update-portable.ps1`, `App.xaml.cs`, `HardwareViewModel.cs`, `WasapiSessionMixer.cs`, `DeviceManagerViewModel.cs`, `build-release.ps1`)** — `[FIXED]`
    * **Finding**: (1) `NovaSonics.iss` queried `HKLM64` instead of `HKLM32` (`WOW6432Node`, where .NET x64 Desktop Runtime registers `sharedfx`) and skipped the runtime check under `WizardSilent()`, risking silent `v1.1.x` in-app upgrades overwriting working installs on PCs lacking `.NET 10`; (2) `ArctisNova7Device.FlushPendingWritesAndCommitOnExit()` raced with an in-flight `DrainPendingWrites()` and could leave a background flush thread running past `1200ms` into `CloseStreams()` / `HidSharpLibrary.ManualShutdown()`; (3) `update-portable.ps1` had unbraced `"$tempZipPath:Zone.Identifier"` (evaluating to `".Identifier"`), lacked `HKLM32`/`ProgramW6432` checks, and `build-release.ps1` only relaunched `C:\Program Files\NovaSonics`; (4) `UpdateService` advertised `IsUpdateAvailable` without requiring `SHA256SUMS.txt` and did not validate HTTP redirect hops; (5) `App.OnStartup` still gated `--minimized` on `StartMinimizedToTray` and called `StartupHelper.SetEnabled` inside `SyncRoot`; (6) `HardwareViewModel.SettingsSyncedFromDevice` did not clamp offline `MicVolumeLevel = 0` to `1..7`, `DelayedSilentUpdateCheckAsync` could overwrite active update progress text, and `WasapiSessionMixer.RebindCaptureEndpoint()` needlessly churned an unchanged Multimedia capture handle on `Role.Communications` changes.
    * **Fix**: Fixed `NovaSonics.iss` to check `HKLM32`/`InstallLocation` and abort silent setups cleanly before `StopNovaSonicsProcess()` if `.NET 10` is missing; serialized `ArctisNova7Device` shutdown flush via `_drainIdleEvent` + cancellation-aware `WaitCommandSpacingLocked(ct)` + synchronous `CommitToFlashCore(ct)`; fixed `update-portable.ps1` `Unblock-File`/`${tempZipPath}:Zone.Identifier`, `WOW6432Node` + `ProgramW6432` runtime checks, `-UseBasicParsing`, graceful close before force-kill, and `build-release.ps1` per-user relaunch; required both trusted download + checksum URLs in `UpdateService` and validated every redirect hop (`AllowAutoRedirect = false`); decoupled `--minimized` startup from `StartMinimizedToTray`, extracted `IStartupService` for registry-free tests, clamped `HardwareMicVolume` in `SettingsSyncedFromDevice`, guarded `DelayedSilentUpdateCheckAsync` against `IsBusyUpdating`, skipped no-op capture swaps in `RebindCaptureEndpoint()`, upgraded `Microsoft.NET.Test.Sdk` to `18.13.0`, and expanded xUnit coverage.

---

## Part 9: Duplicate & Ghost Audio Device Deduplication (v1.2.3)

35. **BUG-QA-35: Duplicate Audio Device Cards from Renamed Bluetooth Stacks, USB Re-Enumeration & Unreferenced Ghost Endpoints (`DeviceSwitchService.cs`, `NovaSonicsConfig.cs`, `AudioDeviceModel.cs`, `CoreAudioHelper.cs`, `DeviceManagerViewModel.cs`, `DeviceManagerView.xaml`)** — `[FIXED]`
    * **Finding**: `RefreshDevices()` enumerated `DeviceState.All` and grouped solely by raw `FriendlyName`, causing duplicate device cards in two common Windows scenarios: (1) Intel SST (`INTELAUDIO`) and Microsoft Bluetooth (`BTHENUM`) leaving separate endpoints for the same Bluetooth speaker/headset after rename (sharing `ContainerId` and `BTHENUM` MAC+service GUID); (2) USB port re-enumeration producing both `(Device)` (`NotPresent`) and `(2- Device)` (`Active`). Unreferenced `NotPresent`/`Disabled` ghost endpoints cluttered the priority list, reordering persisted duplicates into `config.json`, and the UI lacked a way to permanently forget stale offline devices.
    * **Fix**: Added three-stage deduplication (`BuildPlaybackDevices`) collapsing exact name, normalized USB prefix (`NormalizeDeviceName`), and hardware identity (`bt:<mac>:<service>` / non-base `cid:<containerId>:<formFactor>`) while preserving simultaneously active dual endpoints; filtered unreferenced `NotPresent`/`Disabled` ghosts; preserved priority inheritance from non-excluded aliases without letting excluded ghost aliases exclude active endpoints; deduplicated normalized names in `NovaSonicsConfig.ValidateAndSanitize()`; and added `CanRemove` + **Forget** (`RemoveOfflineDeviceCommand`) in Device Manager to permanently purge stale offline entries and their aliases.

---

## Part 10: Idle CPU, COM Churn & Laptop Power-Efficiency Hardening

36. **BUG-QA-36: 1 Hz HID `TimeoutException` Churn, Full WASAPI Session Teardown & Redundant COM Polling (`ArctisNova7Device.cs`, `WasapiSessionMixer.cs`, `MainViewModel.cs`, `DeviceSwitchService.cs`)** — `[FIXED]`
    * **Finding**: Idle power-efficiency profiling identified four background wakeup and COM-churn hotspots: (1) `ArctisNova7Device._syncStream` set `ReadTimeout = 1000`, throwing and catching a `TimeoutException` every second forever while idle (plus 500ms/1000ms sleep polling while unplugged/suspended); (2) `WasapiSessionMixer.RefreshSessions()` ran every 1s active / 5s tray and unconditionally tore down every `TrackedSession`, re-registered `SessionEventClient` COM callbacks, called `Process.GetProcessById`, spawned `Task.Run` COM disposal, and dispatched `Dispatcher.BeginInvoke` + `SessionsRefreshed` even when nothing changed or while hidden in the tray; (3) `PollPeaks()` re-queried `MMDevice.State` and `MMDevice.AudioMeterInformation` COM properties at 30 FPS and polled `MasterPeakValue` on inactive/paused and `Master`-channel sessions; (4) `DeviceSwitchService._watchdogTimer` woke every 5s to enumerate `MMDeviceEnumerator` despite event-driven `IMMNotificationClient` and `WM_DEVICECHANGE`.
    * **Fix**:
      - Switched `ArctisNova7Device._syncStream.ReadTimeout` to `Timeout.Infinite` (verified clean unblock via `WinHidStream._closeEventHandle` on `CloseStreams()`/`CloseSyncStreamOnly()`, bounded task join in `Stop()`, and 0 Hz `_syncWakeEvent` park when suspended or unplugged).
      - Refactored `WasapiSessionMixer.RefreshSessions()` to reconcile sessions incrementally by stable identity (`AudioSessionControl.GetSessionInstanceIdentifier` with fallback), keeping unchanged `TrackedSession`/`SessionEventClient` instances and cached process info intact, disposing only removed/expired sessions (preserving `GC.SuppressFinalize`), diffing visible UI snapshots to skip redundant `Dispatcher.BeginInvoke` (and all hidden-tray UI dispatches until restored via a single sync on `SetActive(true)` with deduplicated transitions in `MainViewModel`), and backing off `_sessionRefreshTimer` in tray from `5000ms` to `15000ms`.
      - Cached `AudioMeterInformation` on render/capture bind/rebind (invalidating on error, healing on refresh) and tracked live `TrackedSession.IsActive` via `SessionEventClient.OnStateChanged` to skip peak polling on inactive/paused and `Master` sessions.
      - Tuned `DeviceSwitchService._watchdogTimer` from `5000ms` to `10000ms` and added xUnit tests covering session identity keys, incremental reconciliation, snapshot diffing, tray UI gating, peak-poll filtering, and timer constants.

---

## Part 11: Hardware Controls, Tray Quick Menu, Routing Durability, AutoEQ & Customizable Hotkeys (v2.1.0)

37. **QA-37: Protocol Safety & Concurrency Verification for Console Feature Additions (`ArctisNova7Device.cs`, `DeviceSwitchService.cs`, `WasapiSessionMixer.cs`, `EqualizerViewModel.cs`, `AutoEqParser.cs`, `HardwareViewModel.cs`, `MainWindow.xaml.cs`)** — `[VERIFIED]`
    * **Hardware Safety & Protocol Parity**:
      - Verified `0xB0[10]` (`mic_mute`, non-zero = muted) and `0x52[3]` (`micEnabled`, zero = muted) polarity consistency in `ArctisNova7Device`, clearing `IsHardwareMicMuted` on offline/disconnect and keeping physical headset mute visually distinct from Windows software `MicMuted`.
      - Enforced firmware safety gate on `0xB0[8]` (`bt_power_default`) and `0xB0[9]` (`bt_call_default`): surfaced as read-only telemetry because write opcodes are not verified in `.edevice` specs.
      - Per-target coalesced EQ queue (`Dictionary<EqualizerTarget, float[]>`) prevents concurrent 2.4 GHz (`0x00`), Bluetooth (`0x01`), and Microphone (`0x02`, Low Shelf `4` / Peaking `1` / High Shelf `5`) writes from clobbering one another while preserving 35ms spacing and 2.5s debounced `0x09` EEPROM commits.
    * **Volume Feedback Loop & GUID Healing Guards**:
      - Per-device Master volume recall applies target volume inside `WasapiSessionMixer.RebindEndpoint` before attaching `OnVolumeNotification` (with `_isUpdatingFromInternal = true`) and records external Windows changes against `_defaultRenderDeviceName` rather than a potentially stale UI selection, preventing previous-device clobbering or feedback loops.
      - Durable channel routing healing (`HealChannelDeviceGuids`) matches missing MMDevice GUIDs via normalized names and `AliasNames` while strictly preserving `UseSameDeviceOnAllChannels`.
    * **Tray Handle Safety, Input Bounds & Hotkey Validation**:
      - Dynamic `ContextMenuStrip.Opening` rebuilds strictly from cached in-memory ViewModel state (zero COM calls on UI thread) and recursively disposes replaced `ToolStripItem` trees to guarantee zero WinForms/GDI handle leaks and 0.0% idle tray CPU.
      - `AutoEqParser` enforces a `256 KB` file size cap, validates malformed `GraphicEQ:` and EqualizerAPO biquad filters, and clamps output to `[-10, +10] dB` in `0.5 dB` steps.
      - Customizable `HotkeyBindings` migrate seamlessly from older `config.json` files (adding `ToggleMicMute` = `Ctrl+Alt+Shift+M`), require at least one modifier + non-modifier key, prevent duplicates, report per-action OS `RegisterHotKey` conflicts, and remain fully compatible with `NovaSonicsJsonContext` source-gen serialization.



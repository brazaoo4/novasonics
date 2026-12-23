using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HidSharp;
using NovaSonics.Models;

namespace NovaSonics.Services
{
    public class ArctisNova7Device : IHeadsetService
    {
        public const int VendorId = 0x1038;

        // Verified SteelSeries Arctis Nova 7 Wireless Family PIDs (from decrypted .edevice specifications)
        // Gen1 (0x2202, 0x2206, 0x220A, 0x223A, 0x2258, 0x227A) uses 0-4 battery scale.
        // Upgrade / Gen2 (0x22A1, 0x227E, 0x2298, 0x229E, 0x22A5, 0x22A7) uses 1-100% battery scale.
        public static readonly int[] SupportedPids =
        {
            0x22A1, // Arctis Nova 7 (Upgrade TX)
            0x227E, // Arctis Nova 7 Gen 2 TX
            0x2202, // Arctis Nova 7 Gen 1 TX
            0x2206, // Arctis Nova 7X Gen 1 TX
            0x220A, // Arctis Nova 7P Gen 1 TX
            0x223A, // Arctis Nova 7 Diablo IV Edition TX
            0x2258, // Arctis Nova 7 White TX
            0x227A, // Arctis Nova 7 Dota 2 Edition TX
            0x2298, // Arctis Nova 7P Gen 2 TX
            0x229E, // Arctis Nova 7X Gen 2 TX
            0x22A5, // Arctis Nova 7X Upgrade TX
            0x22A7, // Arctis Nova 7P Upgrade TX
        };

        private static readonly HashSet<int> LegacyBatteryScalePids = new()
        {
            0x2202, 0x2206, 0x220A, 0x223A, 0x2258, 0x227A
        };

        // Firmware timing specification from base_arctis_nova_7_gen2_tx.edevice:
        // (define (time-between-commands) 30) and 1500ms lockout after 0x09 save_to_flash.
        private const int CommandSpacingMs = 35;
        private const int FlashSaveBlockMs = 1500;
        private const int FlashCommitDebounceMs = 2500;
        private const int WriteCoalesceMs = 60;
        private const int PostConnectSettleMs = 1500;
        internal const int SyncStreamReadTimeoutMs = Timeout.Infinite;

        private readonly bool _ownsPowerMonitor;
        private SystemPowerMonitor? _powerMonitor;

        private volatile HidStream? _commandStream; // MI_03 Col01 (UsagePage 0xFFC0, Usage 0x0001)
        private volatile HidStream? _syncStream;    // MI_03 Col02 (UsagePage 0xFF00, Usage 0x0001)
        private string? _commandDevicePath;
        private int _activePid;
        private byte _lastConnectionByte = 0x02;
        private int _consecutiveCommandTimeouts;
        private DateTime _nextAllowedCommandUtc = DateTime.MinValue;
        private bool _hasInitialStatusRead;
        private int _settingsSyncGeneration;
        private int _resumeGeneration;

        private CancellationTokenSource? _cts;
        private AutoResetEvent? _pollWakeEvent;
        private AutoResetEvent? _syncWakeEvent;
        private Task? _pollingTask;
        private Task? _asyncReaderTask;
        private readonly Lock _ioLock = new();
        private readonly Lock _flashTimerLock = new();
        private System.Threading.Timer? _flashCommitDebounceTimer;
        private volatile bool _hasPendingFlashCommit;

        // Latest-value-wins coalesced write queue: prevents slider drags from flooding _ioLock out of order
        private readonly Lock _writeQueueLock = new();
        private readonly Dictionary<byte, byte> _pendingRegisterWrites = new();
        private readonly Dictionary<EqualizerTarget, float[]> _pendingEqWrites = new();
        private TaskCompletionSource<bool>? _pendingWriteFlushTcs;
        private System.Threading.Timer? _writeCoalesceTimer;
        private int _isDrainingWrites;
        private readonly ManualResetEventSlim _drainIdleEvent = new(initialState: true);
        private volatile bool _isStopping;

        // Cached SteelSeriesEngine process presence check (avoids full OS process snapshots on rapid calls)
        private DateTime _lastGgCheckUtc = DateTime.MinValue;
        private bool _cachedGgRunning;

        private float _previousBalance = float.NaN;
        private bool? _lastNotifiedOnline;

        public HeadsetStatusModel Status { get; } = new();

        public event EventHandler<HeadsetStatusModel>? StatusUpdated;
        public event EventHandler<float>? ChatMixChanged;
        public event EventHandler<bool>? PowerStateChanged;
        public event EventHandler? SettingsSyncedFromDevice;

        private volatile bool _isSuspended;
        private volatile bool _forceStatusQuery;

        public ArctisNova7Device(SystemPowerMonitor? sharedPowerMonitor = null)
        {
            if (sharedPowerMonitor != null)
            {
                _powerMonitor = sharedPowerMonitor;
                _ownsPowerMonitor = false;
            }
            else
            {
                _ownsPowerMonitor = true;
            }
        }

        public void Start()
        {
            if (_cts != null) return;
            _isStopping = false;
            _cts = new CancellationTokenSource();
            _pollWakeEvent = new AutoResetEvent(false);
            _syncWakeEvent = new AutoResetEvent(false);

            lock (_flashTimerLock)
            {
                _flashCommitDebounceTimer = new System.Threading.Timer(
                    _ => { _ = CommitToFlashInternalAsync(); },
                    null,
                    Timeout.Infinite,
                    Timeout.Infinite);
            }

            lock (_writeQueueLock)
            {
                _writeCoalesceTimer = new System.Threading.Timer(
                    _ => DrainPendingWrites(),
                    null,
                    Timeout.Infinite,
                    Timeout.Infinite);
            }

            try
            {
                if (_powerMonitor == null && _ownsPowerMonitor)
                {
                    _powerMonitor = new SystemPowerMonitor();
                }
                if (_powerMonitor != null)
                {
                    _powerMonitor.Suspending += OnSystemSuspending;
                    _powerMonitor.Resumed += OnSystemResumed;
                }
            }
            catch { }

            try
            {
                DeviceList.Local.Changed += OnHidDeviceListChanged;
            }
            catch { }

            try
            {
                if (!IsSteelSeriesEngineRunning() && EnsureConnected())
                {
                    byte[]? resp = SendAndReceiveCommand(0xB0);
                    if (resp != null && resp.Length >= 8 && resp[1] == 0xB0)
                    {
                        _hasInitialStatusRead = true;
                        bool isOnline = ApplyStatusResponse(resp, suppressPowerEvent: true);
                        lock (_ioLock)
                        {
                            _lastNotifiedOnline = isOnline;
                        }
                        StatusUpdated?.Invoke(this, Status);
                        if (isOnline)
                        {
                            ScheduleHardwareSettingsSync(PostConnectSettleMs);
                        }
                    }
                }
            }
            catch { }

            var token = _cts.Token;
            _pollingTask = Task.Run(() => PollingLoop(token));
            _asyncReaderTask = Task.Run(() => AsyncEventReaderLoop(token));
        }

        public void Stop()
        {
            // Persist any dirty coalesced EQ/register changes to headset EEPROM on clean exit
            FlushPendingWritesAndCommitOnExit();

            var cts = _cts;
            _cts = null;
            try { cts?.Cancel(); } catch { }
            try { _pollWakeEvent?.Set(); } catch { }
            try { _syncWakeEvent?.Set(); } catch { }

            try
            {
                DeviceList.Local.Changed -= OnHidDeviceListChanged;
            }
            catch { }

            if (_powerMonitor != null)
            {
                try
                {
                    _powerMonitor.Suspending -= OnSystemSuspending;
                    _powerMonitor.Resumed -= OnSystemResumed;
                    if (_ownsPowerMonitor)
                    {
                        _powerMonitor.Dispose();
                    }
                }
                catch { }
                if (_ownsPowerMonitor) _powerMonitor = null;
            }

            ClearPendingWrites(disposeTimer: true);
            CancelPendingFlashCommit(disposeTimer: true);
            CloseStreams();

            var pollingTask = _pollingTask;
            var readerTask = _asyncReaderTask;
            _pollingTask = null;
            _asyncReaderTask = null;
            try
            {
                var running = new List<Task>(2);
                if (pollingTask != null) running.Add(pollingTask);
                if (readerTask != null) running.Add(readerTask);
                if (running.Count > 0)
                {
                    Task.WaitAll(running.ToArray(), 500);
                }
            }
            catch { }

            try { _pollWakeEvent?.Dispose(); } catch { }
            _pollWakeEvent = null;
            try { _syncWakeEvent?.Dispose(); } catch { }
            _syncWakeEvent = null;
            try { cts?.Dispose(); } catch { }
        }

        public void NotifyDeviceTopologyChanged()
        {
            if (_isSuspended) return;
            _forceStatusQuery = true;
            try { _pollWakeEvent?.Set(); } catch { }
        }

        private void OnHidDeviceListChanged(object? sender, DeviceListChangedEventArgs e)
        {
            NotifyDeviceTopologyChanged();
        }

        private void OnSystemSuspending(object? sender, EventArgs e)
        {
            _isSuspended = true;
            Interlocked.Increment(ref _resumeGeneration);
            Interlocked.Increment(ref _settingsSyncGeneration);
            ClearPendingWrites(disposeTimer: false);
            CancelPendingFlashCommit(disposeTimer: false);
            CloseStreams();
        }

        private void OnSystemResumed(object? sender, EventArgs e)
        {
            int gen = Interlocked.Increment(ref _resumeGeneration);
            var token = _cts?.Token ?? CancellationToken.None;
            Task.Run(async () =>
            {
                try
                {
                    // Allow USB root hubs and wireless dongle endpoints 2500ms to settle after wake (S3 or Modern Standby)
                    await Task.Delay(2500, token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                // Abort if another suspend/resume cycle occurred while waiting
                if (token.IsCancellationRequested || Volatile.Read(ref _resumeGeneration) != gen) return;
                _isSuspended = false;
                CloseStreams();
                _forceStatusQuery = true;
                try { _pollWakeEvent?.Set(); } catch { }
                try { _syncWakeEvent?.Set(); } catch { }
            });
        }

        private void CancelPendingFlashCommit(bool disposeTimer = false)
        {
            _hasPendingFlashCommit = false;
            lock (_flashTimerLock)
            {
                if (disposeTimer)
                {
                    try { _flashCommitDebounceTimer?.Dispose(); } catch { }
                    _flashCommitDebounceTimer = null;
                }
                else
                {
                    try { _flashCommitDebounceTimer?.Change(Timeout.Infinite, Timeout.Infinite); } catch { }
                }
            }
        }

        private void FlushPendingWritesAndCommitOnExit()
        {
            _isStopping = true;

            // Stop coalesce timer so no new background drains race with exit teardown
            lock (_writeQueueLock)
            {
                try { _writeCoalesceTimer?.Change(Timeout.Infinite, Timeout.Infinite); } catch { }
            }

            if (_isSuspended || !Status.IsHeadsetOnline || IsSteelSeriesEngineRunning())
            {
                return;
            }

            bool hasStream;
            lock (_ioLock)
            {
                hasStream = _commandStream != null;
            }
            if (!hasStream)
            {
                return;
            }

            bool isDrainActive = Volatile.Read(ref _isDrainingWrites) != 0;
            bool hasPendingWrites;
            lock (_writeQueueLock)
            {
                hasPendingWrites = _pendingRegisterWrites.Count > 0 || _pendingEqWrites.Count > 0;
            }

            if (!isDrainActive && !hasPendingWrites && !_hasPendingFlashCommit)
            {
                return;
            }

            try
            {
                using var flushCts = new CancellationTokenSource(1200);
                var token = flushCts.Token;

                var flushTask = Task.Run(() =>
                {
                    // Wait for any already in-flight drain before inspecting queues or flash dirty state
                    try { _drainIdleEvent.Wait(token); }
                    catch (OperationCanceledException) { return; }

                    DrainPendingWrites(token);

                    if (_hasPendingFlashCommit && !token.IsCancellationRequested)
                    {
                        CancelPendingFlashCommit(disposeTimer: false);
                        _ = CommitToFlashCore(token);
                    }
                });

                // Wait for bounded flush + any in-flight HID write to complete before CloseStreams/ManualShutdown
                if (!flushTask.Wait(1800))
                {
                    flushCts.Cancel();
                    _ = flushTask.Wait(600);
                }
            }
            catch { }
        }

        private void ClearPendingWrites(bool disposeTimer)
        {
            TaskCompletionSource<bool>? tcs;
            lock (_writeQueueLock)
            {
                _pendingRegisterWrites.Clear();
                _pendingEqWrites.Clear();
                tcs = _pendingWriteFlushTcs;
                _pendingWriteFlushTcs = null;

                if (disposeTimer)
                {
                    try { _writeCoalesceTimer?.Dispose(); } catch { }
                    _writeCoalesceTimer = null;
                }
                else
                {
                    try { _writeCoalesceTimer?.Change(Timeout.Infinite, Timeout.Infinite); } catch { }
                }
            }
            tcs?.TrySetResult(false);
        }

        private void CloseStreams()
        {
            CancelPendingFlashCommit(disposeTimer: false);
            lock (_ioLock)
            {
                try { _commandStream?.Dispose(); } catch { }
                try { _syncStream?.Dispose(); } catch { }
                _commandStream = null;
                _syncStream = null;
                _commandDevicePath = null;
                _consecutiveCommandTimeouts = 0;
            }
        }

        private void CloseCommandStreamOnly()
        {
            CancelPendingFlashCommit(disposeTimer: false);
            lock (_ioLock)
            {
                try { _commandStream?.Dispose(); } catch { }
                _commandStream = null;
                _commandDevicePath = null;
                _consecutiveCommandTimeouts = 0;
            }
        }

        private void CloseSyncStreamOnly(HidStream? expectedStream = null)
        {
            lock (_ioLock)
            {
                if (expectedStream != null && !ReferenceEquals(_syncStream, expectedStream))
                {
                    return;
                }
                try { _syncStream?.Dispose(); } catch { }
                _syncStream = null;
            }
        }

        private void HandleFatalStreamError()
        {
            ClearPendingWrites(disposeTimer: false);
            CloseStreams();
            Status.IsDeviceConnected = false;
            Status.IsCharging = false;
            Status.IsHardwareMicMuted = false;
            Status.IsGen2PeqSupported = false;
            Status.HasBluetoothTelemetry = false;
            Interlocked.Increment(ref _settingsSyncGeneration);
            NotifyPowerState(false);
            StatusUpdated?.Invoke(this, Status);
        }

        private void NotifyPowerState(bool isOnline)
        {
            bool changed;
            lock (_ioLock)
            {
                changed = (_lastNotifiedOnline != isOnline);
                if (!changed) return;
                _lastNotifiedOnline = isOnline;
                Status.IsHeadsetOnline = isOnline;
            }

            if (!isOnline)
            {
                Interlocked.Increment(ref _settingsSyncGeneration);
                ClearPendingWrites(disposeTimer: false);
                CancelPendingFlashCommit(disposeTimer: false);
                Status.IsCharging = false;
                Status.IsHardwareMicMuted = false;
            }

            PowerStateChanged?.Invoke(this, isOnline);
        }

        private bool IsSteelSeriesEngineRunning()
        {
            var now = DateTime.UtcNow;
            if ((now - _lastGgCheckUtc).TotalSeconds < 10)
            {
                return _cachedGgRunning;
            }

            try
            {
                var procs = Process.GetProcessesByName("SteelSeriesEngine");
                bool running = procs.Length > 0;
                for (int i = 0; i < procs.Length; i++)
                {
                    try { procs[i].Dispose(); } catch { }
                }
                _cachedGgRunning = running;
                _lastGgCheckUtc = now;
                return running;
            }
            catch
            {
                return false;
            }
        }

        private bool WaitCommandSpacingLocked(CancellationToken cancelToken = default)
        {
            if (cancelToken.IsCancellationRequested) return false;
            var now = DateTime.UtcNow;
            if (now < _nextAllowedCommandUtc)
            {
                int waitMs = Math.Min((int)Math.Ceiling((_nextAllowedCommandUtc - now).TotalMilliseconds), FlashSaveBlockMs + 250);
                if (waitMs > 0)
                {
                    if (cancelToken.CanBeCanceled)
                    {
                        try { cancelToken.WaitHandle.WaitOne(waitMs); } catch { }
                    }
                    else
                    {
                        var cts = _cts;
                        if (cts != null)
                        {
                            try { cts.Token.WaitHandle.WaitOne(waitMs); } catch { }
                        }
                        else
                        {
                            Thread.Sleep(waitMs);
                        }
                    }
                }
            }
            return !cancelToken.IsCancellationRequested;
        }

        private static string GetProductNameSafe(HidDevice dev)
        {
            try { return dev.GetProductName() ?? string.Empty; }
            catch { return string.Empty; }
        }

        private bool EnsureConnected()
        {
            lock (_ioLock)
            {
                if (_commandStream != null && _syncStream != null) return true;

                try
                {
                    var vendorDevices = DeviceList.Local.GetHidDevices(VendorId).ToList();
                    var devices = vendorDevices.Where(d => SupportedPids.Contains(d.ProductID)).ToList();

                    // Product-string fallback for future Nova 7 hardware revision PIDs
                    if (devices.Count == 0)
                    {
                        devices = vendorDevices
                            .Where(d => GetProductNameSafe(d).Contains("Arctis Nova 7", StringComparison.OrdinalIgnoreCase))
                            .ToList();
                    }

                    if (devices.Count == 0)
                    {
                        if (_commandStream != null || _syncStream != null)
                        {
                            try { _commandStream?.Dispose(); } catch { }
                            try { _syncStream?.Dispose(); } catch { }
                            _commandStream = null;
                            _syncStream = null;
                            _commandDevicePath = null;
                        }
                        Status.IsDeviceConnected = false;
                        Status.IsGen2PeqSupported = false;
                        Status.HasBluetoothTelemetry = false;
                        return false;
                    }

                    if (_commandStream == null)
                    {
                        // 1. Locate Command Interface (UsagePage 0xFFC0, MI_03 / Col01, 65-byte report)
                        var cmdDev = devices.FirstOrDefault(d =>
                            d.GetMaxInputReportLength() == 65 &&
                            d.GetMaxOutputReportLength() == 65 &&
                            (GetUsagePageSafe(d) == 0xFFC0 ||
                             (d.DevicePath.Contains("&mi_03", StringComparison.OrdinalIgnoreCase) &&
                              !d.DevicePath.Contains("&mi_05", StringComparison.OrdinalIgnoreCase) &&
                              !d.DevicePath.Contains("col02", StringComparison.OrdinalIgnoreCase))));

                        cmdDev ??= devices.FirstOrDefault(d =>
                            d.GetMaxInputReportLength() == 65 &&
                            d.GetMaxOutputReportLength() == 65 &&
                            GetUsagePageSafe(d) == 0xFFC0);

                        if (cmdDev != null && cmdDev.TryOpen(out HidStream? openedCmd))
                        {
                            _commandStream = openedCmd;
                            _commandDevicePath = cmdDev.DevicePath;
                            _activePid = cmdDev.ProductID;
                            _consecutiveCommandTimeouts = 0;
                            _commandStream.ReadTimeout = 500;
                            _commandStream.WriteTimeout = 500;
                            Status.IsDeviceConnected = true;
                            Status.IsGen2PeqSupported = IsGen2PeqPid(_activePid);
                            Status.DeviceModelName = _activePid switch
                            {
                                0x22A1 or 0x227E or 0x2202 => "Nova 7",
                                0x2206 or 0x229E or 0x22A5 => "Nova 7X",
                                0x220A or 0x2298 or 0x22A7 => "Nova 7P",
                                0x223A => "Nova 7 D4",
                                0x2258 => "Nova 7 White",
                                0x227A => "Nova 7 Dota2",
                                _ => "Arctis Nova 7"
                            };
                        }
                    }

                    if (_syncStream == null)
                    {
                        // 2. Locate Sync Interrupt Interface (UsagePage 0xFF00, MI_05 / Col02)
                        var syncDev = devices.FirstOrDefault(d =>
                            !string.Equals(d.DevicePath, _commandDevicePath, StringComparison.OrdinalIgnoreCase) &&
                            (GetUsagePageSafe(d) == 0xFF00 ||
                             d.DevicePath.Contains("&mi_05", StringComparison.OrdinalIgnoreCase) ||
                             d.DevicePath.Contains("col02", StringComparison.OrdinalIgnoreCase)));

                        if (syncDev != null && syncDev.TryOpen(out HidStream? openedSync))
                        {
                            // Blocking overlapped HID read: WinHidStream.Dispose() signals _closeEventHandle
                            // to abort pending ReadFile immediately without 1 Hz TimeoutException wakeups.
                            openedSync.ReadTimeout = SyncStreamReadTimeoutMs;
                            _syncStream = openedSync;
                            try { _syncWakeEvent?.Set(); } catch { }
                        }
                    }

                    return _commandStream != null;
                }
                catch
                {
                    Status.IsDeviceConnected = false;
                    return false;
                }
            }
        }

        private static uint GetUsagePageSafe(HidDevice dev)
        {
            try
            {
                var desc = dev.GetReportDescriptor();
                var item = desc.DeviceItems.FirstOrDefault();
                if (item != null && item.Usages.GetAllValues().Any())
                {
                    uint fullUsage = item.Usages.GetAllValues().FirstOrDefault();
                    return (fullUsage >> 16) & 0xFFFF;
                }
            }
            catch { }
            return 0;
        }

        internal static bool IsGen2PeqPid(int pid) => pid != 0 && !LegacyBatteryScalePids.Contains(pid);

        internal static bool ParseMicMuteFromStatus(ReadOnlySpan<byte> resp) =>
            resp.Length > 10 && resp[10] != 0;

        // REA_FINDINGS.md §2.3: 0x52 micStatusEvent reports payload[3] = micEnabled (0 = muted, non-zero = active)
        internal static bool ParseMicMuteFromSyncEvent(ReadOnlySpan<byte> payload) =>
            payload.Length > 3 && payload[3] == 0;

        internal static bool TryParseBluetoothTelemetry(ReadOnlySpan<byte> resp, out int btPowerDefault, out int btCallDefault)
        {
            if (resp.Length >= 10 && resp[8] <= 1 && resp[9] <= 2)
            {
                btPowerDefault = resp[8];
                btCallDefault = resp[9];
                return true;
            }
            btPowerDefault = 0;
            btCallDefault = 0;
            return false;
        }

        internal static int DecodeBatteryPercent(int pid, byte rawBattery)
        {
            return LegacyBatteryScalePids.Contains(pid)
                ? Math.Clamp(rawBattery * 25, 0, 100)
                : Math.Clamp((int)rawBattery, 0, 100);
        }

        private int DecodeBatteryPercent(byte rawBattery) => DecodeBatteryPercent(_activePid, rawBattery);

        internal static float ComputeChatMixBalance(byte rawGame, byte rawChat)
        {
            int g = Math.Clamp((int)rawGame, 0, 100);
            int c = Math.Clamp((int)rawChat, 0, 100);

            // Calculate balance: -1.0 (Full Game) to +1.0 (Full Chat), 0.0 = Center
            float rawBalance = Math.Clamp((c - g) / 100.0f, -1.0f, 1.0f);

            // Center detent deadzone snap: when dial is within 5% of center (or both >= 95), snap strictly to 0.0f
            return (Math.Abs(rawBalance) < 0.05f || (g >= 95 && c >= 95)) ? 0.0f : rawBalance;
        }

        internal bool UpdateChatMixAttenuation(byte rawGame, byte rawChat, bool fromWheel)
        {
            int g = Math.Clamp((int)rawGame, 0, 100);
            int c = Math.Clamp((int)rawChat, 0, 100);
            Status.GameAttenuation = g;
            Status.ChatAttenuation = c;

            float balance = ComputeChatMixBalance(rawGame, rawChat);
            Status.Balance = balance;

            // Center resets the software mix, not the physical wheel. A repeated
            // position must leave that reset intact, but even a one-step turn
            // (0x45) must take control again. Filter jitter only on status polls.
            if (balance == _previousBalance) return false;
            if (!fromWheel && balance != 0f && _previousBalance != 0f &&
                Math.Abs(balance - _previousBalance) < 0.025f) return false;

            _previousBalance = balance;
            ChatMixChanged?.Invoke(this, balance);
            return true;
        }

        internal bool ApplyStatusResponse(byte[] resp, bool suppressPowerEvent = false)
        {
            byte connByte = resp[2];      // [0] Not paired, [1] Searching, [2] Paired offline, [3] Paired connected
            byte battByte = resp[3];      // Gen2/Upgrade: 1..100%; Gen1: 0..4 (*25%)
            byte chargeByte = resp[4];    // [0] Disconnected, [1] Charging, [2] Plugged not charging, [3] Discharging

            _lastConnectionByte = connByte;
            bool isOnline = (connByte == 0x03);
            Status.IsHeadsetOnline = isOnline;
            Status.IsCharging = isOnline && (chargeByte == 0x01);

            if (isOnline)
            {
                int pct = DecodeBatteryPercent(battByte);
                if (pct > 0)
                {
                    Status.BatteryPercent = pct;
                }
            }

            if (TryParseBluetoothTelemetry(resp, out int btPower, out int btCall))
            {
                Status.BluetoothPowerDefault = btPower;
                Status.BluetoothCallDefault = btCall;
                Status.HasBluetoothTelemetry = true;
            }

            if (resp.Length > 10)
            {
                Status.IsHardwareMicMuted = isOnline && ParseMicMuteFromStatus(resp);
            }
            else if (!isOnline)
            {
                Status.IsHardwareMicMuted = false;
            }

            UpdateChatMixAttenuation(resp[5], resp[6], fromWheel: false);

            if (!suppressPowerEvent && _lastNotifiedOnline != isOnline)
            {
                NotifyPowerState(isOnline);
                if (isOnline)
                {
                    ScheduleHardwareSettingsSync(PostConnectSettleMs);
                }
            }

            return isOnline;
        }

        private void ScheduleHardwareSettingsSync(int delayMs)
        {
            int gen = Interlocked.Increment(ref _settingsSyncGeneration);
            var token = _cts?.Token ?? CancellationToken.None;
            Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(delayMs, token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                if (token.IsCancellationRequested || _isSuspended) return;
                if (Volatile.Read(ref _settingsSyncGeneration) != gen) return;
                if (!Status.IsHeadsetOnline) return;
                if (IsSteelSeriesEngineRunning()) return;

                ReadHardwareSettingsFromDevice();
            });
        }

        private void WaitInterruptible(int milliseconds, CancellationToken token)
        {
            var wake = _pollWakeEvent;
            if (wake == null)
            {
                token.WaitHandle.WaitOne(milliseconds);
                return;
            }
            try
            {
                WaitHandle.WaitAny(new WaitHandle[] { wake, token.WaitHandle }, milliseconds);
            }
            catch { }
        }

        private void PollingLoop(CancellationToken token)
        {
            if (_hasInitialStatusRead)
            {
                WaitInterruptible(_syncStream != null ? 10000 : 3000, token);
            }

            while (!token.IsCancellationRequested)
            {
                if (_isSuspended)
                {
                    WaitInterruptible(1000, token);
                    continue;
                }

                if (IsSteelSeriesEngineRunning())
                {
                    if (_commandStream != null)
                    {
                        CloseCommandStreamOnly();
                    }
                    WaitInterruptible(5000, token);
                    continue;
                }

                bool wasConnectedBefore = _commandStream != null;
                bool forced = _forceStatusQuery;
                _forceStatusQuery = false;

                try
                {
                    if (!EnsureConnected())
                    {
                        NotifyPowerState(false);
                        StatusUpdated?.Invoke(this, Status);
                        WaitInterruptible(5000, token);
                        continue;
                    }

                    if (!wasConnectedBefore)
                    {
                        token.WaitHandle.WaitOne(150);
                        if (token.IsCancellationRequested) break;
                    }

                    byte[]? resp = SendAndReceiveCommand(0xB0);
                    if (resp != null && resp.Length >= 8 && resp[1] == 0xB0)
                    {
                        ApplyStatusResponse(resp);
                        StatusUpdated?.Invoke(this, Status);
                    }
                    else if (forced && _commandStream == null)
                    {
                        StatusUpdated?.Invoke(this, Status);
                    }
                }
                catch
                {
                    HandleFatalStreamError();
                }

                int nextWaitMs;
                if (_commandStream == null)
                {
                    nextWaitMs = 5000;
                }
                else if (_lastConnectionByte == 0x00 || _lastConnectionByte == 0x01)
                {
                    nextWaitMs = 10000;
                }
                else if (_syncStream != null)
                {
                    nextWaitMs = Status.IsHeadsetOnline ? 10000 : 15000;
                }
                else
                {
                    nextWaitMs = 3000;
                }

                WaitInterruptible(nextWaitMs, token);
            }
        }

        private void ReadHardwareSettingsFromDevice()
        {
            try
            {
                if (_isSuspended || !Status.IsHeadsetOnline) return;

                if (Status.BatteryPercent <= 0)
                {
                    byte[]? statusResp = SendAndReceiveCommand(0xB0);
                    if (statusResp != null && statusResp.Length >= 8 && statusResp[1] == 0xB0)
                    {
                        ApplyStatusResponse(statusResp);
                        StatusUpdated?.Invoke(this, Status);
                    }
                }

                if (!Status.IsHeadsetOnline) return;

                // 0x20 audio_settings: [0x00, 0x20, mic_volume (0-7), sidetone (0-3), volume_limiter (0-1)]
                byte[]? audioResp = SendAndReceiveCommand(0x20);
                if (audioResp != null && audioResp.Length >= 5 && audioResp[1] == 0x20)
                {
                    bool isAllZero = audioResp[2] == 0 && audioResp[3] == 0 && audioResp[4] == 0;
                    if (!isAllZero)
                    {
                        if (audioResp[2] <= 7) Status.MicVolumeLevel = audioResp[2];
                        if (audioResp[3] <= 3) Status.SidetoneLevel = audioResp[3];
                        if (audioResp[4] <= 1) Status.VolumeLimiterEnabled = audioResp[4] == 1;
                    }
                }

                if (!Status.IsHeadsetOnline) return;

                // 0xA0 ux_settings: [0x00, 0xA0, inactivity_timer (0-255), muted_mic_brightness (0-3)]
                byte[]? uxResp = SendAndReceiveCommand(0xA0);
                if (uxResp != null && uxResp.Length >= 4 && uxResp[1] == 0xA0)
                {
                    Status.InactiveTimerMinutes = uxResp[2];
                    if (uxResp[3] <= 3) Status.MicMuteBrightness = uxResp[3];
                }

                SettingsSyncedFromDevice?.Invoke(this, EventArgs.Empty);
            }
            catch { }
        }

        private static void WaitForSyncStreamOrCancel(WaitHandle[]? waitHandles, CancellationToken token)
        {
            if (waitHandles != null)
            {
                try
                {
                    WaitHandle.WaitAny(waitHandles, Timeout.Infinite);
                    return;
                }
                catch { }
            }

            try { token.WaitHandle.WaitOne(500); } catch { }
        }

        private void AsyncEventReaderLoop(CancellationToken token)
        {
            byte[] buffer = new byte[65];
            var syncWake = _syncWakeEvent;
            WaitHandle[]? waitHandles = syncWake != null
                ? new WaitHandle[] { syncWake, token.WaitHandle }
                : null;

            while (!token.IsCancellationRequested)
            {
                if (_isSuspended)
                {
                    WaitForSyncStreamOrCancel(waitHandles, token);
                    continue;
                }

                HidStream? stream = _syncStream;
                if (stream == null)
                {
                    WaitForSyncStreamOrCancel(waitHandles, token);
                    continue;
                }

                try
                {
                    int read = stream.Read(buffer, 0, buffer.Length);
                    if (read <= 0)
                    {
                        CloseSyncStreamOnly(stream);
                        if (token.IsCancellationRequested) break;
                        token.WaitHandle.WaitOne(250);
                        continue;
                    }

                    if (read >= 3)
                    {
                        ProcessSyncEventPacket(buffer.AsSpan(0, read));
                    }
                }
                catch (TimeoutException)
                {
                    // Defensive fallback if a stream implementation does not honor Timeout.Infinite
                }
                catch (Exception ex) when (ex is IOException || ex is ObjectDisposedException || ex is UnauthorizedAccessException)
                {
                    CloseSyncStreamOnly(stream);
                    if (token.IsCancellationRequested) break;
                    if (!_isSuspended)
                    {
                        _forceStatusQuery = true;
                        try { _pollWakeEvent?.Set(); } catch { }
                        token.WaitHandle.WaitOne(500);
                    }
                }
                catch
                {
                    CloseSyncStreamOnly(stream);
                    if (token.IsCancellationRequested) break;
                    if (!_isSuspended)
                    {
                        token.WaitHandle.WaitOne(500);
                    }
                }
            }
        }

        internal void ProcessSyncEventPacket(ReadOnlySpan<byte> buffer)
        {
            if (buffer.Length < 3) return;
            byte cmd = buffer[1];
            if (cmd == 0x45 && buffer.Length >= 4) // Real-time ChatMix dial turn
            {
                if (UpdateChatMixAttenuation(buffer[2], buffer[3], fromWheel: true))
                {
                    StatusUpdated?.Invoke(this, Status);
                }
            }
            else if (cmd == 0x52 && buffer.Length >= 4) // Physical mic mute button toggled (payload[3] = micEnabled)
            {
                bool muted = Status.IsHeadsetOnline && ParseMicMuteFromSyncEvent(buffer);
                if (Status.IsHardwareMicMuted != muted)
                {
                    Status.IsHardwareMicMuted = muted;
                    StatusUpdated?.Invoke(this, Status);
                }
            }
            else if (cmd == 0xB7) // Battery event (implies PAIRED_CONNECTED)
            {
                int pct = DecodeBatteryPercent(buffer[2]);
                if (pct > 0)
                {
                    Status.BatteryPercent = pct;
                }
                if (_lastNotifiedOnline != true)
                {
                    _lastConnectionByte = 0x03;
                    NotifyPowerState(true);
                    ScheduleHardwareSettingsSync(PostConnectSettleMs);
                }
                StatusUpdated?.Invoke(this, Status);
            }
            else if (cmd == 0xB9) // Connection event
            {
                _lastConnectionByte = buffer[2];
                bool isOnline = (buffer[2] == 0x03);
                if (_lastNotifiedOnline != isOnline)
                {
                    NotifyPowerState(isOnline);
                    if (isOnline)
                    {
                        ScheduleHardwareSettingsSync(PostConnectSettleMs);
                    }
                    StatusUpdated?.Invoke(this, Status);
                }
            }
            else if (cmd == 0xBB) // Charging event
            {
                Status.IsCharging = Status.IsHeadsetOnline && (buffer[2] == 0x01);
                StatusUpdated?.Invoke(this, Status);
            }
            else if (cmd == 0x37 && buffer[2] <= 7) // Passive mic volume sync
            {
                Status.MicVolumeLevel = buffer[2];
                SettingsSyncedFromDevice?.Invoke(this, EventArgs.Empty);
            }
            else if (cmd == 0x39 && buffer[2] <= 3) // Passive sidetone sync
            {
                Status.SidetoneLevel = buffer[2];
                SettingsSyncedFromDevice?.Invoke(this, EventArgs.Empty);
            }
            else if (cmd == 0x3A && buffer[2] <= 1) // Passive volume limiter sync
            {
                Status.VolumeLimiterEnabled = buffer[2] == 1;
                SettingsSyncedFromDevice?.Invoke(this, EventArgs.Empty);
            }
            else if (cmd == 0xA3) // Passive inactivity timer sync
            {
                Status.InactiveTimerMinutes = buffer[2];
                SettingsSyncedFromDevice?.Invoke(this, EventArgs.Empty);
            }
            else if (cmd == 0xAE && buffer[2] <= 3) // Passive mic mute brightness sync
            {
                Status.MicMuteBrightness = buffer[2];
                SettingsSyncedFromDevice?.Invoke(this, EventArgs.Empty);
            }
        }

        private byte[]? SendAndReceiveCommand(byte commandId, params byte[] args)
        {
            bool fatalError = false;
            try
            {
                lock (_ioLock)
                {
                    var cmdStream = _commandStream;
                    if (_isSuspended || cmdStream == null) return null;

                    try
                    {
                        WaitCommandSpacingLocked();
                        if (_isSuspended || _commandStream == null) return null;

                        // Drain up to 4 stale unread input reports from ring buffer without spinning
                        int oldTimeout = cmdStream.ReadTimeout;
                        try
                        {
                            cmdStream.ReadTimeout = 5;
                            byte[] drainBuf = new byte[65];
                            for (int d = 0; d < 4; d++)
                            {
                                try
                                {
                                    int drained = cmdStream.Read(drainBuf, 0, drainBuf.Length);
                                    if (drained <= 0) break;
                                }
                                catch (TimeoutException)
                                {
                                    break;
                                }
                            }
                        }
                        finally
                        {
                            try { cmdStream.ReadTimeout = oldTimeout; } catch { }
                        }

                        byte[] packet = new byte[65];
                        packet[0] = 0x00; // Report ID 0
                        packet[1] = commandId;
                        for (int i = 0; i < args.Length && (i + 2) < 65; i++)
                        {
                            packet[i + 2] = args[i];
                        }

                        cmdStream.Write(packet, 0, packet.Length);

                        byte[] response = new byte[65];
                        int bytesRead = cmdStream.Read(response, 0, response.Length);
                        _nextAllowedCommandUtc = DateTime.UtcNow.AddMilliseconds(CommandSpacingMs);
                        _consecutiveCommandTimeouts = 0;

                        if (bytesRead > 0)
                        {
                            if (response.Length >= 2 && response[1] != commandId)
                            {
                                try
                                {
                                    byte[] secondResp = new byte[65];
                                    int secondRead = cmdStream.Read(secondResp, 0, secondResp.Length);
                                    if (secondRead > 0 && secondResp[1] == commandId)
                                        return secondResp;
                                }
                                catch (TimeoutException)
                                {
                                    return null;
                                }
                            }
                            return response;
                        }
                        return null;
                    }
                    catch (TimeoutException)
                    {
                        _nextAllowedCommandUtc = DateTime.UtcNow.AddMilliseconds(CommandSpacingMs);
                        _consecutiveCommandTimeouts++;
                        if (_consecutiveCommandTimeouts >= 2)
                        {
                            fatalError = true;
                        }
                        return null;
                    }
                    catch (Exception ex) when (ex is IOException || ex is ObjectDisposedException || ex is UnauthorizedAccessException)
                    {
                        fatalError = true;
                        return null;
                    }
                    catch
                    {
                        return null;
                    }
                }
            }
            finally
            {
                if (fatalError)
                {
                    HandleFatalStreamError();
                }
            }
        }

        private bool SendWriteRegister(byte commandId, byte arg, CancellationToken cancelToken = default)
        {
            bool fatalError = false;
            try
            {
                lock (_ioLock)
                {
                    var cmdStream = _commandStream;
                    if (cancelToken.IsCancellationRequested || _isSuspended || cmdStream == null || !Status.IsHeadsetOnline) return false;

                    try
                    {
                        if (!WaitCommandSpacingLocked(cancelToken)) return false;
                        if (_isSuspended || _commandStream == null || !Status.IsHeadsetOnline) return false;

                        byte[] packet = new byte[65];
                        packet[0] = 0x00;
                        packet[1] = commandId;
                        packet[2] = arg;

                        cmdStream.Write(packet, 0, packet.Length);
                        _nextAllowedCommandUtc = DateTime.UtcNow.AddMilliseconds(CommandSpacingMs);
                        return true;
                    }
                    catch (Exception ex) when (ex is IOException || ex is ObjectDisposedException || ex is UnauthorizedAccessException)
                    {
                        fatalError = true;
                        return false;
                    }
                    catch
                    {
                        return false;
                    }
                }
            }
            finally
            {
                if (fatalError)
                {
                    HandleFatalStreamError();
                }
            }
        }

        private Task EnqueueCoalescedRegisterWrite(byte opcode, byte val)
        {
            if (_cts == null) return Task.CompletedTask;
            TaskCompletionSource<bool> tcs;
            lock (_writeQueueLock)
            {
                if (_writeCoalesceTimer == null) return Task.CompletedTask;
                _pendingRegisterWrites[opcode] = val;
                _pendingWriteFlushTcs ??= new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                tcs = _pendingWriteFlushTcs;
                try { _writeCoalesceTimer.Change(WriteCoalesceMs, Timeout.Infinite); } catch { }
            }
            return tcs.Task;
        }

        private Task EnqueueCoalescedEqWrite(float[] bands, EqualizerTarget target)
        {
            if (_cts == null) return Task.CompletedTask;
            float[] copy = new float[10];
            Array.Copy(bands, copy, 10);

            TaskCompletionSource<bool> tcs;
            lock (_writeQueueLock)
            {
                if (_writeCoalesceTimer == null) return Task.CompletedTask;
                _pendingEqWrites[target] = copy;
                _pendingWriteFlushTcs ??= new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                tcs = _pendingWriteFlushTcs;
                try { _writeCoalesceTimer.Change(WriteCoalesceMs, Timeout.Infinite); } catch { }
            }
            return tcs.Task;
        }

        private void DrainPendingWrites() => DrainPendingWrites(CancellationToken.None);

        private void DrainPendingWrites(CancellationToken cancelToken)
        {
            if (Interlocked.CompareExchange(ref _isDrainingWrites, 1, 0) != 0) return;
            _drainIdleEvent.Reset();

            try
            {
                while (!cancelToken.IsCancellationRequested)
                {
                    List<KeyValuePair<byte, byte>> regBatch;
                    List<KeyValuePair<EqualizerTarget, float[]>> eqBatch;
                    TaskCompletionSource<bool>? batchTcs;

                    lock (_writeQueueLock)
                    {
                        if (_pendingRegisterWrites.Count == 0 && _pendingEqWrites.Count == 0)
                        {
                            batchTcs = _pendingWriteFlushTcs;
                            _pendingWriteFlushTcs = null;
                            batchTcs?.TrySetResult(true);
                            break;
                        }

                        regBatch = _pendingRegisterWrites.ToList();
                        _pendingRegisterWrites.Clear();
                        eqBatch = _pendingEqWrites.ToList();
                        _pendingEqWrites.Clear();
                        batchTcs = _pendingWriteFlushTcs;
                        _pendingWriteFlushTcs = null;
                    }

                    bool anyWritten = false;
                    foreach (var kv in regBatch)
                    {
                        if (cancelToken.IsCancellationRequested) break;
                        if (SendWriteRegister(kv.Key, kv.Value, cancelToken))
                        {
                            anyWritten = true;
                        }
                    }

                    foreach (var eq in eqBatch)
                    {
                        if (cancelToken.IsCancellationRequested) break;
                        if (WriteEqualizerBandsInternal(eq.Value, eq.Key, cancelToken))
                        {
                            anyWritten = true;
                        }
                    }

                    if (anyWritten)
                    {
                        QueueFlashCommit();
                    }

                    batchTcs?.TrySetResult(anyWritten);
                }
            }
            finally
            {
                Interlocked.Exchange(ref _isDrainingWrites, 0);
                _drainIdleEvent.Set();

                // Check if new writes arrived right as we released the drain gate
                if (!_isStopping && !cancelToken.IsCancellationRequested)
                {
                    bool hasMore;
                    lock (_writeQueueLock)
                    {
                        hasMore = _pendingRegisterWrites.Count > 0 || _pendingEqWrites.Count > 0;
                    }
                    if (hasMore)
                    {
                        try { _writeCoalesceTimer?.Change(0, Timeout.Infinite); } catch { }
                    }
                }
            }
        }

        private void QueueFlashCommit()
        {
            if (_isSuspended || !Status.IsHeadsetOnline) return;
            _hasPendingFlashCommit = true;
            if (_isStopping) return;
            lock (_flashTimerLock)
            {
                try { _flashCommitDebounceTimer?.Change(FlashCommitDebounceMs, Timeout.Infinite); } catch { }
            }
        }

        public async Task<bool> CommitToFlashAsync()
        {
            CancelPendingFlashCommit(disposeTimer: false);
            // Wait for any in-flight drain and flush coalesced EQ/register writes immediately before committing EEPROM
            await Task.Run(() =>
            {
                try { _drainIdleEvent.Wait(1500); } catch { }
                DrainPendingWrites();
            });
            return await CommitToFlashInternalAsync();
        }

        private Task<bool> CommitToFlashInternalAsync() => Task.Run(() => CommitToFlashCore(CancellationToken.None));

        private bool CommitToFlashCore(CancellationToken cancelToken)
        {
            _hasPendingFlashCommit = false;
            bool fatalError = false;
            bool committed = false;
            try
            {
                if (cancelToken.IsCancellationRequested || _isSuspended || !Status.IsHeadsetOnline || IsSteelSeriesEngineRunning()) return false;

                lock (_ioLock)
                {
                    var cmdStream = _commandStream;
                    if (cancelToken.IsCancellationRequested || _isSuspended || cmdStream == null || !Status.IsHeadsetOnline) return false;

                    try
                    {
                        if (!WaitCommandSpacingLocked(cancelToken)) return false;
                        if (_isSuspended || _commandStream == null || !Status.IsHeadsetOnline) return false;

                        byte[] savePacket = new byte[65];
                        savePacket[0] = 0x00;
                        savePacket[1] = 0x09;
                        cmdStream.Write(savePacket, 0, savePacket.Length);
                        // Enforce 1600ms firmware lockout via _nextAllowedCommandUtc without holding _ioLock during sleep
                        _nextAllowedCommandUtc = DateTime.UtcNow.AddMilliseconds(FlashSaveBlockMs + 100);
                        committed = true;
                    }
                    catch (Exception ex) when (ex is IOException || ex is ObjectDisposedException || ex is UnauthorizedAccessException)
                    {
                        fatalError = true;
                    }
                    catch { }
                }
            }
            finally
            {
                if (fatalError)
                {
                    HandleFatalStreamError();
                }
            }
            return committed;
        }

        public Task SetSidetoneAsync(int level)
        {
            byte val = (byte)Math.Clamp(level, 0, 3);
            Status.SidetoneLevel = val;
            return EnqueueCoalescedRegisterWrite(0x39, val);
        }

        public Task SetInactiveTimerAsync(int minutes)
        {
            byte val = (byte)Math.Clamp(minutes, 0, 255);
            Status.InactiveTimerMinutes = val;
            return EnqueueCoalescedRegisterWrite(0xA3, val);
        }

        public Task SetMicMuteBrightnessAsync(int level)
        {
            byte val = (byte)Math.Clamp(level, 0, 3);
            Status.MicMuteBrightness = val;
            return EnqueueCoalescedRegisterWrite(0xAE, val);
        }

        public Task SetMicVolumeLevelAsync(int level)
        {
            byte val = (byte)Math.Clamp(level, 1, 7);
            Status.MicVolumeLevel = val;
            return EnqueueCoalescedRegisterWrite(0x37, val);
        }

        public Task SetVolumeLimiterAsync(bool enabled)
        {
            byte val = (byte)(enabled ? 1 : 0);
            Status.VolumeLimiterEnabled = enabled;
            return EnqueueCoalescedRegisterWrite(0x3A, val);
        }

        public Task SetEqualizerBandsAsync(float[] bands, EqualizerTarget target = EqualizerTarget.Wireless24G)
        {
            if (bands == null || bands.Length != 10) return Task.CompletedTask;
            return EnqueueCoalescedEqWrite(bands, target);
        }

        internal static (ushort[] Freqs, byte[] FilterTypes, byte PresetSlot) GetGen2PeqSpec(EqualizerTarget target) => target switch
        {
            EqualizerTarget.Microphone => (
                new ushort[] { 31, 62, 125, 250, 500, 1000, 2000, 4000, 8000, 16000 },
                new byte[] { 4, 1, 1, 1, 1, 1, 1, 1, 1, 5 }, // Low Shelf (4), Peaking (1), High Shelf (5)
                (byte)0x01),
            _ => (
                new ushort[] { 32, 64, 125, 250, 500, 1000, 2000, 4000, 8000, 16000 },
                new byte[] { 1, 1, 1, 1, 1, 1, 1, 1, 1, 1 },
                (byte)0x01)
        };

        internal static byte[] BuildGen2PeqPacketForTarget(EqualizerTarget target, ReadOnlySpan<float> gainsDb)
        {
            var (freqs, filterTypes, _) = GetGen2PeqSpec(target);
            return BuildGen2PeqPacket((byte)target, freqs, filterTypes, gainsDb);
        }

        internal static byte[] BuildGen1EqPacket(ReadOnlySpan<float> bands)
        {
            byte[] packet = new byte[65];
            packet[0] = 0x00;
            packet[1] = 0x33;
            int count = Math.Min(bands.Length, 10);
            for (int i = 0; i < count; i++)
            {
                float clamped = Math.Clamp(float.IsFinite(bands[i]) ? bands[i] : 0f, -10.0f, 10.0f);
                packet[2 + i] = (byte)Math.Clamp((int)Math.Round(2 * (10.0f + clamped)), 0, 40);
            }
            return packet;
        }

        internal static byte[] BuildGen2PresetNamePacket(byte connectionType, byte presetSlot, string presetName)
        {
            byte[] namePkt = new byte[65];
            namePkt[0] = 0x00;
            namePkt[1] = 0xA7;
            namePkt[2] = connectionType;
            namePkt[3] = presetSlot;
            byte[] nameBytes = System.Text.Encoding.ASCII.GetBytes((presetName ?? string.Empty) + "\0");
            Array.Copy(nameBytes, 0, namePkt, 4, Math.Min(nameBytes.Length, 61));
            return namePkt;
        }

        internal static byte[] BuildGen2PeqPacket(
            byte connectionType,
            ReadOnlySpan<ushort> freqs,
            ReadOnlySpan<byte> filterTypes,
            ReadOnlySpan<float> gainsDb)
        {
            byte[] bandPkt = new byte[65];
            bandPkt[0] = 0x00;
            bandPkt[1] = 0x33;
            bandPkt[2] = connectionType;

            const ushort qFactor = 1414;
            int count = Math.Min(10, Math.Min(freqs.Length, Math.Min(filterTypes.Length, gainsDb.Length)));
            for (int i = 0; i < count; i++)
            {
                int offset = 3 + (i * 6);
                ushort f = freqs[i];
                float clampedDb = Math.Clamp(float.IsFinite(gainsDb[i]) ? gainsDb[i] : 0f, -12.0f, 12.0f);
                sbyte gainByte = (sbyte)Math.Clamp((int)Math.Round(clampedDb * 10f), -120, 120);

                bandPkt[offset] = (byte)(f & 0xFF);
                bandPkt[offset + 1] = (byte)((f >> 8) & 0xFF);
                bandPkt[offset + 2] = filterTypes[i];
                bandPkt[offset + 3] = (byte)gainByte;
                bandPkt[offset + 4] = (byte)(qFactor & 0xFF);
                bandPkt[offset + 5] = (byte)((qFactor >> 8) & 0xFF);
            }
            return bandPkt;
        }

        private bool WriteGen2PeqLocked(
            HidStream cmdStream,
            byte connectionType,
            byte presetSlot,
            string presetName,
            ushort[] freqs,
            byte[] filterTypes,
            float[] gainsDb,
            CancellationToken cancelToken = default)
        {
            // Packet 1: 0xA7 preset name
            if (!WaitCommandSpacingLocked(cancelToken)) return false;
            byte[] namePkt = BuildGen2PresetNamePacket(connectionType, presetSlot, presetName);
            cmdStream.Write(namePkt, 0, namePkt.Length);
            _nextAllowedCommandUtc = DateTime.UtcNow.AddMilliseconds(CommandSpacingMs);

            // Packet 2: 0x33 PEQ 10 bands (60 bytes payload: uint16 freq LE, uint8 type, int8 gain*10, uint16 Q=1414 LE)
            if (!WaitCommandSpacingLocked(cancelToken)) return false;
            byte[] bandPkt = BuildGen2PeqPacket(connectionType, freqs, filterTypes, gainsDb);
            cmdStream.Write(bandPkt, 0, bandPkt.Length);
            _nextAllowedCommandUtc = DateTime.UtcNow.AddMilliseconds(CommandSpacingMs);

            // Packet 3: 0x27 update_complete trigger (DSP reconfiguration)
            if (!WaitCommandSpacingLocked(cancelToken)) return false;
            byte[] updatePkt = new byte[65];
            updatePkt[0] = 0x00;
            updatePkt[1] = 0x27;
            cmdStream.Write(updatePkt, 0, updatePkt.Length);
            _nextAllowedCommandUtc = DateTime.UtcNow.AddMilliseconds(CommandSpacingMs);
            return true;
        }

        private bool WriteEqualizerBandsInternal(float[] bands, EqualizerTarget target, CancellationToken cancelToken = default)
        {
            bool fatalError = false;
            try
            {
                lock (_ioLock)
                {
                    var cmdStream = _commandStream;
                    if (cancelToken.IsCancellationRequested || _isSuspended || cmdStream == null || !Status.IsHeadsetOnline) return false;

                    try
                    {
                        if (LegacyBatteryScalePids.Contains(_activePid))
                        {
                            // Gen 1 (0x2202, 0x2206, 0x220A, etc.) supports only 2.4 GHz 10-byte Graphic EQ
                            if (target != EqualizerTarget.Wireless24G) return false;
                            if (!WaitCommandSpacingLocked(cancelToken)) return false;
                            byte[] packet = BuildGen1EqPacket(bands);
                            cmdStream.Write(packet, 0, packet.Length);
                            _nextAllowedCommandUtc = DateTime.UtcNow.AddMilliseconds(CommandSpacingMs);
                            return true;
                        }

                        var (freqs, filterTypes, presetSlot) = GetGen2PeqSpec(target);
                        return WriteGen2PeqLocked(cmdStream, (byte)target, presetSlot, "Custom", freqs, filterTypes, bands, cancelToken);
                    }
                    catch (Exception ex) when (ex is IOException || ex is ObjectDisposedException || ex is UnauthorizedAccessException)
                    {
                        fatalError = true;
                        return false;
                    }
                    catch
                    {
                        return false;
                    }
                }
            }
            finally
            {
                if (fatalError)
                {
                    HandleFatalStreamError();
                }
            }
        }

        public Task ResetMicrophoneDspAndGainAsync()
        {
            return Task.Run(() =>
            {
                bool fatalError = false;
                try
                {
                    lock (_ioLock)
                    {
                        var cmdStream = _commandStream;
                        if (_isSuspended || cmdStream == null || !Status.IsHeadsetOnline) return;

                        try
                        {
                            if (!LegacyBatteryScalePids.Contains(_activePid))
                            {
                                ushort[] micFreqs = { 31, 62, 125, 250, 500, 1000, 2000, 4000, 8000, 16000 };
                                byte[] filterTypes = { 4, 1, 1, 1, 1, 1, 1, 1, 1, 5 }; // Low Shelf (4), Peaking (1), High Shelf (5)
                                float[] flatGains = new float[10];
                                WriteGen2PeqLocked(cmdStream, 0x02, 0x00, "Flat", micFreqs, filterTypes, flatGains);
                            }

                            // Restore Hardware Mic Gain to 7 (100% hardware mic volume)
                            WaitCommandSpacingLocked();
                            byte[] micPkt = new byte[65];
                            micPkt[0] = 0x00;
                            micPkt[1] = 0x37;
                            micPkt[2] = 0x07;
                            cmdStream.Write(micPkt, 0, micPkt.Length);
                            _nextAllowedCommandUtc = DateTime.UtcNow.AddMilliseconds(CommandSpacingMs);

                            Status.MicVolumeLevel = 7;
                            QueueFlashCommit();
                        }
                        catch (Exception ex) when (ex is IOException || ex is ObjectDisposedException || ex is UnauthorizedAccessException)
                        {
                            fatalError = true;
                        }
                        catch { }
                    }
                }
                finally
                {
                    if (fatalError)
                    {
                        HandleFatalStreamError();
                    }
                }
            });
        }

        public void Dispose()
        {
            Stop();
            try { _drainIdleEvent.Dispose(); } catch { }
            GC.SuppressFinalize(this);
        }
    }
}

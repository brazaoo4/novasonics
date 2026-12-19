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
            0x22A1, // Arctis Nova 7 (Upgrade TX - active hardware on this system)
            0x227E, // Arctis Nova 7 Gen 2 TX
            0x2202, // Arctis Nova 7 Gen 1 TX
            0x2206, // Arctis Nova 7X Gen 1 TX
            0x220A, // Arctis Nova 7P Gen 1 TX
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
        private const int PostConnectSettleMs = 1500;

        private HidStream? _commandStream; // MI_03 Col01 (UsagePage 0xFFC0, Usage 0x0001)
        private HidStream? _syncStream;    // MI_03 Col02 (UsagePage 0xFF00, Usage 0x0001)
        private string? _commandDevicePath;
        private int _activePid;
        private byte _lastConnectionByte = 0x02;
        private int _consecutiveCommandTimeouts;
        private DateTime _nextAllowedCommandUtc = DateTime.MinValue;
        private bool _hasInitialStatusRead;
        private int _settingsSyncGeneration;

        private CancellationTokenSource? _cts;
        private AutoResetEvent? _pollWakeEvent;
        private SystemPowerMonitor? _powerMonitor;
        private readonly object _ioLock = new();
        private readonly object _flashTimerLock = new();
        private System.Threading.Timer? _flashCommitDebounceTimer;
        private float _previousBalance = float.NaN;
        private bool? _lastNotifiedOnline;

        public HeadsetStatusModel Status { get; } = new();

        public event EventHandler<HeadsetStatusModel>? StatusUpdated;
        public event EventHandler<float>? ChatMixChanged;
        public event EventHandler<bool>? PowerStateChanged;
        public event EventHandler? SettingsSyncedFromDevice;

        private volatile bool _isSuspended;
        private volatile bool _forceStatusQuery;

        public void Start()
        {
            if (_cts != null) return;
            _cts = new CancellationTokenSource();
            _pollWakeEvent = new AutoResetEvent(false);

            try
            {
                _powerMonitor = new SystemPowerMonitor();
                _powerMonitor.Suspending += OnSystemSuspending;
                _powerMonitor.Resumed += OnSystemResumed;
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
            Task.Run(() => PollingLoop(token));
            Task.Run(() => AsyncEventReaderLoop(token));
        }

        public void Stop()
        {
            var cts = _cts;
            _cts = null;
            try { cts?.Cancel(); } catch { }
            try { _pollWakeEvent?.Set(); } catch { }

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
                    _powerMonitor.Dispose();
                }
                catch { }
                _powerMonitor = null;
            }

            CancelPendingFlashCommit();
            CloseStreams();

            try { _pollWakeEvent?.Dispose(); } catch { }
            _pollWakeEvent = null;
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
            Interlocked.Increment(ref _settingsSyncGeneration);
            CancelPendingFlashCommit();
            CloseStreams();
        }

        private void OnSystemResumed(object? sender, EventArgs e)
        {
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

                if (token.IsCancellationRequested) return;
                _isSuspended = false;
                CloseStreams();
                _forceStatusQuery = true;
                try { _pollWakeEvent?.Set(); } catch { }
            });
        }

        private void CancelPendingFlashCommit()
        {
            lock (_flashTimerLock)
            {
                _flashCommitDebounceTimer?.Dispose();
                _flashCommitDebounceTimer = null;
            }
        }

        private void CloseStreams()
        {
            CancelPendingFlashCommit();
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
            CancelPendingFlashCommit();
            lock (_ioLock)
            {
                try { _commandStream?.Dispose(); } catch { }
                _commandStream = null;
                _commandDevicePath = null;
                _consecutiveCommandTimeouts = 0;
            }
        }

        private void CloseSyncStreamOnly()
        {
            lock (_ioLock)
            {
                try { _syncStream?.Dispose(); } catch { }
                _syncStream = null;
            }
        }

        private void HandleFatalStreamError()
        {
            CloseStreams();
            Status.IsDeviceConnected = false;
            Status.IsCharging = false;
            Interlocked.Increment(ref _settingsSyncGeneration);
            if (_lastNotifiedOnline != false)
            {
                NotifyPowerState(false);
            }
            StatusUpdated?.Invoke(this, Status);
        }

        private void NotifyPowerState(bool isOnline)
        {
            if (!isOnline)
            {
                Interlocked.Increment(ref _settingsSyncGeneration);
                CancelPendingFlashCommit();
                Status.IsCharging = false;
            }

            lock (_ioLock)
            {
                if (_lastNotifiedOnline == isOnline) return;
                _lastNotifiedOnline = isOnline;
                Status.IsHeadsetOnline = isOnline;
            }
            PowerStateChanged?.Invoke(this, isOnline);
        }

        private static bool IsSteelSeriesEngineRunning()
        {
            try
            {
                var procs = Process.GetProcessesByName("SteelSeriesEngine");
                bool running = procs.Length > 0;
                for (int i = 0; i < procs.Length; i++)
                {
                    try { procs[i].Dispose(); } catch { }
                }
                return running;
            }
            catch
            {
                return false;
            }
        }

        private void WaitCommandSpacingLocked()
        {
            var now = DateTime.UtcNow;
            if (now < _nextAllowedCommandUtc)
            {
                int waitMs = (int)Math.Ceiling((_nextAllowedCommandUtc - now).TotalMilliseconds);
                if (waitMs > 0)
                {
                    Thread.Sleep(Math.Min(waitMs, FlashSaveBlockMs + 250));
                }
            }
        }

        private bool EnsureConnected()
        {
            lock (_ioLock)
            {
                if (_commandStream != null && _syncStream != null) return true;

                try
                {
                    var devices = DeviceList.Local.GetHidDevices(VendorId)
                        .Where(d => SupportedPids.Contains(d.ProductID))
                        .ToList();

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

                        if (cmdDev != null && cmdDev.TryOpen(out _commandStream))
                        {
                            _commandDevicePath = cmdDev.DevicePath;
                            _activePid = cmdDev.ProductID;
                            _consecutiveCommandTimeouts = 0;
                            _commandStream.ReadTimeout = 500;
                            _commandStream.WriteTimeout = 500;
                            Status.IsDeviceConnected = true;
                            Status.DeviceModelName = _activePid switch
                            {
                                0x22A1 or 0x227E or 0x2202 => "Nova 7",
                                0x2206 or 0x229E or 0x22A5 => "Nova 7X",
                                0x220A or 0x2298 or 0x22A7 => "Nova 7P",
                                0x223A => "Nova 7 D4",
                                0x2258 => "Nova 7 White",
                                0x227A => "Nova 7 Dota2",
                                0x12e0 or 0x12e2 or 0x12e4 or 0x12e6 => "Nova Pro",
                                0x2234 or 0x2238 => "Nova 5",
                                _ => "Arctis Nova"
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

                        if (syncDev != null && syncDev.TryOpen(out _syncStream))
                        {
                            _syncStream.ReadTimeout = 1000;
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

        private bool ApplyStatusResponse(byte[] resp, bool suppressPowerEvent = false)
        {
            byte connByte = resp[2];      // [0] Not paired, [1] Searching, [2] Paired offline, [3] Paired connected
            byte battByte = resp[3];      // Gen2/Upgrade (0x22A1, 0x227E): 1..100%; Gen1 (0x2202): 0..4 (*25%)
            byte chargeByte = resp[4];    // [0] Disconnected, [1] Charging, [2] Plugged not charging, [3] Discharging
            byte gameAtten = resp[5];     // 0..100
            byte chatAtten = resp[6];     // 0..100

            _lastConnectionByte = connByte;
            bool isOnline = (connByte == 0x03);
            Status.IsHeadsetOnline = isOnline;
            Status.IsCharging = isOnline && (chargeByte == 0x01);

            if (isOnline)
            {
                int pct = LegacyBatteryScalePids.Contains(_activePid)
                    ? Math.Clamp(battByte * 25, 0, 100)
                    : Math.Clamp((int)battByte, 0, 100);
                if (pct > 0)
                {
                    Status.BatteryPercent = pct;
                }
            }

            int g = Math.Clamp((int)gameAtten, 0, 100);
            int c = Math.Clamp((int)chatAtten, 0, 100);
            Status.GameAttenuation = g;
            Status.ChatAttenuation = c;

            // Calculate balance: -1.0 (Full Game) to +1.0 (Full Chat), 0.0 = Center
            float rawBalance = (c - g) / 100.0f;
            rawBalance = Math.Clamp(rawBalance, -1.0f, 1.0f);

            // Center detent deadzone snap: when dial is within 5% of center (or both >= 95), snap strictly to 0.0f
            float balance = (Math.Abs(rawBalance) < 0.05f || (g >= 95 && c >= 95)) ? 0.0f : rawBalance;
            Status.Balance = balance;

            // Potentiometer deadband: only invoke when change is >= 0.025f (2.5%) or entering/leaving exact center
            if (float.IsNaN(_previousBalance) ||
                (balance == 0.0f && _previousBalance != 0.0f) ||
                (balance != 0.0f && _previousBalance == 0.0f) ||
                Math.Abs(balance - _previousBalance) >= 0.025f)
            {
                _previousBalance = balance;
                ChatMixChanged?.Invoke(this, balance);
            }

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
                // Initial 0xB0 already succeeded in Start(); wait before first gentle heartbeat
                WaitInterruptible(_syncStream != null ? 10000 : 3000, token);
            }

            while (!token.IsCancellationRequested)
            {
                if (_isSuspended)
                {
                    WaitInterruptible(1000, token);
                    continue;
                }

                bool ggRunning = IsSteelSeriesEngineRunning();
                if (ggRunning)
                {
                    // Yield 0xFFC0 command pipe cleanly while SteelSeries GG is running (pairing/reset/firmware ops)
                    // Passive _syncStream continues delivering real-time power/battery/ChatMix events.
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
                        if (_lastNotifiedOnline != false)
                        {
                            NotifyPowerState(false);
                        }
                        StatusUpdated?.Invoke(this, Status);
                        WaitInterruptible(5000, token);
                        continue;
                    }

                    // If the dongle was just opened, let firmware settle briefly before querying 0xB0
                    if (!wasConnectedBefore)
                    {
                        Thread.Sleep(150);
                    }

                    // Passive-first design matching SteelSeries Engine (.edevice spec):
                    // _syncStream delivers instant 0xB9 (power), 0xB7 (battery), 0xBB (charging), and 0x45 (ChatMix) interrupts.
                    // Send a gentle 0xB0 safety-net query only on connect/wake/topology-change or long heartbeat intervals,
                    // never hammering the dongle MCU every 750ms while offline or pairing.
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
                    // Dongle is unpaired or actively searching/pairing: keep command bus completely quiet
                    nextWaitMs = 10000;
                }
                else if (_syncStream != null)
                {
                    // Healthy async interrupt stream: gentle heartbeat only (10s online, 15s offline)
                    nextWaitMs = Status.IsHeadsetOnline ? 10000 : 15000;
                }
                else
                {
                    // Fallback when sync interrupt interface is unavailable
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

                // If battery hasn't been reported yet after a 0xB9 wake event, fetch 0xB0 once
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
                    // Guard against all-zero waking/uninitialized response (prevents overwriting mic gain to 0)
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

        private void AsyncEventReaderLoop(CancellationToken token)
        {
            byte[] buffer = new byte[65];
            while (!token.IsCancellationRequested)
            {
                if (_isSuspended)
                {
                    token.WaitHandle.WaitOne(1000);
                    continue;
                }

                try
                {
                    var stream = _syncStream;
                    if (stream == null)
                    {
                        token.WaitHandle.WaitOne(500);
                        continue;
                    }

                    int read = stream.Read(buffer, 0, buffer.Length);
                    if (read >= 3)
                    {
                        byte cmd = buffer[1];
                        if (cmd == 0x45 && read >= 4) // Real-time ChatMix dial turn: [ReportID, 0x45, Game(0-100), Chat(0-100)]
                        {
                            int g = Math.Clamp((int)buffer[2], 0, 100);
                            int c = Math.Clamp((int)buffer[3], 0, 100);
                            Status.GameAttenuation = g;
                            Status.ChatAttenuation = c;

                            float rawBalance = (c - g) / 100.0f;
                            rawBalance = Math.Clamp(rawBalance, -1.0f, 1.0f);
                            float balance = (Math.Abs(rawBalance) < 0.05f || (g >= 95 && c >= 95)) ? 0.0f : rawBalance;
                            Status.Balance = balance;

                            if (float.IsNaN(_previousBalance) ||
                                (balance == 0.0f && _previousBalance != 0.0f) ||
                                (balance != 0.0f && _previousBalance == 0.0f) ||
                                Math.Abs(balance - _previousBalance) >= 0.025f)
                            {
                                _previousBalance = balance;
                                ChatMixChanged?.Invoke(this, balance);
                                StatusUpdated?.Invoke(this, Status);
                            }
                        }
                        else if (cmd == 0xB7) // Battery event: [ReportID, 0xB7, Battery] (implies PAIRED_CONNECTED per .edevice spec)
                        {
                            int pct = LegacyBatteryScalePids.Contains(_activePid)
                                ? Math.Clamp(buffer[2] * 25, 0, 100)
                                : Math.Clamp((int)buffer[2], 0, 100);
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
                        else if (cmd == 0xB9) // Connection event: [ReportID, 0xB9, ConnState (3 = PAIRED_CONNECTED)]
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
                        else if (cmd == 0xBB) // Charging event: [ReportID, 0xBB, ChargingState (1 = PLUGGED_IN_CHARGING)]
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
                }
                catch (TimeoutException)
                {
                    // Normal when no hardware events are occurring
                }
                catch (Exception ex) when (ex is IOException || ex is ObjectDisposedException || ex is UnauthorizedAccessException)
                {
                    // Dongle disconnected, USB hub reset, or Modern Standby invalidated handle: release zombie stream immediately
                    CloseSyncStreamOnly();
                    _forceStatusQuery = true;
                    try { _pollWakeEvent?.Set(); } catch { }
                    token.WaitHandle.WaitOne(500);
                }
                catch
                {
                    CloseSyncStreamOnly();
                    token.WaitHandle.WaitOne(500);
                }
            }
        }

        private byte[]? SendAndReceiveCommand(byte commandId, params byte[] args)
        {
            bool fatalError = false;
            try
            {
                lock (_ioLock)
                {
                    if (_isSuspended || _commandStream == null) return null;

                    try
                    {
                        WaitCommandSpacingLocked();

                        // Drain up to 4 stale unread input reports from ring buffer without spinning
                        int oldTimeout = _commandStream.ReadTimeout;
                        _commandStream.ReadTimeout = 5;
                        byte[] drainBuf = new byte[65];
                        for (int d = 0; d < 4; d++)
                        {
                            try
                            {
                                int drained = _commandStream.Read(drainBuf, 0, drainBuf.Length);
                                if (drained <= 0) break;
                            }
                            catch (TimeoutException)
                            {
                                break;
                            }
                        }
                        _commandStream.ReadTimeout = oldTimeout;

                        byte[] packet = new byte[65];
                        packet[0] = 0x00; // Report ID 0
                        packet[1] = commandId;
                        for (int i = 0; i < args.Length && (i + 2) < 65; i++)
                        {
                            packet[i + 2] = args[i];
                        }

                        _commandStream.Write(packet, 0, packet.Length);

                        byte[] response = new byte[65];
                        int bytesRead = _commandStream.Read(response, 0, response.Length);
                        _nextAllowedCommandUtc = DateTime.UtcNow.AddMilliseconds(CommandSpacingMs);
                        _consecutiveCommandTimeouts = 0;

                        if (bytesRead > 0)
                        {
                            // If response opcode doesn't match commandId, try one more read in case an ack was in flight
                            if (response.Length >= 2 && response[1] != commandId)
                            {
                                byte[] secondResp = new byte[65];
                                int secondRead = _commandStream.Read(secondResp, 0, secondResp.Length);
                                if (secondRead > 0 && secondResp[1] == commandId)
                                    return secondResp;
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

        private bool SendWriteRegister(byte commandId, params byte[] args)
        {
            bool fatalError = false;
            try
            {
                lock (_ioLock)
                {
                    if (_isSuspended || _commandStream == null || !Status.IsHeadsetOnline) return false;

                    try
                    {
                        WaitCommandSpacingLocked();

                        byte[] packet = new byte[65];
                        packet[0] = 0x00;
                        packet[1] = commandId;
                        for (int i = 0; i < args.Length && (i + 2) < 65; i++)
                        {
                            packet[i + 2] = args[i];
                        }

                        _commandStream.Write(packet, 0, packet.Length);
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

        private void QueueFlashCommit()
        {
            if (_isSuspended || !Status.IsHeadsetOnline) return;
            lock (_flashTimerLock)
            {
                _flashCommitDebounceTimer?.Dispose();
                _flashCommitDebounceTimer = new System.Threading.Timer(_ =>
                {
                    _ = CommitToFlashInternalAsync();
                }, null, 2500, Timeout.Infinite);
            }
        }

        public Task CommitToFlashAsync()
        {
            CancelPendingFlashCommit();
            return CommitToFlashInternalAsync();
        }

        private Task CommitToFlashInternalAsync()
        {
            return Task.Run(() =>
            {
                bool fatalError = false;
                try
                {
                    lock (_ioLock)
                    {
                        if (_isSuspended || _commandStream == null || !Status.IsHeadsetOnline) return;
                        if (IsSteelSeriesEngineRunning()) return;

                        try
                        {
                            WaitCommandSpacingLocked();
                            byte[] savePacket = new byte[65];
                            savePacket[0] = 0x00;
                            savePacket[1] = 0x09;
                            _commandStream.Write(savePacket, 0, savePacket.Length);
                            _nextAllowedCommandUtc = DateTime.UtcNow.AddMilliseconds(FlashSaveBlockMs + 100);
                            Thread.Sleep(FlashSaveBlockMs); // Firmware block delay per save_to_flash spec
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

        public Task SetSidetoneAsync(int level)
        {
            // Command 0x39: Sidetone (0=Off, 1=Low, 2=Med, 3=High)
            byte val = (byte)Math.Clamp(level, 0, 3);
            Status.SidetoneLevel = val;
            return Task.Run(() =>
            {
                if (SendWriteRegister(0x39, val))
                {
                    QueueFlashCommit();
                }
            });
        }

        public Task SetInactiveTimerAsync(int minutes)
        {
            // Command 0xA3: Inactivity Timer in minutes (0=Never, 1..255 minutes)
            byte val = (byte)Math.Clamp(minutes, 0, 255);
            Status.InactiveTimerMinutes = val;
            return Task.Run(() =>
            {
                if (SendWriteRegister(0xA3, val))
                {
                    QueueFlashCommit();
                }
            });
        }

        public Task SetMicMuteBrightnessAsync(int brightness)
        {
            // Command 0xAE: Muted Mic LED Brightness (0=Off, 1=Low, 2=Med, 3=High)
            byte val = (byte)Math.Clamp(brightness, 0, 3);
            Status.MicMuteBrightness = val;
            return Task.Run(() =>
            {
                if (SendWriteRegister(0xAE, val))
                {
                    QueueFlashCommit();
                }
            });
        }

        public Task SetMicVolumeLevelAsync(int level)
        {
            // Command 0x37: On-headset Hardware Mic Volume (0..7, default 7)
            byte val = (byte)Math.Clamp(level, 0, 7);
            Status.MicVolumeLevel = val;
            return Task.Run(() =>
            {
                if (SendWriteRegister(0x37, val))
                {
                    QueueFlashCommit();
                }
            });
        }

        public Task SetVolumeLimiterAsync(bool enabled)
        {
            // Command 0x3A: EU Volume Limiter (0=Disabled 105dB max, 1=Enabled 99dB max)
            byte val = (byte)(enabled ? 1 : 0);
            Status.VolumeLimiterEnabled = enabled;
            return Task.Run(() =>
            {
                if (SendWriteRegister(0x3A, val))
                {
                    QueueFlashCommit();
                }
            });
        }

        public Task SetEqualizerBandsAsync(float[] bands)
        {
            if (bands == null || bands.Length != 10) return Task.CompletedTask;

            return Task.Run(() =>
            {
                bool fatalError = false;
                try
                {
                    lock (_ioLock)
                    {
                        if (_isSuspended || _commandStream == null || !Status.IsHeadsetOnline) return;

                        try
                        {
                            if (LegacyBatteryScalePids.Contains(_activePid))
                            {
                                // SteelSeries Arctis Nova 7 Gen 1 (0x2202, 0x2206, 0x220A): 10-byte Graphic EQ
                                // Scale: -10 dB to +10 dB mapped to 0..40 (0x00..0x28), with 0 dB = 20 (0x14)
                                byte[] args = new byte[10];
                                for (int i = 0; i < 10; i++)
                                {
                                    float clamped = Math.Clamp(bands[i], -10.0f, 10.0f);
                                    args[i] = (byte)Math.Clamp((int)Math.Round(2 * (10.0f + clamped)), 0, 40);
                                }
                                WaitCommandSpacingLocked();
                                byte[] packet = new byte[65];
                                packet[0] = 0x00;
                                packet[1] = 0x33;
                                Array.Copy(args, 0, packet, 2, 10);
                                _commandStream.Write(packet, 0, packet.Length);
                                _nextAllowedCommandUtc = DateTime.UtcNow.AddMilliseconds(CommandSpacingMs);
                                QueueFlashCommit();
                                return;
                            }

                            // SteelSeries Arctis Nova 7 Gen 2 / Upgrade (0x22A1, 0x227E, etc.):
                            // 4-packet Parametric EQ sequence defined in base_arctis_nova_7_gen2_tx.edevice:
                            // Packet 1: 0xA7 Custom preset name
                            WaitCommandSpacingLocked();
                            byte[] namePkt = new byte[65];
                            namePkt[0] = 0x00;
                            namePkt[1] = 0xA7;
                            namePkt[2] = 0x00; // 0x00 = 2.4G RF connection
                            namePkt[3] = 0x01; // 0x01 = Custom preset
                            byte[] nameBytes = System.Text.Encoding.ASCII.GetBytes("Custom\0");
                            Array.Copy(nameBytes, 0, namePkt, 4, Math.Min(nameBytes.Length, 61));
                            _commandStream.Write(namePkt, 0, namePkt.Length);
                            _nextAllowedCommandUtc = DateTime.UtcNow.AddMilliseconds(CommandSpacingMs);

                            // Packet 2: 0x33 PEQ 10 bands (60 bytes payload)
                            // Format per band: uint16 freq LE, uint8 filter_type, int8 gain (dB * 10), uint16 q_factor LE (1.414 * 1000 = 1414)
                            WaitCommandSpacingLocked();
                            byte[] bandPkt = new byte[65];
                            bandPkt[0] = 0x00;
                            bandPkt[1] = 0x33;
                            bandPkt[2] = 0x00; // 0x00 = 2.4G RF connection

                            ushort[] freqs = { 32, 64, 125, 250, 500, 1000, 2000, 4000, 8000, 16000 };
                            for (int i = 0; i < 10; i++)
                            {
                                int offset = 3 + (i * 6);
                                ushort f = freqs[i];
                                byte filterType = 1; // Peaking EQ
                                float clampedDb = Math.Clamp(bands[i], -12.0f, 12.0f);
                                sbyte gainByte = (sbyte)Math.Clamp((int)Math.Round(clampedDb * 10f), -120, 120);
                                ushort qFactor = 1414; // 1.414 * 1000

                                bandPkt[offset] = (byte)(f & 0xFF);
                                bandPkt[offset + 1] = (byte)((f >> 8) & 0xFF);
                                bandPkt[offset + 2] = filterType;
                                bandPkt[offset + 3] = (byte)gainByte;
                                bandPkt[offset + 4] = (byte)(qFactor & 0xFF);
                                bandPkt[offset + 5] = (byte)((qFactor >> 8) & 0xFF);
                            }
                            _commandStream.Write(bandPkt, 0, bandPkt.Length);
                            _nextAllowedCommandUtc = DateTime.UtcNow.AddMilliseconds(CommandSpacingMs);

                            // Packet 3: 0x27 update_complete trigger (DSP reconfiguration)
                            WaitCommandSpacingLocked();
                            byte[] updatePkt = new byte[65];
                            updatePkt[0] = 0x00;
                            updatePkt[1] = 0x27;
                            _commandStream.Write(updatePkt, 0, updatePkt.Length);
                            _nextAllowedCommandUtc = DateTime.UtcNow.AddMilliseconds(CommandSpacingMs);

                            // Queue flash commit (0x09)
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

        public Task ResetMicrophoneDspAndGainAsync()
        {
            return Task.Run(() =>
            {
                bool fatalError = false;
                try
                {
                    lock (_ioLock)
                    {
                        if (_isSuspended || _commandStream == null || !Status.IsHeadsetOnline) return;

                        try
                        {
                            if (!LegacyBatteryScalePids.Contains(_activePid))
                            {
                                // Reset Gen 2 Mic PEQ (connection_type = 0x02) to flat defaults from base_arctis_nova_7_gen2_tx.edevice
                                WaitCommandSpacingLocked();
                                byte[] namePkt = new byte[65];
                                namePkt[0] = 0x00;
                                namePkt[1] = 0xA7;
                                namePkt[2] = 0x02; // 0x02 = Mic PEQ
                                namePkt[3] = 0x00; // 0x00 = Preset Flat
                                byte[] nameBytes = System.Text.Encoding.ASCII.GetBytes("Flat\0");
                                Array.Copy(nameBytes, 0, namePkt, 4, Math.Min(nameBytes.Length, 61));
                                _commandStream.Write(namePkt, 0, namePkt.Length);
                                _nextAllowedCommandUtc = DateTime.UtcNow.AddMilliseconds(CommandSpacingMs);

                                WaitCommandSpacingLocked();
                                byte[] bandPkt = new byte[65];
                                bandPkt[0] = 0x00;
                                bandPkt[1] = 0x33;
                                bandPkt[2] = 0x02; // 0x02 = Mic PEQ

                                ushort[] micFreqs = { 31, 62, 125, 250, 500, 1000, 2000, 4000, 8000, 16000 };
                                byte[] filterTypes = { 4, 1, 1, 1, 1, 1, 1, 1, 1, 5 }; // Low Shelf (4), Peaking (1), High Shelf (5)
                                for (int i = 0; i < 10; i++)
                                {
                                    int offset = 3 + (i * 6);
                                    bandPkt[offset] = (byte)(micFreqs[i] & 0xFF);
                                    bandPkt[offset + 1] = (byte)((micFreqs[i] >> 8) & 0xFF);
                                    bandPkt[offset + 2] = filterTypes[i];
                                    bandPkt[offset + 3] = 0x00; // 0.0 dB gain
                                    bandPkt[offset + 4] = (byte)(1414 & 0xFF);
                                    bandPkt[offset + 5] = (byte)((1414 >> 8) & 0xFF);
                                }
                                _commandStream.Write(bandPkt, 0, bandPkt.Length);
                                _nextAllowedCommandUtc = DateTime.UtcNow.AddMilliseconds(CommandSpacingMs);

                                WaitCommandSpacingLocked();
                                byte[] updatePkt = new byte[65];
                                updatePkt[0] = 0x00;
                                updatePkt[1] = 0x27;
                                _commandStream.Write(updatePkt, 0, updatePkt.Length);
                                _nextAllowedCommandUtc = DateTime.UtcNow.AddMilliseconds(CommandSpacingMs);
                            }

                            // Restore Hardware Mic Gain to 7 (100% hardware mic volume)
                            WaitCommandSpacingLocked();
                            byte[] micPkt = new byte[65];
                            micPkt[0] = 0x00;
                            micPkt[1] = 0x37;
                            micPkt[2] = 0x07;
                            _commandStream.Write(micPkt, 0, micPkt.Length);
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
        }
    }
}

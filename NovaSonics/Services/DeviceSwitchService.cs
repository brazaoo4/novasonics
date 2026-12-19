using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using NAudio.CoreAudioApi;
using NovaSonics.Models;
using NovaSonics.Services.Interop;

namespace NovaSonics.Services
{
    public partial class DeviceSwitchService : IDeviceSwitchService
    {
        [GeneratedRegex(@"\(\s*\d+\s*-\s*")]
        private static partial Regex WindowsNumericPrefixRegex();

        private readonly IConfigService _configService;
        private readonly IHeadsetService? _headsetService;
        private readonly INotificationService? _notificationService;
        private readonly SystemPowerMonitor _powerMonitor;
        private readonly bool _ownsPowerMonitor;

        private MMDeviceEnumerator? _notificationEnumerator;
        private MMDeviceNotificationClient? _notificationClient;
        private readonly Lock _notificationLock = new();
        private volatile bool _lastKnownHeadsetOnline;
        private readonly System.Threading.Timer _topologyDebounceTimer;
        private readonly System.Threading.Timer _watchdogTimer;
        private readonly Lock _topologyLock = new();
        private readonly Lock _refreshLock = new();
        private readonly Lock _knownOnlineLock = new();
        private readonly Lock _watchdogStateLock = new();
        private readonly Lock _retryLock = new();

        private volatile bool _isSystemSuspended;
        private volatile bool _isSwitchingEndpoint;
        private volatile bool _disposed;
        private int _isWatchdogRunning;
        private int _pendingForceEvaluatePriority;
        private int _resumeGeneration;

        private readonly HashSet<string> _knownOnlineDeviceIds = new(StringComparer.OrdinalIgnoreCase);
        private HashSet<string> _lastWatchdogActiveIds = new(StringComparer.OrdinalIgnoreCase);
        private string _lastWatchdogDefaultId = string.Empty;
        private long _lastNotificationTicks = DateTime.UtcNow.Ticks;

        private volatile string? _userManualOverrideDeviceId;
        private volatile string? _pendingDefaultDeviceId;
        private long _pendingDefaultDeviceExpiryTicks;
        private long _switchCooldownExpiryTicks;
        private string? _lastExternalRenderDefaultId;
        private long _lastExternalRenderDefaultTicks;

        private System.Threading.Timer? _retryTimer;
        private string? _retryTargetDeviceId;
        private int _retryAttempts;
        private System.Threading.Timer? _postConnectVerifyTimer;
        private long _lastErrorLogTicks;

        private volatile AudioDeviceModel? _currentDefaultDevice;
        private volatile AudioDeviceModel? _currentDefaultCaptureDevice;

        public ObservableCollection<AudioDeviceModel> PlaybackDevices { get; } = new();
        public ObservableCollection<AudioDeviceModel> ActivePlaybackDevices { get; } = new();
        public ObservableCollection<AudioDeviceModel> CaptureDevices { get; } = new();
        public AudioDeviceModel? CurrentDefaultDevice
        {
            get => _currentDefaultDevice;
            private set => _currentDefaultDevice = value;
        }
        public AudioDeviceModel? CurrentDefaultCaptureDevice
        {
            get => _currentDefaultCaptureDevice;
            private set => _currentDefaultCaptureDevice = value;
        }

        public event EventHandler<AudioDeviceModel>? DefaultDeviceChanged;
        public event EventHandler? DevicesRefreshed;

        private static void RunOnUI(Action action)
        {
            var app = System.Windows.Application.Current;
            if (app == null) return;
            if (app.Dispatcher.CheckAccess())
            {
                action();
            }
            else
            {
                app.Dispatcher.BeginInvoke(action);
            }
        }

        internal static string NormalizeDeviceName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return string.Empty;
            // Strip Windows USB re-enumeration prefixes such as "(2- Arctis Nova 7)" -> "(Arctis Nova 7)"
            return WindowsNumericPrefixRegex().Replace(name, "(").Trim();
        }

        internal static bool DeviceNameMatches(string actualFriendlyName, string savedEntry)
        {
            if (string.IsNullOrWhiteSpace(actualFriendlyName) || string.IsNullOrWhiteSpace(savedEntry))
                return false;

            if (actualFriendlyName.Contains(savedEntry, StringComparison.OrdinalIgnoreCase) ||
                savedEntry.Contains(actualFriendlyName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            string normActual = NormalizeDeviceName(actualFriendlyName);
            string normSaved = NormalizeDeviceName(savedEntry);
            return normActual.Contains(normSaved, StringComparison.OrdinalIgnoreCase) ||
                   normSaved.Contains(normActual, StringComparison.OrdinalIgnoreCase);
        }

        private void LogErrorThrottled(string source, Exception ex)
        {
            long now = DateTime.UtcNow.Ticks;
            long prev = Interlocked.Read(ref _lastErrorLogTicks);
            if ((now - prev) < TimeSpan.FromSeconds(30).Ticks) return;
            Interlocked.Exchange(ref _lastErrorLogTicks, now);
            App.LogCrash(source, ex);
        }

        private bool IsHeadsetCurrentlyOnline =>
            _headsetService?.Status.IsHeadsetOnline ?? _lastKnownHeadsetOnline;

        public DeviceSwitchService(
            IConfigService configService,
            IHeadsetService? headsetService = null,
            INotificationService? notificationService = null,
            SystemPowerMonitor? sharedPowerMonitor = null)
        {
            _configService = configService;
            _headsetService = headsetService;
            _notificationService = notificationService;
            _lastKnownHeadsetOnline = _headsetService?.Status.IsHeadsetOnline ?? false;

            _topologyDebounceTimer = new System.Threading.Timer(OnTopologyChangedDebounced, null, Timeout.Infinite, Timeout.Infinite);
            // Lightweight 5s MTA safety-net watchdog catches any missed/dropped IMMNotificationClient callbacks
            _watchdogTimer = new System.Threading.Timer(OnWatchdogTimer, null, 5000, 5000);

            if (sharedPowerMonitor != null)
            {
                _powerMonitor = sharedPowerMonitor;
                _ownsPowerMonitor = false;
            }
            else
            {
                _powerMonitor = new SystemPowerMonitor();
                _ownsPowerMonitor = true;
            }
            _powerMonitor.Suspending += OnSystemSuspending;
            _powerMonitor.Resumed += OnSystemResumed;

            // Register IMMNotificationClient on an MTA ThreadPool thread (never on the WPF UI STA thread)
            Task.Run(RegisterNotificationsOnMta);

            if (_headsetService != null)
            {
                _headsetService.PowerStateChanged += (s, isOnline) => Task.Run(() => HandleHeadsetPowerStateChanged(isOnline));
            }
        }

        private void RegisterNotificationsOnMta()
        {
            lock (_notificationLock)
            {
                if (_disposed) return;

                if (_notificationClient != null)
                {
                    try { _notificationClient.DeviceStateChanged -= OnDeviceStateChanged; } catch { }
                    try { _notificationClient.DeviceAdded -= OnDeviceAdded; } catch { }
                    try { _notificationClient.DeviceRemoved -= OnDeviceRemoved; } catch { }
                    try { _notificationClient.DefaultDeviceChanged -= OnDefaultDeviceChanged; } catch { }
                    try { _notificationClient.Dispose(); } catch { }
                    _notificationClient = null;
                }

                if (_notificationEnumerator != null)
                {
                    try { _notificationEnumerator.Dispose(); } catch { }
                    _notificationEnumerator = null;
                }

                try
                {
                    var enumerator = new MMDeviceEnumerator();
                    var client = enumerator.CreateNotificationClient(useSynchronizationContext: false);
                    client.DeviceStateChanged += OnDeviceStateChanged;
                    client.DeviceAdded += OnDeviceAdded;
                    client.DeviceRemoved += OnDeviceRemoved;
                    client.DefaultDeviceChanged += OnDefaultDeviceChanged;
                    _notificationEnumerator = enumerator;
                    _notificationClient = client;
                }
                catch (Exception ex)
                {
                    LogErrorThrottled("DeviceSwitchService.RegisterNotifications", ex);
                }
            }
        }

        public List<AudioDeviceModel> RefreshDevices()
        {
            lock (_refreshLock)
            {
                if (_disposed) return new List<AudioDeviceModel>();

                try
                {
                    using var enumerator = new MMDeviceEnumerator();

                    string defaultId = string.Empty;
                    string? pendingId = _pendingDefaultDeviceId;
                    if (!string.IsNullOrEmpty(pendingId) && DateTime.UtcNow.Ticks < Interlocked.Read(ref _pendingDefaultDeviceExpiryTicks))
                    {
                        defaultId = pendingId;
                    }
                    else
                    {
                        _pendingDefaultDeviceId = null;
                        try
                        {
                            using var def = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                            defaultId = def?.ID ?? string.Empty;
                        }
                        catch { }
                    }

                    bool isHeadsetOnline = IsHeadsetCurrentlyOnline;
                    _lastKnownHeadsetOnline = isHeadsetOnline;

                    var endpoints = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.All);

                    List<string> priorityList;
                    List<string> excludedList;
                    lock (_configService.SyncRoot)
                    {
                        priorityList = _configService.Config.PriorityDevices?.ToList() ?? new List<string>();
                        excludedList = _configService.Config.ExcludedDevices?.ToList() ?? new List<string>();
                    }

                    var endpointList = new List<(MMDevice Device, string FriendlyName)>();
                    foreach (var ep in endpoints)
                    {
                        try
                        {
                            string friendlyName = ep.FriendlyName;
                            if (friendlyName.Contains("SteelSeries Sonar", StringComparison.OrdinalIgnoreCase))
                            {
                                ep.Dispose();
                                continue;
                            }
                            endpointList.Add((ep, friendlyName));
                        }
                        catch
                        {
                            try { ep.Dispose(); } catch { }
                        }
                    }

                    var grouped = endpointList.GroupBy(e => e.FriendlyName, StringComparer.OrdinalIgnoreCase);
                    var tempDevices = new List<AudioDeviceModel>();
                    var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                    foreach (var g in grouped)
                    {
                        try
                        {
                            var activeItem = g.FirstOrDefault(e => e.Device.State == DeviceState.Active);
                            var chosenItem = activeItem.Device != null
                                ? activeItem
                                : (g.FirstOrDefault(e => e.Device.State != DeviceState.Disabled).Device != null
                                    ? g.FirstOrDefault(e => e.Device.State != DeviceState.Disabled)
                                    : g.First());

                            var chosen = chosenItem.Device;
                            string friendlyName = chosenItem.FriendlyName;
                            seenNames.Add(friendlyName);
                            bool isExcluded = excludedList.Any(ex => DeviceNameMatches(friendlyName, ex));

                            int order = 999;
                            for (int i = 0; i < priorityList.Count; i++)
                            {
                                if (DeviceNameMatches(friendlyName, priorityList[i]))
                                {
                                    order = i;
                                    break;
                                }
                            }

                            string safeDeviceFriendly = friendlyName;
                            try { safeDeviceFriendly = chosen.DeviceFriendlyName; } catch { }

                            bool isNova = AudioDeviceModel.IsNovaHeadsetName(friendlyName, safeDeviceFriendly);
                            bool isOnline = (chosen.State == DeviceState.Active) && (!isNova || isHeadsetOnline);

                            string description = isOnline
                                ? safeDeviceFriendly
                                : (isNova ? "Headset Powered Off / Offline" : "Disconnected / Offline");

                            tempDevices.Add(new AudioDeviceModel
                            {
                                Id = chosen.ID,
                                Name = friendlyName,
                                Description = description,
                                IsDefault = !string.IsNullOrEmpty(defaultId) && string.Equals(chosen.ID, defaultId, StringComparison.OrdinalIgnoreCase),
                                IsOnline = isOnline,
                                IsExcluded = isExcluded,
                                PriorityOrder = order
                            });
                        }
                        catch { }
                        finally
                        {
                            foreach (var item in g)
                            {
                                try { item.Device.Dispose(); } catch { }
                            }
                        }
                    }

                    for (int i = 0; i < priorityList.Count; i++)
                    {
                        string savedName = priorityList[i];
                        bool alreadyPresent = seenNames.Any(sn => DeviceNameMatches(sn, savedName));
                        if (!alreadyPresent)
                        {
                            bool isExcluded = excludedList.Any(ex => DeviceNameMatches(savedName, ex));
                            tempDevices.Add(new AudioDeviceModel
                            {
                                Id = string.Empty,
                                Name = savedName,
                                Description = "Disconnected / Offline",
                                IsDefault = false,
                                IsOnline = false,
                                IsExcluded = isExcluded,
                                PriorityOrder = i
                            });
                            seenNames.Add(savedName);
                        }
                    }

                    var sorted = tempDevices.OrderBy(d => d.PriorityOrder).ThenBy(d => d.Name).ToList();
                    var activePriority = sorted.Where(d => !d.IsExcluded && d.IsOnline).ToList();
                    CoreAudioHelper.UpdateNextDeviceBadge(activePriority);

                    string defaultCapId = string.Empty;
                    try
                    {
                        using var defCap = CoreAudioHelper.GetDefaultCaptureEndpoint(enumerator);
                        defaultCapId = defCap?.ID ?? string.Empty;
                    }
                    catch { }

                    var tempCaptureDevices = new List<AudioDeviceModel>();
                    try
                    {
                        var capEndpoints = enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active);
                        foreach (var ep in capEndpoints)
                        {
                            try
                            {
                                string friendlyName = ep.FriendlyName;
                                if (friendlyName.Contains("SteelSeries Sonar", StringComparison.OrdinalIgnoreCase))
                                    continue;

                                string devFriendly = friendlyName;
                                try { devFriendly = ep.DeviceFriendlyName; } catch { }

                                bool isNova = AudioDeviceModel.IsNovaHeadsetName(friendlyName, devFriendly);
                                bool isOnline = (ep.State == DeviceState.Active) && (!isNova || isHeadsetOnline);

                                if (isOnline)
                                {
                                    tempCaptureDevices.Add(new AudioDeviceModel
                                    {
                                        Id = ep.ID,
                                        Name = friendlyName,
                                        Description = devFriendly,
                                        IsDefault = string.Equals(ep.ID, defaultCapId, StringComparison.OrdinalIgnoreCase),
                                        IsOnline = true,
                                        IsExcluded = false,
                                        PriorityOrder = 0
                                    });
                                }
                            }
                            catch { }
                            finally
                            {
                                try { ep.Dispose(); } catch { }
                            }
                        }
                    }
                    catch { }

                    lock (_knownOnlineLock)
                    {
                        if (_knownOnlineDeviceIds.Count == 0)
                        {
                            foreach (var d in activePriority.Where(d => !string.IsNullOrEmpty(d.Id)))
                            {
                                _knownOnlineDeviceIds.Add(d.Id);
                            }
                        }
                    }

                    CurrentDefaultDevice = activePriority.FirstOrDefault(d => d.IsDefault)
                                        ?? sorted.FirstOrDefault(d => d.IsDefault);
                    CurrentDefaultCaptureDevice = tempCaptureDevices.FirstOrDefault(c => c.IsDefault);

                    lock (_watchdogStateLock)
                    {
                        _lastWatchdogActiveIds = new HashSet<string>(
                            activePriority.Where(d => !string.IsNullOrEmpty(d.Id)).Select(d => d.Id),
                            StringComparer.OrdinalIgnoreCase);
                        _lastWatchdogDefaultId = defaultId;
                    }

                    RunOnUI(() =>
                    {
                        CoreAudioHelper.SyncDeviceCollection(PlaybackDevices, sorted);
                        CoreAudioHelper.SyncDeviceCollection(ActivePlaybackDevices, activePriority);
                        CoreAudioHelper.SyncDeviceCollection(CaptureDevices, tempCaptureDevices);
                        DevicesRefreshed?.Invoke(this, EventArgs.Empty);
                    });

                    return sorted;
                }
                catch (Exception ex)
                {
                    LogErrorThrottled("DeviceSwitchService.RefreshDevices", ex);
                }
                return new List<AudioDeviceModel>();
            }
        }

        private static bool SetDefaultEndpointForAllRoles(string deviceId)
        {
            if (string.IsNullOrWhiteSpace(deviceId)) return false;
            bool ok = false;
            object? client = null;
            try
            {
                client = new PolicyConfigClient();
                if (client is IPolicyConfig policyConfig)
                {
                    int hr1 = policyConfig.SetDefaultEndpoint(deviceId, ERole.eConsole);
                    int hr2 = policyConfig.SetDefaultEndpoint(deviceId, ERole.eMultimedia);
                    int hr3 = policyConfig.SetDefaultEndpoint(deviceId, ERole.eCommunications);
                    ok = (hr1 == 0 && hr2 == 0);
                }
                if (!ok && client is IPolicyConfigVista vistaConfig)
                {
                    int hr1 = vistaConfig.SetDefaultEndpoint(deviceId, ERole.eConsole);
                    int hr2 = vistaConfig.SetDefaultEndpoint(deviceId, ERole.eMultimedia);
                    int hr3 = vistaConfig.SetDefaultEndpoint(deviceId, ERole.eCommunications);
                    ok = (hr1 == 0 && hr2 == 0);
                }
            }
            catch { }
            finally
            {
                if (client != null && System.Runtime.InteropServices.Marshal.IsComObject(client))
                {
                    try { System.Runtime.InteropServices.Marshal.ReleaseComObject(client); } catch { }
                }
            }

            return ok;
        }

        public bool SwitchCaptureDevice(string deviceId)
        {
            if (string.IsNullOrWhiteSpace(deviceId)) return false;
            _isSwitchingEndpoint = true;
            Interlocked.Exchange(ref _switchCooldownExpiryTicks, DateTime.UtcNow.AddMilliseconds(500).Ticks);
            bool ok;
            try
            {
                ok = SetDefaultEndpointForAllRoles(deviceId);
            }
            finally
            {
                _isSwitchingEndpoint = false;
            }
            if (ok)
            {
                lock (_configService.SyncRoot)
                {
                    _configService.Config.MicDeviceId = deviceId;
                }
                _configService.Save();

                RunOnUI(() =>
                {
                    var found = CaptureDevices.FirstOrDefault(d => string.Equals(d.Id, deviceId, StringComparison.OrdinalIgnoreCase));
                    if (found != null)
                    {
                        foreach (var d in CaptureDevices)
                        {
                            d.IsDefault = (d == found);
                        }
                        CurrentDefaultCaptureDevice = found;
                    }
                });
                Task.Run(() => RefreshDevices());
            }
            return ok;
        }

        public bool SwitchToDevice(string deviceId) => SwitchToDeviceInternal(deviceId, preserveManualOverride: false);

        private bool SwitchToDeviceInternal(string deviceId, bool preserveManualOverride)
        {
            if (string.IsNullOrWhiteSpace(deviceId)) return false;

            if (!preserveManualOverride)
            {
                _userManualOverrideDeviceId = null;
            }

            string targetName = string.Empty;
            string targetDescription = string.Empty;
            try
            {
                using var enumerator = new MMDeviceEnumerator();
                using var dev = enumerator.GetDevice(deviceId);
                if (dev == null || dev.State != DeviceState.Active)
                {
                    return false;
                }
                targetName = dev.FriendlyName;
                try { targetDescription = dev.DeviceFriendlyName; } catch { targetDescription = targetName; }
            }
            catch
            {
                return false;
            }

            _pendingDefaultDeviceId = deviceId;
            Interlocked.Exchange(ref _pendingDefaultDeviceExpiryTicks, DateTime.UtcNow.AddMilliseconds(1000).Ticks);
            _isSwitchingEndpoint = true;
            Interlocked.Exchange(ref _switchCooldownExpiryTicks, DateTime.UtcNow.AddMilliseconds(500).Ticks);

            bool ok = false;
            try
            {
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    ok = SetDefaultEndpointForAllRoles(deviceId);
                    if (ok) break;
                    if (attempt < 2) Thread.Sleep(100);
                }
            }
            finally
            {
                _isSwitchingEndpoint = false;
            }

            if (!ok)
            {
                _pendingDefaultDeviceId = null;
                return false;
            }

            HashSet<string> activeIds;
            lock (_watchdogStateLock)
            {
                activeIds = new HashSet<string>(_lastWatchdogActiveIds, StringComparer.OrdinalIgnoreCase);
                _lastWatchdogDefaultId = deviceId;
            }

            lock (_configService.SyncRoot)
            {
                var cfg = _configService.Config;
                string previousDefaultId = cfg.MasterDeviceId ?? string.Empty;
                cfg.MasterDeviceId = deviceId;

                if (cfg.UseSameDeviceOnAllChannels)
                {
                    cfg.GameDeviceId = deviceId;
                    cfg.MediaDeviceId = deviceId;
                    cfg.ChatDeviceId = deviceId;
                }
                else
                {
                    // Only migrate channels whose assigned device is offline or was tracking the previous default
                    if (string.IsNullOrEmpty(cfg.GameDeviceId) ||
                        !activeIds.Contains(cfg.GameDeviceId) ||
                        string.Equals(cfg.GameDeviceId, previousDefaultId, StringComparison.OrdinalIgnoreCase))
                    {
                        cfg.GameDeviceId = deviceId;
                    }
                    if (string.IsNullOrEmpty(cfg.MediaDeviceId) ||
                        !activeIds.Contains(cfg.MediaDeviceId) ||
                        string.Equals(cfg.MediaDeviceId, previousDefaultId, StringComparison.OrdinalIgnoreCase))
                    {
                        cfg.MediaDeviceId = deviceId;
                    }
                    if (string.IsNullOrEmpty(cfg.ChatDeviceId) ||
                        !activeIds.Contains(cfg.ChatDeviceId) ||
                        string.Equals(cfg.ChatDeviceId, previousDefaultId, StringComparison.OrdinalIgnoreCase))
                    {
                        cfg.ChatDeviceId = deviceId;
                    }
                }
            }
            _configService.Save();

            var fallbackModel = new AudioDeviceModel
            {
                Id = deviceId,
                Name = targetName,
                Description = targetDescription,
                IsDefault = true,
                IsOnline = true
            };

            // Update CurrentDefaultDevice and fire DefaultDeviceChanged exactly once on the UI thread
            RunOnUI(() =>
            {
                foreach (var d in PlaybackDevices)
                {
                    d.IsDefault = string.Equals(d.Id, deviceId, StringComparison.OrdinalIgnoreCase);
                }
                foreach (var d in ActivePlaybackDevices)
                {
                    d.IsDefault = string.Equals(d.Id, deviceId, StringComparison.OrdinalIgnoreCase);
                }

                var activePriority = PlaybackDevices.Where(d => !d.IsExcluded && d.IsOnline).OrderBy(d => d.PriorityOrder).ToList();
                CoreAudioHelper.UpdateNextDeviceBadge(activePriority);

                var resolved = PlaybackDevices.FirstOrDefault(d => string.Equals(d.Id, deviceId, StringComparison.OrdinalIgnoreCase))
                               ?? ActivePlaybackDevices.FirstOrDefault(d => string.Equals(d.Id, deviceId, StringComparison.OrdinalIgnoreCase))
                               ?? fallbackModel;
                CurrentDefaultDevice = resolved;
                DefaultDeviceChanged?.Invoke(this, resolved);
            });

            // Sync capture device and refresh full topology in background
            Task.Run(() =>
            {
                TrySyncCaptureDevice(deviceId);
                RefreshDevices();
            });

            return true;
        }

        public int PurgeStalePropertyStoreKeys()
        {
            int deletedCount = 0;
            try
            {
                const string storeSubKey = @"Software\Microsoft\Internet Explorer\LowRegistry\Audio\PolicyConfig\PropertyStore";
                using var baseKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(storeSubKey, true);
                if (baseKey == null) return 0;

                var subKeyNames = baseKey.GetSubKeyNames();
                foreach (var name in subKeyNames)
                {
                    try
                    {
                        using var sub = baseKey.OpenSubKey(name);
                        string? defVal = sub?.GetValue(null) as string;
                        if (string.IsNullOrEmpty(defVal)) continue;

                        bool shouldDelete = false;

                        // 1. Always purge legacy SteelSeries Sonar virtual devices (root#media)
                        if (defVal.Contains("root#media", StringComparison.OrdinalIgnoreCase))
                        {
                            shouldDelete = true;
                        }

                        // 2. Purge outdated Discord squirrel version folders if they no longer exist on disk
                        if (!shouldDelete && defVal.Contains(@"\Discord\app-", StringComparison.OrdinalIgnoreCase))
                        {
                            try
                            {
                                string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                                int appIdx = defVal.IndexOf("app-", StringComparison.OrdinalIgnoreCase);
                                if (appIdx >= 0)
                                {
                                    int endIdx = defVal.IndexOf('\\', appIdx);
                                    string folder = (endIdx > appIdx) ? defVal.Substring(appIdx, endIdx - appIdx) : defVal.Substring(appIdx);
                                    string fullPath = System.IO.Path.Combine(localAppData, "Discord", folder);
                                    if (!System.IO.Directory.Exists(fullPath))
                                    {
                                        shouldDelete = true;
                                    }
                                }
                            }
                            catch { }
                        }

                        if (shouldDelete)
                        {
                            baseKey.DeleteSubKeyTree(name, false);
                            deletedCount++;
                        }
                    }
                    catch { }
                }
            }
            catch { }
            return deletedCount;
        }

        private void TrySyncCaptureDevice(string renderDeviceId)
        {
            try
            {
                using var enumerator = new MMDeviceEnumerator();
                bool isTargetNova = false;
                try
                {
                    using var renderDev = enumerator.GetDevice(renderDeviceId);
                    string rName = renderDev?.FriendlyName ?? string.Empty;
                    string rDevName = string.Empty;
                    try { rDevName = renderDev?.DeviceFriendlyName ?? string.Empty; } catch { }
                    isTargetNova = AudioDeviceModel.IsNovaHeadsetName(rName, rDevName);
                }
                catch { }

                string? preferredNonNovaMicId;
                lock (_configService.SyncRoot)
                {
                    preferredNonNovaMicId = _configService.Config.MicDeviceId;
                }

                string? chosenCapId = null;
                string? fallbackNonNovaId = null;

                // Enumerate ALL capture endpoints and dispose every single MMDevice (no early break!)
                var captureEndpoints = enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active);
                foreach (var cap in captureEndpoints)
                {
                    try
                    {
                        string capId = cap.ID;
                        string capName = cap.FriendlyName;
                        if (capName.Contains("SteelSeries Sonar", StringComparison.OrdinalIgnoreCase))
                            continue;

                        string capDevName = capName;
                        try { capDevName = cap.DeviceFriendlyName; } catch { }
                        bool isCapNova = AudioDeviceModel.IsNovaHeadsetName(capName, capDevName);

                        if (isTargetNova)
                        {
                            if (isCapNova && chosenCapId == null)
                            {
                                chosenCapId = capId;
                            }
                        }
                        else if (!isCapNova)
                        {
                            if (!string.IsNullOrEmpty(preferredNonNovaMicId) &&
                                string.Equals(capId, preferredNonNovaMicId, StringComparison.OrdinalIgnoreCase))
                            {
                                chosenCapId = capId;
                            }
                            else if (fallbackNonNovaId == null)
                            {
                                fallbackNonNovaId = capId;
                            }
                        }
                    }
                    catch { }
                    finally
                    {
                        try { cap.Dispose(); } catch { }
                    }
                }

                chosenCapId ??= fallbackNonNovaId;
                if (string.IsNullOrEmpty(chosenCapId)) return;

                _isSwitchingEndpoint = true;
                Interlocked.Exchange(ref _switchCooldownExpiryTicks, DateTime.UtcNow.AddMilliseconds(500).Ticks);
                try
                {
                    SetDefaultEndpointForAllRoles(chosenCapId);
                }
                finally
                {
                    _isSwitchingEndpoint = false;
                }

                if (!isTargetNova)
                {
                    lock (_configService.SyncRoot)
                    {
                        _configService.Config.MicDeviceId = chosenCapId;
                    }
                    _configService.Save();
                }

                string capturedId = chosenCapId;
                RunOnUI(() =>
                {
                    foreach (var d in CaptureDevices)
                    {
                        d.IsDefault = string.Equals(d.Id, capturedId, StringComparison.OrdinalIgnoreCase);
                    }
                    CurrentDefaultCaptureDevice = CaptureDevices.FirstOrDefault(d => string.Equals(d.Id, capturedId, StringComparison.OrdinalIgnoreCase));
                });
            }
            catch { }
        }

        public bool SwitchNextDevice()
        {
            var devices = RefreshDevices();
            var candidates = devices.Where(d => !d.IsExcluded && d.IsOnline && !string.IsNullOrEmpty(d.Id)).OrderBy(d => d.PriorityOrder).ToList();
            if (candidates.Count == 0) return false;
            int idx = candidates.FindIndex(d => d.IsDefault);
            int nextIdx = idx >= 0 ? (idx + 1) % candidates.Count : 0;
            _userManualOverrideDeviceId = candidates[nextIdx].Id;
            return SwitchToDeviceInternal(candidates[nextIdx].Id, preserveManualOverride: true);
        }

        public bool SwitchPreviousDevice()
        {
            var devices = RefreshDevices();
            var candidates = devices.Where(d => !d.IsExcluded && d.IsOnline && !string.IsNullOrEmpty(d.Id)).OrderBy(d => d.PriorityOrder).ToList();
            if (candidates.Count == 0) return false;
            int idx = candidates.FindIndex(d => d.IsDefault);
            int prevIdx = idx >= 0 ? (idx - 1 + candidates.Count) % candidates.Count : 0;
            _userManualOverrideDeviceId = candidates[prevIdx].Id;
            return SwitchToDeviceInternal(candidates[prevIdx].Id, preserveManualOverride: true);
        }

        public void HandleHeadsetPowerStateChanged(bool isOnline)
        {
            _lastKnownHeadsetOnline = isOnline;

            bool autoSwitchEnabled, autoSwitchOnPowerOff, autoSwitchAtBoot;
            lock (_configService.SyncRoot)
            {
                autoSwitchEnabled = _configService.Config.AutoSwitchEnabled;
                autoSwitchOnPowerOff = _configService.Config.AutoSwitchOnPowerOff;
                autoSwitchAtBoot = _configService.Config.AutoSwitchAtBoot;
            }

            if (!autoSwitchEnabled)
            {
                RefreshDevices();
                return;
            }

            if (isOnline)
            {
                Task.Run(async () =>
                {
                    await Task.Delay(250);
                    List<AudioDeviceModel> devices = new();
                    AudioDeviceModel? novaDevice = null;
                    for (int attempt = 0; attempt < 8; attempt++)
                    {
                        if (_disposed) return;
                        devices = RefreshDevices();
                        novaDevice = devices.FirstOrDefault(d => d.IsNovaHeadset && !d.IsExcluded && d.IsOnline && !string.IsNullOrEmpty(d.Id));
                        if (novaDevice != null)
                        {
                            break;
                        }
                        await Task.Delay(300);
                    }

                    if (novaDevice != null && !string.IsNullOrEmpty(novaDevice.Id))
                    {
                        lock (_topologyLock)
                        {
                            var topPriority = devices
                                .Where(d => !d.IsExcluded && d.IsOnline && !string.IsNullOrEmpty(d.Id))
                                .OrderBy(d => d.PriorityOrder)
                                .FirstOrDefault();

                            var currentDef = CurrentDefaultDevice;
                            bool shouldSwitch = topPriority == null ||
                                                string.Equals(topPriority.Id, novaDevice.Id, StringComparison.OrdinalIgnoreCase) ||
                                                currentDef == null ||
                                                !currentDef.IsOnline ||
                                                novaDevice.PriorityOrder <= currentDef.PriorityOrder;

                            if (shouldSwitch)
                            {
                                _userManualOverrideDeviceId = null;
                                if (SwitchToDevice(novaDevice.Id))
                                {
                                    lock (_knownOnlineLock) { _knownOnlineDeviceIds.Add(novaDevice.Id); }
                                    _notificationService?.ShowCustomToast("Headset Connected", $"{novaDevice.Name} is online. Audio routed to headset.");
                                    SchedulePostConnectVerify(novaDevice.Id);
                                }
                                else
                                {
                                    ScheduleTopologyRetry(novaDevice.Id);
                                }
                            }
                            else
                            {
                                lock (_knownOnlineLock) { _knownOnlineDeviceIds.Add(novaDevice.Id); }
                            }
                        }
                    }
                });
            }
            else if (autoSwitchOnPowerOff || autoSwitchAtBoot)
            {
                lock (_topologyLock)
                {
                    var devices = RefreshDevices();
                    lock (_knownOnlineLock)
                    {
                        foreach (var nova in devices.Where(d => d.IsNovaHeadset && !string.IsNullOrEmpty(d.Id)))
                        {
                            _knownOnlineDeviceIds.Remove(nova.Id);
                        }
                    }

                    var currentDef = CurrentDefaultDevice;
                    bool currentIsOfflineOrNova = currentDef == null ||
                                                  !currentDef.IsOnline ||
                                                  currentDef.IsNovaHeadset;

                    if (currentIsOfflineOrNova)
                    {
                        var fallback = devices
                            .Where(d => !d.IsNovaHeadset && !d.IsExcluded && d.IsOnline && !string.IsNullOrEmpty(d.Id))
                            .OrderBy(d => d.PriorityOrder)
                            .FirstOrDefault();

                        if (fallback != null && !string.IsNullOrEmpty(fallback.Id))
                        {
                            _userManualOverrideDeviceId = null;
                            SwitchToDevice(fallback.Id);
                            _notificationService?.ShowCustomToast("Headset Offline", $"Headset powered off. Fallback to {fallback.Name}.");
                        }
                    }
                }
            }
            else
            {
                RefreshDevices();
            }
        }

        public void EnforcePriorityDevice(bool isHeadsetOnline = false)
        {
            _lastKnownHeadsetOnline = isHeadsetOnline;

            bool shouldEnforce;
            lock (_configService.SyncRoot)
            {
                shouldEnforce = _configService.Config.AutoSwitchEnabled && _configService.Config.AutoSwitchAtBoot;
            }
            if (!shouldEnforce) return;

            lock (_topologyLock)
            {
                var devices = RefreshDevices();

                var topDevice = devices
                    .Where(d => !d.IsExcluded && d.IsOnline && (!d.IsNovaHeadset || isHeadsetOnline) && !string.IsNullOrEmpty(d.Id))
                    .OrderBy(d => d.PriorityOrder)
                    .FirstOrDefault();

                if (topDevice != null && !topDevice.IsDefault && !string.IsNullOrEmpty(topDevice.Id))
                {
                    _userManualOverrideDeviceId = null;
                    SwitchToDevice(topDevice.Id);
                }

                lock (_knownOnlineLock)
                {
                    _knownOnlineDeviceIds.Clear();
                    foreach (var d in devices.Where(d => !d.IsExcluded && d.IsOnline && (!d.IsNovaHeadset || isHeadsetOnline) && !string.IsNullOrEmpty(d.Id)))
                    {
                        _knownOnlineDeviceIds.Add(d.Id);
                    }
                }
            }
        }

        public void TriggerTopologyCheck(bool forceEvaluatePriority = false)
        {
            if (_disposed || _isSystemSuspended) return;
            if (forceEvaluatePriority)
            {
                Interlocked.Exchange(ref _pendingForceEvaluatePriority, 1);
            }
            TriggerTopologyDebounce(250);
        }

        private void TriggerTopologyDebounce(int delayMs = 300)
        {
            if (_disposed) return;
            try
            {
                _topologyDebounceTimer.Change(delayMs, Timeout.Infinite);
            }
            catch { }
        }

        private void ScheduleTopologyRetry(string targetDeviceId)
        {
            lock (_retryLock)
            {
                if (_disposed) return;
                if (!string.Equals(_retryTargetDeviceId, targetDeviceId, StringComparison.OrdinalIgnoreCase))
                {
                    _retryTargetDeviceId = targetDeviceId;
                    _retryAttempts = 0;
                }
                if (_retryAttempts >= 3) return;
                _retryAttempts++;

                _retryTimer?.Dispose();
                _retryTimer = new System.Threading.Timer(_ =>
                {
                    if (_disposed || _isSystemSuspended) return;
                    TriggerTopologyDebounce(50);
                }, null, 1200, Timeout.Infinite);
            }
        }

        private void ClearTopologyRetry()
        {
            lock (_retryLock)
            {
                _retryTimer?.Dispose();
                _retryTimer = null;
                _retryTargetDeviceId = null;
                _retryAttempts = 0;
            }
        }

        private void SchedulePostConnectVerify(string expectedDeviceId)
        {
            lock (_retryLock)
            {
                if (_disposed) return;
                _postConnectVerifyTimer?.Dispose();
                _postConnectVerifyTimer = new System.Threading.Timer(_ =>
                {
                    if (_disposed || _isSystemSuspended) return;

                    bool autoSwitch;
                    lock (_configService.SyncRoot) { autoSwitch = _configService.Config.AutoSwitchEnabled; }
                    if (!autoSwitch) return;

                    lock (_topologyLock)
                    {
                        if (!string.IsNullOrEmpty(_userManualOverrideDeviceId)) return;

                        _pendingDefaultDeviceId = null;
                        var devices = RefreshDevices();
                        var expected = devices.FirstOrDefault(d =>
                            string.Equals(d.Id, expectedDeviceId, StringComparison.OrdinalIgnoreCase) &&
                            d.IsOnline && !d.IsExcluded);

                        if (expected != null && !expected.IsDefault)
                        {
                            var topOnline = devices
                                .Where(d => !d.IsExcluded && d.IsOnline && (!d.IsNovaHeadset || IsHeadsetCurrentlyOnline) && !string.IsNullOrEmpty(d.Id))
                                .OrderBy(d => d.PriorityOrder)
                                .FirstOrDefault();

                            if (topOnline != null && string.Equals(topOnline.Id, expected.Id, StringComparison.OrdinalIgnoreCase))
                            {
                                SwitchToDevice(expected.Id);
                            }
                        }
                    }
                }, null, 1500, Timeout.Infinite);
            }
        }

        private void OnSystemSuspending(object? sender, EventArgs e)
        {
            _isSystemSuspended = true;
            Interlocked.Increment(ref _resumeGeneration);
            ClearTopologyRetry();
        }

        private void OnSystemResumed(object? sender, EventArgs e)
        {
            int gen = Interlocked.Increment(ref _resumeGeneration);
            Task.Run(async () =>
            {
                await Task.Delay(2500);
                if (_disposed || Volatile.Read(ref _resumeGeneration) != gen) return;

                _isSystemSuspended = false;
                _userManualOverrideDeviceId = null;
                RegisterNotificationsOnMta();
                TriggerTopologyCheck(forceEvaluatePriority: true);
            });
        }

        private void OnWatchdogTimer(object? state)
        {
            if (_disposed || _isSystemSuspended || _isSwitchingEndpoint) return;
            if (Interlocked.CompareExchange(ref _isWatchdogRunning, 1, 0) != 0) return;

            try
            {
                using var enumerator = new MMDeviceEnumerator();
                string currentDefaultId = string.Empty;
                try
                {
                    using var def = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                    currentDefaultId = def?.ID ?? string.Empty;
                }
                catch { }

                bool isHeadsetOnline = IsHeadsetCurrentlyOnline;
                List<string> excludedList;
                lock (_configService.SyncRoot)
                {
                    excludedList = _configService.Config.ExcludedDevices?.ToList() ?? new List<string>();
                }

                var currentActiveIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var seenFriendlyNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                var activeEndpoints = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
                foreach (var ep in activeEndpoints)
                {
                    try
                    {
                        string friendlyName = ep.FriendlyName;
                        if (friendlyName.Contains("SteelSeries Sonar", StringComparison.OrdinalIgnoreCase))
                            continue;

                        if (!seenFriendlyNames.Add(friendlyName))
                            continue;

                        if (excludedList.Any(ex => DeviceNameMatches(friendlyName, ex)))
                            continue;

                        string safeDevName = friendlyName;
                        try { safeDevName = ep.DeviceFriendlyName; } catch { }

                        if (AudioDeviceModel.IsNovaHeadsetName(friendlyName, safeDevName) && !isHeadsetOnline)
                            continue;

                        if (!string.IsNullOrEmpty(ep.ID))
                        {
                            currentActiveIds.Add(ep.ID);
                        }
                    }
                    catch { }
                    finally
                    {
                        try { ep.Dispose(); } catch { }
                    }
                }

                bool topologyChanged;
                lock (_watchdogStateLock)
                {
                    bool setsEqual = _lastWatchdogActiveIds.Count == currentActiveIds.Count &&
                                     _lastWatchdogActiveIds.SetEquals(currentActiveIds);
                    bool defaultChanged = !string.Equals(_lastWatchdogDefaultId, currentDefaultId, StringComparison.OrdinalIgnoreCase);
                    topologyChanged = !setsEqual || defaultChanged;
                }

                if (topologyChanged)
                {
                    long elapsedTicks = DateTime.UtcNow.Ticks - Interlocked.Read(ref _lastNotificationTicks);
                    if (elapsedTicks > TimeSpan.FromSeconds(10).Ticks)
                    {
                        Task.Run(RegisterNotificationsOnMta);
                    }
                    TriggerTopologyDebounce(150);
                }
            }
            catch { }
            finally
            {
                Interlocked.Exchange(ref _isWatchdogRunning, 0);
            }
        }

        private void OnTopologyChangedDebounced(object? state)
        {
            if (_disposed || _isSystemSuspended) return;

            bool forceEvaluate = Interlocked.Exchange(ref _pendingForceEvaluatePriority, 0) != 0;

            lock (_topologyLock)
            {
                if (_disposed || _isSystemSuspended) return;
                try
                {
                    var devices = RefreshDevices();
                    bool isHeadsetOnline = IsHeadsetCurrentlyOnline;

                    var currentOnline = devices
                        .Where(d => !d.IsExcluded && d.IsOnline && (!d.IsNovaHeadset || isHeadsetOnline) && !string.IsNullOrEmpty(d.Id))
                        .ToList();

                    string? manualOverrideId = _userManualOverrideDeviceId;
                    if (!string.IsNullOrEmpty(manualOverrideId) &&
                        !currentOnline.Any(d => string.Equals(d.Id, manualOverrideId, StringComparison.OrdinalIgnoreCase)))
                    {
                        _userManualOverrideDeviceId = null;
                        manualOverrideId = null;
                    }

                    string? failedSwitchDeviceId = null;

                    bool autoSwitchEnabled;
                    string? savedMasterId;
                    lock (_configService.SyncRoot)
                    {
                        autoSwitchEnabled = _configService.Config.AutoSwitchEnabled;
                        savedMasterId = _configService.Config.MasterDeviceId;
                    }

                    var currentDef = CurrentDefaultDevice;

                    if (autoSwitchEnabled)
                    {
                        bool isCurrentDefActive = currentDef != null &&
                                                  currentDef.IsOnline &&
                                                  !currentDef.IsExcluded &&
                                                  (!currentDef.IsNovaHeadset || isHeadsetOnline);

                        if (!isCurrentDefActive)
                        {
                            var fallback = currentOnline
                                .OrderBy(d => d.PriorityOrder)
                                .FirstOrDefault();

                            if (fallback != null &&
                                !string.Equals(fallback.Id, currentDef?.Id, StringComparison.OrdinalIgnoreCase) &&
                                !string.IsNullOrEmpty(fallback.Id))
                            {
                                _userManualOverrideDeviceId = null;
                                if (SwitchToDevice(fallback.Id))
                                {
                                    ClearTopologyRetry();
                                    _notificationService?.ShowCustomToast("Audio Output Switched", $"Switched to {fallback.Name} (Priority Fallback).");
                                }
                                else
                                {
                                    failedSwitchDeviceId = fallback.Id;
                                    ScheduleTopologyRetry(fallback.Id);
                                }
                            }
                        }
                        else
                        {
                            var topPriority = currentOnline
                                .OrderBy(d => d.PriorityOrder)
                                .FirstOrDefault();

                            bool isTopNewlyConnected;
                            bool isCurrentNewlyConnected;
                            lock (_knownOnlineLock)
                            {
                                isTopNewlyConnected = topPriority != null && !_knownOnlineDeviceIds.Contains(topPriority.Id);
                                isCurrentNewlyConnected = currentDef != null && !_knownOnlineDeviceIds.Contains(currentDef.Id);
                            }

                            if (isTopNewlyConnected)
                            {
                                _userManualOverrideDeviceId = null;
                                manualOverrideId = null;
                            }

                            bool manualOverrideActive = !string.IsNullOrEmpty(manualOverrideId) &&
                                                        string.Equals(manualOverrideId, currentDef?.Id, StringComparison.OrdinalIgnoreCase);

                            bool higherPriorityAvailable = topPriority != null && currentDef != null &&
                                topPriority.PriorityOrder < currentDef.PriorityOrder &&
                                !string.Equals(topPriority.Id, currentDef.Id, StringComparison.OrdinalIgnoreCase);

                            bool configOutOfSync = topPriority != null && currentDef != null &&
                                string.Equals(topPriority.Id, currentDef.Id, StringComparison.OrdinalIgnoreCase) &&
                                !string.Equals(savedMasterId, topPriority.Id, StringComparison.OrdinalIgnoreCase);

                            if (higherPriorityAvailable && topPriority != null &&
                                (isTopNewlyConnected || isCurrentNewlyConnected || currentDef?.PriorityOrder == 999 || (forceEvaluate && !manualOverrideActive)))
                            {
                                bool switched = SwitchToDevice(topPriority.Id);
                                if (switched)
                                {
                                    ClearTopologyRetry();
                                    if (isTopNewlyConnected)
                                    {
                                        _notificationService?.ShowCustomToast("Device Connected", $"{topPriority.Name} is online. Switched to high-priority output.");
                                        SchedulePostConnectVerify(topPriority.Id);
                                    }
                                }
                                else
                                {
                                    failedSwitchDeviceId = topPriority.Id;
                                    ScheduleTopologyRetry(topPriority.Id);
                                }
                            }
                            else if (configOutOfSync && topPriority != null)
                            {
                                if (SwitchToDevice(topPriority.Id))
                                {
                                    ClearTopologyRetry();
                                    if (isTopNewlyConnected)
                                    {
                                        _notificationService?.ShowCustomToast("Device Connected", $"{topPriority.Name} is online. Switched to high-priority output.");
                                    }
                                }
                            }
                        }
                    }

                    var currentCap = CurrentDefaultCaptureDevice;
                    if (currentCap == null || !currentCap.IsOnline)
                    {
                        var latestDef = CurrentDefaultDevice;
                        if (latestDef != null && !string.IsNullOrEmpty(latestDef.Id))
                        {
                            TrySyncCaptureDevice(latestDef.Id);
                        }
                    }

                    lock (_knownOnlineLock)
                    {
                        _knownOnlineDeviceIds.Clear();
                        foreach (var d in currentOnline)
                        {
                            if (!string.IsNullOrEmpty(failedSwitchDeviceId) &&
                                string.Equals(d.Id, failedSwitchDeviceId, StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }
                            _knownOnlineDeviceIds.Add(d.Id);
                        }
                    }
                }
                catch (Exception ex)
                {
                    LogErrorThrottled("DeviceSwitchService.OnTopologyChanged", ex);
                }
            }
        }

        #region MMDeviceNotificationClient Event Handlers

        private void OnDeviceStateChanged(object? sender, DeviceStateChangedEventArgs e)
        {
            Interlocked.Exchange(ref _lastNotificationTicks, DateTime.UtcNow.Ticks);
            TriggerTopologyDebounce();
        }

        private void OnDeviceAdded(object? sender, DeviceNotificationEventArgs e)
        {
            Interlocked.Exchange(ref _lastNotificationTicks, DateTime.UtcNow.Ticks);
            TriggerTopologyDebounce();
        }

        private void OnDeviceRemoved(object? sender, DeviceNotificationEventArgs e)
        {
            Interlocked.Exchange(ref _lastNotificationTicks, DateTime.UtcNow.Ticks);
            TriggerTopologyDebounce();
        }

        private void OnDefaultDeviceChanged(object? sender, DefaultDeviceChangedEventArgs e)
        {
            DataFlow flow = e.Flow;
            Role role = e.Role;
            string defaultDeviceId = e.DeviceId ?? string.Empty;

            long nowTicks = DateTime.UtcNow.Ticks;
            Interlocked.Exchange(ref _lastNotificationTicks, nowTicks);

            if (string.IsNullOrEmpty(defaultDeviceId))
            {
                TriggerTopologyDebounce();
                return;
            }

            if (_isSwitchingEndpoint)
            {
                return;
            }

            if (nowTicks < Interlocked.Read(ref _switchCooldownExpiryTicks))
            {
                string? pendingId = _pendingDefaultDeviceId;
                if (flow == DataFlow.Render &&
                    !string.IsNullOrEmpty(pendingId) &&
                    !string.Equals(pendingId, defaultDeviceId, StringComparison.OrdinalIgnoreCase))
                {
                    TriggerTopologyDebounce(350);
                }
                return;
            }

            if (flow == DataFlow.Render && (role == Role.Multimedia || role == Role.Console))
            {
                if (string.Equals(_pendingDefaultDeviceId, defaultDeviceId, StringComparison.OrdinalIgnoreCase) &&
                    nowTicks < Interlocked.Read(ref _pendingDefaultDeviceExpiryTicks))
                {
                    return;
                }

                if (string.Equals(_lastExternalRenderDefaultId, defaultDeviceId, StringComparison.OrdinalIgnoreCase) &&
                    (nowTicks - Interlocked.Read(ref _lastExternalRenderDefaultTicks)) < TimeSpan.FromMilliseconds(300).Ticks)
                {
                    return;
                }
                _lastExternalRenderDefaultId = defaultDeviceId;
                Interlocked.Exchange(ref _lastExternalRenderDefaultTicks, nowTicks);

                Task.Run(() =>
                {
                    try
                    {
                        bool wasAlreadyKnownOnline;
                        lock (_knownOnlineLock)
                        {
                            wasAlreadyKnownOnline = _knownOnlineDeviceIds.Contains(defaultDeviceId);
                        }

                        var refreshed = RefreshDevices();
                        var targetDevice = refreshed.FirstOrDefault(d => string.Equals(d.Id, defaultDeviceId, StringComparison.OrdinalIgnoreCase));
                        if (targetDevice == null)
                        {
                            TriggerTopologyDebounce();
                            return;
                        }

                        bool autoSwitchEnabled;
                        lock (_configService.SyncRoot) { autoSwitchEnabled = _configService.Config.AutoSwitchEnabled; }

                        if (autoSwitchEnabled)
                        {
                            if (targetDevice.IsExcluded || !targetDevice.IsOnline)
                            {
                                TriggerTopologyDebounce();
                                return;
                            }

                            bool isHeadsetOnline = IsHeadsetCurrentlyOnline;
                            var topOnline = refreshed
                                .Where(d => !d.IsExcluded && d.IsOnline && (!d.IsNovaHeadset || isHeadsetOnline) && !string.IsNullOrEmpty(d.Id))
                                .OrderBy(d => d.PriorityOrder)
                                .FirstOrDefault();

                            if (!wasAlreadyKnownOnline && topOnline != null &&
                                topOnline.PriorityOrder < targetDevice.PriorityOrder &&
                                !string.Equals(topOnline.Id, targetDevice.Id, StringComparison.OrdinalIgnoreCase))
                            {
                                TriggerTopologyDebounce();
                                return;
                            }

                            if (wasAlreadyKnownOnline && topOnline != null &&
                                topOnline.PriorityOrder < targetDevice.PriorityOrder &&
                                !string.Equals(topOnline.Id, targetDevice.Id, StringComparison.OrdinalIgnoreCase))
                            {
                                lock (_knownOnlineLock)
                                {
                                    if (_knownOnlineDeviceIds.Contains(topOnline.Id))
                                    {
                                        _userManualOverrideDeviceId = targetDevice.Id;
                                    }
                                }
                            }
                            else if (topOnline != null && string.Equals(topOnline.Id, targetDevice.Id, StringComparison.OrdinalIgnoreCase))
                            {
                                _userManualOverrideDeviceId = null;
                                if (!wasAlreadyKnownOnline)
                                {
                                    _notificationService?.ShowCustomToast("Device Connected", $"{targetDevice.Name} is online. Switched to high-priority output.");
                                    SchedulePostConnectVerify(targetDevice.Id);
                                }
                                lock (_knownOnlineLock)
                                {
                                    _knownOnlineDeviceIds.Add(targetDevice.Id);
                                }
                            }
                        }

                        lock (_configService.SyncRoot)
                        {
                            var cfg = _configService.Config;
                            cfg.MasterDeviceId = targetDevice.Id;
                            if (cfg.UseSameDeviceOnAllChannels)
                            {
                                cfg.GameDeviceId = targetDevice.Id;
                                cfg.MediaDeviceId = targetDevice.Id;
                                cfg.ChatDeviceId = targetDevice.Id;
                            }
                        }
                        _configService.Save();

                        RunOnUI(() =>
                        {
                            try
                            {
                                var resolved = PlaybackDevices.FirstOrDefault(d => string.Equals(d.Id, targetDevice.Id, StringComparison.OrdinalIgnoreCase))
                                               ?? targetDevice;
                                CurrentDefaultDevice = resolved;
                                DefaultDeviceChanged?.Invoke(this, resolved);
                            }
                            catch { }
                        });

                        TrySyncCaptureDevice(defaultDeviceId);
                    }
                    catch (Exception ex)
                    {
                        LogErrorThrottled("DeviceSwitchService.OnDefaultDeviceChanged", ex);
                    }
                });
            }
            else if (flow == DataFlow.Capture && (role == Role.Multimedia || role == Role.Console || role == Role.Communications))
            {
                RunOnUI(() =>
                {
                    try
                    {
                        AudioDeviceModel? matchedCap = null;
                        foreach (var d in CaptureDevices)
                        {
                            d.IsDefault = string.Equals(d.Id, defaultDeviceId, StringComparison.OrdinalIgnoreCase);
                            if (d.IsDefault)
                            {
                                matchedCap = d;
                                CurrentDefaultCaptureDevice = d;
                            }
                        }

                        if (matchedCap != null)
                        {
                            lock (_configService.SyncRoot)
                            {
                                _configService.Config.MicDeviceId = matchedCap.Id;
                            }
                            _configService.Save();
                        }

                        DevicesRefreshed?.Invoke(this, EventArgs.Empty);
                    }
                    catch { }
                });
            }
        }

        #endregion

        public void Dispose()
        {
            _disposed = true;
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
            try { _topologyDebounceTimer.Dispose(); } catch { }
            try { _watchdogTimer.Dispose(); } catch { }
            ClearTopologyRetry();
            lock (_retryLock)
            {
                try { _postConnectVerifyTimer?.Dispose(); } catch { }
                _postConnectVerifyTimer = null;
            }
            lock (_notificationLock)
            {
                if (_notificationClient != null)
                {
                    try { _notificationClient.DeviceStateChanged -= OnDeviceStateChanged; } catch { }
                    try { _notificationClient.DeviceAdded -= OnDeviceAdded; } catch { }
                    try { _notificationClient.DeviceRemoved -= OnDeviceRemoved; } catch { }
                    try { _notificationClient.DefaultDeviceChanged -= OnDefaultDeviceChanged; } catch { }
                    try { _notificationClient.Dispose(); } catch { }
                    _notificationClient = null;
                }
                if (_notificationEnumerator != null)
                {
                    try { _notificationEnumerator.Dispose(); } catch { }
                    _notificationEnumerator = null;
                }
            }
            GC.SuppressFinalize(this);
        }
    }
}

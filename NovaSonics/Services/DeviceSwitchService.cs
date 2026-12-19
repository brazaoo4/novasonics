using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NovaSonics.Models;
using NovaSonics.Services.Interop;

namespace NovaSonics.Services
{
    public class DeviceSwitchService : IDeviceSwitchService, IMMNotificationClient
    {
        private static readonly Regex WindowsNumericPrefixRegex = new(@"\(\s*\d+\s*-\s*", RegexOptions.Compiled);

        private readonly IConfigService _configService;
        private readonly IHeadsetService? _headsetService;
        private readonly INotificationService? _notificationService;
        private readonly SystemPowerMonitor _powerMonitor;

        private MMDeviceEnumerator? _notificationEnumerator;
        private readonly object _notificationLock = new();
        private bool _lastKnownHeadsetOnline;
        private readonly System.Threading.Timer _topologyDebounceTimer;
        private readonly System.Threading.Timer _watchdogTimer;
        private readonly object _topologyLock = new();
        private readonly object _refreshLock = new();
        private readonly object _watchdogStateLock = new();
        private readonly object _retryLock = new();

        private volatile bool _isSystemSuspended;
        private volatile bool _isSwitchingEndpoint;
        private volatile bool _disposed;
        private int _isWatchdogRunning;
        private int _pendingForceEvaluatePriority;

        private readonly HashSet<string> _knownOnlineDeviceIds = new(StringComparer.OrdinalIgnoreCase);
        private HashSet<string> _lastWatchdogActiveIds = new(StringComparer.OrdinalIgnoreCase);
        private string _lastWatchdogDefaultId = string.Empty;
        private DateTime _lastNotificationUtc = DateTime.UtcNow;

        private string? _userManualOverrideDeviceId;
        private string? _pendingDefaultDeviceId;
        private DateTime _pendingDefaultDeviceExpiry = DateTime.MinValue;
        private DateTime _switchCooldownExpiry = DateTime.MinValue;
        private string? _lastExternalRenderDefaultId;
        private DateTime _lastExternalRenderDefaultTime = DateTime.MinValue;

        private System.Threading.Timer? _retryTimer;
        private string? _retryTargetDeviceId;
        private int _retryAttempts;
        private System.Threading.Timer? _postConnectVerifyTimer;
        private DateTime _lastErrorLogUtc = DateTime.MinValue;

        public ObservableCollection<AudioDeviceModel> PlaybackDevices { get; } = new();
        public ObservableCollection<AudioDeviceModel> ActivePlaybackDevices { get; } = new();
        public ObservableCollection<AudioDeviceModel> CaptureDevices { get; } = new();
        public AudioDeviceModel? CurrentDefaultDevice { get; private set; }
        public AudioDeviceModel? CurrentDefaultCaptureDevice { get; private set; }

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

        private static string NormalizeDeviceName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return string.Empty;
            // Strip Windows USB re-enumeration prefixes such as "(2- Arctis Nova 7)" -> "(Arctis Nova 7)"
            return WindowsNumericPrefixRegex.Replace(name, "(").Trim();
        }

        private static bool DeviceNameMatches(string actualFriendlyName, string savedEntry)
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
            var now = DateTime.UtcNow;
            if ((now - _lastErrorLogUtc).TotalSeconds < 30) return;
            _lastErrorLogUtc = now;
            App.LogCrash(source, ex);
        }

        private bool IsHeadsetCurrentlyOnline =>
            _headsetService?.Status.IsHeadsetOnline ?? _lastKnownHeadsetOnline;

        public DeviceSwitchService(IConfigService configService, IHeadsetService? headsetService = null, INotificationService? notificationService = null)
        {
            _configService = configService;
            _headsetService = headsetService;
            _notificationService = notificationService;
            _lastKnownHeadsetOnline = _headsetService?.Status.IsHeadsetOnline ?? false;

            _topologyDebounceTimer = new System.Threading.Timer(OnTopologyChangedDebounced, null, Timeout.Infinite, Timeout.Infinite);
            // Lightweight 5s MTA safety-net watchdog catches any missed/dropped IMMNotificationClient callbacks
            // (e.g., after Modern Standby S0ix, Bluetooth A2DP delayed activation, or AudioSrv restart) at ~0% CPU.
            _watchdogTimer = new System.Threading.Timer(OnWatchdogTimer, null, 5000, 5000);

            _powerMonitor = new SystemPowerMonitor();
            _powerMonitor.Suspending += OnSystemSuspending;
            _powerMonitor.Resumed += OnSystemResumed;

            // Register IMMNotificationClient on an MTA ThreadPool thread (never on the WPF UI STA thread)
            // so endpoint callbacks and COM enumerators never suffer STA/MTA marshaling stalls.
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

                if (_notificationEnumerator != null)
                {
                    try { _notificationEnumerator.UnregisterEndpointNotificationCallback(this); } catch { }
                    try { _notificationEnumerator.Dispose(); } catch { }
                    _notificationEnumerator = null;
                }

                try
                {
                    var enumerator = new MMDeviceEnumerator();
                    enumerator.RegisterEndpointNotificationCallback(this);
                    _notificationEnumerator = enumerator;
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
                    // Create a short-lived apartment-local MMDeviceEnumerator on the current thread
                    // so calls from MTA workers or STA UI never cross COM apartments.
                    using var enumerator = new MMDeviceEnumerator();

                    string defaultId = string.Empty;
                    if (!string.IsNullOrEmpty(_pendingDefaultDeviceId) && DateTime.UtcNow < _pendingDefaultDeviceExpiry)
                    {
                        defaultId = _pendingDefaultDeviceId;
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

                    // Enumerate ALL render states (Active, Unplugged, NotPresent, Disabled) so disconnected devices persist
                    var endpoints = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.All);
                    var priorityList = _configService.Config.PriorityDevices ?? new List<string>();
                    var excludedList = _configService.Config.ExcludedDevices ?? new List<string>();

                    // Group endpoints by friendly name to eliminate duplicate ghost endpoints (e.g. multiple JBL NotPresent GUIDs)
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
                            // Prefer Active endpoint if available, otherwise Unplugged/NotPresent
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

                            bool isNova = (friendlyName.Contains("Nova", StringComparison.OrdinalIgnoreCase) ||
                                           friendlyName.Contains("Arctis", StringComparison.OrdinalIgnoreCase) ||
                                           safeDeviceFriendly.Contains("Nova", StringComparison.OrdinalIgnoreCase) ||
                                           safeDeviceFriendly.Contains("Arctis", StringComparison.OrdinalIgnoreCase)) &&
                                          !friendlyName.Contains("SteelSeries Sonar", StringComparison.OrdinalIgnoreCase);

                            bool isOnline = (chosen.State == DeviceState.Active);
                            if (isNova && !isHeadsetOnline)
                            {
                                isOnline = false;
                            }

                            string description = isOnline
                                ? safeDeviceFriendly
                                : (isNova ? "Headset Powered Off / Offline" : "Disconnected / Offline");

                            var model = new AudioDeviceModel
                            {
                                Id = chosen.ID,
                                Name = friendlyName,
                                Description = description,
                                IsDefault = !string.IsNullOrEmpty(defaultId) && string.Equals(chosen.ID, defaultId, StringComparison.OrdinalIgnoreCase),
                                IsActive = isOnline,
                                IsOnline = isOnline,
                                IsExcluded = isExcluded,
                                PriorityOrder = order
                            };

                            tempDevices.Add(model);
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

                    // Preserve devices previously in user priority list that are completely detached/powered off (e.g. JBL Bluetooth)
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
                                IsActive = false,
                                IsOnline = false,
                                IsExcluded = isExcluded,
                                PriorityOrder = i
                            });
                            seenNames.Add(savedName);
                        }
                    }

                    var sorted = tempDevices.OrderBy(d => d.PriorityOrder).ThenBy(d => d.Name).ToList();

                    // Assign ACTIVE / NEXT / PREVIOUS device badges relative to CurrentDefaultDevice among non-excluded ONLINE priority devices
                    var activePriority = sorted.Where(d => !d.IsExcluded && d.IsOnline).ToList();
                    int currentIdx = activePriority.FindIndex(d => d.IsDefault);

                    // If the current Windows default endpoint is offline (e.g. powered-off Nova 7 dongle) or excluded,
                    // calculate Next/Previous badges relative to the highest-priority online device without spoofing IsDefault
                    int badgeRefIdx = currentIdx >= 0 ? currentIdx : 0;

                    if (activePriority.Count > 1)
                    {
                        int nextIdx = (badgeRefIdx + 1) % activePriority.Count;
                        int prevIdx = (badgeRefIdx - 1 + activePriority.Count) % activePriority.Count;
                        activePriority[nextIdx].IsNextDevice = true;
                        if (prevIdx != nextIdx)
                        {
                            activePriority[prevIdx].IsPreviousDevice = true;
                        }
                    }

                    string defaultCapId = string.Empty;
                    try
                    {
                        MMDevice? defCap = null;
                        try { defCap = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia); } catch { }
                        if (defCap == null)
                        {
                            try { defCap = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Console); } catch { }
                        }
                        if (defCap == null)
                        {
                            try { defCap = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications); } catch { }
                        }
                        using (defCap)
                        {
                            defaultCapId = defCap?.ID ?? string.Empty;
                        }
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
                                bool isSonarVirtual = friendlyName.Contains("SteelSeries Sonar", StringComparison.OrdinalIgnoreCase);
                                if (isSonarVirtual) continue;

                                bool isNova = (friendlyName.Contains("Nova", StringComparison.OrdinalIgnoreCase) ||
                                               friendlyName.Contains("Arctis", StringComparison.OrdinalIgnoreCase) ||
                                               ep.DeviceFriendlyName.Contains("Nova", StringComparison.OrdinalIgnoreCase) ||
                                               ep.DeviceFriendlyName.Contains("Arctis", StringComparison.OrdinalIgnoreCase)) &&
                                              !friendlyName.Contains("SteelSeries Sonar", StringComparison.OrdinalIgnoreCase);

                                bool isOnline = (ep.State == DeviceState.Active);
                                if (isNova && !isHeadsetOnline)
                                {
                                    isOnline = false;
                                }

                                if (isOnline)
                                {
                                    tempCaptureDevices.Add(new AudioDeviceModel
                                    {
                                        Id = ep.ID,
                                        Name = friendlyName,
                                        Description = ep.DeviceFriendlyName,
                                        IsDefault = string.Equals(ep.ID, defaultCapId, StringComparison.OrdinalIgnoreCase),
                                        IsActive = true,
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

                    if (_knownOnlineDeviceIds.Count == 0)
                    {
                        foreach (var d in sorted.Where(d => d.IsOnline && !d.IsExcluded && !string.IsNullOrEmpty(d.Id)))
                        {
                            _knownOnlineDeviceIds.Add(d.Id);
                        }
                    }

                    var activeSorted = sorted.Where(d => !d.IsExcluded && d.IsOnline).ToList();
                    CurrentDefaultDevice = activeSorted.FirstOrDefault(d => d.IsDefault)
                                        ?? sorted.FirstOrDefault(d => d.IsDefault);
                    CurrentDefaultCaptureDevice = tempCaptureDevices.FirstOrDefault(c => c.IsDefault);

                    lock (_watchdogStateLock)
                    {
                        _lastWatchdogActiveIds = new HashSet<string>(
                            activeSorted.Where(d => !string.IsNullOrEmpty(d.Id)).Select(d => d.Id),
                            StringComparer.OrdinalIgnoreCase);
                        _lastWatchdogDefaultId = defaultId;
                    }

                    RunOnUI(() =>
                    {
                        SyncDeviceList(PlaybackDevices, sorted);
                        SyncDeviceList(ActivePlaybackDevices, activeSorted);
                        SyncDeviceList(CaptureDevices, tempCaptureDevices);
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

        private static void SyncDeviceList(ObservableCollection<AudioDeviceModel> target, List<AudioDeviceModel> source)
        {
            // Remove items no longer in source
            for (int i = target.Count - 1; i >= 0; i--)
            {
                var item = target[i];
                if (!source.Any(s => (!string.IsNullOrEmpty(s.Id) && !string.IsNullOrEmpty(item.Id) && string.Equals(s.Id, item.Id, StringComparison.OrdinalIgnoreCase)) ||
                                     string.Equals(s.Name, item.Name, StringComparison.OrdinalIgnoreCase)))
                {
                    target.RemoveAt(i);
                }
            }

            // Update existing items or insert new ones at proper index
            for (int i = 0; i < source.Count; i++)
            {
                var s = source[i];
                var existing = target.FirstOrDefault(t =>
                    (!string.IsNullOrEmpty(t.Id) && !string.IsNullOrEmpty(s.Id) && string.Equals(t.Id, s.Id, StringComparison.OrdinalIgnoreCase)) ||
                    string.Equals(t.Name, s.Name, StringComparison.OrdinalIgnoreCase));

                if (existing != null)
                {
                    existing.Id = s.Id;
                    existing.Name = s.Name;
                    existing.Description = s.Description;
                    existing.IsDefault = s.IsDefault;
                    existing.IsActive = s.IsActive;
                    existing.IsOnline = s.IsOnline;
                    existing.IsExcluded = s.IsExcluded;
                    existing.PriorityOrder = s.PriorityOrder;
                    existing.IsNextDevice = s.IsNextDevice;
                    existing.IsPreviousDevice = s.IsPreviousDevice;

                    int currentIdx = target.IndexOf(existing);
                    if (currentIdx != i && i < target.Count)
                    {
                        target.Move(currentIdx, i);
                    }
                }
                else
                {
                    if (i < target.Count)
                    {
                        target.Insert(i, s);
                    }
                    else
                    {
                        target.Add(s);
                    }
                }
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

        public bool SetRoleEndpoint(string deviceId, ERole role)
        {
            if (string.IsNullOrWhiteSpace(deviceId)) return false;
            bool ok = false;
            object? client = null;
            _isSwitchingEndpoint = true;
            _switchCooldownExpiry = DateTime.UtcNow.AddMilliseconds(500);
            try
            {
                client = new PolicyConfigClient();
                if (client is IPolicyConfig policyConfig)
                {
                    int hr = policyConfig.SetDefaultEndpoint(deviceId, role);
                    ok = (hr == 0);
                }
                if (!ok && client is IPolicyConfigVista vistaConfig)
                {
                    int hr = vistaConfig.SetDefaultEndpoint(deviceId, role);
                    ok = (hr == 0);
                }
            }
            catch { }
            finally
            {
                if (client != null && System.Runtime.InteropServices.Marshal.IsComObject(client))
                {
                    try { System.Runtime.InteropServices.Marshal.ReleaseComObject(client); } catch { }
                }
                _isSwitchingEndpoint = false;
            }

            return ok;
        }

        public bool SwitchCaptureDevice(string deviceId)
        {
            if (string.IsNullOrWhiteSpace(deviceId)) return false;
            _isSwitchingEndpoint = true;
            _switchCooldownExpiry = DateTime.UtcNow.AddMilliseconds(500);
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

        public bool SwitchToDevice(string deviceId)
        {
            if (string.IsNullOrWhiteSpace(deviceId)) return false;

            try
            {
                using var enumerator = new MMDeviceEnumerator();
                using var dev = enumerator.GetDevice(deviceId);
                if (dev == null || dev.State != DeviceState.Active)
                {
                    return false;
                }
            }
            catch
            {
                return false;
            }

            _pendingDefaultDeviceId = deviceId;
            _pendingDefaultDeviceExpiry = DateTime.UtcNow.AddMilliseconds(1000);
            _isSwitchingEndpoint = true;
            _switchCooldownExpiry = DateTime.UtcNow.AddMilliseconds(500);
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

            string previousDefaultId = _configService.Config.MasterDeviceId ?? string.Empty;
            _configService.Config.MasterDeviceId = deviceId;

            bool shouldSyncAll = _configService.Config.UseSameDeviceOnAllChannels ||
                (string.Equals(_configService.Config.GameDeviceId, _configService.Config.MediaDeviceId, StringComparison.OrdinalIgnoreCase) &&
                 string.Equals(_configService.Config.MediaDeviceId, _configService.Config.ChatDeviceId, StringComparison.OrdinalIgnoreCase));

            if (shouldSyncAll)
            {
                _configService.Config.UseSameDeviceOnAllChannels = true;
                _configService.Config.GameDeviceId = deviceId;
                _configService.Config.MediaDeviceId = deviceId;
                _configService.Config.ChatDeviceId = deviceId;
            }
            else
            {
                // If a channel's assigned device is no longer online (e.g. headset powered off),
                // or if it was following the previous default device, reassign that channel to the active target device
                HashSet<string> activeIds;
                lock (_watchdogStateLock)
                {
                    activeIds = new HashSet<string>(_lastWatchdogActiveIds, StringComparer.OrdinalIgnoreCase);
                }
                if (string.IsNullOrEmpty(_configService.Config.GameDeviceId) ||
                    !activeIds.Contains(_configService.Config.GameDeviceId) ||
                    string.Equals(_configService.Config.GameDeviceId, previousDefaultId, StringComparison.OrdinalIgnoreCase))
                {
                    _configService.Config.GameDeviceId = deviceId;
                }
                if (string.IsNullOrEmpty(_configService.Config.MediaDeviceId) ||
                    !activeIds.Contains(_configService.Config.MediaDeviceId) ||
                    string.Equals(_configService.Config.MediaDeviceId, previousDefaultId, StringComparison.OrdinalIgnoreCase))
                {
                    _configService.Config.MediaDeviceId = deviceId;
                }
                if (string.IsNullOrEmpty(_configService.Config.ChatDeviceId) ||
                    !activeIds.Contains(_configService.Config.ChatDeviceId) ||
                    string.Equals(_configService.Config.ChatDeviceId, previousDefaultId, StringComparison.OrdinalIgnoreCase))
                {
                    _configService.Config.ChatDeviceId = deviceId;
                }
            }
            _configService.Save();

            lock (_watchdogStateLock)
            {
                _lastWatchdogDefaultId = deviceId;
            }

            // Update CurrentDefaultDevice immediately in memory on UI thread for 0ms UI responsiveness
            bool invokedChange = false;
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

                // Recalculate next/previous badges immediately
                var activePriority = PlaybackDevices.Where(d => !d.IsExcluded && d.IsOnline).OrderBy(d => d.PriorityOrder).ToList();
                foreach (var d in activePriority)
                {
                    d.IsNextDevice = false;
                    d.IsPreviousDevice = false;
                }
                int currentIdx = activePriority.FindIndex(d => d.IsDefault);
                int badgeRefIdx = currentIdx >= 0 ? currentIdx : 0;
                if (activePriority.Count > 1)
                {
                    int nextIdx = (badgeRefIdx + 1) % activePriority.Count;
                    int prevIdx = (badgeRefIdx - 1 + activePriority.Count) % activePriority.Count;
                    activePriority[nextIdx].IsNextDevice = true;
                    if (prevIdx != nextIdx)
                    {
                        activePriority[prevIdx].IsPreviousDevice = true;
                    }
                }

                CurrentDefaultDevice = PlaybackDevices.FirstOrDefault(d => string.Equals(d.Id, deviceId, StringComparison.OrdinalIgnoreCase))
                                       ?? ActivePlaybackDevices.FirstOrDefault(d => string.Equals(d.Id, deviceId, StringComparison.OrdinalIgnoreCase));
                if (CurrentDefaultDevice != null)
                {
                    invokedChange = true;
                    DefaultDeviceChanged?.Invoke(this, CurrentDefaultDevice);
                }
            });

            // Always synchronize capture device when switching to/from Nova headset
            TrySyncCaptureDevice(deviceId);

            // Run full re-scan in background so UI thread never stutters
            Task.Run(() =>
            {
                var refreshed = RefreshDevices();
                if (!invokedChange)
                {
                    var target = refreshed.FirstOrDefault(d => string.Equals(d.Id, deviceId, StringComparison.OrdinalIgnoreCase));
                    if (target != null)
                    {
                        RunOnUI(() =>
                        {
                            CurrentDefaultDevice = target;
                            DefaultDeviceChanged?.Invoke(this, target);
                        });
                    }
                }
            });

            return true;
        }

        public int PurgeStalePropertyStoreKeys(string? activeDeviceId = null)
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
                    isTargetNova = (rName.Contains("Nova", StringComparison.OrdinalIgnoreCase) ||
                                    rName.Contains("Arctis", StringComparison.OrdinalIgnoreCase) ||
                                    rDevName.Contains("Nova", StringComparison.OrdinalIgnoreCase) ||
                                    rDevName.Contains("Arctis", StringComparison.OrdinalIgnoreCase)) &&
                                   !rName.Contains("SteelSeries Sonar", StringComparison.OrdinalIgnoreCase);
                }
                catch { }

                var captureEndpoints = enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active);
                foreach (var cap in captureEndpoints)
                {
                    string capId = string.Empty;
                    string capName = string.Empty;
                    try
                    {
                        capId = cap.ID;
                        capName = cap.FriendlyName;
                        if (capName.Contains("SteelSeries Sonar", StringComparison.OrdinalIgnoreCase))
                            continue;

                        bool isCapNova = capName.Contains("Nova", StringComparison.OrdinalIgnoreCase) ||
                                         capName.Contains("Arctis", StringComparison.OrdinalIgnoreCase);

                        if ((isTargetNova && isCapNova) || (!isTargetNova && !isCapNova))
                        {
                            SetDefaultEndpointForAllRoles(capId);
                            _configService.Config.MicDeviceId = capId;
                            _configService.Save();

                            string capturedId = capId;
                            RunOnUI(() =>
                            {
                                foreach (var d in CaptureDevices)
                                {
                                    d.IsDefault = string.Equals(d.Id, capturedId, StringComparison.OrdinalIgnoreCase);
                                }
                                CurrentDefaultCaptureDevice = CaptureDevices.FirstOrDefault(d => string.Equals(d.Id, capturedId, StringComparison.OrdinalIgnoreCase));
                            });
                            break;
                        }
                    }
                    catch { }
                    finally
                    {
                        try { cap.Dispose(); } catch { }
                    }
                }
            }
            catch { }
        }

        public bool SwitchToDeviceByName(string nameSubstring)
        {
            var devices = RefreshDevices();
            var target = devices.FirstOrDefault(d =>
                !d.IsExcluded &&
                d.IsOnline &&
                d.Name.Contains(nameSubstring, StringComparison.OrdinalIgnoreCase));

            if (target != null && !string.IsNullOrEmpty(target.Id))
            {
                _userManualOverrideDeviceId = target.Id;
                return SwitchToDevice(target.Id);
            }
            return false;
        }

        public bool SwitchNextDevice()
        {
            var devices = RefreshDevices();
            var candidates = devices.Where(d => !d.IsExcluded && d.IsOnline && !string.IsNullOrEmpty(d.Id)).OrderBy(d => d.PriorityOrder).ToList();
            if (candidates.Count == 0) return false;
            int idx = candidates.FindIndex(d => d.IsDefault);
            int nextIdx = idx >= 0 ? (idx + 1) % candidates.Count : 0;
            _userManualOverrideDeviceId = candidates[nextIdx].Id;
            return SwitchToDevice(candidates[nextIdx].Id);
        }

        public bool SwitchPreviousDevice()
        {
            var devices = RefreshDevices();
            var candidates = devices.Where(d => !d.IsExcluded && d.IsOnline && !string.IsNullOrEmpty(d.Id)).OrderBy(d => d.PriorityOrder).ToList();
            if (candidates.Count == 0) return false;
            int idx = candidates.FindIndex(d => d.IsDefault);
            int prevIdx = idx >= 0 ? (idx - 1 + candidates.Count) % candidates.Count : 0;
            _userManualOverrideDeviceId = candidates[prevIdx].Id;
            return SwitchToDevice(candidates[prevIdx].Id);
        }

        public void HandleHeadsetPowerStateChanged(bool isOnline)
        {
            _lastKnownHeadsetOnline = isOnline;

            if (!_configService.Config.AutoSwitchEnabled)
            {
                RefreshDevices();
                return;
            }

            if (isOnline)
            {
                // Headset just powered ON -> wait for Windows audio endpoint to be Active and switch if highest priority
                Task.Run(async () =>
                {
                    await Task.Delay(250);
                    List<AudioDeviceModel> devices = new();
                    AudioDeviceModel? novaDevice = null;
                    for (int attempt = 0; attempt < 8; attempt++)
                    {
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

                            bool shouldSwitch = topPriority == null ||
                                                string.Equals(topPriority.Id, novaDevice.Id, StringComparison.OrdinalIgnoreCase) ||
                                                CurrentDefaultDevice == null ||
                                                !CurrentDefaultDevice.IsOnline ||
                                                novaDevice.PriorityOrder <= CurrentDefaultDevice.PriorityOrder;

                            if (shouldSwitch)
                            {
                                _userManualOverrideDeviceId = null;
                                if (SwitchToDevice(novaDevice.Id))
                                {
                                    _knownOnlineDeviceIds.Add(novaDevice.Id);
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
                                _knownOnlineDeviceIds.Add(novaDevice.Id);
                            }
                        }
                    }
                });
            }
            else if (_configService.Config.AutoSwitchOnPowerOff || _configService.Config.AutoSwitchAtBoot)
            {
                lock (_topologyLock)
                {
                    var devices = RefreshDevices();
                    foreach (var nova in devices.Where(d => d.IsNovaHeadset && !string.IsNullOrEmpty(d.Id)))
                    {
                        _knownOnlineDeviceIds.Remove(nova.Id);
                    }

                    bool currentIsOfflineOrNova = CurrentDefaultDevice == null ||
                                                  !CurrentDefaultDevice.IsOnline ||
                                                  CurrentDefaultDevice.IsNovaHeadset;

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
            if (!_configService.Config.AutoSwitchEnabled || !_configService.Config.AutoSwitchAtBoot)
                return;

            lock (_topologyLock)
            {
                var devices = RefreshDevices();

                // Pick highest-priority device that is actually available (skip Nova if wireless headset is offline)
                var topDevice = devices
                    .Where(d => !d.IsExcluded && d.IsOnline && (!d.IsNovaHeadset || isHeadsetOnline) && !string.IsNullOrEmpty(d.Id))
                    .OrderBy(d => d.PriorityOrder)
                    .FirstOrDefault();

                if (topDevice != null && !topDevice.IsDefault && !string.IsNullOrEmpty(topDevice.Id))
                {
                    _userManualOverrideDeviceId = null;
                    SwitchToDevice(topDevice.Id);
                }

                _knownOnlineDeviceIds.Clear();
                foreach (var d in devices.Where(d => !d.IsExcluded && d.IsOnline && (!d.IsNovaHeadset || isHeadsetOnline) && !string.IsNullOrEmpty(d.Id)))
                {
                    _knownOnlineDeviceIds.Add(d.Id);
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
                    if (!_configService.Config.AutoSwitchEnabled) return;

                    lock (_topologyLock)
                    {
                        // If the user didn't manually override, verify Windows PnP / Bluetooth / HDMI driver
                        // didn't bounce the default away from the newly connected priority device.
                        if (!string.IsNullOrEmpty(_userManualOverrideDeviceId)) return;

                        // Clear any cached pending default so RefreshDevices reads the true live Windows default endpoint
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
            ClearTopologyRetry();
        }

        private void OnSystemResumed(object? sender, EventArgs e)
        {
            Task.Run(async () =>
            {
                // Settle delay of 2500ms so Bluetooth audio endpoints, HDMI/DP audio, and USB adapters re-enumerate cleanly
                await Task.Delay(2500);
                if (_disposed) return;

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
                var excludedList = _configService.Config.ExcludedDevices ?? new List<string>();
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

                        bool isNova = (friendlyName.Contains("Nova", StringComparison.OrdinalIgnoreCase) ||
                                       friendlyName.Contains("Arctis", StringComparison.OrdinalIgnoreCase) ||
                                       safeDevName.Contains("Nova", StringComparison.OrdinalIgnoreCase) ||
                                       safeDevName.Contains("Arctis", StringComparison.OrdinalIgnoreCase));

                        if (isNova && !isHeadsetOnline)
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
                    // If a real endpoint change was missed by IMMNotificationClient (e.g. AudioSrv restart),
                    // refresh the COM notification registration in the background as well.
                    if ((DateTime.UtcNow - _lastNotificationUtc).TotalSeconds > 10)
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

                    if (!string.IsNullOrEmpty(_userManualOverrideDeviceId) &&
                        !currentOnline.Any(d => string.Equals(d.Id, _userManualOverrideDeviceId, StringComparison.OrdinalIgnoreCase)))
                    {
                        _userManualOverrideDeviceId = null;
                    }

                    string? failedSwitchDeviceId = null;

                    if (_configService.Config.AutoSwitchEnabled)
                    {
                        bool isCurrentDefActive = CurrentDefaultDevice != null &&
                                                  CurrentDefaultDevice.IsOnline &&
                                                  !CurrentDefaultDevice.IsExcluded &&
                                                  (!CurrentDefaultDevice.IsNovaHeadset || isHeadsetOnline);

                        if (!isCurrentDefActive)
                        {
                            // Current default device went offline or is excluded -> fallback to highest-priority online device
                            var fallback = currentOnline
                                .OrderBy(d => d.PriorityOrder)
                                .FirstOrDefault();

                            if (fallback != null &&
                                !string.Equals(fallback.Id, CurrentDefaultDevice?.Id, StringComparison.OrdinalIgnoreCase) &&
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

                            bool isTopNewlyConnected = topPriority != null && !_knownOnlineDeviceIds.Contains(topPriority.Id);
                            bool isCurrentNewlyConnected = CurrentDefaultDevice != null && !_knownOnlineDeviceIds.Contains(CurrentDefaultDevice.Id);

                            if (isTopNewlyConnected)
                            {
                                // A newly connected top-priority device supersedes any earlier manual override
                                _userManualOverrideDeviceId = null;
                            }

                            bool manualOverrideActive = !string.IsNullOrEmpty(_userManualOverrideDeviceId) &&
                                                        string.Equals(_userManualOverrideDeviceId, CurrentDefaultDevice?.Id, StringComparison.OrdinalIgnoreCase);

                            bool higherPriorityAvailable = topPriority != null && CurrentDefaultDevice != null &&
                                topPriority.PriorityOrder < CurrentDefaultDevice.PriorityOrder &&
                                !string.Equals(topPriority.Id, CurrentDefaultDevice.Id, StringComparison.OrdinalIgnoreCase);

                            bool configOutOfSync = topPriority != null && CurrentDefaultDevice != null &&
                                string.Equals(topPriority.Id, CurrentDefaultDevice.Id, StringComparison.OrdinalIgnoreCase) &&
                                !string.Equals(_configService.Config.MasterDeviceId, topPriority.Id, StringComparison.OrdinalIgnoreCase);

                            if (higherPriorityAvailable && topPriority != null &&
                                (isTopNewlyConnected || isCurrentNewlyConnected || CurrentDefaultDevice?.PriorityOrder == 999 || (forceEvaluate && !manualOverrideActive)))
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
                                    // Do NOT mark this device as known-online if switching failed while endpoint was still initializing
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

                    // Check if capture device needs re-syncing
                    if (CurrentDefaultCaptureDevice == null || !CurrentDefaultCaptureDevice.IsOnline)
                    {
                        if (CurrentDefaultDevice != null && !string.IsNullOrEmpty(CurrentDefaultDevice.Id))
                        {
                            TrySyncCaptureDevice(CurrentDefaultDevice.Id);
                        }
                    }

                    // Update known online device set (excluding any device whose switch just failed so retries still treat it as newly connected)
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
                catch (Exception ex)
                {
                    LogErrorThrottled("DeviceSwitchService.OnTopologyChanged", ex);
                }
            }
        }

        #region IMMNotificationClient Implementation

        public void OnDeviceStateChanged(string deviceId, DeviceState newState)
        {
            _lastNotificationUtc = DateTime.UtcNow;
            TriggerTopologyDebounce();
        }

        public void OnDeviceAdded(string pwstrDeviceId)
        {
            _lastNotificationUtc = DateTime.UtcNow;
            TriggerTopologyDebounce();
        }

        public void OnDeviceRemoved(string deviceId)
        {
            _lastNotificationUtc = DateTime.UtcNow;
            TriggerTopologyDebounce();
        }

        public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
        {
            _lastNotificationUtc = DateTime.UtcNow;

            if (_isSwitchingEndpoint)
            {
                return;
            }

            if (DateTime.UtcNow < _switchCooldownExpiry)
            {
                // Suppress our own role-switch echoes, but if Windows PnP snapped to a DIFFERENT device
                // during our cooldown window, re-evaluate topology instead of blindly dropping the event!
                if (flow == DataFlow.Render &&
                    !string.IsNullOrEmpty(_pendingDefaultDeviceId) &&
                    !string.Equals(_pendingDefaultDeviceId, defaultDeviceId, StringComparison.OrdinalIgnoreCase))
                {
                    TriggerTopologyDebounce(350);
                }
                return;
            }

            if (flow == DataFlow.Render && (role == Role.Multimedia || role == Role.Console))
            {
                if (string.Equals(_pendingDefaultDeviceId, defaultDeviceId, StringComparison.OrdinalIgnoreCase) &&
                    DateTime.UtcNow < _pendingDefaultDeviceExpiry)
                {
                    return;
                }

                // Deduplicate consecutive Role.Console + Role.Multimedia notifications for the same endpoint
                var now = DateTime.UtcNow;
                if (string.Equals(_lastExternalRenderDefaultId, defaultDeviceId, StringComparison.OrdinalIgnoreCase) &&
                    (now - _lastExternalRenderDefaultTime).TotalMilliseconds < 300)
                {
                    return;
                }
                _lastExternalRenderDefaultId = defaultDeviceId;
                _lastExternalRenderDefaultTime = now;

                Task.Run(() =>
                {
                    try
                    {
                        bool wasAlreadyKnownOnline;
                        lock (_topologyLock)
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

                        if (_configService.Config.AutoSwitchEnabled)
                        {
                            // 1. Never adopt an excluded or offline device when AutoSwitch is enabled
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

                            // 2. If this device was just plugged in (not previously online) and a higher-priority online device
                            //    is already active, do not let Windows PnP hijack output—let OnTopologyChangedDebounced switch back.
                            if (!wasAlreadyKnownOnline && topOnline != null &&
                                topOnline.PriorityOrder < targetDevice.PriorityOrder &&
                                !string.Equals(topOnline.Id, targetDevice.Id, StringComparison.OrdinalIgnoreCase))
                            {
                                TriggerTopologyDebounce();
                                return;
                            }

                            // 3. If both targetDevice and a higher-priority device were ALREADY online, the user manually switched
                            //    output via Windows Sound settings—respect their choice until topology changes.
                            if (wasAlreadyKnownOnline && topOnline != null &&
                                topOnline.PriorityOrder < targetDevice.PriorityOrder &&
                                !string.Equals(topOnline.Id, targetDevice.Id, StringComparison.OrdinalIgnoreCase))
                            {
                                lock (_topologyLock)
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
                                lock (_topologyLock)
                                {
                                    _knownOnlineDeviceIds.Add(targetDevice.Id);
                                }
                            }
                        }

                        _configService.Config.MasterDeviceId = targetDevice.Id;
                        if (_configService.Config.UseSameDeviceOnAllChannels)
                        {
                            _configService.Config.GameDeviceId = targetDevice.Id;
                            _configService.Config.MediaDeviceId = targetDevice.Id;
                            _configService.Config.ChatDeviceId = targetDevice.Id;
                        }
                        _configService.Save();

                        RunOnUI(() =>
                        {
                            try
                            {
                                CurrentDefaultDevice = PlaybackDevices.FirstOrDefault(d => string.Equals(d.Id, targetDevice.Id, StringComparison.OrdinalIgnoreCase))
                                                       ?? targetDevice;
                                DefaultDeviceChanged?.Invoke(this, CurrentDefaultDevice);
                            }
                            catch { }
                        });

                        // Also sync capture device if appropriate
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
                        foreach (var d in CaptureDevices)
                        {
                            d.IsDefault = string.Equals(d.Id, defaultDeviceId, StringComparison.OrdinalIgnoreCase);
                            if (d.IsDefault)
                            {
                                CurrentDefaultCaptureDevice = d;
                            }
                        }

                        if (CurrentDefaultCaptureDevice != null)
                        {
                            _configService.Config.MicDeviceId = CurrentDefaultCaptureDevice.Id;
                            _configService.Save();
                        }

                        DevicesRefreshed?.Invoke(this, EventArgs.Empty);
                    }
                    catch { }
                });
            }
        }

        public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key)
        {
        }

        #endregion

        public void Dispose()
        {
            _disposed = true;
            try
            {
                _powerMonitor.Suspending -= OnSystemSuspending;
                _powerMonitor.Resumed -= OnSystemResumed;
                _powerMonitor.Dispose();
            }
            catch { }
            try { _topologyDebounceTimer?.Dispose(); } catch { }
            try { _watchdogTimer?.Dispose(); } catch { }
            ClearTopologyRetry();
            lock (_retryLock)
            {
                try { _postConnectVerifyTimer?.Dispose(); } catch { }
                _postConnectVerifyTimer = null;
            }
            lock (_notificationLock)
            {
                if (_notificationEnumerator != null)
                {
                    try { _notificationEnumerator.UnregisterEndpointNotificationCallback(this); } catch { }
                    try { _notificationEnumerator.Dispose(); } catch { }
                    _notificationEnumerator = null;
                }
            }
        }
    }
}

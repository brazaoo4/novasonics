using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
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

        [GeneratedRegex(@"BTHENUM\\\{(?<service>[0-9a-fA-F\-]+)\}[^\\]*\\[^\\]*&(?<mac>[0-9a-fA-F]{12})(?:_|$)", RegexOptions.IgnoreCase)]
        private static partial Regex BluetoothEndpointIdentityRegex();

        internal const int WatchdogIntervalMs = 10000;

        private static readonly Guid BaseComputerContainerId = new("00000000-0000-0000-ffff-ffffffffffff");
        private static readonly PropertyKey PKeyDeviceContainerId = new(new Guid("8c7ed206-3f8a-4827-b3ab-ae9e1faefc6c"), 2);
        private static readonly PropertyKey PKeyAudioEndpointFormFactor = new(new Guid("1da5d803-d492-4edd-8c23-e0c0ffee7f0e"), 0);
        private static readonly PropertyKey PKeyDeviceIsPresent = new(new Guid("039c335a-b204-48d5-a758-8aacd27fa183"), 2);
        private static readonly PropertyKey PKeyEndpointLastActive = new(new Guid("194ef948-7cdb-403e-9f47-19418f7b24fd"), 2);
        private static readonly PropertyKey PKeyDevicePnpPath = new(new Guid("b3f8fa53-0004-438e-9003-51a46e139bfc"), 2);
        private static readonly PropertyKey PKeyDeviceBluetoothPath = new(new Guid("b3f8fa53-0004-438e-9003-51a46e139bfc"), 39);

        internal sealed record EndpointSnapshot(
            string Id,
            string FriendlyName,
            string DeviceFriendlyName,
            DeviceState State,
            Guid ContainerId = default,
            int? FormFactor = null,
            string? HardwareGroupKey = null,
            DateTime? LastActiveUtc = null,
            bool? IsPresent = null);

        private sealed class MergedEndpointGroup
        {
            public EndpointSnapshot Chosen { get; }
            public HashSet<string> AliasNames { get; }

            public MergedEndpointGroup(EndpointSnapshot chosen)
            {
                Chosen = chosen;
                AliasNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { chosen.FriendlyName };
            }
        }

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
        // Enumeration, remembered online IDs and Windows role changes share one
        // ordering. OS callbacks enqueue work without waiting for this lock.
        private readonly Lock _topologyLock = new();
        private readonly Lock _retryLock = new();

        private volatile bool _isSystemSuspended;
        private volatile bool _isSwitchingEndpoint;
        private volatile bool _disposed;
        private int _isWatchdogRunning;
        private int _pendingForceEvaluatePriority;
        private int _resumeGeneration;
        private int _powerGeneration;

        private readonly PlaybackPriority _priority = new();
        internal IReadOnlySet<string>? OnlinePlaybackIds => _priority.OnlineIds;
        private string _lastWatchdogDefaultId = string.Empty;
        private long _lastNotificationMs = Environment.TickCount64;

        private volatile string? _pendingDefaultDeviceId;
        private long _pendingDefaultDeviceExpiryMs;
        private long _switchCooldownExpiryMs;
        private string? _lastExternalRenderDefaultId;
        private long _lastExternalRenderDefaultMs;

        private System.Threading.Timer? _retryTimer;
        private string? _retryTargetDeviceId;
        private int _retryAttempts;
        private System.Threading.Timer? _postConnectVerifyTimer;
        private long _lastErrorLogMs = -30_000;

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
            return (name.Contains('-') ? WindowsNumericPrefixRegex().Replace(name, "(") : name).Trim();
        }

        internal static bool NormalizedDeviceNameEquals(string? a, string? b)
        {
            if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return false;
            return string.Equals(NormalizeDeviceName(a), NormalizeDeviceName(b), StringComparison.OrdinalIgnoreCase);
        }

        internal static bool IsDistinctHardwareContainerId(Guid containerId)
        {
            return containerId != Guid.Empty && containerId != BaseComputerContainerId;
        }

        internal static string? BuildHardwareGroupKey(Guid containerId, int? formFactor, string? pnpPath, string? bluetoothPath)
        {
            foreach (var candidate in new[] { bluetoothPath, pnpPath })
            {
                if (string.IsNullOrWhiteSpace(candidate)) continue;
                var match = BluetoothEndpointIdentityRegex().Match(candidate);
                if (match.Success)
                {
                    string mac = match.Groups["mac"].Value.ToUpperInvariant();
                    string service = match.Groups["service"].Value.ToUpperInvariant();
                    return $"bt:{mac}:{service}";
                }
            }

            if (IsDistinctHardwareContainerId(containerId) && formFactor.HasValue)
            {
                return $"cid:{containerId:D}:{formFactor.Value}";
            }

            return null;
        }

        internal static AudioDeviceModel? ResolveEndpointWithFallback(
            IEnumerable<AudioDeviceModel> onlineDevices,
            string? savedId,
            string? savedName,
            out bool healed)
        {
            healed = false;
            var list = onlineDevices as IList<AudioDeviceModel> ?? onlineDevices.ToList();
            if (!string.IsNullOrWhiteSpace(savedId))
            {
                var byId = list.FirstOrDefault(d => string.Equals(d.Id, savedId, StringComparison.OrdinalIgnoreCase));
                if (byId != null) return byId;
            }

            if (string.IsNullOrWhiteSpace(savedName)) return null;
            AudioDeviceModel? match = null;
            foreach (var device in list)
            {
                if (string.IsNullOrWhiteSpace(device.Id) ||
                    (!NormalizedDeviceNameEquals(device.Name, savedName) &&
                     !device.AliasNames.Any(alias => NormalizedDeviceNameEquals(alias, savedName)))) continue;
                // Two active devices can share a name after USB renumbering.
                // Keep the saved ID until we can identify its replacement.
                if (match != null && !match.Equals(device)) return null;
                match = device;
            }
            healed = match != null;
            return match;
        }

        // Heals stale MMDevice GUIDs using normalized names/aliases while strictly preserving UseSameDeviceOnAllChannels.
        internal static bool HealChannelDeviceGuids(
            NovaSonicsConfig cfg,
            IReadOnlyList<AudioDeviceModel> onlinePlayback,
            IReadOnlyList<AudioDeviceModel> onlineCapture)
        {
            bool changed = false;

            bool HealSlot(IReadOnlyList<AudioDeviceModel> pool, ref string? id, ref string? name)
            {
                var match = ResolveEndpointWithFallback(pool, id, name, out bool healed);
                if (match == null || string.IsNullOrWhiteSpace(match.Id)) return false;

                string normalized = NormalizeDeviceName(match.Name);
                bool slotChanged = false;
                if (healed)
                {
                    id = match.Id;
                    slotChanged = true;
                }
                if (!string.IsNullOrEmpty(normalized) &&
                    !string.Equals(name, normalized, StringComparison.OrdinalIgnoreCase))
                {
                    name = normalized;
                    slotChanged = true;
                }
                return slotChanged;
            }

            string? mId = cfg.MasterDeviceId, mName = cfg.MasterDeviceName;
            if (HealSlot(onlinePlayback, ref mId, ref mName)) { cfg.MasterDeviceId = mId; cfg.MasterDeviceName = mName; changed = true; }

            string? gId = cfg.GameDeviceId, gName = cfg.GameDeviceName;
            if (HealSlot(onlinePlayback, ref gId, ref gName)) { cfg.GameDeviceId = gId; cfg.GameDeviceName = gName; changed = true; }

            string? mdId = cfg.MediaDeviceId, mdName = cfg.MediaDeviceName;
            if (HealSlot(onlinePlayback, ref mdId, ref mdName)) { cfg.MediaDeviceId = mdId; cfg.MediaDeviceName = mdName; changed = true; }

            string? cId = cfg.ChatDeviceId, cName = cfg.ChatDeviceName;
            if (HealSlot(onlinePlayback, ref cId, ref cName)) { cfg.ChatDeviceId = cId; cfg.ChatDeviceName = cName; changed = true; }

            string? micId = cfg.MicDeviceId, micName = cfg.MicDeviceName;
            if (HealSlot(onlineCapture, ref micId, ref micName)) { cfg.MicDeviceId = micId; cfg.MicDeviceName = micName; changed = true; }

            return changed;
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

        private static EndpointSnapshot? CaptureEndpointSnapshot(MMDevice ep)
        {
            try
            {
                string friendlyName = ep.FriendlyName;
                if (string.IsNullOrWhiteSpace(friendlyName) ||
                    friendlyName.Contains("SteelSeries Sonar", StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }

                string id = ep.ID;
                DeviceState state = ep.State;
                string safeDeviceFriendly = friendlyName;
                try { safeDeviceFriendly = ep.DeviceFriendlyName; } catch { }

                Guid containerId = Guid.Empty;
                int? formFactor = null;
                DateTime? lastActiveUtc = null;
                bool? isPresent = null;
                string? pnpPath = null;
                string? bluetoothPath = null;

                try
                {
                    var props = ep.Properties;
                    if (props != null)
                    {
                        if (props.Contains(PKeyDeviceContainerId))
                        {
                            object? raw = props[PKeyDeviceContainerId].Value;
                            if (raw is Guid g)
                            {
                                containerId = g;
                            }
                            else if (raw is string s && Guid.TryParse(s, out Guid parsed))
                            {
                                containerId = parsed;
                            }
                        }

                        if (props.Contains(PKeyAudioEndpointFormFactor))
                        {
                            object? raw = props[PKeyAudioEndpointFormFactor].Value;
                            if (raw != null)
                            {
                                formFactor = Convert.ToInt32(raw, System.Globalization.CultureInfo.InvariantCulture);
                            }
                        }

                        if (props.Contains(PKeyEndpointLastActive))
                        {
                            object? raw = props[PKeyEndpointLastActive].Value;
                            if (raw is DateTime dt)
                            {
                                lastActiveUtc = dt.Kind == DateTimeKind.Utc ? dt : dt.ToUniversalTime();
                            }
                        }

                        if (props.Contains(PKeyDeviceIsPresent))
                        {
                            object? raw = props[PKeyDeviceIsPresent].Value;
                            if (raw is bool b)
                            {
                                isPresent = b;
                            }
                        }

                        if (props.Contains(PKeyDevicePnpPath))
                        {
                            pnpPath = props[PKeyDevicePnpPath].Value as string;
                        }

                        if (props.Contains(PKeyDeviceBluetoothPath))
                        {
                            bluetoothPath = props[PKeyDeviceBluetoothPath].Value as string;
                        }
                    }
                }
                catch { }

                string? hardwareGroupKey = BuildHardwareGroupKey(containerId, formFactor, pnpPath, bluetoothPath);
                return new EndpointSnapshot(
                    id,
                    friendlyName,
                    safeDeviceFriendly,
                    state,
                    containerId,
                    formFactor,
                    hardwareGroupKey,
                    lastActiveUtc,
                    isPresent);
            }
            catch
            {
                return null;
            }
        }

        private static int GetStateRank(DeviceState state) => state switch
        {
            DeviceState.Active => 3,
            DeviceState.Unplugged => 2,
            DeviceState.NotPresent => 1,
            DeviceState.Disabled => 0,
            _ => 0
        };

        private static int FindPriorityIndex(string name, IReadOnlyList<string> priorityList)
        {
            for (int i = 0; i < priorityList.Count; i++)
            {
                if (DeviceNameMatches(name, priorityList[i]))
                {
                    return i;
                }
            }
            return 999;
        }

        private static int CompareEndpointPreference(
            EndpointSnapshot a,
            EndpointSnapshot b,
            string defaultId,
            IReadOnlyList<string> priorityList)
        {
            int stateCmp = GetStateRank(a.State).CompareTo(GetStateRank(b.State));
            if (stateCmp != 0) return stateCmp;

            bool aDefault = !string.IsNullOrEmpty(defaultId) && string.Equals(a.Id, defaultId, StringComparison.OrdinalIgnoreCase);
            bool bDefault = !string.IsNullOrEmpty(defaultId) && string.Equals(b.Id, defaultId, StringComparison.OrdinalIgnoreCase);
            if (aDefault != bDefault) return aDefault ? 1 : -1;

            DateTime aLast = a.LastActiveUtc ?? DateTime.MinValue;
            DateTime bLast = b.LastActiveUtc ?? DateTime.MinValue;
            int lastCmp = aLast.CompareTo(bLast);
            if (lastCmp != 0) return lastCmp;

            bool aPresent = a.IsPresent == true;
            bool bPresent = b.IsPresent == true;
            if (aPresent != bPresent) return aPresent ? 1 : -1;

            int aPrio = FindPriorityIndex(a.FriendlyName, priorityList);
            int bPrio = FindPriorityIndex(b.FriendlyName, priorityList);
            int prioCmp = bPrio.CompareTo(aPrio); // lower priority index is better
            if (prioCmp != 0) return prioCmp;

            int lenCmp = b.FriendlyName.Length.CompareTo(a.FriendlyName.Length); // shorter (non-numbered) name wins ties
            if (lenCmp != 0) return lenCmp;

            return StringComparer.OrdinalIgnoreCase.Compare(b.FriendlyName, a.FriendlyName);
        }

        private static List<MergedEndpointGroup> CollapseGroupCluster(
            IEnumerable<MergedEndpointGroup> cluster,
            string defaultId,
            IReadOnlyList<string> priorityList)
        {
            var items = cluster.ToList();
            if (items.Count <= 1) return items;

            items.Sort((x, y) => CompareEndpointPreference(y.Chosen, x.Chosen, defaultId, priorityList));

            var activeItems = items.Where(x => x.Chosen.State == DeviceState.Active).ToList();
            var inactiveItems = items.Where(x => x.Chosen.State != DeviceState.Active).ToList();

            if (activeItems.Count > 0)
            {
                // Keep all simultaneously Active endpoints (e.g. dual Game/Chat outputs or two identical USB headsets),
                // while folding any offline/ghost duplicates into the highest-ranked active endpoint.
                foreach (var inactive in inactiveItems)
                {
                    activeItems[0].AliasNames.UnionWith(inactive.AliasNames);
                }
                return activeItems;
            }

            // All endpoints in this cluster are offline/ghost: keep only the single best representative.
            var winner = items[0];
            for (int i = 1; i < items.Count; i++)
            {
                winner.AliasNames.UnionWith(items[i].AliasNames);
            }
            return new List<MergedEndpointGroup> { winner };
        }

        internal static List<AudioDeviceModel> BuildPlaybackDevices(
            IReadOnlyList<EndpointSnapshot> snapshots,
            string defaultId,
            bool isHeadsetOnline,
            IReadOnlyList<string> priorityList,
            IReadOnlyList<string> excludedList)
        {
            // Fold offline aliases by normalized name, preserving every active endpoint ID.
            var byName = snapshots.GroupBy(s => NormalizeDeviceName(s.FriendlyName), StringComparer.OrdinalIgnoreCase)
                .SelectMany(g => CollapseGroupCluster(g.Select(s => new MergedEndpointGroup(s)), defaultId, priorityList));

            var groups = new List<MergedEndpointGroup>();
            var hardwareGrouped = new List<MergedEndpointGroup>();
            foreach (var item in byName)
            {
                if (string.IsNullOrEmpty(item.Chosen.HardwareGroupKey))
                {
                    groups.Add(item);
                }
                else
                {
                    hardwareGrouped.Add(item);
                }
            }

            foreach (var g in hardwareGrouped.GroupBy(item => item.Chosen.HardwareGroupKey!, StringComparer.OrdinalIgnoreCase))
            {
                groups.AddRange(CollapseGroupCluster(g, defaultId, priorityList));
            }

            var tempDevices = new List<AudioDeviceModel>();
            var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var group in groups)
            {
                var chosen = group.Chosen;
                string friendlyName = chosen.FriendlyName;
                bool isExcluded = excludedList.Any(ex => DeviceNameMatches(friendlyName, ex));

                int order = FindPriorityIndex(friendlyName, priorityList);
                foreach (var alias in group.AliasNames)
                {
                    if (string.Equals(alias, friendlyName, StringComparison.OrdinalIgnoreCase)) continue;
                    // Do not inherit priority from an alias that the user explicitly excluded
                    if (excludedList.Any(ex => DeviceNameMatches(alias, ex))) continue;
                    int aliasOrder = FindPriorityIndex(alias, priorityList);
                    if (aliasOrder < order)
                    {
                        order = aliasOrder;
                    }
                }

                // Skip unreferenced ghost endpoints (historical NotPresent or Windows-Disabled devices not saved by user)
                bool isGhost = (chosen.State == DeviceState.NotPresent || chosen.State == DeviceState.Disabled)
                               && order == 999
                               && !isExcluded;
                if (isGhost)
                {
                    continue;
                }

                foreach (var alias in group.AliasNames)
                {
                    seenNames.Add(alias);
                }

                bool isNova = AudioDeviceModel.IsNovaHeadsetName(friendlyName, chosen.DeviceFriendlyName);
                bool isOnline = (chosen.State == DeviceState.Active) && (!isNova || isHeadsetOnline);
                bool canRemove = !isOnline && (chosen.State == DeviceState.NotPresent || chosen.State == DeviceState.Disabled || string.IsNullOrEmpty(chosen.Id));

                // A user-renamed Nova may only be identifiable by the driver description.
                string description = isOnline || isNova
                    ? chosen.DeviceFriendlyName
                    : "Disconnected / Offline";

                tempDevices.Add(new AudioDeviceModel
                {
                    Id = chosen.Id,
                    Name = friendlyName,
                    Description = description,
                    IsDefault = !string.IsNullOrEmpty(defaultId) && string.Equals(chosen.Id, defaultId, StringComparison.OrdinalIgnoreCase),
                    IsOnline = isOnline,
                    IsExcluded = isExcluded,
                    PriorityOrder = order,
                    CanRemove = canRemove,
                    AliasNames = group.AliasNames.ToList()
                });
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
                        PriorityOrder = i,
                        CanRemove = true,
                        AliasNames = new[] { savedName }
                    });
                    seenNames.Add(savedName);
                }
            }

            return tempDevices.OrderBy(d => d.PriorityOrder).ThenBy(d => d.Name)
                .ThenBy(d => d.Id, StringComparer.OrdinalIgnoreCase).ToList();
        }

        private void LogErrorThrottled(string source, Exception ex)
        {
            long now = Environment.TickCount64;
            long prev = Interlocked.Read(ref _lastErrorLogMs);
            if (now - prev < 30_000 || Interlocked.CompareExchange(ref _lastErrorLogMs, now, prev) != prev) return;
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
            // Lightweight 10s MTA safety-net watchdog catches any missed/dropped IMMNotificationClient callbacks
            _watchdogTimer = new System.Threading.Timer(OnWatchdogTimer, null, WatchdogIntervalMs, WatchdogIntervalMs);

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
                _headsetService.PowerStateChanged += OnHeadsetPowerStateChanged;
            }
        }

        private void OnHeadsetPowerStateChanged(object? sender, bool isOnline) =>
            HandleHeadsetPowerStateChanged(isOnline);

        private void ReleaseNotificationsLocked()
        {
            if (_notificationClient != null)
            {
                try { _notificationClient.DeviceStateChanged -= OnTopologyNotification; } catch { }
                try { _notificationClient.DeviceAdded -= OnTopologyNotification; } catch { }
                try { _notificationClient.DeviceRemoved -= OnTopologyNotification; } catch { }
                try { _notificationClient.DefaultDeviceChanged -= OnDefaultDeviceChanged; } catch { }
                try { _notificationClient.Dispose(); } catch { }
                _notificationClient = null;
            }
            try { _notificationEnumerator?.Dispose(); } catch { }
            _notificationEnumerator = null;
        }

        private void RegisterNotificationsOnMta()
        {
            lock (_notificationLock)
            {
                if (_disposed) return;

                ReleaseNotificationsLocked();
                try
                {
                    _notificationEnumerator = new MMDeviceEnumerator();
                    _notificationClient = _notificationEnumerator.CreateNotificationClient(useSynchronizationContext: false);
                    _notificationClient.DeviceStateChanged += OnTopologyNotification;
                    _notificationClient.DeviceAdded += OnTopologyNotification;
                    _notificationClient.DeviceRemoved += OnTopologyNotification;
                    _notificationClient.DefaultDeviceChanged += OnDefaultDeviceChanged;
                }
                catch (Exception ex)
                {
                    ReleaseNotificationsLocked();
                    LogErrorThrottled("DeviceSwitchService.RegisterNotifications", ex);
                }
            }
        }

        public List<AudioDeviceModel> RefreshDevices()
        {
            lock (_topologyLock)
            {
                if (_disposed) return new List<AudioDeviceModel>();

                try
                {
                    using var enumerator = new MMDeviceEnumerator();

                    string defaultId = string.Empty;
                    string? pendingId = _pendingDefaultDeviceId;
                    if (!string.IsNullOrEmpty(pendingId) && Environment.TickCount64 < Interlocked.Read(ref _pendingDefaultDeviceExpiryMs))
                    {
                        defaultId = pendingId;
                    }
                    else
                    {
                        _pendingDefaultDeviceId = null;
                        try
                        {
                            using var def = CoreAudioHelper.GetDefaultRenderEndpoint(enumerator);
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

                    var snapshots = new List<EndpointSnapshot>();
                    foreach (var ep in endpoints)
                    {
                        try
                        {
                            var snap = CaptureEndpointSnapshot(ep);
                            if (snap != null)
                            {
                                snapshots.Add(snap);
                            }
                        }
                        finally
                        {
                            try { ep.Dispose(); } catch { }
                        }
                    }

                    var sorted = BuildPlaybackDevices(snapshots, defaultId, isHeadsetOnline, priorityList, excludedList);
                    var activePriority = sorted.FindAll(IsEligibleOutput);
                    CoreAudioHelper.UpdateNextDeviceBadge(activePriority);

                    string defaultCapId = string.Empty;
                    try
                    {
                        using var defCap = CoreAudioHelper.GetDefaultCaptureEndpoint(enumerator);
                        defaultCapId = defCap?.ID ?? string.Empty;
                    }
                    catch { }

                    var tempCaptureDevices = EnumerateMicrophones(enumerator, isHeadsetOnline, defaultCapId);

                    CurrentDefaultDevice = activePriority.FirstOrDefault(d => d.IsDefault)
                                        ?? sorted.FirstOrDefault(d => d.IsDefault);
                    CurrentDefaultCaptureDevice = tempCaptureDevices.FirstOrDefault(c => c.IsDefault);

                    bool healedGuids;
                    lock (_configService.SyncRoot)
                    {
                        healedGuids = HealChannelDeviceGuids(_configService.Config, activePriority, tempCaptureDevices);
                    }
                    if (healedGuids)
                    {
                        _configService.Save();
                    }

                    _priority.ObserveScan(activePriority);
                    _lastWatchdogDefaultId = defaultId;

                    RunOnUI(() =>
                    {
                        if (_disposed) return;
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

        private static List<AudioDeviceModel> EnumerateMicrophones(MMDeviceEnumerator enumerator, bool headsetOnline, string? defaultId = null)
        {
            var microphones = new List<AudioDeviceModel>();
            try
            {
                foreach (var ep in enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
                {
                    try
                    {
                        string name = ep.FriendlyName;
                        if (name.Contains("SteelSeries Sonar", StringComparison.OrdinalIgnoreCase)) continue;
                        string description = name;
                        try { description = ep.DeviceFriendlyName; } catch { }
                        if (!headsetOnline && AudioDeviceModel.IsNovaHeadsetName(name, description)) continue;
                        var id = ep.ID;
                        microphones.Add(new()
                        {
                            Id = id, Name = name, Description = description,
                            IsDefault = string.Equals(id, defaultId, StringComparison.OrdinalIgnoreCase)
                        });
                    }
                    catch { }
                    finally { try { ep.Dispose(); } catch { } }
                }
            }
            catch { }
            return microphones;
        }

        private static bool SetDefaultEndpointForAllRoles(string deviceId)
        {
            if (string.IsNullOrWhiteSpace(deviceId)) return false;
            bool ok = false;
            object? client = null;
            try
            {
                client = new PolicyConfigClient();
                bool primaryOk = false;
                bool commOk = false;
                if (client is IPolicyConfig policyConfig)
                {
                    int hr1 = policyConfig.SetDefaultEndpoint(deviceId, ERole.eConsole);
                    int hr2 = policyConfig.SetDefaultEndpoint(deviceId, ERole.eMultimedia);
                    int hr3 = policyConfig.SetDefaultEndpoint(deviceId, ERole.eCommunications);
                    primaryOk = (hr1 == 0 && hr2 == 0);
                    commOk = (hr3 == 0);
                }
                if ((!primaryOk || !commOk) && client is IPolicyConfigVista vistaConfig)
                {
                    int hr1 = primaryOk ? 0 : vistaConfig.SetDefaultEndpoint(deviceId, ERole.eConsole);
                    int hr2 = primaryOk ? 0 : vistaConfig.SetDefaultEndpoint(deviceId, ERole.eMultimedia);
                    int hr3 = commOk ? 0 : vistaConfig.SetDefaultEndpoint(deviceId, ERole.eCommunications);
                    primaryOk |= (hr1 == 0 && hr2 == 0);
                }
                ok = primaryOk;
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

        private bool TrySetEndpoint(string deviceId, int attempts = 1)
        {
            if (_disposed || _isSystemSuspended || string.IsNullOrWhiteSpace(deviceId)) return false;
            _isSwitchingEndpoint = true;
            try
            {
                for (int i = 0; i < attempts; i++)
                {
                    if (i > 0) Thread.Sleep(100);
                    if (_disposed || _isSystemSuspended) return false;
                    if (SetDefaultEndpointForAllRoles(deviceId)) return true;
                }
                // The caller refreshes or schedules a bounded retry. Re-arming the
                // topology timer here would retry a permanently failing role forever.
                return false;
            }
            finally
            {
                Interlocked.Exchange(ref _switchCooldownExpiryMs, Environment.TickCount64 + 500);
                _isSwitchingEndpoint = false;
            }
        }

        internal static bool RememberCaptureDevice(NovaSonicsConfig config, string deviceId, string? name, bool pairedDesktop = false)
        {
            // Remember a successfully paired desktop mic when starting with
            // only a headset. A temporary substitute must not erase a saved
            // desktop choice. RefreshDevices handles unambiguous ID changes.
            if (pairedDesktop && (!string.IsNullOrEmpty(config.MicDeviceId) || !string.IsNullOrEmpty(config.MicDeviceName)) &&
                !AudioDeviceModel.IsNovaHeadsetName(config.MicDeviceName) &&
                !string.Equals(config.MicDeviceId, deviceId, StringComparison.OrdinalIgnoreCase)) return false;
            string? normalized = string.IsNullOrWhiteSpace(name) ? null : NormalizeDeviceName(name);
            if (config.MicDeviceId == deviceId && config.MicDeviceName == normalized) return false;
            config.MicDeviceId = deviceId;
            config.MicDeviceName = normalized;
            return true;
        }

        public bool SwitchCaptureDevice(string deviceId)
        {
            lock (_topologyLock)
            {
                if (!TrySetEndpoint(deviceId)) return false;
                string? captureName = null;
                try
                {
                    using var enumerator = new MMDeviceEnumerator();
                    using var capDev = enumerator.GetDevice(deviceId);
                    captureName = capDev?.FriendlyName;
                }
                catch { }

                SaveCaptureChoice(deviceId, captureName);
                PublishCaptureChange(deviceId);
                Task.Run(() => RefreshDevices());
                return true;
            }
        }

        private void SaveCaptureChoice(string deviceId, string? name, bool pairedDesktop = false)
        {
            bool changed;
            lock (_configService.SyncRoot)
                changed = RememberCaptureDevice(_configService.Config, deviceId, name, pairedDesktop);
            if (changed) _configService.Save();
        }

        private void PublishCaptureChange(string deviceId)
        {
            RunOnUI(() =>
            {
                if (_disposed) return;
                foreach (var d in CaptureDevices)
                    d.IsDefault = string.Equals(d.Id, deviceId, StringComparison.OrdinalIgnoreCase);
                CurrentDefaultCaptureDevice = CaptureDevices.FirstOrDefault(d => d.IsDefault);
                DevicesRefreshed?.Invoke(this, EventArgs.Empty);
            });
        }

        public bool SwitchToDevice(string deviceId)
        {
            lock (_topologyLock) return SwitchToDeviceInternal(deviceId, Selection.Direct);
        }

        // Called only after Windows accepts the switch, under the config lock.
        internal static void ApplyPlaybackSwitch(
            NovaSonicsConfig cfg,
            string deviceId,
            IReadOnlySet<string> activeIds,
            string? deviceName = null)
        {
            string? previousDefaultId = cfg.MasterDeviceId;
            string? normalizedNewName = string.IsNullOrWhiteSpace(deviceName) ? null : NormalizeDeviceName(deviceName);

            // Every confirmed Master switch moves unavailable and previous-default
            // routes. A passive picker refresh never calls this method.
            bool ShouldMigrate(string? route) =>
                cfg.UseSameDeviceOnAllChannels || string.IsNullOrEmpty(route) || !activeIds.Contains(route) ||
                string.Equals(route, previousDefaultId, StringComparison.OrdinalIgnoreCase);

            cfg.MasterDeviceId = deviceId;
            if (!string.IsNullOrEmpty(normalizedNewName)) cfg.MasterDeviceName = normalizedNewName;

            if (ShouldMigrate(cfg.GameDeviceId))
            {
                cfg.GameDeviceId = deviceId;
                if (!string.IsNullOrEmpty(normalizedNewName)) cfg.GameDeviceName = normalizedNewName;
            }
            if (ShouldMigrate(cfg.MediaDeviceId))
            {
                cfg.MediaDeviceId = deviceId;
                if (!string.IsNullOrEmpty(normalizedNewName)) cfg.MediaDeviceName = normalizedNewName;
            }
            if (ShouldMigrate(cfg.ChatDeviceId))
            {
                cfg.ChatDeviceId = deviceId;
                if (!string.IsNullOrEmpty(normalizedNewName)) cfg.ChatDeviceName = normalizedNewName;
            }
        }

        // All callers hold _topologyLock across selection and the Windows role changes.
        private bool SwitchToDeviceInternal(string deviceId, Selection selection = Selection.Automatic)
        {
            if (_disposed || _isSystemSuspended || string.IsNullOrWhiteSpace(deviceId)) return false;
            // Direct selections and priority promotions end a previous cycling override.
            // A failed cycle leaves the previous successful choice in place.
            if (selection != Selection.Cycle) _priority.OverrideId = null;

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

            if (!TrySetEndpoint(deviceId, attempts: 3))
            {
                _pendingDefaultDeviceId = null;
                return false;
            }

            Interlocked.Exchange(ref _pendingDefaultDeviceExpiryMs, Environment.TickCount64 + 1000);
            _pendingDefaultDeviceId = deviceId;
            if (selection != Selection.Automatic)
            {
                Interlocked.Increment(ref _powerGeneration);
                _priority.ConfirmManualSelection(deviceId, selection);
                ClearTopologyRetry();
            }
            _lastWatchdogDefaultId = deviceId;

            lock (_configService.SyncRoot)
            {
                ApplyPlaybackSwitch(_configService.Config, deviceId, OnlinePlaybackIds ?? _priority.KnownOnlineIds, targetName);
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

            // A hotkey caller can read the confirmed output before the dispatcher runs.
            CurrentDefaultDevice = fallbackModel;
            RunOnUI(() =>
            {
                if (_disposed || (_pendingDefaultDeviceId is { } pending &&
                    !string.Equals(pending, deviceId, StringComparison.OrdinalIgnoreCase))) return;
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

            // Pair before releasing the switch lock so a later manual microphone
            // choice cannot be undone by an older playback request.
            TrySyncCaptureDevice(fallbackModel.IsNovaHeadset);
            Task.Run(RefreshDevices);

            return true;
        }

        internal enum RootMediaStatus { Unknown, OtherDevice, Sonar, Missing }

        private static bool TryExtractRootMediaInstance(string value, int rootIdx, out string instance)
        {
            instance = string.Empty;
            int sep = rootIdx + "root#media".Length;
            if (sep >= value.Length || value[sep] != '#') return false;
            int start = sep + 1;
            int end = start;
            while (end < value.Length && (char.IsAsciiLetterOrDigit(value[end]) || value[end] is '_' or '-')) end++;
            if (end == start) return false;
            if (end < value.Length && value[end] is not ('#' or '|' or '\\' or '/')) return false;
            instance = value[start..end];
            return true;
        }

        private static bool PrecededByNtVolumePrefix(string value, int index)
        {
            // Windows PropertyStore stores NT device paths such as \Device\HarddiskVolume3\Users\...
            int pos = index;
            while (pos > 0 && char.IsAsciiDigit(value[pos - 1])) pos--;
            if (pos == index) return false;
            const string ntVolume = @"\Device\HarddiskVolume";
            return pos >= ntVolume.Length &&
                   value.AsSpan(pos - ntVolume.Length, ntVolume.Length).Equals(ntVolume, StringComparison.OrdinalIgnoreCase);
        }

        private static bool TryExtractDiscordVersion(string value, string discordRoot, out string version)
        {
            version = string.Empty;
            string prefix = discordRoot + @"\app-";
            int start = value.IndexOf(prefix, StringComparison.OrdinalIgnoreCase);
            if (start >= 0)
            {
                start += prefix.Length;
            }
            else
            {
                string root = Path.GetPathRoot(discordRoot) ?? string.Empty;
                string relativeRoot = root.Length > 0 ? discordRoot[root.Length..].TrimStart('\\') : discordRoot.TrimStart('\\');
                if (relativeRoot.Length == 0) return false;
                string ntSuffix = @"\" + relativeRoot + @"\app-";
                int searchFrom = 0;
                while ((start = value.IndexOf(ntSuffix, searchFrom, StringComparison.OrdinalIgnoreCase)) >= 0)
                {
                    if (PrecededByNtVolumePrefix(value, start))
                    {
                        start += ntSuffix.Length;
                        break;
                    }
                    searchFrom = start + 1;
                }
                if (start < 0) return false;
            }

            int end = value.IndexOf('\\', start);
            if (end < 0) return false;
            var span = value.AsSpan(start, end - start);
            if (!Version.TryParse(span, out _)) return false;
            version = value[start..end];
            return true;
        }

        private static RootMediaStatus ResolveRootMediaStatus(string instance)
        {
            try
            {
                using var mediaKey = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\ROOT\MEDIA");
                if (mediaKey == null) return RootMediaStatus.Unknown;

                using var instKey = mediaKey.OpenSubKey(instance);
                if (instKey == null) return RootMediaStatus.Missing;

                static bool MentionsSonar(string? text) =>
                    !string.IsNullOrEmpty(text) &&
                    text.Contains("SteelSeries", StringComparison.OrdinalIgnoreCase) &&
                    text.Contains("Sonar", StringComparison.OrdinalIgnoreCase);

                if (MentionsSonar(instKey.GetValue("DeviceDesc") as string) ||
                    MentionsSonar(instKey.GetValue("FriendlyName") as string) ||
                    MentionsSonar(instKey.GetValue("Service") as string))
                    return RootMediaStatus.Sonar;

                if (instKey.GetValue("HardwareID") is string[] hwIds && hwIds.Any(MentionsSonar))
                    return RootMediaStatus.Sonar;

                return RootMediaStatus.OtherDevice;
            }
            catch
            {
                return RootMediaStatus.Unknown;
            }
        }

        internal static bool IsStaleAudioEntry(
            string value,
            string discordRoot,
            Func<string, RootMediaStatus>? resolveRootMedia = null)
        {
            // ROOT#MEDIA also identifies unrelated Windows virtual audio devices.
            int rootIdx = value.IndexOf("root#media", StringComparison.OrdinalIgnoreCase);
            if (rootIdx >= 0)
            {
                if (value.Contains("SteelSeries Sonar", StringComparison.OrdinalIgnoreCase) ||
                    value.Contains("SteelSeries_Sonar", StringComparison.OrdinalIgnoreCase))
                    return true;

                if (resolveRootMedia != null && TryExtractRootMediaInstance(value, rootIdx, out string instance) &&
                    resolveRootMedia(instance) is RootMediaStatus.Sonar or RootMediaStatus.Missing)
                    return true;
            }

            string trimmedRoot = Path.TrimEndingDirectorySeparator(discordRoot);
            if (trimmedRoot.Length == 0 || !Directory.Exists(trimmedRoot)) return false;
            return TryExtractDiscordVersion(value, trimmedRoot, out string version) &&
                   !Directory.Exists(Path.Combine(trimmedRoot, "app-" + version));
        }

        public int PurgeStalePropertyStoreKeys()
        {
            int deletedCount = 0;
            try
            {
                const string storeSubKey = @"Software\Microsoft\Internet Explorer\LowRegistry\Audio\PolicyConfig\PropertyStore";
                using var baseKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(storeSubKey, true);
                if (baseKey == null) return 0;

                string discordRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Discord");
                var rootMediaCache = new Dictionary<string, RootMediaStatus>(StringComparer.OrdinalIgnoreCase);
                RootMediaStatus LookupRootMedia(string instance)
                {
                    if (!rootMediaCache.TryGetValue(instance, out var status))
                        rootMediaCache[instance] = status = ResolveRootMediaStatus(instance);
                    return status;
                }

                foreach (var name in baseKey.GetSubKeyNames())
                {
                    try
                    {
                        using var sub = baseKey.OpenSubKey(name);
                        string? defVal = sub?.GetValue(null) as string;
                        if (!string.IsNullOrEmpty(defVal) && IsStaleAudioEntry(defVal, discordRoot, LookupRootMedia))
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

        internal static AudioDeviceModel? ChoosePairedMicrophone(
            List<AudioDeviceModel> microphones, bool nova, string? preferredId, string? preferredName)
        {
            if (nova) return microphones.Find(d => d.IsNovaHeadset);
            return microphones.Find(d => !d.IsNovaHeadset && string.Equals(d.Id, preferredId, StringComparison.OrdinalIgnoreCase))
                ?? microphones.Find(d => !d.IsNovaHeadset && NormalizedDeviceNameEquals(d.Name, preferredName))
                ?? microphones.Find(d => !d.IsNovaHeadset);
        }

        private void TrySyncCaptureDevice(bool nova)
        {
            if (_disposed || _isSystemSuspended || (nova && !IsHeadsetCurrentlyOnline)) return;
            try
            {
                using var enumerator = new MMDeviceEnumerator();
                var microphones = EnumerateMicrophones(enumerator, IsHeadsetCurrentlyOnline);
                AudioDeviceModel? chosen;
                lock (_configService.SyncRoot)
                {
                    var cfg = _configService.Config;
                    chosen = ChoosePairedMicrophone(microphones, nova, cfg.MicDeviceId, cfg.MicDeviceName);
                }
                if (chosen == null || (nova && !IsHeadsetCurrentlyOnline) || !TrySetEndpoint(chosen.Id)) return;
                if (!nova) SaveCaptureChoice(chosen.Id, chosen.Name, pairedDesktop: true);
                PublishCaptureChange(chosen.Id);
            }
            catch { }
        }

        public bool SwitchNextDevice() => CycleDevice(1);
        public bool SwitchPreviousDevice() => CycleDevice(-1);

        // RefreshDevices returns priority order and already accounts for wireless power.
        private static bool IsEligibleOutput(AudioDeviceModel d) =>
            !d.IsExcluded && d.IsOnline && !string.IsNullOrEmpty(d.Id);

        private bool CycleDevice(int direction)
        {
            lock (_topologyLock)
            {
                var candidates = RefreshDevices().FindAll(IsEligibleOutput);
                if (candidates.Count == 0) return false;
                int idx = candidates.FindIndex(d => d.IsDefault);
                int next = idx >= 0 ? (idx + direction + candidates.Count) % candidates.Count : 0;
                return SwitchToDeviceInternal(candidates[next].Id, Selection.Cycle);
            }
        }

        internal static bool ShouldFallbackOnPowerOff(NovaSonicsConfig config) =>
            config.AutoSwitchEnabled && (config.AutoSwitchOnPowerOff || config.AutoSwitchAtBoot);

        public void HandleHeadsetPowerStateChanged(bool isOnline)
        {
            if (_disposed || _isSystemSuspended || (_headsetService != null && isOnline != IsHeadsetCurrentlyOnline)) return;
            _lastKnownHeadsetOnline = isOnline;
            int generation = Interlocked.Increment(ref _powerGeneration);
            Task.Run(() => ProcessPowerChangeAsync(isOnline, generation));
        }

        private async Task ProcessPowerChangeAsync(bool online, int generation)
        {
            bool Superseded() => _disposed || _isSystemSuspended || generation != Volatile.Read(ref _powerGeneration)
                || online != IsHeadsetCurrentlyOnline;
            if (Superseded()) return;

            bool autoSwitch;
            lock (_configService.SyncRoot) autoSwitch = _configService.Config.AutoSwitchEnabled;
            if (!autoSwitch)
            {
                RefreshDevices();
                return;
            }

            if (!online)
            {
                lock (_topologyLock)
                {
                    var devices = RefreshDevices();
                    if (Superseded()) return;
                    foreach (var d in devices)
                        if (d.IsNovaHeadset) _priority.KnownOnlineIds.Remove(d.Id);
                    lock (_configService.SyncRoot)
                        if (!ShouldFallbackOnPowerOff(_configService.Config)) return;
                    if (CurrentDefaultDevice is { IsOnline: true, IsNovaHeadset: false }) return;
                    var fallback = devices.Find(d => IsEligibleOutput(d) && !d.IsNovaHeadset);
                    if (fallback == null) return;
                    if (SwitchToDeviceInternal(fallback.Id))
                        _notificationService?.ShowCustomToast("Headset Offline", $"Headset powered off. Fallback to {fallback.Name}.");
                    else ScheduleTopologyRetry(fallback.Id);
                }
                return;
            }

            for (int attempt = 0; attempt < 8; attempt++)
            {
                await Task.Delay(attempt == 0 ? 250 : 300);
                if (Superseded()) return;
                lock (_topologyLock)
                {
                    var devices = RefreshDevices();
                    var nova = devices.Find(d => d.IsNovaHeadset && IsEligibleOutput(d));
                    if (nova == null) continue;
                    if (Superseded()) return;
                    lock (_configService.SyncRoot)
                        if (!_configService.Config.AutoSwitchEnabled) return;
                    var current = CurrentDefaultDevice;
                    if (current?.IsOnline != true || nova.PriorityOrder <= current.PriorityOrder || devices.Find(IsEligibleOutput) == nova)
                    {
                        if (!SwitchToDeviceInternal(nova.Id))
                        {
                            ScheduleTopologyRetry(nova.Id);
                            return;
                        }
                        _notificationService?.ShowCustomToast("Headset Connected", $"{nova.Name} is online. Audio routed to headset.");
                        SchedulePostConnectVerify(nova.Id);
                    }
                    _priority.KnownOnlineIds.Add(nova.Id);
                }
                return;
            }
        }

        public void EnforcePriorityDevice(bool isHeadsetOnline = false)
        {
            lock (_topologyLock)
            {
                bool enforce;
                lock (_configService.SyncRoot)
                    enforce = _configService.Config.AutoSwitchEnabled && _configService.Config.AutoSwitchAtBoot;
                if (!enforce && OnlinePlaybackIds != null && isHeadsetOnline == _lastKnownHeadsetOnline) return;

                _lastKnownHeadsetOnline = isHeadsetOnline;
                var devices = RefreshDevices();
                // Initial HID status is not a new headset connection.
                foreach (var device in devices)
                    if (device.IsNovaHeadset && IsEligibleOutput(device)) _priority.KnownOnlineIds.Add(device.Id);
                if (!enforce) return;

                var topDevice = devices.Find(IsEligibleOutput);
                if (topDevice != null && !topDevice.IsDefault && !SwitchToDeviceInternal(topDevice.Id))
                {
                    _priority.KnownOnlineIds.Remove(topDevice.Id);
                    ScheduleTopologyRetry(topDevice.Id);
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
                int generation = Volatile.Read(ref _powerGeneration);
                _postConnectVerifyTimer = new System.Threading.Timer(_ =>
                {
                    if (_disposed || _isSystemSuspended) return;

                    bool autoSwitch;
                    lock (_configService.SyncRoot) { autoSwitch = _configService.Config.AutoSwitchEnabled; }
                    if (!autoSwitch) return;

                    lock (_topologyLock)
                    {
                        if (_disposed || _isSystemSuspended || generation != Volatile.Read(ref _powerGeneration) ||
                            !string.IsNullOrEmpty(_priority.OverrideId)) return;

                        _pendingDefaultDeviceId = null;
                        var devices = RefreshDevices();
                        var expected = devices.FirstOrDefault(d =>
                            string.Equals(d.Id, expectedDeviceId, StringComparison.OrdinalIgnoreCase) &&
                            d.IsOnline && !d.IsExcluded);

                        if (expected != null && !expected.IsDefault)
                        {
                            var topOnline = devices.Find(IsEligibleOutput);

                            if (topOnline != null && string.Equals(topOnline.Id, expected.Id, StringComparison.OrdinalIgnoreCase))
                            {
                                SwitchToDeviceInternal(expected.Id);
                            }
                        }
                    }
                }, null, 1500, Timeout.Infinite);
            }
        }

        private void OnSystemSuspending(object? sender, EventArgs e)
        {
            _isSystemSuspended = true;
            Interlocked.Increment(ref _powerGeneration);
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
                _priority.OverrideId = null;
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
                    using var def = CoreAudioHelper.GetDefaultRenderEndpoint(enumerator);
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

                var activeEndpoints = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
                foreach (var ep in activeEndpoints)
                {
                    try
                    {
                        string friendlyName = ep.FriendlyName;
                        if (friendlyName.Contains("SteelSeries Sonar", StringComparison.OrdinalIgnoreCase))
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
                lock (_topologyLock)
                {
                    bool setsEqual = OnlinePlaybackIds?.SetEquals(currentActiveIds) == true;
                    bool defaultChanged = !string.Equals(_lastWatchdogDefaultId, currentDefaultId, StringComparison.OrdinalIgnoreCase);
                    topologyChanged = !setsEqual || defaultChanged;
                }

                if (topologyChanged)
                {
                    if (Environment.TickCount64 - Interlocked.Read(ref _lastNotificationMs) > WatchdogIntervalMs)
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

        internal enum Selection { Automatic, Direct, Cycle }
        internal enum PriorityAction { None, Fallback, Promote, Connected }

        // Scanning for pickers and meters must not consume arrivals before the
        // priority check. Only the initial scan seeds both sets, even if empty.
        internal sealed class PlaybackPriority
        {
            internal readonly HashSet<string> KnownOnlineIds = new(StringComparer.OrdinalIgnoreCase);
            internal volatile string? OverrideId;
            private volatile HashSet<string>? _onlineIds;
            internal IReadOnlySet<string>? OnlineIds => _onlineIds;

            internal void ObserveScan(List<AudioDeviceModel> eligible)
            {
                var ids = eligible.Select(d => d.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (_onlineIds == null) KnownOnlineIds.UnionWith(ids);
                _onlineIds = ids; // Publish a fresh snapshot for audio workers.
            }

            internal void ConfirmManualSelection(string id, Selection selection)
            {
                OverrideId = selection == Selection.Cycle ? id : null;
                if (_onlineIds != null) KnownOnlineIds.UnionWith(_onlineIds);
                KnownOnlineIds.Add(id);
            }

            internal void CompletePass(string? failedId)
            {
                KnownOnlineIds.Clear();
                if (_onlineIds != null) KnownOnlineIds.UnionWith(_onlineIds);
                if (failedId != null) KnownOnlineIds.Remove(failedId);
            }

            internal PriorityAction Evaluate(NovaSonicsConfig cfg, AudioDeviceModel? top, AudioDeviceModel? current,
                bool headsetOnline, bool force)
            {
                if (OverrideId != null && _onlineIds?.Contains(OverrideId) != true) OverrideId = null;
                if (top == null || !cfg.AutoSwitchEnabled) return PriorityAction.None;
                bool poweredOff = current?.IsNovaHeadset == true && !headsetOnline;
                if (poweredOff && !ShouldFallbackOnPowerOff(cfg)) return PriorityAction.None;
                if (current == null || !IsEligibleOutput(current) || poweredOff)
                    return top.Equals(current) ? PriorityAction.None : PriorityAction.Fallback;

                bool arrived = !KnownOnlineIds.Contains(top.Id);
                if (arrived) OverrideId = null;
                bool switchNeeded = top.Equals(current)
                    ? !string.Equals(cfg.MasterDeviceId, top.Id, StringComparison.OrdinalIgnoreCase)
                    : top.PriorityOrder < current.PriorityOrder &&
                      (arrived || !KnownOnlineIds.Contains(current.Id) || current.PriorityOrder == 999 ||
                       (force && !string.Equals(OverrideId, current.Id, StringComparison.OrdinalIgnoreCase)));
                if (!switchNeeded) return PriorityAction.None;
                return arrived ? PriorityAction.Connected : PriorityAction.Promote;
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

                    var top = devices.Find(d => IsEligibleOutput(d) && (!d.IsNovaHeadset || isHeadsetOnline));
                    var currentDef = CurrentDefaultDevice;
                    PriorityAction action;
                    lock (_configService.SyncRoot)
                        action = _priority.Evaluate(_configService.Config, top, currentDef, isHeadsetOnline, forceEvaluate);

                    string? failedId = null;
                    if (top != null && action != PriorityAction.None)
                    {
                        if (!SwitchToDeviceInternal(top.Id))
                        {
                            failedId = top.Id;
                            ScheduleTopologyRetry(top.Id);
                        }
                        else
                        {
                            ClearTopologyRetry();
                            if (action == PriorityAction.Fallback)
                                _notificationService?.ShowCustomToast("Audio Output Switched", $"Switched to {top.Name} (Priority Fallback).");
                            if (action == PriorityAction.Connected)
                            {
                                _notificationService?.ShowCustomToast("Device Connected", $"{top.Name} is online. Switched to high-priority output.");
                                if (!top.Equals(currentDef)) SchedulePostConnectVerify(top.Id);
                            }
                        }
                    }

                    if (CurrentDefaultCaptureDevice?.IsOnline != true &&
                        CurrentDefaultDevice is { IsOnline: true } latest && latest == currentDef)
                        TrySyncCaptureDevice(latest.IsNovaHeadset);

                    _priority.CompletePass(failedId);
                }
                catch (Exception ex)
                {
                    LogErrorThrottled("DeviceSwitchService.OnTopologyChanged", ex);
                }
            }
        }

        #region MMDeviceNotificationClient Event Handlers

        private void OnTopologyNotification(object? sender, EventArgs e)
        {
            Interlocked.Exchange(ref _lastNotificationMs, Environment.TickCount64);
            TriggerTopologyDebounce();
        }

        private void OnDefaultDeviceChanged(object? sender, DefaultDeviceChangedEventArgs e)
        {
            if (_disposed || _isSystemSuspended) return;
            DataFlow flow = e.Flow;
            Role role = e.Role;
            string defaultDeviceId = e.DeviceId ?? string.Empty;

            long now = Environment.TickCount64;
            Interlocked.Exchange(ref _lastNotificationMs, now);

            if (string.IsNullOrEmpty(defaultDeviceId))
            {
                TriggerTopologyDebounce();
                return;
            }

            if (_isSwitchingEndpoint)
            {
                return;
            }

            if (now < Interlocked.Read(ref _switchCooldownExpiryMs))
            {
                string? pendingId = _pendingDefaultDeviceId;
                if (flow == DataFlow.Render &&
                    !string.IsNullOrEmpty(pendingId) &&
                    !string.Equals(pendingId, defaultDeviceId, StringComparison.OrdinalIgnoreCase))
                {
                    // Wait until RefreshDevices will read Windows instead of the pending ID.
                    long remaining = Interlocked.Read(ref _pendingDefaultDeviceExpiryMs) - now;
                    TriggerTopologyDebounce((int)Math.Max(350, remaining + 50));
                }
                return;
            }

            if (flow == DataFlow.Render && (role == Role.Multimedia || role == Role.Console))
            {
                if (string.Equals(_pendingDefaultDeviceId, defaultDeviceId, StringComparison.OrdinalIgnoreCase) &&
                    now < Interlocked.Read(ref _pendingDefaultDeviceExpiryMs))
                {
                    return;
                }

                if (string.Equals(_lastExternalRenderDefaultId, defaultDeviceId, StringComparison.OrdinalIgnoreCase) &&
                    now - Interlocked.Read(ref _lastExternalRenderDefaultMs) < 300)
                {
                    return;
                }
                _lastExternalRenderDefaultId = defaultDeviceId;
                Interlocked.Exchange(ref _lastExternalRenderDefaultMs, now);

                Task.Run(() => ProcessExternalDefault(defaultDeviceId, capture: false));
            }
            else if (flow == DataFlow.Capture)
            {
                Task.Run(() => ProcessExternalDefault(defaultDeviceId, capture: true));
            }
        }

        private void ProcessExternalDefault(string deviceId, bool capture)
        {
            lock (_topologyLock)
            {
                if (_disposed || _isSystemSuspended) return;
                try
                {
                    if (capture)
                    {
                        // A communications-only notification need not change the
                        // microphone controlled by the mixer. Check the same roles.
                        using var enumerator = new MMDeviceEnumerator();
                        using var mic = CoreAudioHelper.GetDefaultCaptureEndpoint(enumerator);
                        if (mic == null || !string.Equals(mic.ID, deviceId, StringComparison.OrdinalIgnoreCase)) return;
                        if (string.Equals(CurrentDefaultCaptureDevice?.Id, deviceId, StringComparison.OrdinalIgnoreCase)) return;
                        RefreshDevices();
                        if (CurrentDefaultCaptureDevice is { IsNovaHeadset: false } current &&
                            string.Equals(current.Id, deviceId, StringComparison.OrdinalIgnoreCase))
                            SaveCaptureChoice(deviceId, current.Name);
                        return;
                    }

                    bool known = _priority.KnownOnlineIds.Contains(deviceId);
                    var refreshed = RefreshDevices();
                    var target = refreshed.Find(d => d.IsDefault && string.Equals(d.Id, deviceId, StringComparison.OrdinalIgnoreCase));
                    if (_disposed || _isSystemSuspended) return;
                    if (target == null)
                    {
                        // Windows may announce an endpoint before enumeration sees it,
                        // or while our previous role switch is still settling.
                        long remaining = Interlocked.Read(ref _pendingDefaultDeviceExpiryMs) - Environment.TickCount64;
                        TriggerTopologyDebounce((int)Math.Max(300, remaining + 50));
                        return;
                    }

                    bool auto;
                    lock (_configService.SyncRoot) auto = _configService.Config.AutoSwitchEnabled;
                    if (auto)
                    {
                        var top = refreshed.Find(IsEligibleOutput);
                        bool higherPriority = top != null && top.PriorityOrder < target.PriorityOrder;
                        if (!IsEligibleOutput(target) || (!known && higherPriority))
                        {
                            TriggerTopologyDebounce();
                            return;
                        }
                        if (higherPriority && _priority.KnownOnlineIds.Contains(top!.Id))
                        {
                            _priority.OverrideId = deviceId;
                            Interlocked.Increment(ref _powerGeneration);
                        }
                        else if (top == target)
                        {
                            _priority.OverrideId = null;
                            if (_priority.KnownOnlineIds.Add(deviceId))
                            {
                                _notificationService?.ShowCustomToast("Device Connected", $"{target.Name} is online. Switched to high-priority output.");
                                SchedulePostConnectVerify(deviceId);
                            }
                        }
                    }

                    lock (_configService.SyncRoot)
                    {
                        var cfg = _configService.Config;
                        cfg.MasterDeviceId = deviceId;
                        cfg.MasterDeviceName = NormalizeDeviceName(target.Name);
                        if (cfg.UseSameDeviceOnAllChannels)
                        {
                            cfg.GameDeviceId = cfg.MediaDeviceId = cfg.ChatDeviceId = deviceId;
                            cfg.GameDeviceName = cfg.MediaDeviceName = cfg.ChatDeviceName = cfg.MasterDeviceName;
                        }
                    }
                    _configService.Save();
                    RunOnUI(() =>
                    {
                        if (_disposed || !string.Equals(CurrentDefaultDevice?.Id, deviceId, StringComparison.OrdinalIgnoreCase)) return;
                        DefaultDeviceChanged?.Invoke(this, PlaybackDevices.FirstOrDefault(d => d.Equals(target)) ?? target);
                    });
                    // Auto-switch governs output priority. An actual Windows output
                    // change still pairs its microphone when that rule is disabled.
                    TrySyncCaptureDevice(target.IsNovaHeadset);
                }
                catch (Exception ex) { LogErrorThrottled("DeviceSwitchService.OnDefaultDeviceChanged", ex); }
            }
        }

        #endregion

        public void Dispose()
        {
            _disposed = true;
            if (_headsetService != null) _headsetService.PowerStateChanged -= OnHeadsetPowerStateChanged;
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
            lock (_notificationLock) ReleaseNotificationsLocked();
            GC.SuppressFinalize(this);
        }
    }
}

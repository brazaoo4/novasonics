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

            public MergedEndpointGroup(EndpointSnapshot chosen, IEnumerable<string>? extraAliases = null)
            {
                Chosen = chosen;
                AliasNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { chosen.FriendlyName };
                if (extraAliases != null)
                {
                    foreach (var alias in extraAliases)
                    {
                        if (!string.IsNullOrWhiteSpace(alias))
                        {
                            AliasNames.Add(alias);
                        }
                    }
                }
            }

            public void AbsorbAliases(IEnumerable<string> aliases)
            {
                foreach (var alias in aliases)
                {
                    if (!string.IsNullOrWhiteSpace(alias))
                    {
                        AliasNames.Add(alias);
                    }
                }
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

            if (!string.IsNullOrWhiteSpace(savedName))
            {
                var byName = list.FirstOrDefault(d =>
                    !string.IsNullOrWhiteSpace(d.Id) &&
                    (NormalizedDeviceNameEquals(d.Name, savedName) ||
                     (d.AliasNames != null && d.AliasNames.Any(a => NormalizedDeviceNameEquals(a, savedName)))));
                if (byName != null)
                {
                    healed = !string.Equals(savedId, byName.Id, StringComparison.OrdinalIgnoreCase);
                    return byName;
                }
            }

            return null;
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
                    activeItems[0].AbsorbAliases(inactive.AliasNames);
                }
                return activeItems;
            }

            // All endpoints in this cluster are offline/ghost: keep only the single best representative.
            var winner = items[0];
            for (int i = 1; i < items.Count; i++)
            {
                winner.AbsorbAliases(items[i].AliasNames);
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
            // Pass 1: Collapse duplicate endpoints with the exact same FriendlyName
            var pass1 = new List<MergedEndpointGroup>();
            foreach (var g in snapshots.GroupBy(s => s.FriendlyName, StringComparer.OrdinalIgnoreCase))
            {
                var ordered = g.ToList();
                ordered.Sort((x, y) => CompareEndpointPreference(y, x, defaultId, priorityList));
                pass1.Add(new MergedEndpointGroup(ordered[0]));
            }

            // Pass 2: Collapse Windows USB re-enumeration duplicates ("(2- Device)" vs "(Device)")
            var pass2 = new List<MergedEndpointGroup>();
            foreach (var g in pass1.GroupBy(item => NormalizeDeviceName(item.Chosen.FriendlyName), StringComparer.OrdinalIgnoreCase))
            {
                pass2.AddRange(CollapseGroupCluster(g, defaultId, priorityList));
            }

            // Pass 3: Collapse same-hardware driver/rename duplicates (e.g. INTELAUDIO vs BTHENUM on same BT MAC/profile or ContainerId+FormFactor)
            var pass3 = new List<MergedEndpointGroup>();
            var hardwareGrouped = new List<MergedEndpointGroup>();
            foreach (var item in pass2)
            {
                if (string.IsNullOrEmpty(item.Chosen.HardwareGroupKey))
                {
                    pass3.Add(item);
                }
                else
                {
                    hardwareGrouped.Add(item);
                }
            }

            foreach (var g in hardwareGrouped.GroupBy(item => item.Chosen.HardwareGroupKey!, StringComparer.OrdinalIgnoreCase))
            {
                pass3.AddRange(CollapseGroupCluster(g, defaultId, priorityList));
            }

            var tempDevices = new List<AudioDeviceModel>();
            var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var group in pass3)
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

                string description = isOnline
                    ? chosen.DeviceFriendlyName
                    : (isNova ? "Headset Powered Off / Offline" : "Disconnected / Offline");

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

            return tempDevices.OrderBy(d => d.PriorityOrder).ThenBy(d => d.Name).ToList();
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

                    bool healedGuids;
                    lock (_configService.SyncRoot)
                    {
                        healedGuids = HealChannelDeviceGuids(_configService.Config, activePriority, tempCaptureDevices);
                    }
                    if (healedGuids)
                    {
                        _configService.Save();
                    }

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
                string? captureName = null;
                try
                {
                    using var enumerator = new MMDeviceEnumerator();
                    using var capDev = enumerator.GetDevice(deviceId);
                    if (capDev != null) captureName = NormalizeDeviceName(capDev.FriendlyName);
                }
                catch { }

                lock (_configService.SyncRoot)
                {
                    _configService.Config.MicDeviceId = deviceId;
                    if (!string.IsNullOrEmpty(captureName))
                    {
                        _configService.Config.MicDeviceName = captureName;
                    }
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

        // Called only after Windows accepts the switch, under the config lock.
        internal static void ApplyPlaybackSwitch(
            NovaSonicsConfig cfg,
            string deviceId,
            IReadOnlySet<string> activeIds,
            string? deviceName = null)
        {
            string? previousDefaultId = cfg.MasterDeviceId;
            string? normalizedNewName = string.IsNullOrWhiteSpace(deviceName) ? null : NormalizeDeviceName(deviceName);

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
                ApplyPlaybackSwitch(_configService.Config, deviceId, activeIds, targetName);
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
                string? preferredNonNovaMicName;
                lock (_configService.SyncRoot)
                {
                    preferredNonNovaMicId = _configService.Config.MicDeviceId;
                    preferredNonNovaMicName = _configService.Config.MicDeviceName;
                }

                string? chosenCapId = null;
                string? chosenCapName = null;
                string? nameMatchedNonNovaId = null;
                string? nameMatchedNonNovaName = null;
                string? fallbackNonNovaId = null;
                string? fallbackNonNovaName = null;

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
                                chosenCapName = capName;
                            }
                        }
                        else if (!isCapNova)
                        {
                            if (!string.IsNullOrEmpty(preferredNonNovaMicId) &&
                                string.Equals(capId, preferredNonNovaMicId, StringComparison.OrdinalIgnoreCase))
                            {
                                chosenCapId = capId;
                                chosenCapName = capName;
                            }
                            else if (nameMatchedNonNovaId == null &&
                                     !string.IsNullOrEmpty(preferredNonNovaMicName) &&
                                     NormalizedDeviceNameEquals(capName, preferredNonNovaMicName))
                            {
                                nameMatchedNonNovaId = capId;
                                nameMatchedNonNovaName = capName;
                            }
                            else if (fallbackNonNovaId == null)
                            {
                                fallbackNonNovaId = capId;
                                fallbackNonNovaName = capName;
                            }
                        }
                    }
                    catch { }
                    finally
                    {
                        try { cap.Dispose(); } catch { }
                    }
                }

                if (string.IsNullOrEmpty(chosenCapId))
                {
                    chosenCapId = nameMatchedNonNovaId ?? fallbackNonNovaId;
                    chosenCapName = nameMatchedNonNovaName ?? fallbackNonNovaName;
                }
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
                    string normalizedCapName = NormalizeDeviceName(chosenCapName ?? string.Empty);
                    lock (_configService.SyncRoot)
                    {
                        _configService.Config.MicDeviceId = chosenCapId;
                        if (!string.IsNullOrEmpty(normalizedCapName))
                        {
                            _configService.Config.MicDeviceName = normalizedCapName;
                        }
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

        internal static bool ShouldFallbackOnPowerOff(NovaSonicsConfig config) =>
            config.AutoSwitchEnabled && (config.AutoSwitchOnPowerOff || config.AutoSwitchAtBoot);

        public void HandleHeadsetPowerStateChanged(bool isOnline)
        {
            _lastKnownHeadsetOnline = isOnline;

            bool autoSwitchEnabled, fallbackOnPowerOff;
            lock (_configService.SyncRoot)
            {
                autoSwitchEnabled = _configService.Config.AutoSwitchEnabled;
                fallbackOnPowerOff = ShouldFallbackOnPowerOff(_configService.Config);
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
            else if (fallbackOnPowerOff)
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
                            string normTarget = NormalizeDeviceName(targetDevice.Name);
                            cfg.MasterDeviceId = targetDevice.Id;
                            if (!string.IsNullOrEmpty(normTarget)) cfg.MasterDeviceName = normTarget;
                            if (cfg.UseSameDeviceOnAllChannels)
                            {
                                cfg.GameDeviceId = targetDevice.Id;
                                cfg.MediaDeviceId = targetDevice.Id;
                                cfg.ChatDeviceId = targetDevice.Id;
                                if (!string.IsNullOrEmpty(normTarget))
                                {
                                    cfg.GameDeviceName = normTarget;
                                    cfg.MediaDeviceName = normTarget;
                                    cfg.ChatDeviceName = normTarget;
                                }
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
                            string normCap = NormalizeDeviceName(matchedCap.Name);
                            lock (_configService.SyncRoot)
                            {
                                _configService.Config.MicDeviceId = matchedCap.Id;
                                if (!string.IsNullOrEmpty(normCap)) _configService.Config.MicDeviceName = normCap;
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

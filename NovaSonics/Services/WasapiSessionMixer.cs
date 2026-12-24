using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NovaSonics.Models;
using NovaSonics.Services.Interop;

namespace NovaSonics.Services
{
    public class WasapiSessionMixer : IAudioMixerService, IDisposable
    {
        internal const int PeakPollIntervalMs = 33;
        internal const int ActiveSessionRefreshIntervalMs = 1000;
        internal const int InactiveSessionRefreshIntervalMs = 15000;

        internal sealed record SessionUiEntry(
            string ProcessName,
            int ProcessId,
            string DisplayName,
            AppChannel Channel,
            BitmapSource? Icon);

        private sealed class SessionEventClient : IAudioSessionEventsHandler
        {
            private readonly WasapiSessionMixer _mixer;
            private readonly TrackedSession _trackedSession;

            public SessionEventClient(WasapiSessionMixer mixer, TrackedSession trackedSession)
            {
                _mixer = mixer;
                _trackedSession = trackedSession;
            }

            public void OnVolumeChanged(float volume, bool isMuted) { }
            public void OnDisplayNameChanged(string displayName) { }
            public void OnIconPathChanged(string iconPath) { }
            public void OnChannelVolumeChanged(uint channelCount, IntPtr newVolumes, uint channelIndex) { }
            public void OnGroupingParamChanged(ref Guid groupingId) { }

            public void OnStateChanged(AudioSessionState state)
            {
                _trackedSession.IsActive = (state == AudioSessionState.AudioSessionStateActive);
                if (state == AudioSessionState.AudioSessionStateActive)
                {
                    _mixer.ScheduleVolumeApply(ApplyFlagSessions);
                }
                else if (state == AudioSessionState.AudioSessionStateExpired)
                {
                    _mixer.ScheduleSessionRefresh();
                }
            }

            public void OnSessionDisconnected(AudioSessionDisconnectReason disconnectReason)
            {
                _trackedSession.IsActive = false;
                _mixer.ScheduleSessionRefresh();
            }
        }

        private sealed class TrackedSession : IDisposable
        {
            private volatile bool _isActive;

            public string SessionKey { get; set; } = string.Empty;
            public long EndpointEpoch { get; set; }
            public int ProcessId { get; set; }
            public string ProcessName { get; set; } = string.Empty;
            public string DisplayName { get; set; } = string.Empty;
            public BitmapSource? Icon { get; set; }
            public bool IsSystemSounds { get; set; }
            public AppChannel Channel { get; set; }
            public bool IsActive { get => _isActive; set => _isActive = value; }
            public AudioSessionControl Session { get; set; } = null!;
            public AudioMeterInformation Meter { get; set; } = null!;
            public SimpleAudioVolume Volume { get; set; } = null!;
            public SessionEventClient? EventClient { get; set; }

            public void Dispose()
            {
                if (EventClient != null)
                {
                    try { Session.UnRegisterEventClient(EventClient); } catch { }
                }
                DisposeSessionControlSafe(Session);
            }
        }

        private static void DisposeSessionControlSafe(AudioSessionControl? session)
        {
            if (session == null) return;
            try { session.Dispose(); } catch { }
#pragma warning disable CA1816 // Suppress NAudio AudioSessionControl finalizer COM crash on disposed RCW
            try { GC.SuppressFinalize(session); } catch { }
#pragma warning restore CA1816
        }

        private static AudioMeterInformation? TryGetActiveMeter(MMDevice? device)
        {
            if (device == null) return null;
            try
            {
                return device.State == DeviceState.Active ? device.AudioMeterInformation : null;
            }
            catch
            {
                return null;
            }
        }

        private static string? TryGetSessionInstanceIdentifier(AudioSessionControl session)
        {
            try { return session.GetSessionInstanceIdentifier; }
            catch { return null; }
        }

        internal static string BuildSessionKey(
            string? deviceId,
            string? instanceIdentifier,
            bool isSystemSounds,
            int processId,
            int occurrenceIndex)
        {
            string dev = deviceId ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(instanceIdentifier))
            {
                return $"{dev}|{instanceIdentifier}";
            }

            return isSystemSounds
                ? $"{dev}|sys|{occurrenceIndex}"
                : $"{dev}|pid:{processId}|{occurrenceIndex}";
        }

        internal static string EnsureUniqueSessionKey(string baseKey, HashSet<string> seenKeys)
        {
            if (seenKeys.Add(baseKey))
            {
                return baseKey;
            }

            int suffix = 2;
            while (true)
            {
                string candidate = $"{baseKey}#{suffix}";
                if (seenKeys.Add(candidate))
                {
                    return candidate;
                }
                suffix++;
            }
        }

        // Discovery has already resolved each unique key to a new or retained COM
        // wrapper. Reuse the live index to find removed and replaced wrappers.
        internal static List<T> ReconcileByKey<T>(Dictionary<string, T> index, List<T> tracked,
            List<T> next, Func<T, string> key) where T : class
        {
            index.Clear();
            foreach (var item in next) index.Add(key(item), item);
            var removed = new List<T>();
            foreach (var item in tracked)
                if (!index.TryGetValue(key(item), out var retained) || !ReferenceEquals(retained, item))
                    removed.Add(item);
            tracked.Clear();
            tracked.AddRange(next);
            return removed;
        }

        internal static bool AreSessionSnapshotsEquivalent(
            IReadOnlyList<SessionUiEntry> previous,
            IReadOnlyList<SessionUiEntry> current)
        {
            if (previous.Count != current.Count) return false;
            if (previous.Count == 0 || previous.SequenceEqual(current)) return true;

            var prevByName = new Dictionary<string, SessionUiEntry>(previous.Count, StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < previous.Count; i++)
            {
                prevByName[previous[i].ProcessName] = previous[i];
            }

            for (int i = 0; i < current.Count; i++)
            {
                var curr = current[i];
                if (!prevByName.TryGetValue(curr.ProcessName, out var prev))
                {
                    return false;
                }

                if (prev.ProcessId != curr.ProcessId ||
                    prev.Channel != curr.Channel ||
                    !string.Equals(prev.DisplayName, curr.DisplayName, StringComparison.Ordinal) ||
                    !ReferenceEquals(prev.Icon, curr.Icon))
                {
                    return false;
                }
            }

            return true;
        }

        internal static bool ShouldDispatchUiSnapshot(bool isActive, bool snapshotChanged, bool uiSyncPending)
            => isActive && (snapshotChanged || uiSyncPending);

        internal static bool ShouldPollSessionPeak(bool isActive, AppChannel channel)
            => isActive && channel != AppChannel.Master;

        internal static bool CanReuseSessionIdentity(
            long existingEpoch,
            int existingProcessId,
            bool existingIsSystemSounds,
            long currentEpoch,
            int candidateProcessId,
            bool candidateIsSystemSounds)
            => existingEpoch == currentEpoch &&
               existingProcessId == candidateProcessId &&
               existingIsSystemSounds == candidateIsSystemSounds;

        private sealed record ProcessMetadata(string FriendlyName, BitmapSource? Icon);

        private readonly IConfigService _configService;
        private readonly IAudioRoutingService? _routingService;
        private readonly Func<IReadOnlySet<string>?>? _onlinePlaybackIds;
        private readonly ProcessRouteCache _routes = new();
        private readonly AudioSessionManager.SessionCreatedDelegate _onSessionCreatedHandler;
        private MMDeviceEnumerator? _enumerator;
        private MMDeviceNotificationClient? _notificationClient;
        private volatile bool _isActive = true;
        private volatile bool _disposed;

        private MMDevice? _defaultRenderDevice;
        private bool _renderInvalidated;
        private AudioEndpointVolumeNotificationDelegate? _onVolumeChanged;
        private AudioMeterInformation? _defaultRenderMeter;
        private string _defaultRenderDeviceId = string.Empty;
        private string _defaultRenderDeviceName = string.Empty;
        private MMDevice? _defaultCaptureDevice;
        private AudioMeterInformation? _defaultCaptureMeter;
        private string _defaultCaptureDeviceId = string.Empty;
        private long _endpointEpoch;
        private int _assignmentRevision;
        private readonly Dictionary<string, MMDevice> _cachedRenderDevices = new(StringComparer.OrdinalIgnoreCase);

        private readonly Lock _pollingLock = new();
        private System.Threading.Timer? _peakTimer;
        private System.Threading.Timer? _sessionRefreshTimer;
        private System.Threading.Timer? _sessionEventDebounceTimer;
        [Flags]
        internal enum RefreshTargets { None = 0, Capture = 1, Render = 2, All = Capture | Render }
        private int _pendingRefreshTargets;
        private int _isPeakPolling;
        private int _isRefreshingSessions;
        private int _isApplyingVolumes;
        private int _pendingApplyFlags;
        private const int ApplyFlagMaster = 1;
        private const int ApplyFlagCapture = 2;
        private const int ApplyFlagSessions = 4;
        private const int ApplyFlagRecall = 8;
        private sealed record VolumeRecall(string DeviceId, float Volume);
        private VolumeRecall? _pendingRecall;

        private readonly Lock _sessionLock = new();
        private readonly List<TrackedSession> _trackedSessions = new();
        private readonly Dictionary<string, TrackedSession> _trackedSessionsByKey = new(StringComparer.OrdinalIgnoreCase);
        private List<SessionUiEntry> _latestSessionSnapshot = new();
        private List<SessionUiEntry> _lastPublishedUiSnapshot = new();
        private bool _uiSyncPending;
        private readonly Dictionary<string, ProcessMetadata> _processMetadataCache = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, long> _inactiveSinceTracker = new(StringComparer.OrdinalIgnoreCase);
        private volatile bool _isUpdatingFromInternal;
        private long _lastInternalVolumeUpdateMs;

        private static readonly Dictionary<string, string> _friendlyProcessNames = new(StringComparer.OrdinalIgnoreCase)
        {
            { "cmd", "Command Prompt" },
            { "powershell", "PowerShell" },
            { "pwsh", "PowerShell" },
            { "conhost", "Console Window Host" },
            { "explorer", "Windows Explorer" },
            { "brave", "Brave Browser" },
            { "steamwebhelper", "Steam" },
            { "steam", "Steam" },
            { "msedge", "Microsoft Edge" },
            { "chrome", "Google Chrome" },
            { "firefox", "Mozilla Firefox" },
            { "discord", "Discord" },
            { "spotify", "Spotify" },
            { "vlc", "VLC Media Player" },
            { "obs64", "OBS Studio" },
            { "devenv", "Visual Studio" },
            { "code", "Visual Studio Code" }
        };

        private static readonly HashSet<string> _transientProcesses = new(StringComparer.OrdinalIgnoreCase)
        {
            "cmd", "powershell", "pwsh", "conhost", "bash", "wsl", "wslhost", "wt"
        };

        public event EventHandler<(float volume, bool isMuted)>? MasterVolumeExternalChanged;
        public event EventHandler? SessionsRefreshed;

        private readonly HashSet<string> _defaultChatProcesses = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _defaultMediaProcesses = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _excludedProcesses = new(StringComparer.OrdinalIgnoreCase);

        public ObservableCollection<AppSessionModel> ActiveSessions { get; } = new();

        private volatile float _masterVolume = 1.0f;
        private volatile float _gameVolume = 1.0f;
        private volatile float _mediaVolume = 1.0f;
        private volatile float _chatVolume = 1.0f;
        private volatile float _micVolume = 1.0f;
        private volatile bool _masterMuted;
        private volatile bool _gameMuted;
        private volatile bool _mediaMuted;
        private volatile bool _chatMuted;
        private volatile bool _micMuted;
        private volatile float _chatMixBalance;

        public float MasterVolume
        {
            get => _masterVolume;
            set
            {
                Interlocked.Exchange(ref _pendingRecall, null);
                _masterVolume = Math.Clamp(value, 0f, 1f);
                ScheduleVolumeApply(ApplyFlagMaster);
            }
        }

        public void RestoreMasterVolume(string deviceId, float volume)
        {
            // The picker runs on the UI thread. Check the bound ID on the audio
            // worker so a slow session enumeration cannot block the window.
            if (_disposed) return;
            Interlocked.Exchange(ref _pendingRecall, new VolumeRecall(deviceId, volume));
            ScheduleVolumeApply(ApplyFlagRecall);
        }

        public float GameVolume
        {
            get => _gameVolume;
            set { _gameVolume = Math.Clamp(value, 0f, 1f); ScheduleVolumeApply(ApplyFlagSessions); }
        }
        public float MediaVolume
        {
            get => _mediaVolume;
            set { _mediaVolume = Math.Clamp(value, 0f, 1f); ScheduleVolumeApply(ApplyFlagSessions); }
        }
        public float ChatVolume
        {
            get => _chatVolume;
            set { _chatVolume = Math.Clamp(value, 0f, 1f); ScheduleVolumeApply(ApplyFlagSessions); }
        }
        public float MicVolume
        {
            get => _micVolume;
            set { _micVolume = Math.Clamp(value, 0f, 1f); ScheduleVolumeApply(ApplyFlagCapture); }
        }

        public bool MasterMuted
        {
            get => _masterMuted;
            set
            {
                _masterMuted = value;
                ScheduleVolumeApply(ApplyFlagMaster | ApplyFlagSessions);
            }
        }
        public bool GameMuted
        {
            get => _gameMuted;
            set { _gameMuted = value; ScheduleVolumeApply(ApplyFlagSessions); }
        }
        public bool MediaMuted
        {
            get => _mediaMuted;
            set { _mediaMuted = value; ScheduleVolumeApply(ApplyFlagSessions); }
        }
        public bool ChatMuted
        {
            get => _chatMuted;
            set { _chatMuted = value; ScheduleVolumeApply(ApplyFlagSessions); }
        }
        public bool MicMuted
        {
            get => _micMuted;
            set { _micMuted = value; ScheduleVolumeApply(ApplyFlagCapture); }
        }

        public float ChatMixBalance
        {
            get => _chatMixBalance;
            set { _chatMixBalance = Math.Clamp(value, -1f, 1f); ScheduleVolumeApply(ApplyFlagSessions); }
        }

        public float MasterPeak { get; private set; }
        public float GamePeak { get; private set; }
        public float MediaPeak { get; private set; }
        public float ChatPeak { get; private set; }
        public float MicPeak { get; private set; }

        public WasapiSessionMixer(IConfigService configService, IAudioRoutingService? routingService = null,
            Func<IReadOnlySet<string>?>? onlinePlaybackIds = null)
        {
            _configService = configService;
            _routingService = routingService;
            _onlinePlaybackIds = onlinePlaybackIds;
            _onSessionCreatedHandler = (_, _) => ScheduleSessionRefresh();

            lock (_configService.SyncRoot)
            {
                _configService.Config.AppChannelAssignments.Remove("audiodg");
                _configService.Config.AppChannelAssignments.Remove("audiodg.exe");
            }

            LoadDefaultCategories();
        }

        private void LoadDefaultCategories()
        {
            static void ReadNames(JsonElement parent, string key, HashSet<string> destination)
            {
                if (!parent.TryGetProperty(key, out var names) || names.ValueKind != JsonValueKind.Array) return;
                foreach (var item in names.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.String &&
                        AudioPolicyConfigInterop.NormalizeProcessName(item.GetString()) is { } name)
                        destination.Add(name);
            }

            try
            {
                string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Resources", "default_app_categories.json");
                if (File.Exists(path))
                {
                    string json = File.ReadAllText(path);
                    using var doc = JsonDocument.Parse(json);
                    if (doc.RootElement.TryGetProperty("categories", out var cats) && cats.ValueKind == JsonValueKind.Object)
                    {
                        ReadNames(cats, "chat", _defaultChatProcesses);
                        ReadNames(cats, "media", _defaultMediaProcesses);
                    }
                    ReadNames(doc.RootElement, "exclusions", _excludedProcesses);
                }
            }
            catch { }

            _defaultChatProcesses.UnionWith(["Discord", "TeamSpeak3", "ts3client_win64", "Zoom", "Teams", "ms-teams", "Slack", "Skype", "Mumble", "Ventrilo"]);
            _defaultMediaProcesses.UnionWith(["Spotify", "vlc", "wmplayer", "musicbee", "foobar2000", "tidal", "deezer", "aimp", "plexamp", "audacity"]);
            _excludedProcesses.UnionWith(["audiodg", "novasonics", "steelseriessonar"]);
        }

        public void Initialize()
        {
            lock (_sessionLock)
            {
                if (_disposed || _sessionRefreshTimer != null) return;
                try
                {
                    // Initialize on the calling MTA thread.
                    _enumerator = new MMDeviceEnumerator();
                    _notificationClient = _enumerator.CreateNotificationClient(useSynchronizationContext: false);
                    _notificationClient.DefaultDeviceChanged += OnDefaultDeviceChanged;
                }
                catch (Exception ex)
                {
                    App.LogCrash("WasapiSessionMixer.Initialize", ex);
                }

                _sessionEventDebounceTimer = new System.Threading.Timer(_ =>
                    RefreshSessions((RefreshTargets)Interlocked.Exchange(ref _pendingRefreshTargets, 0)));
                lock (_pollingLock)
                {
                    _peakTimer = new System.Threading.Timer(OnPeakTimer);
                    _sessionRefreshTimer = new System.Threading.Timer(_ => RefreshSessions());
                    UpdatePollingIntervals();
                }
            }
            RefreshSessions();
        }

        private void UpdatePollingIntervals()
        {
            _peakTimer?.Change(_isActive ? 0 : Timeout.Infinite, _isActive ? PeakPollIntervalMs : Timeout.Infinite);
            int refresh = _isActive ? ActiveSessionRefreshIntervalMs : InactiveSessionRefreshIntervalMs;
            _sessionRefreshTimer?.Change(refresh, refresh);
        }

        private void ScheduleSessionRefresh(RefreshTargets targets = RefreshTargets.All)
        {
            if (_disposed || targets == RefreshTargets.None) return;
            Interlocked.Or(ref _pendingRefreshTargets, (int)targets);
            try { _sessionEventDebounceTimer?.Change(150, Timeout.Infinite); } catch { }
        }

        private void ScheduleVolumeApply(int flags)
        {
            if (_disposed) return;
            Interlocked.Or(ref _pendingApplyFlags, flags);
            if (Interlocked.CompareExchange(ref _isApplyingVolumes, 1, 0) == 0)
            {
                Task.Run(DrainVolumeApplyLoop);
            }
        }

        private void DrainVolumeApplyLoop()
        {
            try
            {
                while (!_disposed)
                {
                    int flags = Interlocked.Exchange(ref _pendingApplyFlags, 0);
                    if (flags == 0) break;

                    if ((flags & (ApplyFlagMaster | ApplyFlagRecall)) != 0) ApplyMasterEndpointVolume(flags);
                    if ((flags & ApplyFlagCapture) != 0) ApplyCaptureVolume();
                    if ((flags & ApplyFlagSessions) != 0) ApplyVolumes();
                }
            }
            finally
            {
                Interlocked.Exchange(ref _isApplyingVolumes, 0);
                if (!_disposed && Volatile.Read(ref _pendingApplyFlags) != 0 &&
                    Interlocked.CompareExchange(ref _isApplyingVolumes, 1, 0) == 0)
                {
                    Task.Run(DrainVolumeApplyLoop);
                }
            }
        }

        private void OnPeakTimer(object? state)
        {
            if (_disposed || !_isActive) return;
            if (Interlocked.CompareExchange(ref _isPeakPolling, 1, 0) != 0) return;
            try
            {
                PollPeaks();
            }
            finally
            {
                Interlocked.Exchange(ref _isPeakPolling, 0);
            }
        }

        public void RefreshSessions() => RefreshSessions(RefreshTargets.All);

        private void RefreshSessions(RefreshTargets targets)
        {
            if (_disposed || targets == RefreshTargets.None) return;
            // Rebind, import, timers and COM notifications can all request a refresh.
            // Never reconcile two snapshots against the same set of owned COM sessions.
            if (Interlocked.CompareExchange(ref _isRefreshingSessions, 1, 0) != 0)
            {
                ScheduleSessionRefresh(targets);
                return;
            }
            try
            {
                RefreshSessionsCore(targets);
            }
            finally
            {
                Interlocked.Exchange(ref _isRefreshingSessions, 0);
            }
        }

        internal static bool TryGetRememberedVolumeForSwitch(
            IConfigService configService,
            string? previousDeviceId,
            string? newDeviceId,
            string? newDeviceName,
            out float rememberedVolume)
        {
            rememberedVolume = 0f;
            if (string.IsNullOrEmpty(previousDeviceId) ||
                string.IsNullOrEmpty(newDeviceId) ||
                string.Equals(previousDeviceId, newDeviceId, StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(newDeviceName))
            {
                return false;
            }

            lock (configService.SyncRoot)
            {
                return configService.Config.TryGetRememberedDeviceVolume(newDeviceName, out rememberedVolume);
            }
        }

        internal static bool RecordDeviceMasterVolume(IConfigService configService, string? deviceName, float volume)
        {
            if (string.IsNullOrWhiteSpace(deviceName)) return false;
            bool changed;
            lock (configService.SyncRoot)
            {
                changed = configService.Config.SetRememberedDeviceVolume(deviceName, volume);
            }
            if (changed)
            {
                configService.Save();
            }
            return changed;
        }

        // Transfer ownership under _sessionLock. Unregistering COM callbacks and
        // releasing the old devices must happen after the lock is released.
        private Action DetachRenderLocked()
        {
            List<MMDevice> retiredRenderDevices = [];
            var render = _defaultRenderDevice;
            var volumeHandler = _onVolumeChanged;
            foreach (var device in _cachedRenderDevices.Values)
                if (!ReferenceEquals(device, render)) retiredRenderDevices.Add(device);
            _cachedRenderDevices.Clear();
            if (render != null) retiredRenderDevices.Add(render);
            _defaultRenderDevice = null;
            _defaultRenderMeter = null;
            _defaultRenderDeviceId = _defaultRenderDeviceName = string.Empty;
            _onVolumeChanged = null;
            _endpointEpoch++;

            return () =>
            {
                if (render != null && volumeHandler != null)
                    try { render.AudioEndpointVolume.OnVolumeNotification -= volumeHandler; } catch { }
                ReleaseRenderDevices(retiredRenderDevices);
            };
        }

        private void ReleaseRenderDevices(List<MMDevice> devices)
        {
            foreach (var device in devices)
            {
                try { device.AudioSessionManager.OnSessionCreated -= _onSessionCreatedHandler; } catch { }
                try { device.Dispose(); } catch { }
            }
        }

        // Only the serialized refresh pass changes the binding. A render change
        // must not reopen the microphone or reapply its volume and mute settings.
        private void RefreshRenderEndpoint(MMDeviceEnumerator enumerator)
        {
            var next = CoreAudioHelper.GetDefaultRenderEndpoint(enumerator);
            try
            {
                string id = next?.ID ?? string.Empty;
                (float volume, bool muted)? snapshot = null;
                Action release;
                lock (_sessionLock)
                {
                    string previous = _defaultRenderDeviceId;
                    if (_disposed || (!_renderInvalidated && string.Equals(previous, id, StringComparison.OrdinalIgnoreCase))) return;
                    release = DetachRenderLocked();
                    _renderInvalidated = false;

                    if (next != null)
                    {
                        var render = _defaultRenderDevice = next;
                        next = null; // ownership transferred to the mixer
                        _defaultRenderDeviceId = id;
                        _defaultRenderMeter = TryGetActiveMeter(render);
                        try { _defaultRenderDeviceName = DeviceSwitchService.NormalizeDeviceName(render.FriendlyName); } catch { }
                        try { render.AudioSessionManager.OnSessionCreated += _onSessionCreatedHandler; } catch { }

                        try
                        {
                            var endpoint = render.AudioEndpointVolume;
                            if (TryGetRememberedVolumeForSwitch(_configService, previous, id, _defaultRenderDeviceName, out float volume))
                            {
                                _isUpdatingFromInternal = true;
                                try
                                {
                                    _lastInternalVolumeUpdateMs = Environment.TickCount64;
                                    endpoint.MasterVolumeLevelScalar = volume;
                                }
                                finally { _isUpdatingFromInternal = false; }
                            }
                            else volume = endpoint.MasterVolumeLevelScalar;
                            _masterMuted = endpoint.Mute;
                            _masterVolume = volume;
                            snapshot = (volume, _masterMuted);
                        }
                        catch { }

                        long epoch = _endpointEpoch;
                        _onVolumeChanged = data => OnVolumeChanged(data, epoch);
                        try { render.AudioEndpointVolume.OnVolumeNotification += _onVolumeChanged; } catch { }
                    }
                }
                Task.Run(release);
                if (!_disposed && snapshot.HasValue) MasterVolumeExternalChanged?.Invoke(this, snapshot.Value);
            }
            finally { next?.Dispose(); }
        }

        private void RefreshCaptureEndpoint(MMDeviceEnumerator enumerator)
        {
            var next = CoreAudioHelper.GetDefaultCaptureEndpoint(enumerator);
            try
            {
                string id = next?.ID ?? string.Empty;
                lock (_sessionLock)
                {
                    if (_disposed || string.Equals(id, _defaultCaptureDeviceId, StringComparison.OrdinalIgnoreCase)) return;
                    (_defaultCaptureDevice, next) = (next, _defaultCaptureDevice);
                    _defaultCaptureDeviceId = id;
                    _defaultCaptureMeter = TryGetActiveMeter(_defaultCaptureDevice);
                    ApplyCaptureVolume();
                }
            }
            finally { next?.Dispose(); }
        }

        private void UpdateCachedRenderDevicesLocked(List<MMDevice> devicesToDispose)
        {
            try
            {
                ChannelRoutes routes;
                lock (_configService.SyncRoot) routes = new(_configService.Config);
                var neededIds = routes.RenderIds(_defaultRenderDeviceId, _onlinePlaybackIds?.Invoke());

                foreach (var id in _cachedRenderDevices.Keys)
                {
                    if (!neededIds.Contains(id) && _cachedRenderDevices.Remove(id, out var dev) &&
                        !string.Equals(id, _defaultRenderDeviceId, StringComparison.OrdinalIgnoreCase))
                        devicesToDispose.Add(dev);
                }

                foreach (var id in neededIds)
                {
                    if (!_cachedRenderDevices.ContainsKey(id))
                    {
                        if (!string.IsNullOrEmpty(_defaultRenderDeviceId) &&
                            string.Equals(_defaultRenderDeviceId, id, StringComparison.OrdinalIgnoreCase) &&
                            _defaultRenderDevice != null)
                        {
                            _cachedRenderDevices[id] = _defaultRenderDevice;
                        }
                        else
                        {
                            MMDevice? dev = null;
                            try
                            {
                                dev = _enumerator?.GetDevice(id);
                                if (dev != null && dev.State == DeviceState.Active)
                                {
                                    dev.AudioSessionManager.OnSessionCreated += _onSessionCreatedHandler;
                                    _cachedRenderDevices[id] = dev;
                                    dev = null; // ownership transferred to the cache
                                }
                            }
                            catch { }
                            finally { if (dev != null) devicesToDispose.Add(dev); }
                        }
                    }
                }
            }
            catch { }
        }

        private void OnVolumeChanged(AudioVolumeNotificationData data, long epoch)
        {
            if (_disposed || _isUpdatingFromInternal) return;

            float newVol = data.MasterVolume;
            bool newMute = data.Muted;
            string? changedDevice;
            lock (_sessionLock)
            {
                // The old endpoint may still fire notifications before asynchronous unsubscribe.
                if (_disposed || epoch != _endpointEpoch) return;
                float difference = Math.Abs(_masterVolume - newVol);
                bool muteChanged = _masterMuted != newMute;
                if (!muteChanged && (difference <= 0.002f || (difference < 0.005f &&
                    Environment.TickCount64 - _lastInternalVolumeUpdateMs < 150))) return;
                changedDevice = difference > 0.002f ? _defaultRenderDeviceName : null;
                _masterVolume = newVol;
                _masterMuted = newMute;
                if (muteChanged) ScheduleVolumeApply(ApplyFlagSessions);
            }
            if (changedDevice != null) RecordDeviceMasterVolume(_configService, changedDevice, newVol);
            if (!_disposed && epoch == Interlocked.Read(ref _endpointEpoch))
                MasterVolumeExternalChanged?.Invoke(this, (newVol, newMute));
        }

        private ProcessMetadata GetOrCreateProcessMetadata(Process proc, string procName)
        {
            if (_processMetadataCache.TryGetValue(procName, out var cached))
            {
                return cached;
            }

            // Perform disk I/O (FileVersionInfo + ExtractAssociatedIcon) OUTSIDE _sessionLock
            string friendly = ResolveProcessDisplayName(proc, procName);
            BitmapSource? extractedIcon = null;

            try
            {
                string? exePath = null;
                try { exePath = proc.MainModule?.FileName; } catch { }

                if (!string.IsNullOrEmpty(exePath) && File.Exists(exePath))
                {
                    // System.Drawing.Icon owns its HICON handle and destroys it cleanly on Dispose() — never double-free via DestroyIcon!
                    using var sysIcon = Icon.ExtractAssociatedIcon(exePath);
                    if (sysIcon != null)
                    {
                        var iconBmp = Imaging.CreateBitmapSourceFromHIcon(
                            sysIcon.Handle,
                            Int32Rect.Empty,
                            BitmapSizeOptions.FromWidthAndHeight(32, 32));
                        iconBmp.Freeze();
                        extractedIcon = iconBmp;
                    }
                }
            }
            catch { }

            var created = new ProcessMetadata(friendly, extractedIcon);
            _processMetadataCache[procName] = created;
            return created;
        }

        private readonly struct PendingSessionCandidate
        {
            public string SessionKey { get; init; }
            public AudioSessionControl? Session { get; init; }
            public TrackedSession? Existing { get; init; }
            public int ProcessId { get; init; }
            public bool IsSystemSounds { get; init; }
            public bool IsActive { get; init; }
        }

        // Called only by the serialized refresh pass, outside _sessionLock. Reused
        // sessions retain their COM wrappers, process metadata and event client.
        private TrackedSession? ResolveSession(PendingSessionCandidate candidate, long epoch,
            Dictionary<string, string> assignments, HashSet<string> seenInactive, long now)
        {
            var existing = candidate.Existing;
            using var process = existing == null && !candidate.IsSystemSounds
                ? Process.GetProcessById(candidate.ProcessId) : null;
            if (process != null)
            {
                try { if (process.HasExited) return null; }
                catch (Win32Exception) { /* Elevated apps can deny the exit check. */ }
            }

            string name = existing?.ProcessName ?? process?.ProcessName ?? "SystemSounds";
            if (!candidate.IsSystemSounds)
            {
                if (string.IsNullOrWhiteSpace(name) || _excludedProcesses.Contains(name)) return null;
                if (candidate.IsActive)
                {
                    _inactiveSinceTracker.Remove(name);
                }
                else if (!assignments.ContainsKey(name))
                {
                    if (_transientProcesses.Contains(name)) return null;
                    seenInactive.Add(name);
                    if (!_inactiveSinceTracker.TryGetValue(name, out var since))
                        _inactiveSinceTracker[name] = now;
                    else if (now - since > 30_000)
                        return null;
                }
            }

            if (existing != null) return existing;
            var session = candidate.Session!;
            var metadata = process == null ? null : GetOrCreateProcessMetadata(process, name);
            var tracked = new TrackedSession
            {
                SessionKey = candidate.SessionKey,
                EndpointEpoch = epoch,
                ProcessId = candidate.ProcessId,
                ProcessName = name,
                DisplayName = metadata?.FriendlyName ?? "System Sounds & Notifications",
                Icon = metadata?.Icon,
                IsSystemSounds = candidate.IsSystemSounds,
                IsActive = candidate.IsActive,
                Session = session,
                Meter = session.AudioMeterInformation,
                Volume = session.SimpleAudioVolume
            };
            tracked.EventClient = new SessionEventClient(this, tracked);
            try { session.RegisterEventClient(tracked.EventClient); } catch { }
            return tracked;
        }

        private void PublishSessionSnapshotToUi(List<SessionUiEntry> snapshot)
        {
            Application.Current?.Dispatcher?.BeginInvoke(() =>
            {
                if (_disposed || !ReferenceEquals(snapshot, _lastPublishedUiSnapshot)) return;
                var previous = ActiveSessions.ToDictionary(a => a.ProcessName, StringComparer.OrdinalIgnoreCase);
                foreach (var kv in snapshot)
                {
                    if (!previous.Remove(kv.ProcessName, out var existing))
                    {
                        ActiveSessions.Add(new AppSessionModel
                        {
                            ProcessId = kv.ProcessId,
                            ProcessName = kv.ProcessName,
                            DisplayName = kv.DisplayName,
                            Icon = kv.Icon,
                            Channel = kv.Channel
                        });
                    }
                    else
                    {
                        existing.ProcessId = kv.ProcessId;
                        existing.DisplayName = kv.DisplayName;
                        existing.Channel = kv.Channel;
                        if (kv.Icon != null) existing.Icon = kv.Icon;
                    }
                }
                foreach (var removed in previous.Values) ActiveSessions.Remove(removed);

                SessionsRefreshed?.Invoke(this, EventArgs.Empty);
            });
        }

        private void FlushPendingUiSnapshotIfNeeded()
        {
            List<SessionUiEntry>? snapshotToPublish = null;
            lock (_sessionLock)
            {
                if (_disposed || !_isActive) return;
                bool snapshotChanged = !AreSessionSnapshotsEquivalent(_lastPublishedUiSnapshot, _latestSessionSnapshot);
                if (ShouldDispatchUiSnapshot(_isActive, snapshotChanged, _uiSyncPending))
                {
                    _lastPublishedUiSnapshot = _latestSessionSnapshot;
                    _uiSyncPending = false;
                    snapshotToPublish = _latestSessionSnapshot;
                }
            }

            if (snapshotToPublish != null)
            {
                PublishSessionSnapshotToUi(snapshotToPublish);
            }
        }

        private void RefreshSessionsCore(RefreshTargets targets)
        {
            if (_disposed) return;
            var enumerator = _enumerator;
            if (enumerator == null) return;

            try
            {
                if ((targets & RefreshTargets.Capture) != 0)
                    try { RefreshCaptureEndpoint(enumerator); } catch { }
                // Changing the input alone must not enumerate or rewrite playback sessions.
                if ((targets & RefreshTargets.Render) == 0) return;
                try { RefreshRenderEndpoint(enumerator); } catch { }

                // Phase 1: Briefly hold _sessionLock to enumerate sessions and match live tracked sessions by stable identity
                var candidates = new List<PendingSessionCandidate>();
                var invalidatedDevices = new List<MMDevice>();
                long currentEpoch;
                int assignmentRevision;

                lock (_sessionLock)
                {
                    if (_disposed) return;
                    UpdateCachedRenderDevicesLocked(invalidatedDevices);

                    // Lazily heal cached endpoint meters if a prior PollPeaks error invalidated them
                    if (_defaultRenderMeter == null && _defaultRenderDevice != null)
                    {
                        _defaultRenderMeter = TryGetActiveMeter(_defaultRenderDevice);
                    }
                    if (_defaultCaptureMeter == null && _defaultCaptureDevice != null)
                    {
                        _defaultCaptureMeter = TryGetActiveMeter(_defaultCaptureDevice);
                    }

                    // Reconcile an empty snapshot too: unplugging the last output must
                    // retire its session callbacks and remove the app rows from the UI.
                    currentEpoch = _endpointEpoch;
                    assignmentRevision = _assignmentRevision;
                    var seenKeysInPass = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                    foreach (var kvp in _cachedRenderDevices)
                    {
                        var dev = kvp.Value;
                        try
                        {
                            if (!ReferenceEquals(dev, _defaultRenderDevice) && dev.State != DeviceState.Active)
                            {
                                _cachedRenderDevices.Remove(kvp.Key);
                                invalidatedDevices.Add(dev);
                                continue;
                            }
                            dev.AudioSessionManager.RefreshSessions();
                            var sessions = dev.AudioSessionManager.Sessions;

                            for (int i = 0; i < sessions.Count; i++)
                            {
                                AudioSessionControl? s = null;
                                bool keep = false;
                                try
                                {
                                    s = sessions[i];
                                    var state = s.State;
                                    if (state == AudioSessionState.AudioSessionStateExpired)
                                    {
                                        continue;
                                    }

                                    bool isSys = s.IsSystemSoundsSession;
                                    int pid = isSys ? 0 : (int)s.GetProcessID;
                                    if (!isSys && pid == 0)
                                    {
                                        continue;
                                    }

                                    string? instanceId = TryGetSessionInstanceIdentifier(s);
                                    string baseKey = BuildSessionKey(kvp.Key, instanceId, isSys, pid, i);
                                    string sessionKey = EnsureUniqueSessionKey(baseKey, seenKeysInPass);
                                    bool isActive = (state == AudioSessionState.AudioSessionStateActive);

                                    bool reuse = _trackedSessionsByKey.TryGetValue(sessionKey, out var existingTracked) &&
                                        CanReuseSessionIdentity(
                                            existingTracked.EndpointEpoch,
                                            existingTracked.ProcessId,
                                            existingTracked.IsSystemSounds,
                                            currentEpoch,
                                            pid,
                                            isSys);

                                    candidates.Add(new PendingSessionCandidate
                                    {
                                        SessionKey = sessionKey,
                                        Session = reuse ? null : s,
                                        Existing = reuse ? existingTracked : null,
                                        ProcessId = pid,
                                        IsSystemSounds = isSys,
                                        IsActive = isActive
                                    });
                                    keep = !reuse;
                                }
                                catch { }
                                finally
                                {
                                    if (!keep && s != null)
                                    {
                                        DisposeSessionControlSafe(s);
                                    }
                                }
                            }
                        }
                        catch
                        {
                            _cachedRenderDevices.Remove(kvp.Key);
                            if (!string.Equals(kvp.Key, _defaultRenderDeviceId, StringComparison.OrdinalIgnoreCase))
                            {
                                invalidatedDevices.Add(dev);
                            }
                            else _renderInvalidated = true; // Reopen a failed session manager even if the device ID did not change.
                        }
                    }
                }

                if (invalidatedDevices.Count > 0) Task.Run(() => ReleaseRenderDevices(invalidatedDevices));

                // Phase 2: Reconcile kept sessions without redundant Process.GetProcessById calls and resolve only brand-new sessions OUTSIDE _sessionLock
                Dictionary<string, string> assignmentsSnapshot;
                lock (_configService.SyncRoot)
                {
                    var cfg = _configService.Config;
                    assignmentsSnapshot = new Dictionary<string, string>(cfg.AppChannelAssignments, StringComparer.OrdinalIgnoreCase);
                }

                var currentModels = new Dictionary<string, SessionUiEntry>(StringComparer.OrdinalIgnoreCase);
                var reconciledTracked = new List<TrackedSession>(candidates.Count);
                var newlyCreatedTracked = new List<TrackedSession>();
                var seenInactiveNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                long now = Environment.TickCount64;

                foreach (var c in candidates)
                {
                    TrackedSession? tracked = null;
                    try
                    {
                        tracked = ResolveSession(c, currentEpoch, assignmentsSnapshot, seenInactiveNames, now);
                    }
                    catch { /* The process or audio session exited during discovery. */ }
                    if (tracked == null)
                    {
                        DisposeSessionControlSafe(c.Session);
                        continue;
                    }

                    if (c.Existing == null) newlyCreatedTracked.Add(tracked);
                    else tracked.IsActive = c.IsActive;
                    reconciledTracked.Add(tracked);

                    string name = tracked.ProcessName;
                    var channel = DetermineChannelForProcess(name, assignmentsSnapshot);
                    if (!currentModels.TryGetValue(name, out var entry) || c.IsActive)
                    {
                        currentModels[name] = new SessionUiEntry(name, c.ProcessId, tracked.DisplayName,
                            channel, entry?.Icon ?? tracked.Icon);
                    }
                }

                foreach (string key in _inactiveSinceTracker.Keys)
                    if (!seenInactiveNames.Contains(key)) _inactiveSinceTracker.Remove(key);
                foreach (string key in _processMetadataCache.Keys)
                    if (!currentModels.ContainsKey(key)) _processMetadataCache.Remove(key);

                // Phase 3: Incrementally commit reconciled sessions and dispose ONLY removed/expired ones
                List<TrackedSession> sessionsToDispose;
                List<SessionUiEntry>? snapshotToPublish = null;
                bool epochStale = false;

                lock (_sessionLock)
                {
                    if (_disposed || _endpointEpoch != currentEpoch || _assignmentRevision != assignmentRevision)
                    {
                        // A rebind, user assignment or shutdown superseded this pass.
                        sessionsToDispose = newlyCreatedTracked;
                        epochStale = true;
                        ScheduleSessionRefresh();
                    }
                    else
                    {
                        // Candidates have unique keys and reuse exact tracked references.
                        // The common unchanged pass needs no index rebuild.
                        if (newlyCreatedTracked.Count == 0 && reconciledTracked.Count == _trackedSessions.Count)
                        {
                            sessionsToDispose = [];
                        }
                        else
                        {
                            sessionsToDispose = ReconcileByKey(_trackedSessionsByKey, _trackedSessions,
                                reconciledTracked, static t => t.SessionKey);
                        }
                        foreach (var t in _trackedSessions)
                            t.Channel = currentModels[t.ProcessName].Channel;
                        QueueSessionRoutesLocked();

                        var snapshot = currentModels.Values.ToList();
                        _latestSessionSnapshot = snapshot;
                        bool snapshotChanged = !AreSessionSnapshotsEquivalent(_lastPublishedUiSnapshot, snapshot);
                        if (ShouldDispatchUiSnapshot(_isActive, snapshotChanged, _uiSyncPending))
                        {
                            _lastPublishedUiSnapshot = snapshot;
                            _uiSyncPending = false;
                            snapshotToPublish = snapshot;
                        }
                        else if (!_isActive)
                        {
                            _uiSyncPending = snapshotChanged;
                        }
                    }
                }

                if (sessionsToDispose.Count > 0)
                {
                    Task.Run(() =>
                    {
                        foreach (var old in sessionsToDispose)
                        {
                            try { old.Dispose(); } catch { }
                        }
                    });
                }

                if (_disposed || epochStale) return;

                if (snapshotToPublish != null)
                {
                    PublishSessionSnapshotToUi(snapshotToPublish);
                }

                ApplyVolumes();
            }
            catch (Exception ex) { App.LogCrash("WasapiSessionMixer.RefreshSessions", ex); }
        }

        private static string ResolveProcessDisplayName(Process proc, string procName)
        {
            if (_friendlyProcessNames.TryGetValue(procName, out var friendly))
            {
                return friendly;
            }

            string? exePath = null;
            try { exePath = proc.MainModule?.FileName; } catch { }

            if (!string.IsNullOrEmpty(exePath) && File.Exists(exePath))
            {
                try
                {
                    var vi = FileVersionInfo.GetVersionInfo(exePath);
                    if (!string.IsNullOrWhiteSpace(vi.FileDescription) &&
                        !vi.FileDescription.Contains('\\') &&
                        !vi.FileDescription.Contains('/') &&
                        !vi.FileDescription.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    {
                        return vi.FileDescription.Trim();
                    }
                }
                catch { }
            }

            try
            {
                string? title = proc.MainWindowTitle;
                if (!string.IsNullOrWhiteSpace(title) &&
                    !title.Contains('\\') &&
                    !title.Contains('/') &&
                    !title.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
                    !title.StartsWith('@'))
                {
                    return title.Trim();
                }
            }
            catch { }

            if (procName.Length > 0)
            {
                return char.ToUpper(procName[0], CultureInfo.InvariantCulture) + (procName.Length > 1 ? procName.Substring(1) : string.Empty);
            }

            return procName;
        }

        private AppChannel DetermineChannelForProcess(string processName, Dictionary<string, string> assignments)
        {
            if (assignments.TryGetValue(processName, out string? saved))
            {
                if (string.Equals(saved, "chat", StringComparison.OrdinalIgnoreCase))
                    return AppChannel.Chat;
                if (string.Equals(saved, "media", StringComparison.OrdinalIgnoreCase))
                    return AppChannel.Media;
                if (string.Equals(saved, "game", StringComparison.OrdinalIgnoreCase))
                    return AppChannel.Game;
                if (string.Equals(saved, "master", StringComparison.OrdinalIgnoreCase))
                    return AppChannel.Master;
            }

            if (_defaultChatProcesses.Contains(processName))
                return AppChannel.Chat;

            if (_defaultMediaProcesses.Contains(processName))
                return AppChannel.Media;

            return AppChannel.Game;
        }

        // Snapshot under SyncRoot. A disconnected split output temporarily follows
        // the live master; its configured ID stays available for reconnection.
        internal readonly record struct ChannelRoutes(bool Linked, string? Master, string? Game, string? Media, string? Chat)
        {
            internal ChannelRoutes(NovaSonicsConfig cfg) : this(cfg.UseSameDeviceOnAllChannels,
                cfg.MasterDeviceId, cfg.GameDeviceId, cfg.MediaDeviceId, cfg.ChatDeviceId) { }

            internal HashSet<string> RenderIds(string liveMaster, IReadOnlySet<string>? online)
            {
                var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (!string.IsNullOrEmpty(liveMaster)) ids.Add(liveMaster);
                // A powered-off receiver still reports DeviceState.Active to WASAPI.
                void Add(string? id)
                {
                    if (!string.IsNullOrWhiteSpace(id) && (online == null || online.Contains(id))) ids.Add(id);
                }
                if (!Linked) { Add(Game); Add(Media); Add(Chat); }
                return ids;
            }

            internal string? Resolve(AppChannel channel, ICollection<string>? active, string? liveMaster)
            {
                if (Linked) return null;
                string? id = channel switch
                {
                    AppChannel.Media => Media,
                    AppChannel.Chat => Chat,
                    AppChannel.Game => Game,
                    _ => liveMaster ?? Master
                };
                return active == null || (!string.IsNullOrEmpty(id) && active.Contains(id)) ? id : liveMaster;
            }
        }

        // Windows routes processes. Replacing a session for the same PID must not
        // cause an endless sequence of route changes and new audio sessions.
        internal sealed class ProcessRouteCache
        {
            private readonly Dictionary<int, (string Name, string? Device, int Pass)> _entries = [];
            private int _pass;
            private (long Endpoint, int Reset) _binding;

            internal void BeginPass(long endpoint, int reset)
            {
                if (_binding != (endpoint, reset)) _entries.Clear();
                _binding = (endpoint, reset);
                _pass++;
            }

            internal bool Update(int pid, string name, string? device)
            {
                bool changed = !_entries.TryGetValue(pid, out var old) ||
                    !string.Equals(old.Name, name, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(old.Device, device, StringComparison.OrdinalIgnoreCase);
                _entries[pid] = (name, device, _pass);
                return changed;
            }

            internal void EndPass()
            {
                foreach (var (pid, entry) in _entries)
                    if (entry.Pass != _pass) _entries.Remove(pid);
            }
        }

        private void QueueSessionRoutesLocked()
        {
            if (_routingService == null) return;
            _routes.BeginPass(_endpointEpoch, _routingService.ResetVersion);
            // Read the current link mode immediately before enqueueing. A preference
            // change must not leave stale split routes behind a global reset in the FIFO.
            lock (_configService.SyncRoot)
            {
                var routes = new ChannelRoutes(_configService.Config);
                if (!routes.Linked)
                {
                    HashSet<string>? routed = null;
                    foreach (var t in _trackedSessions)
                    {
                        if (t.IsSystemSounds) continue;
                        var target = routes.Resolve(t.Channel, _cachedRenderDevices.Keys, _defaultRenderDeviceId);
                        if (_routes.Update(t.ProcessId, t.ProcessName, target) &&
                            (routed ??= new(StringComparer.OrdinalIgnoreCase)).Add(t.ProcessName))
                            _routingService.RouteAppToDevice(t.ProcessName, target);
                    }
                }
            }
            _routes.EndPass();
        }

        public void SetAppChannel(AppSessionModel app, AppChannel channel)
        {
            app.Channel = channel;

            ChannelRoutes routes;

            lock (_configService.SyncRoot)
            {
                var cfg = _configService.Config;
                cfg.AppChannelAssignments[app.ProcessName] = channel switch
                {
                    AppChannel.Chat => "chat",
                    AppChannel.Media => "media",
                    AppChannel.Game => "game",
                    _ => "master"
                };

                routes = new(cfg);
            }

            _configService.Save();

            // Immediately update tracked session channels and cached UI snapshots under _sessionLock
            lock (_sessionLock)
            {
                string? targetDeviceId = _enumerator == null
                    ? routes.Resolve(channel, null, null)
                    : routes.Resolve(channel, _cachedRenderDevices.Keys, _defaultRenderDeviceId);
                for (int i = 0; i < _trackedSessions.Count; i++)
                {
                    if (string.Equals(_trackedSessions[i].ProcessName, app.ProcessName, StringComparison.OrdinalIgnoreCase))
                    {
                        _trackedSessions[i].Channel = channel;
                        _routes.Update(_trackedSessions[i].ProcessId, app.ProcessName, targetDeviceId);
                    }
                }

                _assignmentRevision++;
                UpdateSnapshotChannelLocked(_latestSessionSnapshot, app.ProcessName, channel);
                UpdateSnapshotChannelLocked(_lastPublishedUiSnapshot, app.ProcessName, channel);

                if (string.IsNullOrEmpty(targetDeviceId))
                    _routingService?.ResetAppToDefault(app.ProcessName);
                else
                    _routingService?.RouteAppToDevice(app.ProcessName, targetDeviceId);
            }

            ScheduleVolumeApply(ApplyFlagSessions);
        }

        private void ApplyCaptureVolume()
        {
            lock (_sessionLock)
            {
                if (_disposed || _defaultCaptureDevice == null) return;
                try
                {
                    _defaultCaptureDevice.AudioEndpointVolume.MasterVolumeLevelScalar = Math.Clamp(_micVolume, 0f, 1f);
                    _defaultCaptureDevice.AudioEndpointVolume.Mute = _micMuted;
                }
                catch { }
            }
        }

        private void ApplyMasterEndpointVolume(int flags)
        {
            lock (_sessionLock)
            {
                var recall = Interlocked.Exchange(ref _pendingRecall, null);
                if (_disposed || _defaultRenderDevice == null) return;
                bool applyMaster = (flags & ApplyFlagMaster) != 0;
                if (recall != null && string.Equals(recall.DeviceId, _defaultRenderDeviceId, StringComparison.OrdinalIgnoreCase)
                    && Math.Abs(_masterVolume - recall.Volume) > 0.001f)
                    _masterVolume = Math.Clamp(recall.Volume, 0f, 1f);
                else if (!applyMaster) return; // RefreshRenderEndpoint restores a newly bound output.
                try
                {
                    _isUpdatingFromInternal = true;
                    _lastInternalVolumeUpdateMs = Environment.TickCount64;
                    try
                    {
                        _defaultRenderDevice.AudioEndpointVolume.MasterVolumeLevelScalar = Math.Clamp(_masterVolume, 0f, 1f);
                        if (applyMaster) _defaultRenderDevice.AudioEndpointVolume.Mute = _masterMuted;
                    }
                    finally
                    {
                        _isUpdatingFromInternal = false;
                    }
                }
                catch { }
            }
        }

        internal readonly record struct SessionLevels(
            (float, bool) Game, (float, bool) Media, (float, bool) Chat, bool MasterMuted)
        {
            public (float Volume, bool Muted) For(AppChannel channel) => channel switch
            {
                AppChannel.Game => Game,
                AppChannel.Media => Media,
                AppChannel.Chat => Chat,
                _ => (1f, MasterMuted) // The endpoint already applies Master volume.
            };
        }

        internal SessionLevels GetSessionLevels()
        {
            float balance = _chatMixBalance;
            float game = Math.Min(1f, 1f - balance);
            float chat = Math.Min(1f, 1f + balance);
            bool masterMuted = _masterMuted;
            (float, bool) Level(float volume, bool muted, float attenuation) =>
                (muted ? 0f : Math.Clamp(volume * attenuation, 0f, 1f), muted || masterMuted);

            return new(Level(_gameVolume, _gameMuted, game), Level(_mediaVolume, _mediaMuted, game),
                Level(_chatVolume, _chatMuted, chat), masterMuted);
        }

        private void ApplyVolumes()
        {
            lock (_sessionLock)
            {
                if (_disposed || (_defaultRenderDevice == null && _cachedRenderDevices.Count == 0)) return;
                var levels = GetSessionLevels();
                foreach (var session in _trackedSessions)
                {
                    try
                    {
                        var (volume, muted) = levels.For(session.Channel);
                        if (Math.Abs(session.Volume.Volume - volume) > 0.001f) session.Volume.Volume = volume;
                        if (session.Volume.Mute != muted) session.Volume.Mute = muted;
                    }
                    catch { /* The session can disappear between enumeration and this write. */ }
                }
            }
        }

        private static void UpdateSnapshotChannelLocked(List<SessionUiEntry> snapshot, string processName, AppChannel channel)
        {
            for (int i = 0; i < snapshot.Count; i++)
            {
                if (string.Equals(snapshot[i].ProcessName, processName, StringComparison.OrdinalIgnoreCase))
                {
                    snapshot[i] = snapshot[i] with { Channel = channel };
                }
            }
        }

        private void PollPeaks()
        {
            float masterPeak = 0f;
            float maxGamePeak = 0f;
            float maxMediaPeak = 0f;
            float maxChatPeak = 0f;
            float micPeak = 0f;

            lock (_sessionLock)
            {
                if (_disposed || !_isActive) return;

                var renderMeter = _defaultRenderMeter;
                if (renderMeter != null)
                {
                    try
                    {
                        masterPeak = renderMeter.MasterPeakValue;
                    }
                    catch
                    {
                        _defaultRenderMeter = null;
                    }
                }

                for (int i = 0; i < _trackedSessions.Count; i++)
                {
                    var track = _trackedSessions[i];
                    if (!ShouldPollSessionPeak(track.IsActive, track.Channel))
                    {
                        continue;
                    }

                    float peak = 0f;
                    try
                    {
                        peak = track.Meter.MasterPeakValue;
                    }
                    catch { }

                    if (track.Channel == AppChannel.Game && peak > maxGamePeak) maxGamePeak = peak;
                    else if (track.Channel == AppChannel.Media && peak > maxMediaPeak) maxMediaPeak = peak;
                    else if (track.Channel == AppChannel.Chat && peak > maxChatPeak) maxChatPeak = peak;
                }

                var captureMeter = _defaultCaptureMeter;
                if (captureMeter != null)
                {
                    try
                    {
                        micPeak = captureMeter.MasterPeakValue;
                    }
                    catch
                    {
                        _defaultCaptureMeter = null;
                    }
                }
                lock (_pollingLock)
                {
                    if (!_isActive) return;
                    MasterPeak = masterPeak;
                    GamePeak = maxGamePeak;
                    MediaPeak = maxMediaPeak;
                    ChatPeak = maxChatPeak;
                    MicPeak = micPeak;
                }
            }
        }

        public void SetActive(bool isActive)
        {
            // Tray and tab transitions must never wait for the COM session lock.
            lock (_pollingLock)
            {
                if (_disposed || _isActive == isActive) return;
                _isActive = isActive;
                UpdatePollingIntervals();
                if (!isActive) MasterPeak = GamePeak = MediaPeak = ChatPeak = MicPeak = 0;
            }

            if (isActive)
            {
                Task.Run(FlushPendingUiSnapshotIfNeeded);
                ScheduleSessionRefresh();
            }
        }

        public void Dispose()
        {
            lock (_sessionLock)
            {
                if (_disposed) return;
                _disposed = true;
            }
            if (_notificationClient != null)
            {
                try { _notificationClient.DefaultDeviceChanged -= OnDefaultDeviceChanged; } catch { }
                try { _notificationClient.Dispose(); } catch { }
                _notificationClient = null;
            }
            lock (_pollingLock)
            {
                _peakTimer?.Dispose();
                _sessionRefreshTimer?.Dispose();
            }
            try { _sessionEventDebounceTimer?.Dispose(); } catch { }

            List<TrackedSession> sessionsToDispose;
            Action release;
            MMDevice? capture;

            lock (_sessionLock)
            {
                sessionsToDispose = _trackedSessions.ToList();
                _trackedSessions.Clear();
                _trackedSessionsByKey.Clear();
                release = DetachRenderLocked();
                capture = _defaultCaptureDevice;
                _defaultCaptureDevice = null;
                _defaultCaptureMeter = null;
                _latestSessionSnapshot = new List<SessionUiEntry>();
                _lastPublishedUiSnapshot = new List<SessionUiEntry>();
                _uiSyncPending = false;
            }

            foreach (var t in sessionsToDispose)
            {
                try { t.Dispose(); } catch { }
            }

            release();
            try { capture?.Dispose(); } catch { }
            try { _enumerator?.Dispose(); } catch { }
            _enumerator = null;
            GC.SuppressFinalize(this);
        }

        #region MMDeviceNotificationClient Handler
        internal static RefreshTargets DefaultChangeTargets(DataFlow flow, Role role) => flow switch
        {
            DataFlow.Capture => RefreshTargets.Capture,
            DataFlow.Render when role is Role.Multimedia or Role.Console => RefreshTargets.Render,
            _ => RefreshTargets.None
        };

        private void OnDefaultDeviceChanged(object? sender, DefaultDeviceChangedEventArgs e) =>
            ScheduleSessionRefresh(DefaultChangeTargets(e.Flow, e.Role));
        #endregion
    }
}

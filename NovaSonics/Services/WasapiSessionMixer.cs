using System;
using System.Collections.Concurrent;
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

namespace NovaSonics.Services
{
    public class WasapiSessionMixer : IAudioMixerService, IDisposable
    {
        private sealed class SessionEventClient : IAudioSessionEventsHandler
        {
            private readonly WasapiSessionMixer _mixer;

            public SessionEventClient(WasapiSessionMixer mixer)
            {
                _mixer = mixer;
            }

            public void OnVolumeChanged(float volume, bool isMuted) { }
            public void OnDisplayNameChanged(string displayName) { }
            public void OnIconPathChanged(string iconPath) { }
            public void OnChannelVolumeChanged(uint channelCount, IntPtr newVolumes, uint channelIndex) { }
            public void OnGroupingParamChanged(ref Guid groupingId) { }

            public void OnStateChanged(AudioSessionState state)
            {
                if (state == AudioSessionState.AudioSessionStateActive)
                {
                    _mixer.ScheduleVolumeApply(master: false, capture: false, sessions: true);
                }
            }

            public void OnSessionDisconnected(AudioSessionDisconnectReason disconnectReason)
            {
                _mixer.ScheduleSessionRefresh();
            }
        }

        private sealed class TrackedSession : IDisposable
        {
            public int ProcessId { get; set; }
            public string ProcessName { get; set; } = string.Empty;
            public bool IsSystemSounds { get; set; }
            public AppChannel Channel { get; set; }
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
                try { Session.Dispose(); } catch { }
#pragma warning disable CA1816 // Suppress NAudio AudioSessionControl finalizer COM crash on disposed RCW
                try { GC.SuppressFinalize(Session); } catch { }
#pragma warning restore CA1816
            }
        }

        private sealed class ProcessMetadata
        {
            public string FriendlyName { get; }
            public BitmapSource? Icon { get; }

            public ProcessMetadata(string friendlyName, BitmapSource? icon)
            {
                FriendlyName = friendlyName;
                Icon = icon;
            }
        }

        private readonly IConfigService _configService;
        private readonly IAudioRoutingService? _routingService;
        private readonly AudioSessionManager.SessionCreatedDelegate _onSessionCreatedHandler;
        private MMDeviceEnumerator? _enumerator;
        private MMDeviceNotificationClient? _notificationClient;
        private volatile bool _isActive = true;
        private volatile bool _disposed;

        private MMDevice? _defaultRenderDevice;
        private string _defaultRenderDeviceId = string.Empty;
        private MMDevice? _defaultCaptureDevice;
        private string _defaultCaptureDeviceId = string.Empty;
        private readonly Dictionary<string, MMDevice> _cachedRenderDevices = new(StringComparer.OrdinalIgnoreCase);

        private System.Threading.Timer? _peakTimer;
        private System.Threading.Timer? _sessionRefreshTimer;
        private System.Threading.Timer? _sessionEventDebounceTimer;
        private int _isPeakPolling;
        private int _isRefreshingSessions;
        private int _isApplyingVolumes;
        private int _pendingApplyFlags; // bit 0 = master, bit 1 = capture, bit 2 = sessions
        private const int ApplyFlagMaster = 1;
        private const int ApplyFlagCapture = 2;
        private const int ApplyFlagSessions = 4;

        private readonly Lock _sessionLock = new();
        private readonly List<TrackedSession> _trackedSessions = new();
        private readonly ConcurrentDictionary<string, ProcessMetadata> _processMetadataCache = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, DateTime> _inactiveSinceTracker = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _lastRoutedDeviceByProcess = new(StringComparer.OrdinalIgnoreCase);
        private volatile bool _isUpdatingFromInternal;
        private long _lastInternalVolumeUpdateTicks;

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
                _masterVolume = Math.Clamp(value, 0f, 1f);
                ScheduleVolumeApply(master: true, capture: false, sessions: false);
            }
        }
        public float GameVolume
        {
            get => _gameVolume;
            set { _gameVolume = Math.Clamp(value, 0f, 1f); ScheduleVolumeApply(false, false, true); }
        }
        public float MediaVolume
        {
            get => _mediaVolume;
            set { _mediaVolume = Math.Clamp(value, 0f, 1f); ScheduleVolumeApply(false, false, true); }
        }
        public float ChatVolume
        {
            get => _chatVolume;
            set { _chatVolume = Math.Clamp(value, 0f, 1f); ScheduleVolumeApply(false, false, true); }
        }
        public float MicVolume
        {
            get => _micVolume;
            set { _micVolume = Math.Clamp(value, 0f, 1f); ScheduleVolumeApply(false, true, false); }
        }

        public bool MasterMuted
        {
            get => _masterMuted;
            set
            {
                _masterMuted = value;
                ScheduleVolumeApply(master: true, capture: false, sessions: true);
            }
        }
        public bool GameMuted
        {
            get => _gameMuted;
            set { _gameMuted = value; ScheduleVolumeApply(false, false, true); }
        }
        public bool MediaMuted
        {
            get => _mediaMuted;
            set { _mediaMuted = value; ScheduleVolumeApply(false, false, true); }
        }
        public bool ChatMuted
        {
            get => _chatMuted;
            set { _chatMuted = value; ScheduleVolumeApply(false, false, true); }
        }
        public bool MicMuted
        {
            get => _micMuted;
            set { _micMuted = value; ScheduleVolumeApply(false, true, false); }
        }

        public float ChatMixBalance
        {
            get => _chatMixBalance;
            set { _chatMixBalance = Math.Clamp(value, -1f, 1f); ScheduleVolumeApply(false, false, true); }
        }

        public float MasterPeak { get; private set; }
        public float GamePeak { get; private set; }
        public float MediaPeak { get; private set; }
        public float ChatPeak { get; private set; }
        public float MicPeak { get; private set; }

        public WasapiSessionMixer(IConfigService configService, IAudioRoutingService? routingService = null)
        {
            _configService = configService;
            _routingService = routingService;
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
            try
            {
                string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Resources", "default_app_categories.json");
                if (File.Exists(path))
                {
                    string json = File.ReadAllText(path);
                    using var doc = JsonDocument.Parse(json);
                    if (doc.RootElement.TryGetProperty("categories", out var cats))
                    {
                        if (cats.TryGetProperty("chat", out var chatArr))
                        {
                            foreach (var item in chatArr.EnumerateArray())
                            {
                                string name = Path.GetFileNameWithoutExtension(item.GetString() ?? string.Empty);
                                if (!string.IsNullOrWhiteSpace(name)) _defaultChatProcesses.Add(name);
                            }
                        }
                        if (cats.TryGetProperty("media", out var mediaArr))
                        {
                            foreach (var item in mediaArr.EnumerateArray())
                            {
                                string name = Path.GetFileNameWithoutExtension(item.GetString() ?? string.Empty);
                                if (!string.IsNullOrWhiteSpace(name)) _defaultMediaProcesses.Add(name);
                            }
                        }
                    }

                    if (doc.RootElement.TryGetProperty("exclusions", out var exclArr))
                    {
                        foreach (var item in exclArr.EnumerateArray())
                        {
                            string name = Path.GetFileNameWithoutExtension(item.GetString() ?? string.Empty);
                            if (!string.IsNullOrWhiteSpace(name)) _excludedProcesses.Add(name);
                        }
                    }
                }
            }
            catch { }

            string[] builtInChat = { "Discord", "TeamSpeak3", "ts3client_win64", "Zoom", "Teams", "ms-teams", "Slack", "Skype", "Mumble", "Ventrilo" };
            foreach (var c in builtInChat) _defaultChatProcesses.Add(c);
            string[] builtInMedia = { "Spotify", "vlc", "wmplayer", "musicbee", "foobar2000", "tidal", "deezer", "aimp", "plexamp", "audacity" };
            foreach (var m in builtInMedia) _defaultMediaProcesses.Add(m);
            string[] builtInExclusions = { "audiodg", "novasonics", "steelseriessonar" };
            foreach (var ex in builtInExclusions) _excludedProcesses.Add(ex);
        }

        public void Initialize()
        {
            if (_disposed) return;

            try
            {
                // Construct MMDeviceEnumerator on the calling MTA thread so all timer/COM operations share one apartment
                _enumerator ??= new MMDeviceEnumerator();
                _notificationClient = _enumerator.CreateNotificationClient(useSynchronizationContext: false);
                _notificationClient.DefaultDeviceChanged += OnDefaultDeviceChanged;
            }
            catch (Exception ex)
            {
                App.LogCrash("WasapiSessionMixer.Initialize", ex);
            }

            RebindEndpoint(force: true);

            bool active = _isActive;
            _sessionEventDebounceTimer = new System.Threading.Timer(
                OnSessionRefreshTimer,
                null,
                Timeout.Infinite,
                Timeout.Infinite);
            _peakTimer = new System.Threading.Timer(
                OnPeakTimer,
                null,
                active ? 0 : Timeout.Infinite,
                active ? 33 : Timeout.Infinite);
            _sessionRefreshTimer = new System.Threading.Timer(
                OnSessionRefreshTimer,
                null,
                active ? 1000 : 5000,
                active ? 1000 : 5000);
        }

        private void ScheduleSessionRefresh()
        {
            if (_disposed) return;
            try { _sessionEventDebounceTimer?.Change(150, Timeout.Infinite); } catch { }
        }

        private void ScheduleVolumeApply(bool master, bool capture, bool sessions)
        {
            if (_disposed) return;
            int flags = (master ? ApplyFlagMaster : 0) |
                        (capture ? ApplyFlagCapture : 0) |
                        (sessions ? ApplyFlagSessions : 0);
            if (flags == 0) return;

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

                    if ((flags & ApplyFlagMaster) != 0) ApplyMasterEndpointVolume();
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

        private void OnSessionRefreshTimer(object? state)
        {
            if (_disposed) return;
            if (Interlocked.CompareExchange(ref _isRefreshingSessions, 1, 0) != 0) return;
            try
            {
                RefreshSessions();
            }
            finally
            {
                Interlocked.Exchange(ref _isRefreshingSessions, 0);
            }
        }

        private HashSet<string> GetNeededRenderDeviceIds(string defaultRenderId)
        {
            var neededIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrEmpty(defaultRenderId))
            {
                neededIds.Add(defaultRenderId);
            }

            lock (_configService.SyncRoot)
            {
                var cfg = _configService.Config;
                if (!cfg.UseSameDeviceOnAllChannels)
                {
                    if (!string.IsNullOrWhiteSpace(cfg.MasterDeviceId)) neededIds.Add(cfg.MasterDeviceId);
                    if (!string.IsNullOrWhiteSpace(cfg.GameDeviceId)) neededIds.Add(cfg.GameDeviceId);
                    if (!string.IsNullOrWhiteSpace(cfg.MediaDeviceId)) neededIds.Add(cfg.MediaDeviceId);
                    if (!string.IsNullOrWhiteSpace(cfg.ChatDeviceId)) neededIds.Add(cfg.ChatDeviceId);
                }
            }
            return neededIds;
        }

        public void RebindEndpoint(string? targetDeviceId = null, bool force = false)
        {
            if (_disposed) return;
            var enumerator = _enumerator;
            if (enumerator == null) return;

            List<MMDevice> devicesToDispose = new();
            (float volume, bool muted)? externalMasterSnapshot = null;

            lock (_sessionLock)
            {
                if (_disposed) return;

                // Short-circuit redundant rebind storms when already bound to the exact requested device
                if (!force &&
                    !string.IsNullOrEmpty(targetDeviceId) &&
                    _defaultRenderDevice != null &&
                    string.Equals(_defaultRenderDeviceId, targetDeviceId, StringComparison.OrdinalIgnoreCase))
                {
                    var needed = GetNeededRenderDeviceIds(_defaultRenderDeviceId);
                    bool cacheMatches = _cachedRenderDevices.Count == needed.Count &&
                                        needed.All(id => _cachedRenderDevices.ContainsKey(id));
                    if (cacheMatches)
                    {
                        return;
                    }
                }

                try
                {
                    foreach (var kvp in _cachedRenderDevices.ToList())
                    {
                        if (!string.Equals(kvp.Key, _defaultRenderDeviceId, StringComparison.OrdinalIgnoreCase))
                        {
                            devicesToDispose.Add(kvp.Value);
                        }
                    }
                    _cachedRenderDevices.Clear();

                    if (_defaultRenderDevice != null)
                    {
                        devicesToDispose.Add(_defaultRenderDevice);
                        _defaultRenderDevice = null;
                        _defaultRenderDeviceId = string.Empty;
                    }
                    if (_defaultCaptureDevice != null)
                    {
                        devicesToDispose.Add(_defaultCaptureDevice);
                        _defaultCaptureDevice = null;
                        _defaultCaptureDeviceId = string.Empty;
                    }

                    try
                    {
                        if (!string.IsNullOrEmpty(targetDeviceId))
                        {
                            var dev = enumerator.GetDevice(targetDeviceId);
                            if (dev != null && dev.State == DeviceState.Active)
                            {
                                _defaultRenderDevice = dev;
                                _defaultRenderDeviceId = dev.ID ?? string.Empty;
                            }
                            else
                            {
                                try { dev?.Dispose(); } catch { }
                            }
                        }

                        if (_defaultRenderDevice == null)
                        {
                            _defaultRenderDevice = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                            _defaultRenderDeviceId = _defaultRenderDevice?.ID ?? string.Empty;
                        }
                    }
                    catch
                    {
                        try
                        {
                            _defaultRenderDevice = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                            _defaultRenderDeviceId = _defaultRenderDevice?.ID ?? string.Empty;
                        }
                        catch
                        {
                            _defaultRenderDevice = null;
                            _defaultRenderDeviceId = string.Empty;
                        }
                    }

                    _defaultCaptureDevice = CoreAudioHelper.GetDefaultCaptureEndpoint(enumerator);
                    try { _defaultCaptureDeviceId = _defaultCaptureDevice?.ID ?? string.Empty; } catch { _defaultCaptureDeviceId = string.Empty; }

                    if (_defaultRenderDevice != null)
                    {
                        try { _defaultRenderDevice.AudioSessionManager.OnSessionCreated += _onSessionCreatedHandler; } catch { }
                        try { _defaultRenderDevice.AudioEndpointVolume.OnVolumeNotification += AudioEndpointVolume_OnVolumeNotification; } catch { }

                        try
                        {
                            float currentVol = _defaultRenderDevice.AudioEndpointVolume.MasterVolumeLevelScalar;
                            bool currentMute = _defaultRenderDevice.AudioEndpointVolume.Mute;
                            _masterVolume = currentVol;
                            _masterMuted = currentMute;
                            externalMasterSnapshot = (currentVol, currentMute);
                        }
                        catch { }
                    }

                    _lastRoutedDeviceByProcess.Clear();
                    UpdateCachedRenderDevicesLocked(devicesToDispose);

                    if (_defaultCaptureDevice != null)
                    {
                        try
                        {
                            _defaultCaptureDevice.AudioEndpointVolume.MasterVolumeLevelScalar = Math.Clamp(_micVolume, 0f, 1f);
                            _defaultCaptureDevice.AudioEndpointVolume.Mute = _micMuted;
                        }
                        catch { }
                    }
                }
                catch { }
            }

            if (externalMasterSnapshot.HasValue)
            {
                MasterVolumeExternalChanged?.Invoke(this, externalMasterSnapshot.Value);
            }

            if (devicesToDispose.Count > 0)
            {
                Task.Run(() =>
                {
                    foreach (var dev in devicesToDispose)
                    {
                        try { dev.AudioSessionManager.OnSessionCreated -= _onSessionCreatedHandler; } catch { }
                        try { dev.AudioEndpointVolume.OnVolumeNotification -= AudioEndpointVolume_OnVolumeNotification; } catch { }
                        try { dev.Dispose(); } catch { }
                    }
                });
            }

            try { RefreshSessions(); } catch { }
        }

        private void RebindCaptureEndpoint()
        {
            if (_disposed) return;
            var enumerator = _enumerator;
            if (enumerator == null) return;

            MMDevice? deviceToDispose = null;
            lock (_sessionLock)
            {
                if (_disposed) return;
                var newCapture = CoreAudioHelper.GetDefaultCaptureEndpoint(enumerator);
                string newCapId;
                try { newCapId = newCapture?.ID ?? string.Empty; } catch { newCapId = string.Empty; }

                // Skip tearing down and overwriting volume when the resolved default Multimedia/Console mic did not change
                // (e.g. only Role.Communications changed to a different capture device).
                if (newCapture != null && _defaultCaptureDevice != null &&
                    string.Equals(newCapId, _defaultCaptureDeviceId, StringComparison.OrdinalIgnoreCase))
                {
                    deviceToDispose = newCapture;
                }
                else
                {
                    deviceToDispose = _defaultCaptureDevice;
                    _defaultCaptureDevice = newCapture;
                    _defaultCaptureDeviceId = newCapId;

                    if (_defaultCaptureDevice != null)
                    {
                        try
                        {
                            _defaultCaptureDevice.AudioEndpointVolume.MasterVolumeLevelScalar = Math.Clamp(_micVolume, 0f, 1f);
                            _defaultCaptureDevice.AudioEndpointVolume.Mute = _micMuted;
                        }
                        catch { }
                    }
                }
            }

            if (deviceToDispose != null)
            {
                Task.Run(() => { try { deviceToDispose.Dispose(); } catch { } });
            }
        }

        private void UpdateCachedRenderDevicesLocked(List<MMDevice>? outDevicesToDispose = null)
        {
            try
            {
                var neededIds = GetNeededRenderDeviceIds(_defaultRenderDeviceId);

                var toRemove = _cachedRenderDevices.Keys.Where(k => !neededIds.Contains(k)).ToList();
                foreach (var id in toRemove)
                {
                    if (_cachedRenderDevices.TryGetValue(id, out var dev))
                    {
                        if (!string.Equals(id, _defaultRenderDeviceId, StringComparison.OrdinalIgnoreCase))
                        {
                            if (outDevicesToDispose != null)
                            {
                                outDevicesToDispose.Add(dev);
                            }
                            else
                            {
                                Task.Run(() =>
                                {
                                    try { dev.AudioSessionManager.OnSessionCreated -= _onSessionCreatedHandler; } catch { }
                                    try { dev.Dispose(); } catch { }
                                });
                            }
                        }
                        _cachedRenderDevices.Remove(id);
                    }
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
                            try
                            {
                                var dev = _enumerator?.GetDevice(id);
                                if (dev != null && dev.State == DeviceState.Active)
                                {
                                    dev.AudioSessionManager.OnSessionCreated += _onSessionCreatedHandler;
                                    _cachedRenderDevices[id] = dev;
                                }
                                else
                                {
                                    try { dev?.Dispose(); } catch { }
                                }
                            }
                            catch { }
                        }
                    }
                }
            }
            catch { }
        }

        private void AudioEndpointVolume_OnVolumeNotification(AudioVolumeNotificationData data)
        {
            if (_isUpdatingFromInternal) return;

            float newVol = data.MasterVolume;
            bool newMute = data.Muted;

            long lastTicks = Interlocked.Read(ref _lastInternalVolumeUpdateTicks);
            if ((DateTime.UtcNow.Ticks - lastTicks) < TimeSpan.FromMilliseconds(150).Ticks &&
                Math.Abs(_masterVolume - newVol) < 0.005f &&
                _masterMuted == newMute)
            {
                return;
            }

            if (Math.Abs(_masterVolume - newVol) > 0.002f || _masterMuted != newMute)
            {
                _masterVolume = newVol;
                _masterMuted = newMute;

                MasterVolumeExternalChanged?.Invoke(this, (newVol, newMute));
            }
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
            return _processMetadataCache.GetOrAdd(procName, created);
        }

        private readonly struct PendingSessionCandidate
        {
            public AudioSessionControl Session { get; init; }
            public int ProcessId { get; init; }
            public bool IsSystemSounds { get; init; }
            public bool IsActive { get; init; }
        }

        public void RefreshSessions()
        {
            if (_disposed) return;
            var enumerator = _enumerator;
            if (enumerator == null) return;

            try
            {
                string boundRenderId;
                string boundCaptureId;
                lock (_sessionLock)
                {
                    boundRenderId = _defaultRenderDeviceId;
                    boundCaptureId = _defaultCaptureDeviceId;
                }

                try
                {
                    using var currentDef = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                    if (currentDef != null && !string.IsNullOrEmpty(currentDef.ID) &&
                        !string.Equals(currentDef.ID, boundRenderId, StringComparison.OrdinalIgnoreCase))
                    {
                        RebindEndpoint(currentDef.ID, force: true);
                        return;
                    }
                }
                catch { }

                try
                {
                    using var currentCap = CoreAudioHelper.GetDefaultCaptureEndpoint(enumerator);
                    string liveCapId = currentCap?.ID ?? string.Empty;
                    if (!string.IsNullOrEmpty(liveCapId) &&
                        !string.Equals(liveCapId, boundCaptureId, StringComparison.OrdinalIgnoreCase))
                    {
                        RebindCaptureEndpoint();
                    }
                }
                catch { }

                // Phase 1: Briefly hold _sessionLock to harvest raw AudioSessionControl objects from cached endpoints
                var candidates = new List<PendingSessionCandidate>();
                var invalidatedDevices = new List<MMDevice>();

                lock (_sessionLock)
                {
                    if (_disposed) return;
                    UpdateCachedRenderDevicesLocked(invalidatedDevices);
                    if (_defaultRenderDevice == null && _cachedRenderDevices.Count == 0) return;

                    foreach (var kvp in _cachedRenderDevices.ToList())
                    {
                        var dev = kvp.Value;
                        try
                        {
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

                                    candidates.Add(new PendingSessionCandidate
                                    {
                                        Session = s,
                                        ProcessId = pid,
                                        IsSystemSounds = isSys,
                                        IsActive = (state == AudioSessionState.AudioSessionStateActive)
                                    });
                                    keep = true;
                                }
                                catch { }
                                finally
                                {
                                    if (!keep && s != null)
                                    {
                                        try { s.Dispose(); } catch { }
#pragma warning disable CA1816 // Suppress NAudio AudioSessionControl finalizer COM crash on disposed RCW
                                        try { GC.SuppressFinalize(s); } catch { }
#pragma warning restore CA1816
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
                        }
                    }
                }

                if (invalidatedDevices.Count > 0)
                {
                    Task.Run(() =>
                    {
                        foreach (var dev in invalidatedDevices)
                        {
                            try { dev.AudioSessionManager.OnSessionCreated -= _onSessionCreatedHandler; } catch { }
                            try { dev.Dispose(); } catch { }
                        }
                    });
                }

                // Phase 2: Resolve process names, icons, and channels OUTSIDE _sessionLock (never stalls UI or 33ms peaks)
                Dictionary<string, string> assignmentsSnapshot;
                bool useSameDevice;
                string? masterDevId, gameDevId, mediaDevId, chatDevId;
                lock (_configService.SyncRoot)
                {
                    var cfg = _configService.Config;
                    useSameDevice = cfg.UseSameDeviceOnAllChannels;
                    masterDevId = cfg.MasterDeviceId;
                    gameDevId = cfg.GameDeviceId;
                    mediaDevId = cfg.MediaDeviceId;
                    chatDevId = cfg.ChatDeviceId;
                    assignmentsSnapshot = new Dictionary<string, string>(cfg.AppChannelAssignments, StringComparer.OrdinalIgnoreCase);
                }

                var currentModels = new Dictionary<string, AppSessionModel>(StringComparer.OrdinalIgnoreCase);
                var newTracked = new List<TrackedSession>();
                var seenInactiveNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var routesToApply = new List<(string ProcessName, string TargetDeviceId, string RouteKey)>();
                DateTime now = DateTime.UtcNow;

                foreach (var c in candidates)
                {
                    AudioSessionControl s = c.Session;
                    bool ownershipTransferred = false;
                    try
                    {
                        if (c.IsSystemSounds)
                        {
                            const string sysProc = "SystemSounds";
                            if (!currentModels.TryGetValue(sysProc, out var sysModel))
                            {
                                sysModel = new AppSessionModel
                                {
                                    ProcessId = 0,
                                    ProcessName = sysProc,
                                    DisplayName = "System Sounds & Notifications",
                                    Icon = null,
                                    Channel = DetermineChannelForProcess(sysProc, assignmentsSnapshot)
                                };
                                currentModels[sysProc] = sysModel;
                            }

                            var sysClient = new SessionEventClient(this);
                            try { s.RegisterEventClient(sysClient); } catch { }

                            newTracked.Add(new TrackedSession
                            {
                                ProcessId = 0,
                                ProcessName = sysProc,
                                IsSystemSounds = true,
                                Channel = sysModel.Channel,
                                Session = s,
                                Meter = s.AudioMeterInformation,
                                Volume = s.SimpleAudioVolume,
                                EventClient = sysClient
                            });
                            ownershipTransferred = true;
                            continue;
                        }

                        Process? proc;
                        try
                        {
                            proc = Process.GetProcessById(c.ProcessId);
                        }
                        catch
                        {
                            continue;
                        }

                        using (proc)
                        {
                            try
                            {
                                if (proc.HasExited) continue;
                            }
                            catch (Win32Exception)
                            {
                                // Access denied on elevated/anti-cheat process: treat as alive
                            }
                            catch (InvalidOperationException)
                            {
                                continue;
                            }

                            string procName;
                            try
                            {
                                procName = proc.ProcessName;
                            }
                            catch
                            {
                                continue;
                            }

                            if (string.IsNullOrWhiteSpace(procName) || _excludedProcesses.Contains(procName))
                            {
                                continue;
                            }

                            bool isPinned = assignmentsSnapshot.ContainsKey(procName);

                            if (c.IsActive)
                            {
                                lock (_sessionLock) { _inactiveSinceTracker.Remove(procName); }
                            }
                            else
                            {
                                if (_transientProcesses.Contains(procName) && !isPinned)
                                {
                                    continue;
                                }

                                seenInactiveNames.Add(procName);
                                bool expired = false;
                                lock (_sessionLock)
                                {
                                    if (!_inactiveSinceTracker.TryGetValue(procName, out var inactiveSince))
                                    {
                                        _inactiveSinceTracker[procName] = now;
                                    }
                                    else if ((now - inactiveSince).TotalSeconds > 30 && !isPinned)
                                    {
                                        expired = true;
                                    }
                                }
                                if (expired) continue;
                            }

                            var meta = GetOrCreateProcessMetadata(proc, procName);
                            var assignedChannel = DetermineChannelForProcess(procName, assignmentsSnapshot);

                            if (!currentModels.TryGetValue(procName, out var existing))
                            {
                                existing = new AppSessionModel
                                {
                                    ProcessId = c.ProcessId,
                                    ProcessName = procName,
                                    DisplayName = meta.FriendlyName,
                                    Icon = meta.Icon,
                                    Channel = assignedChannel
                                };
                                currentModels[procName] = existing;
                            }
                            else if (c.IsActive)
                            {
                                existing.ProcessId = c.ProcessId;
                                existing.DisplayName = meta.FriendlyName;
                                if (meta.Icon != null && existing.Icon == null) existing.Icon = meta.Icon;
                            }

                            if (!useSameDevice)
                            {
                                string? targetDevId = assignedChannel switch
                                {
                                    AppChannel.Media => mediaDevId,
                                    AppChannel.Chat => chatDevId,
                                    AppChannel.Game => gameDevId,
                                    _ => masterDevId
                                };

                                if (!string.IsNullOrEmpty(targetDevId))
                                {
                                    routesToApply.Add((procName, targetDevId, $"{c.ProcessId}:{procName}"));
                                }
                            }

                            var client = new SessionEventClient(this);
                            try { s.RegisterEventClient(client); } catch { }

                            newTracked.Add(new TrackedSession
                            {
                                ProcessId = c.ProcessId,
                                ProcessName = procName,
                                IsSystemSounds = false,
                                Channel = assignedChannel,
                                Session = s,
                                Meter = s.AudioMeterInformation,
                                Volume = s.SimpleAudioVolume,
                                EventClient = client
                            });
                            ownershipTransferred = true;
                        }
                    }
                    catch { }
                    finally
                    {
                        if (!ownershipTransferred)
                        {
                            try { s.Dispose(); } catch { }
#pragma warning disable CA1816 // Suppress NAudio AudioSessionControl finalizer COM crash on disposed RCW
                            try { GC.SuppressFinalize(s); } catch { }
#pragma warning restore CA1816
                        }
                    }
                }

                // Phase 3: Atomically swap _trackedSessions and prune stale trackers under _sessionLock
                List<TrackedSession> oldTracked;
                var pendingRoutes = new List<(string ProcessName, string TargetDeviceId)>();

                lock (_sessionLock)
                {
                    if (_disposed)
                    {
                        oldTracked = newTracked;
                    }
                    else
                    {
                        if (useSameDevice)
                        {
                            _lastRoutedDeviceByProcess.Clear();
                        }
                        else
                        {
                            foreach (var r in routesToApply)
                            {
                                if (!_lastRoutedDeviceByProcess.TryGetValue(r.RouteKey, out var prevDevId) ||
                                    !string.Equals(prevDevId, r.TargetDeviceId, StringComparison.OrdinalIgnoreCase))
                                {
                                    _lastRoutedDeviceByProcess[r.RouteKey] = r.TargetDeviceId;
                                    pendingRoutes.Add((r.ProcessName, r.TargetDeviceId));
                                }
                            }

                            if (_lastRoutedDeviceByProcess.Count > 0)
                            {
                                var activeRouteKeys = new HashSet<string>(
                                    newTracked.Where(t => !t.IsSystemSounds).Select(t => $"{t.ProcessId}:{t.ProcessName}"),
                                    StringComparer.OrdinalIgnoreCase);
                                var staleRouteKeys = _lastRoutedDeviceByProcess.Keys.Where(k => !activeRouteKeys.Contains(k)).ToList();
                                foreach (var k in staleRouteKeys)
                                {
                                    _lastRoutedDeviceByProcess.Remove(k);
                                }
                            }
                        }

                        // Prune exited processes from _inactiveSinceTracker so it stays bounded over 24/7 uptime
                        if (_inactiveSinceTracker.Count > 0)
                        {
                            var staleInactive = _inactiveSinceTracker.Keys.Where(k => !seenInactiveNames.Contains(k)).ToList();
                            foreach (var k in staleInactive)
                            {
                                _inactiveSinceTracker.Remove(k);
                            }
                        }

                        oldTracked = _trackedSessions.ToList();
                        _trackedSessions.Clear();
                        _trackedSessions.AddRange(newTracked);
                    }
                }

                foreach (var r in pendingRoutes)
                {
                    _routingService?.RouteAppToDevice(r.ProcessName, r.TargetDeviceId);
                }

                if (oldTracked.Count > 0)
                {
                    Task.Run(() =>
                    {
                        foreach (var old in oldTracked)
                        {
                            try { old.Dispose(); } catch { }
                        }
                    });
                }

                if (_disposed) return;

                var snapshot = currentModels.Values.ToList();

                Application.Current?.Dispatcher?.BeginInvoke(() =>
                {
                    var toRemove = ActiveSessions
                        .Where(a => !snapshot.Any(s => s.ProcessName.Equals(a.ProcessName, StringComparison.OrdinalIgnoreCase)))
                        .ToList();
                    foreach (var r in toRemove) ActiveSessions.Remove(r);

                    foreach (var kv in snapshot)
                    {
                        var existing = ActiveSessions.FirstOrDefault(a => a.ProcessName.Equals(kv.ProcessName, StringComparison.OrdinalIgnoreCase));
                        if (existing == null)
                        {
                            ActiveSessions.Add(kv);
                        }
                        else
                        {
                            existing.ProcessId = kv.ProcessId;
                            existing.DisplayName = kv.DisplayName;
                            existing.Channel = kv.Channel;
                            if (kv.Icon != null && existing.Icon == null) existing.Icon = kv.Icon;
                        }
                    }

                    SessionsRefreshed?.Invoke(this, EventArgs.Empty);
                });

                ApplyVolumes();
            }
            catch { }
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

        public void SetAppChannel(AppSessionModel app, AppChannel channel)
        {
            app.Channel = channel;

            bool useSameDevice;
            string? targetDeviceId = null;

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

                useSameDevice = cfg.UseSameDeviceOnAllChannels;
                if (!useSameDevice)
                {
                    targetDeviceId = channel switch
                    {
                        AppChannel.Media => cfg.MediaDeviceId,
                        AppChannel.Chat => cfg.ChatDeviceId,
                        AppChannel.Game => cfg.GameDeviceId,
                        _ => cfg.MasterDeviceId
                    };
                }
            }

            _configService.Save();

            // Immediately update tracked session channels under _sessionLock so volume applies without waiting for 1s refresh
            lock (_sessionLock)
            {
                for (int i = 0; i < _trackedSessions.Count; i++)
                {
                    if (string.Equals(_trackedSessions[i].ProcessName, app.ProcessName, StringComparison.OrdinalIgnoreCase))
                    {
                        _trackedSessions[i].Channel = channel;
                    }
                }

                if (!useSameDevice && !string.IsNullOrEmpty(targetDeviceId))
                {
                    var matchingKeys = _lastRoutedDeviceByProcess.Keys
                        .Where(k => k.EndsWith($":{app.ProcessName}", StringComparison.OrdinalIgnoreCase))
                        .ToList();
                    foreach (var k in matchingKeys)
                    {
                        _lastRoutedDeviceByProcess[k] = targetDeviceId;
                    }
                }
            }

            if (useSameDevice || string.IsNullOrEmpty(targetDeviceId))
            {
                _routingService?.ResetAppToDefault(app.ProcessName);
            }
            else
            {
                _routingService?.RouteAppToDevice(app.ProcessName, targetDeviceId);
            }

            ScheduleVolumeApply(master: false, capture: false, sessions: true);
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

        private void ApplyMasterEndpointVolume()
        {
            lock (_sessionLock)
            {
                if (_disposed || _defaultRenderDevice == null) return;
                try
                {
                    _isUpdatingFromInternal = true;
                    Interlocked.Exchange(ref _lastInternalVolumeUpdateTicks, DateTime.UtcNow.Ticks);
                    try
                    {
                        _defaultRenderDevice.AudioEndpointVolume.MasterVolumeLevelScalar = Math.Clamp(_masterVolume, 0f, 1f);
                        _defaultRenderDevice.AudioEndpointVolume.Mute = _masterMuted;
                    }
                    finally
                    {
                        _isUpdatingFromInternal = false;
                    }
                }
                catch { }
            }
        }

        public void ApplyVolumes()
        {
            lock (_sessionLock)
            {
                if (_disposed || (_defaultRenderDevice == null && _cachedRenderDevices.Count == 0)) return;

                try
                {
                    // Sonar-identical ChatMix attenuation curve:
                    // Balance in [-1.0 (Full Game/Media), +1.0 (Full Chat)]
                    float balance = _chatMixBalance;
                    float gameAtten = balance <= 0f ? 1.0f : Math.Clamp(1.0f - balance, 0f, 1f);
                    float chatAtten = balance >= 0f ? 1.0f : Math.Clamp(1.0f + balance, 0f, 1f);

                    bool masterMuted = _masterMuted;
                    bool gameMuted = _gameMuted;
                    bool mediaMuted = _mediaMuted;
                    bool chatMuted = _chatMuted;

                    float effectiveGameVol = gameMuted ? 0f : Math.Clamp(_gameVolume * gameAtten, 0f, 1f);
                    float effectiveMediaVol = mediaMuted ? 0f : Math.Clamp(_mediaVolume * gameAtten, 0f, 1f);
                    float effectiveChatVol = chatMuted ? 0f : Math.Clamp(_chatVolume * chatAtten, 0f, 1f);

                    for (int i = 0; i < _trackedSessions.Count; i++)
                    {
                        var ts = _trackedSessions[i];
                        try
                        {
                            float targetVol;
                            bool targetMute;

                            switch (ts.Channel)
                            {
                                case AppChannel.Chat:
                                    targetVol = effectiveChatVol;
                                    targetMute = chatMuted || masterMuted;
                                    break;
                                case AppChannel.Media:
                                    targetVol = effectiveMediaVol;
                                    targetMute = mediaMuted || masterMuted;
                                    break;
                                case AppChannel.Game:
                                    targetVol = effectiveGameVol;
                                    targetMute = gameMuted || masterMuted;
                                    break;
                                default:
                                    // MasterVolume already scales the endpoint's AudioEndpointVolume; keep session at 1.0 to avoid double attenuation
                                    targetVol = 1.0f;
                                    targetMute = masterMuted;
                                    break;
                            }

                            if (Math.Abs(ts.Volume.Volume - targetVol) > 0.001f)
                            {
                                ts.Volume.Volume = targetVol;
                            }
                            if (ts.Volume.Mute != targetMute)
                            {
                                ts.Volume.Mute = targetMute;
                            }
                        }
                        catch { }
                    }
                }
                catch { }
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
                if (_disposed) return;

                if (_defaultRenderDevice != null)
                {
                    try
                    {
                        if (_defaultRenderDevice.State == DeviceState.Active)
                        {
                            masterPeak = _defaultRenderDevice.AudioMeterInformation.MasterPeakValue;
                        }
                    }
                    catch { }
                }

                for (int i = 0; i < _trackedSessions.Count; i++)
                {
                    var track = _trackedSessions[i];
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

                if (_defaultCaptureDevice != null)
                {
                    try
                    {
                        if (_defaultCaptureDevice.State == DeviceState.Active)
                        {
                            micPeak = _defaultCaptureDevice.AudioMeterInformation.MasterPeakValue;
                        }
                    }
                    catch { }
                }
            }

            MasterPeak = masterPeak;
            GamePeak = maxGamePeak;
            MediaPeak = maxMediaPeak;
            ChatPeak = maxChatPeak;
            MicPeak = micPeak;
        }

        public void SetActive(bool isActive)
        {
            _isActive = isActive;
            if (isActive)
            {
                try { _peakTimer?.Change(0, 33); } catch { }
                try { _sessionRefreshTimer?.Change(1000, 1000); } catch { }
            }
            else
            {
                try { _peakTimer?.Change(Timeout.Infinite, Timeout.Infinite); } catch { }
                MasterPeak = 0;
                GamePeak = 0;
                MediaPeak = 0;
                ChatPeak = 0;
                MicPeak = 0;
                try { _sessionRefreshTimer?.Change(5000, 5000); } catch { }
            }
        }

        public void Dispose()
        {
            _disposed = true;
            if (_notificationClient != null)
            {
                try { _notificationClient.DefaultDeviceChanged -= OnDefaultDeviceChanged; } catch { }
                try { _notificationClient.Dispose(); } catch { }
                _notificationClient = null;
            }
            try { _peakTimer?.Dispose(); } catch { }
            try { _sessionRefreshTimer?.Dispose(); } catch { }
            try { _sessionEventDebounceTimer?.Dispose(); } catch { }

            List<TrackedSession> sessionsToDispose;
            List<MMDevice> devicesToDispose = new();

            lock (_sessionLock)
            {
                sessionsToDispose = _trackedSessions.ToList();
                _trackedSessions.Clear();

                foreach (var kvp in _cachedRenderDevices.ToList())
                {
                    if (!string.Equals(kvp.Key, _defaultRenderDeviceId, StringComparison.OrdinalIgnoreCase))
                    {
                        devicesToDispose.Add(kvp.Value);
                    }
                }
                _cachedRenderDevices.Clear();

                if (_defaultRenderDevice != null)
                {
                    devicesToDispose.Add(_defaultRenderDevice);
                    _defaultRenderDevice = null;
                    _defaultRenderDeviceId = string.Empty;
                }
                if (_defaultCaptureDevice != null)
                {
                    devicesToDispose.Add(_defaultCaptureDevice);
                    _defaultCaptureDevice = null;
                    _defaultCaptureDeviceId = string.Empty;
                }
            }

            foreach (var t in sessionsToDispose)
            {
                try { t.Dispose(); } catch { }
            }

            foreach (var dev in devicesToDispose)
            {
                try { dev.AudioSessionManager.OnSessionCreated -= _onSessionCreatedHandler; } catch { }
                try { dev.AudioEndpointVolume.OnVolumeNotification -= AudioEndpointVolume_OnVolumeNotification; } catch { }
                try { dev.Dispose(); } catch { }
            }

            try { _enumerator?.Dispose(); } catch { }
            _enumerator = null;
            GC.SuppressFinalize(this);
        }

        #region MMDeviceNotificationClient Handler
        private void OnDefaultDeviceChanged(object? sender, DefaultDeviceChangedEventArgs e)
        {
            string defaultDeviceId = e.DeviceId ?? string.Empty;
            if (e.Flow == DataFlow.Render && (e.Role == Role.Multimedia || e.Role == Role.Console))
            {
                Task.Run(() =>
                {
                    string currentId;
                    lock (_sessionLock) { currentId = _defaultRenderDeviceId; }
                    if (!string.Equals(currentId, defaultDeviceId, StringComparison.OrdinalIgnoreCase))
                    {
                        RebindEndpoint(string.IsNullOrEmpty(defaultDeviceId) ? null : defaultDeviceId, force: true);
                    }
                });
            }
            else if (e.Flow == DataFlow.Capture && (e.Role == Role.Multimedia || e.Role == Role.Console || e.Role == Role.Communications))
            {
                Task.Run(() =>
                {
                    string currentCapId;
                    lock (_sessionLock) { currentCapId = _defaultCaptureDeviceId; }
                    if (!string.Equals(currentCapId, defaultDeviceId, StringComparison.OrdinalIgnoreCase))
                    {
                        RebindCaptureEndpoint();
                    }
                });
            }
        }
        #endregion
    }
}

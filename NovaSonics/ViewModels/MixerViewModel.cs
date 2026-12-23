using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NovaSonics.Models;
using NovaSonics.Services;

namespace NovaSonics.ViewModels
{
    public partial class MixerViewModel : ObservableObject
    {
        private readonly IAudioMixerService _mixerService;
        private readonly IDeviceSwitchService _deviceService;
        private readonly IConfigService _configService;
        private readonly IAudioRoutingService _routingService;

        public ObservableCollection<AudioDeviceModel> PlaybackDevices => _deviceService.PlaybackDevices;
        public ObservableCollection<AudioDeviceModel> ActivePlaybackDevices => _deviceService.ActivePlaybackDevices;
        public ObservableCollection<AudioDeviceModel> CaptureDevices => _deviceService.CaptureDevices;

        [ObservableProperty]
        private AudioDeviceModel? _selectedMasterDevice;

        [ObservableProperty]
        private bool _isSwitchingMaster;

        [ObservableProperty]
        private string _switchError = string.Empty;

        [ObservableProperty]
        private AudioDeviceModel? _selectedGameDevice;

        [ObservableProperty]
        private AudioDeviceModel? _selectedMediaDevice;

        [ObservableProperty]
        private AudioDeviceModel? _selectedChatDevice;

        [ObservableProperty]
        private AudioDeviceModel? _selectedMicDevice;

        [ObservableProperty]
        private float _masterVolume;

        [ObservableProperty]
        private float _gameVolume;

        [ObservableProperty]
        private float _mediaVolume;

        [ObservableProperty]
        private float _chatVolume;

        [ObservableProperty]
        private float _micVolume;

        [ObservableProperty]
        private bool _masterMuted;

        [ObservableProperty]
        private bool _gameMuted;

        [ObservableProperty]
        private bool _mediaMuted;

        [ObservableProperty]
        private bool _chatMuted;

        [ObservableProperty]
        private bool _micMuted;

        [ObservableProperty]
        private float _chatMixBalance;

        [ObservableProperty]
        private float _masterPeak;

        [ObservableProperty]
        private float _gamePeak;

        [ObservableProperty]
        private float _mediaPeak;

        [ObservableProperty]
        private float _chatPeak;

        [ObservableProperty]
        private float _micPeak;

        public ObservableCollection<AppSessionModel> AllSessions => _mixerService.ActiveSessions;

        public ObservableCollection<AppSessionModel> MasterSessions { get; } = new();
        public ObservableCollection<AppSessionModel> GameSessions { get; } = new();
        public ObservableCollection<AppSessionModel> MediaSessions { get; } = new();
        public ObservableCollection<AppSessionModel> ChatSessions { get; } = new();

        private readonly DispatcherTimer _saveDebounceTimer;
        private bool _isExternalUpdate;
        private bool _isInternalDeviceSwitch;
        // A backup can change the routing mode without moving any picker.
        private bool? _lastBoundLinkMode;

        public MixerViewModel(
            IAudioMixerService mixerService,
            IDeviceSwitchService deviceService,
            IConfigService configService,
            IAudioRoutingService routingService)
        {
            _mixerService = mixerService;
            _deviceService = deviceService;
            _configService = configService;
            _routingService = routingService;

            _saveDebounceTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(1)
            };
            _saveDebounceTimer.Tick += (s, e) =>
            {
                _saveDebounceTimer.Stop();
                _configService.Save();
            };

            lock (_configService.SyncRoot)
            {
                var cfg = _configService.Config;
                _masterVolume = cfg.MasterVolume;
                _gameVolume = cfg.GameVolume;
                _mediaVolume = cfg.MediaVolume;
                _chatVolume = cfg.ChatVolume;
                _micVolume = cfg.MicVolume;

                _masterMuted = cfg.MasterMuted;
                _gameMuted = cfg.GameMuted;
                _mediaMuted = cfg.MediaMuted;
                _chatMuted = cfg.ChatMuted;
                _micMuted = cfg.MicMuted;

                _chatMixBalance = cfg.ChatMixBalance;
            }

            SyncMixerService();
            RebindSelectedDevices();

            _deviceService.DevicesRefreshed += (s, e) =>
            {
                App.Current?.Dispatcher?.BeginInvoke(RebindSelectedDevices);
            };

            _deviceService.DefaultDeviceChanged += OnDefaultDeviceChanged;
            _mixerService.MasterVolumeExternalChanged += OnMasterVolumeExternalChanged;
            _mixerService.SessionsRefreshed += (s, e) => RefreshCategorizedLists();
            _configService.UseSameDeviceOnAllChannelsChanged += (s, _) =>
            {
                App.Current?.Dispatcher?.BeginInvoke(() => RebindSelectedDevices(imported: false, linkNotification: true));
            };
            RefreshCategorizedLists();
        }

        // The Master picker and Devices page share this explicit switch action.
        // Notifications and passive refreshes must never initiate a switch.
        [RelayCommand]
        public async Task SwitchMasterDeviceAsync(AudioDeviceModel? device)
        {
            if (IsSwitchingMaster || device == null || !device.IsOnline || string.IsNullOrWhiteSpace(device.Id)
                || !ActivePlaybackDevices.Contains(device) || device.Equals(SelectedMasterDevice)) return;

            var id = device.Id;
            SwitchError = string.Empty;
            IsSwitchingMaster = true;
            try
            {
                if (!await Task.Run(() => _deviceService.SwitchToDevice(id)))
                {
                    SwitchError = "Could not switch output. Check the device and try again.";
                    await Task.Run(() => _deviceService.RefreshDevices());
                }
            }
            catch (Exception ex)
            {
                SwitchError = $"Could not switch output: {ex.Message}";
            }
            finally
            {
                IsSwitchingMaster = false;
                RebindSelectedDevices();
            }
        }

        private void OnDefaultDeviceChanged(object? sender, AudioDeviceModel dev)
        {
            var disp = App.Current?.Dispatcher;
            if (disp == null) return;

            void ApplyDefault()
            {
                SwitchError = string.Empty;
                RebindSelectedDevices(imported: false, confirmedDefault: dev);
            }

            if (disp.CheckAccess()) ApplyDefault();
            else disp.BeginInvoke(ApplyDefault);
        }

        public void ReloadFromConfig()
        {
            _isExternalUpdate = true;
            try
            {
                lock (_configService.SyncRoot)
                {
                    var cfg = _configService.Config;
                    MasterVolume = cfg.MasterVolume;
                    GameVolume = cfg.GameVolume;
                    MediaVolume = cfg.MediaVolume;
                    ChatVolume = cfg.ChatVolume;
                    MicVolume = cfg.MicVolume;

                    MasterMuted = cfg.MasterMuted;
                    GameMuted = cfg.GameMuted;
                    MediaMuted = cfg.MediaMuted;
                    ChatMuted = cfg.ChatMuted;
                    MicMuted = cfg.MicMuted;

                    ChatMixBalance = cfg.ChatMixBalance;
                }
            }
            finally
            {
                _isExternalUpdate = false;
            }

            SyncMixerService();
            RebindSelectedDevices(imported: true);
            RefreshCategorizedLists();
        }

        public void RebindSelectedDevices() => RebindSelectedDevices(imported: false);

        private void RebindSelectedDevices(bool imported, AudioDeviceModel? confirmedDefault = null, bool linkNotification = false)
        {
            string? prevMasterId = SelectedMasterDevice?.Id;
            string? prevGameId = SelectedGameDevice?.Id;
            string? prevMediaId = SelectedMediaDevice?.Id;
            string? prevChatId = SelectedChatDevice?.Id;

            string? cfgMasterId, cfgGameId, cfgMediaId, cfgChatId, cfgMicId;
            string? cfgMasterName, cfgGameName, cfgMediaName, cfgChatName, cfgMicName;
            bool syncAll;
            lock (_configService.SyncRoot)
            {
                var cfg = _configService.Config;
                cfgMasterId = cfg.MasterDeviceId;
                cfgGameId = cfg.GameDeviceId;
                cfgMediaId = cfg.MediaDeviceId;
                cfgChatId = cfg.ChatDeviceId;
                cfgMicId = cfg.MicDeviceId;
                cfgMasterName = cfg.MasterDeviceName;
                cfgGameName = cfg.GameDeviceName;
                cfgMediaName = cfg.MediaDeviceName;
                cfgChatName = cfg.ChatDeviceName;
                cfgMicName = cfg.MicDeviceName;
                syncAll = cfg.UseSameDeviceOnAllChannels;
            }

            _isInternalDeviceSwitch = true;
            try
            {
                // The live Windows endpoint takes precedence over a stale saved
                // ID (including after a failed switch or capture pairing).
                static AudioDeviceModel? Find(IEnumerable<AudioDeviceModel> devices, string? id) =>
                    string.IsNullOrEmpty(id) ? null : devices.FirstOrDefault(d => string.Equals(d.Id, id, StringComparison.OrdinalIgnoreCase));

                // Windows can still be playing through an excluded output
                // while automatic switching is off. Don't imply a switch to
                // the first eligible item, or prevent the user choosing it.
                var current = confirmedDefault ?? _deviceService.CurrentDefaultDevice;
                var liveMaster = confirmedDefault == null ? ActivePlaybackDevices.FirstOrDefault(d => d.IsDefault) : null;
                liveMaster ??= Find(ActivePlaybackDevices, current?.Id) ?? current;
                var targetMaster = liveMaster
                    ?? DeviceSwitchService.ResolveEndpointWithFallback(ActivePlaybackDevices, cfgMasterId, cfgMasterName, out _)
                    ?? ActivePlaybackDevices.FirstOrDefault();

                AudioDeviceModel? ChannelOutput(string? id, string? savedName, out bool healed)
                {
                    healed = false;
                    if (syncAll) return targetMaster;
                    return DeviceSwitchService.ResolveEndpointWithFallback(ActivePlaybackDevices, id, savedName, out healed) ?? targetMaster;
                }

                var targetGame = ChannelOutput(cfgGameId, cfgGameName, out bool healedGame);
                var targetMedia = ChannelOutput(cfgMediaId, cfgMediaName, out bool healedMedia);
                var targetChat = ChannelOutput(cfgChatId, cfgChatName, out bool healedChat);

                bool healedMic = false;
                var targetMic = CaptureDevices.FirstOrDefault(d => d.IsDefault)
                    ?? Find(CaptureDevices, _deviceService.CurrentDefaultCaptureDevice?.Id)
                    ?? DeviceSwitchService.ResolveEndpointWithFallback(CaptureDevices, cfgMicId, cfgMicName, out healedMic)
                    ?? CaptureDevices.FirstOrDefault();

                bool devicesChanged = !_lastBoundLinkMode.HasValue ||
                    !string.Equals(prevMasterId, targetMaster?.Id, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(prevGameId, targetGame?.Id, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(prevMediaId, targetMedia?.Id, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(prevChatId, targetChat?.Id, StringComparison.OrdinalIgnoreCase);

                bool masterSwitched = !imported &&
                    !string.IsNullOrEmpty(prevMasterId) &&
                    targetMaster != null &&
                    !string.Equals(prevMasterId, targetMaster.Id, StringComparison.OrdinalIgnoreCase);

#pragma warning disable MVVMTK0034
                _selectedMasterDevice = targetMaster;
                OnPropertyChanged(nameof(SelectedMasterDevice));

                _selectedGameDevice = targetGame;
                OnPropertyChanged(nameof(SelectedGameDevice));

                _selectedMediaDevice = targetMedia;
                OnPropertyChanged(nameof(SelectedMediaDevice));

                _selectedChatDevice = targetChat;
                OnPropertyChanged(nameof(SelectedChatDevice));

                _selectedMicDevice = targetMic;
                OnPropertyChanged(nameof(SelectedMicDevice));
#pragma warning restore MVVMTK0034

                bool healedAny = false;
                float? recalledMasterVolume = null;
                lock (_configService.SyncRoot)
                {
                    var cfg = _configService.Config;
                    static string? Norm(AudioDeviceModel? dev) =>
                        dev == null || string.IsNullOrWhiteSpace(dev.Name) ? null : DeviceSwitchService.NormalizeDeviceName(dev.Name);

                    // SetAppChannel and the session worker read the stored
                    // Master ID. Align it with Windows when loading a backup
                    // or starting up, without switching or rewriting split IDs.
                    if (liveMaster is { Id.Length: > 0 } && (imported || !_lastBoundLinkMode.HasValue || confirmedDefault != null)
                        && cfg.MasterDeviceId == cfgMasterId)
                    {
                        cfg.MasterDeviceId = liveMaster.Id;
                        cfg.MasterDeviceName = Norm(liveMaster) ?? cfg.MasterDeviceName;
                        if (syncAll)
                        {
                            cfg.GameDeviceId = cfg.MediaDeviceId = cfg.ChatDeviceId = liveMaster.Id;
                            cfg.GameDeviceName = cfg.MediaDeviceName = cfg.ChatDeviceName = cfg.MasterDeviceName;
                        }
                    }
                    else if (SelectedMasterDevice != null && string.IsNullOrEmpty(cfg.MasterDeviceId))
                    {
                        cfg.MasterDeviceId = SelectedMasterDevice.Id;
                        cfg.MasterDeviceName = Norm(SelectedMasterDevice);
                    }

                    if (SelectedGameDevice != null && (string.IsNullOrEmpty(cfg.GameDeviceId) || healedGame))
                    {
                        cfg.GameDeviceId = SelectedGameDevice.Id;
                        cfg.GameDeviceName = Norm(SelectedGameDevice);
                        if (healedGame) healedAny = true;
                    }
                    else if (SelectedGameDevice != null && string.IsNullOrEmpty(cfg.GameDeviceName))
                    {
                        cfg.GameDeviceName = Norm(SelectedGameDevice);
                    }

                    if (SelectedMediaDevice != null && (string.IsNullOrEmpty(cfg.MediaDeviceId) || healedMedia))
                    {
                        cfg.MediaDeviceId = SelectedMediaDevice.Id;
                        cfg.MediaDeviceName = Norm(SelectedMediaDevice);
                        if (healedMedia) healedAny = true;
                    }
                    else if (SelectedMediaDevice != null && string.IsNullOrEmpty(cfg.MediaDeviceName))
                    {
                        cfg.MediaDeviceName = Norm(SelectedMediaDevice);
                    }

                    if (SelectedChatDevice != null && (string.IsNullOrEmpty(cfg.ChatDeviceId) || healedChat))
                    {
                        cfg.ChatDeviceId = SelectedChatDevice.Id;
                        cfg.ChatDeviceName = Norm(SelectedChatDevice);
                        if (healedChat) healedAny = true;
                    }
                    else if (SelectedChatDevice != null && string.IsNullOrEmpty(cfg.ChatDeviceName))
                    {
                        cfg.ChatDeviceName = Norm(SelectedChatDevice);
                    }

                    if (SelectedMicDevice != null && (string.IsNullOrEmpty(cfg.MicDeviceId) || healedMic))
                    {
                        cfg.MicDeviceId = SelectedMicDevice.Id;
                        cfg.MicDeviceName = Norm(SelectedMicDevice);
                        if (healedMic) healedAny = true;
                    }
                    else if (SelectedMicDevice != null && string.IsNullOrEmpty(cfg.MicDeviceName))
                    {
                        cfg.MicDeviceName = Norm(SelectedMicDevice);
                    }

                    if (masterSwitched && targetMaster != null && cfg.TryGetRememberedDeviceVolume(targetMaster.Name, out float remembered))
                    {
                        recalledMasterVolume = remembered;
                        cfg.MasterVolume = remembered;
                    }
                }

                if (recalledMasterVolume.HasValue)
                {
                    _isExternalUpdate = true;
                    try
                    {
                        MasterVolume = recalledMasterVolume.Value;
                        _mixerService.MasterVolume = recalledMasterVolume.Value;
                    }
                    finally
                    {
                        _isExternalUpdate = false;
                    }
                }

                if (healedAny)
                {
                    QueueSave();
                }

                // A backup can change app assignments without moving any of
                // the pickers. Resolve those assignments on the audio worker.
                if (targetMaster == null) return;
                bool importedLink = imported && syncAll && _lastBoundLinkMode == false;
                _lastBoundLinkMode = syncAll;
                if (devicesChanged || imported)
                {
                    // Direct link actions have already queued the clear.
                    if (syncAll && !linkNotification && (devicesChanged || importedLink))
                    {
                        _routingService.ClearAllPersistedEndpoints();
                    }
                    else if (!syncAll)
                    {
                        EnforceAllChannelRoutes();
                    }

                    string masterId = targetMaster.Id;
                    Task.Run(async () =>
                    {
                        try
                        {
                            await _routingService.FlushAsync();
                            if (devicesChanged) _mixerService.RebindEndpoint(masterId);
                            if (imported) _mixerService.RefreshSessions();
                        }
                        catch { }
                    });
                }
            }
            finally
            {
                _isInternalDeviceSwitch = false;
            }
        }

        private HashSet<string> GetChannelProcessNames(AppChannel channel, ObservableCollection<AppSessionModel> channelSessions)
        {
            string channelKey = channel switch
            {
                AppChannel.Media => "media",
                AppChannel.Chat => "chat",
                AppChannel.Game => "game",
                _ => "master"
            };

            var apps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var s in channelSessions)
            {
                if (!string.IsNullOrEmpty(s.ProcessName)) apps.Add(s.ProcessName);
            }
            foreach (var s in AllSessions.Where(a => a.Channel == channel))
            {
                if (!string.IsNullOrEmpty(s.ProcessName)) apps.Add(s.ProcessName);
            }
            lock (_configService.SyncRoot)
            {
                foreach (var kv in _configService.Config.AppChannelAssignments)
                {
                    if (string.Equals(kv.Value, channelKey, StringComparison.OrdinalIgnoreCase))
                    {
                        apps.Add(kv.Key);
                    }
                    else
                    {
                        // Live sessions can still have the prior channel while
                        // the session worker is applying imported assignments.
                        apps.Remove(kv.Key);
                    }
                }
            }
            return apps;
        }

        public void EnforceAllChannelRoutes()
        {
            bool useSame;
            string? gameDevId, mediaDevId, chatDevId;
            lock (_configService.SyncRoot)
            {
                var cfg = _configService.Config;
                useSame = cfg.UseSameDeviceOnAllChannels;
                gameDevId = SelectedGameDevice?.Id ?? cfg.GameDeviceId;
                mediaDevId = SelectedMediaDevice?.Id ?? cfg.MediaDeviceId;
                chatDevId = SelectedChatDevice?.Id ?? cfg.ChatDeviceId;
            }
            if (useSame) return;

            if (SelectedMasterDevice is { Id.Length: > 0 } master)
                _routingService.RouteAppsToDevice(GetChannelProcessNames(AppChannel.Master, MasterSessions), master.Id);
            var gameApps = GetChannelProcessNames(AppChannel.Game, GameSessions);
            var mediaApps = GetChannelProcessNames(AppChannel.Media, MediaSessions);
            var chatApps = GetChannelProcessNames(AppChannel.Chat, ChatSessions);

            if (!string.IsNullOrEmpty(gameDevId)) _routingService.RouteAppsToDevice(gameApps, gameDevId);
            if (!string.IsNullOrEmpty(mediaDevId)) _routingService.RouteAppsToDevice(mediaApps, mediaDevId);
            if (!string.IsNullOrEmpty(chatDevId)) _routingService.RouteAppsToDevice(chatApps, chatDevId);
        }

        private void HandleChannelDeviceChanged(AppChannel channel, AudioDeviceModel? value)
        {
            if (_isInternalDeviceSwitch || value == null) return;

            bool? syncModeChangedTo = null;
            lock (_configService.SyncRoot)
            {
                var cfg = _configService.Config;
                string? currentSaved = channel switch
                {
                    AppChannel.Game => cfg.GameDeviceId,
                    AppChannel.Media => cfg.MediaDeviceId,
                    AppChannel.Chat => cfg.ChatDeviceId,
                    _ => null
                };
                if (cfg.UseSameDeviceOnAllChannels && SelectedMasterDevice != null)
                {
                    // A linked config may have been imported with old split IDs.
                    // Start an explicit split from what the pickers actually show.
                    cfg.GameDeviceId = cfg.MediaDeviceId = cfg.ChatDeviceId = SelectedMasterDevice.Id;
                    string normMaster = DeviceSwitchService.NormalizeDeviceName(SelectedMasterDevice.Name);
                    cfg.GameDeviceName = cfg.MediaDeviceName = cfg.ChatDeviceName = string.IsNullOrEmpty(normMaster) ? null : normMaster;
                    currentSaved = SelectedMasterDevice.Id;
                }
                if (string.Equals(currentSaved, value.Id, StringComparison.OrdinalIgnoreCase)) return;

                string? normalizedValName = string.IsNullOrWhiteSpace(value.Name) ? null : DeviceSwitchService.NormalizeDeviceName(value.Name);
                switch (channel)
                {
                    case AppChannel.Game: cfg.GameDeviceId = value.Id; cfg.GameDeviceName = normalizedValName; break;
                    case AppChannel.Media: cfg.MediaDeviceId = value.Id; cfg.MediaDeviceName = normalizedValName; break;
                    case AppChannel.Chat: cfg.ChatDeviceId = value.Id; cfg.ChatDeviceName = normalizedValName; break;
                }

                string? masterId = SelectedMasterDevice?.Id ?? cfg.MasterDeviceId;
                if (!string.IsNullOrEmpty(masterId))
                {
                    bool allMatchMaster =
                        string.Equals(cfg.GameDeviceId, masterId, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(cfg.MediaDeviceId, masterId, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(cfg.ChatDeviceId, masterId, StringComparison.OrdinalIgnoreCase);

                    if (!allMatchMaster && cfg.UseSameDeviceOnAllChannels)
                    {
                        cfg.UseSameDeviceOnAllChannels = false;
                        syncModeChangedTo = false;
                    }
                    else if (allMatchMaster && !cfg.UseSameDeviceOnAllChannels)
                    {
                        cfg.UseSameDeviceOnAllChannels = true;
                        syncModeChangedTo = true;
                    }
                }
            }

            if (syncModeChangedTo.HasValue)
            {
                _configService.NotifyUseSameDeviceChanged(syncModeChangedTo.Value);
            }

            QueueSave();

            if (syncModeChangedTo == true)
            {
                _routingService.ClearAllPersistedEndpoints();
            }
            else
            {
                EnforceAllChannelRoutes();
            }

            Task.Run(async () =>
            {
                try
                {
                    await _routingService.FlushAsync();
                    _mixerService.RebindEndpoint(force: true);
                }
                catch { }
            });
        }

        partial void OnSelectedGameDeviceChanged(AudioDeviceModel? value) =>
            HandleChannelDeviceChanged(AppChannel.Game, value);

        partial void OnSelectedMediaDeviceChanged(AudioDeviceModel? value) =>
            HandleChannelDeviceChanged(AppChannel.Media, value);

        partial void OnSelectedChatDeviceChanged(AudioDeviceModel? value) =>
            HandleChannelDeviceChanged(AppChannel.Chat, value);

        partial void OnSelectedMicDeviceChanged(AudioDeviceModel? value)
        {
            if (_isInternalDeviceSwitch || value == null || string.IsNullOrEmpty(value.Id)) return;

            // A saved preference may already name this input even though the
            // live input differs. Only an explicit change invokes this setter.
            string micId = value.Id;
            string? micName = string.IsNullOrWhiteSpace(value.Name) ? null : DeviceSwitchService.NormalizeDeviceName(value.Name);
            string? previousMicId;
            string? previousMicName;
            SwitchError = string.Empty;
            lock (_configService.SyncRoot)
            {
                previousMicId = _configService.Config.MicDeviceId;
                previousMicName = _configService.Config.MicDeviceName;
                _configService.Config.MicDeviceId = micId;
                _configService.Config.MicDeviceName = micName;
            }
            QueueSave();

            Task.Run(() =>
            {
                bool switched = false;
                try
                {
                    switched = _deviceService.SwitchCaptureDevice(micId);
                }
                catch { }

                if (!switched)
                {
                    lock (_configService.SyncRoot)
                    {
                        if (string.Equals(_configService.Config.MicDeviceId, micId, StringComparison.OrdinalIgnoreCase))
                        {
                            var liveCap = _deviceService.CurrentDefaultCaptureDevice;
                            _configService.Config.MicDeviceId = liveCap?.Id ?? previousMicId;
                            _configService.Config.MicDeviceName = liveCap != null ? DeviceSwitchService.NormalizeDeviceName(liveCap.Name) : previousMicName;
                        }
                    }
                    _deviceService.RefreshDevices();
                    App.Current?.Dispatcher?.BeginInvoke(() =>
                    {
                        SwitchError = "Could not switch microphone. Check the device and try again.";
                        RebindSelectedDevices();
                    });
                }
            });
        }

        private void SyncMixerService()
        {
            _mixerService.MasterVolume = MasterVolume;
            _mixerService.GameVolume = GameVolume;
            _mixerService.MediaVolume = MediaVolume;
            _mixerService.ChatVolume = ChatVolume;
            _mixerService.MicVolume = MicVolume;

            _mixerService.MasterMuted = MasterMuted;
            _mixerService.GameMuted = GameMuted;
            _mixerService.MediaMuted = MediaMuted;
            _mixerService.ChatMuted = ChatMuted;
            _mixerService.MicMuted = MicMuted;

            _mixerService.ChatMixBalance = ChatMixBalance;
        }

        public void UpdatePeaks()
        {
            MasterPeak = _mixerService.MasterPeak;
            GamePeak = _mixerService.GamePeak;
            MediaPeak = _mixerService.MediaPeak;
            ChatPeak = _mixerService.ChatPeak;
            MicPeak = _mixerService.MicPeak;
        }

        public void ResetPeaks()
        {
            MasterPeak = 0f;
            GamePeak = 0f;
            MediaPeak = 0f;
            ChatPeak = 0f;
            MicPeak = 0f;
        }

        private void QueueSave()
        {
            if (App.Current?.Dispatcher?.CheckAccess() == false)
            {
                App.Current.Dispatcher.BeginInvoke(QueueSave);
                return;
            }
            _saveDebounceTimer.Stop();
            _saveDebounceTimer.Start();
        }

        private void OnMasterVolumeExternalChanged(object? sender, (float volume, bool isMuted) e)
        {
            App.Current?.Dispatcher?.InvokeAsync(() =>
            {
                _isExternalUpdate = true;
                try
                {
                    MasterVolume = e.volume;
                    MasterMuted = e.isMuted;
                    lock (_configService.SyncRoot)
                    {
                        _configService.Config.MasterVolume = e.volume;
                        _configService.Config.MasterMuted = e.isMuted;
                    }
                    QueueSave();
                }
                finally
                {
                    _isExternalUpdate = false;
                }
            });
        }

        partial void OnMasterVolumeChanged(float value)
        {
            if (_isExternalUpdate) return;
            _mixerService.MasterVolume = value;
            string? activeName = !IsSwitchingMaster ? SelectedMasterDevice?.Name : null;
            lock (_configService.SyncRoot)
            {
                _configService.Config.MasterVolume = value;
                if (!string.IsNullOrWhiteSpace(activeName))
                {
                    _configService.Config.SetRememberedDeviceVolume(activeName, value);
                }
            }
            QueueSave();
        }

        partial void OnGameVolumeChanged(float value)
        {
            if (_isExternalUpdate) return;
            _mixerService.GameVolume = value;
            lock (_configService.SyncRoot) { _configService.Config.GameVolume = value; }
            QueueSave();
        }

        partial void OnMediaVolumeChanged(float value)
        {
            if (_isExternalUpdate) return;
            _mixerService.MediaVolume = value;
            lock (_configService.SyncRoot) { _configService.Config.MediaVolume = value; }
            QueueSave();
        }

        partial void OnChatVolumeChanged(float value)
        {
            if (_isExternalUpdate) return;
            _mixerService.ChatVolume = value;
            lock (_configService.SyncRoot) { _configService.Config.ChatVolume = value; }
            QueueSave();
        }

        partial void OnMicVolumeChanged(float value)
        {
            if (_isExternalUpdate) return;
            _mixerService.MicVolume = value;
            lock (_configService.SyncRoot) { _configService.Config.MicVolume = value; }
            QueueSave();
        }

        partial void OnMasterMutedChanged(bool value)
        {
            if (_isExternalUpdate) return;
            _mixerService.MasterMuted = value;
            lock (_configService.SyncRoot) { _configService.Config.MasterMuted = value; }
            QueueSave();
        }

        partial void OnGameMutedChanged(bool value)
        {
            if (_isExternalUpdate) return;
            _mixerService.GameMuted = value;
            lock (_configService.SyncRoot) { _configService.Config.GameMuted = value; }
            QueueSave();
        }

        partial void OnMediaMutedChanged(bool value)
        {
            if (_isExternalUpdate) return;
            _mixerService.MediaMuted = value;
            lock (_configService.SyncRoot) { _configService.Config.MediaMuted = value; }
            QueueSave();
        }

        partial void OnChatMutedChanged(bool value)
        {
            if (_isExternalUpdate) return;
            _mixerService.ChatMuted = value;
            lock (_configService.SyncRoot) { _configService.Config.ChatMuted = value; }
            QueueSave();
        }

        partial void OnMicMutedChanged(bool value)
        {
            if (_isExternalUpdate) return;
            _mixerService.MicMuted = value;
            lock (_configService.SyncRoot) { _configService.Config.MicMuted = value; }
            QueueSave();
        }

        // The view smooths hardware reports only. All sources still apply and
        // persist the exact balance through OnChatMixBalanceChanged.
        internal bool IsApplyingHardwareBalance { get; private set; }

        public void SetChatMixFromHardware(float balance)
        {
            float clamped = Math.Clamp(balance, -1f, 1f);
            if (Math.Abs(ChatMixBalance - clamped) < 0.001f) return;
            IsApplyingHardwareBalance = true;
            try
            {
                ChatMixBalance = clamped;
            }
            finally
            {
                IsApplyingHardwareBalance = false;
            }
        }

        partial void OnChatMixBalanceChanged(float value)
        {
            if (_isExternalUpdate) return;
            _mixerService.ChatMixBalance = value;
            lock (_configService.SyncRoot) { _configService.Config.ChatMixBalance = value; }
            QueueSave();
        }

        [RelayCommand]
        public void ToggleMasterMute() => MasterMuted = !MasterMuted;

        [RelayCommand]
        public void ToggleGameMute() => GameMuted = !GameMuted;

        [RelayCommand]
        public void ToggleMediaMute() => MediaMuted = !MediaMuted;

        [RelayCommand]
        public void ToggleChatMute() => ChatMuted = !ChatMuted;

        [RelayCommand]
        public void ToggleMicMute() => MicMuted = !MicMuted;

        [RelayCommand]
        public void CenterBalance() => ChatMixBalance = 0;

        public void MoveAppToChannel(AppSessionModel app, AppChannel targetChannel)
        {
            if (targetChannel == AppChannel.Mic || app == null || string.IsNullOrEmpty(app.ProcessName)
                || !AllSessions.Contains(app) || app.Channel == targetChannel) return;
            _mixerService.SetAppChannel(app, targetChannel);
            RefreshCategorizedLists();
        }

        private static void DiffSessionCollection(ObservableCollection<AppSessionModel> target, List<AppSessionModel> desired)
        {
            for (int i = target.Count - 1; i >= 0; i--)
            {
                if (!desired.Contains(target[i]))
                {
                    target.RemoveAt(i);
                }
            }

            foreach (var item in desired)
            {
                if (!target.Contains(item))
                {
                    target.Add(item);
                }
            }
        }

        public void RefreshCategorizedLists()
        {
            var disp = App.Current?.Dispatcher;
            if (disp == null) return;

            Action act = () =>
            {
                var master = new List<AppSessionModel>();
                var game = new List<AppSessionModel>();
                var media = new List<AppSessionModel>();
                var chat = new List<AppSessionModel>();

                foreach (var s in _mixerService.ActiveSessions)
                {
                    switch (s.Channel)
                    {
                        case AppChannel.Chat: chat.Add(s); break;
                        case AppChannel.Media: media.Add(s); break;
                        case AppChannel.Game: game.Add(s); break;
                        default: master.Add(s); break;
                    }
                }

                // Diff in-place so existing WPF app pills keep their containers, hover, and drag state
                DiffSessionCollection(MasterSessions, master);
                DiffSessionCollection(GameSessions, game);
                DiffSessionCollection(MediaSessions, media);
                DiffSessionCollection(ChatSessions, chat);
            };

            if (disp.CheckAccess())
            {
                act();
            }
            else
            {
                disp.BeginInvoke(act);
            }
        }
    }
}

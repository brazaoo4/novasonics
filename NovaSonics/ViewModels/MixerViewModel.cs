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
        private bool _hasPerformedInitialRebind;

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
                App.Current?.Dispatcher?.BeginInvoke(RebindSelectedDevices);
            };
            RefreshCategorizedLists();
        }

        private void OnDefaultDeviceChanged(object? sender, AudioDeviceModel dev)
        {
            var disp = App.Current?.Dispatcher;
            if (disp == null) return;

            Action act = () =>
            {
                _isInternalDeviceSwitch = true;
                try
                {
                    var activeDev = ActivePlaybackDevices.FirstOrDefault(d => string.Equals(d.Id, dev.Id, StringComparison.OrdinalIgnoreCase)) ?? dev;

                    bool syncAll;
                    string? gameDevId, mediaDevId, chatDevId;
                    lock (_configService.SyncRoot)
                    {
                        var cfg = _configService.Config;
                        syncAll = cfg.UseSameDeviceOnAllChannels;
                        if (syncAll)
                        {
                            cfg.GameDeviceId = activeDev.Id;
                            cfg.MediaDeviceId = activeDev.Id;
                            cfg.ChatDeviceId = activeDev.Id;
                        }
                        gameDevId = cfg.GameDeviceId;
                        mediaDevId = cfg.MediaDeviceId;
                        chatDevId = cfg.ChatDeviceId;
                    }

#pragma warning disable MVVMTK0034
                    _selectedMasterDevice = activeDev;
                    OnPropertyChanged(nameof(SelectedMasterDevice));

                    if (syncAll)
                    {
                        _selectedGameDevice = activeDev;
                        _selectedMediaDevice = activeDev;
                        _selectedChatDevice = activeDev;
                        OnPropertyChanged(nameof(SelectedGameDevice));
                        OnPropertyChanged(nameof(SelectedMediaDevice));
                        OnPropertyChanged(nameof(SelectedChatDevice));
                        _configService.Save();

                        _routingService.ClearAllPersistedEndpoints();
                    }
                    else
                    {
                        _selectedGameDevice = (!string.IsNullOrEmpty(gameDevId)
                            ? ActivePlaybackDevices.FirstOrDefault(d => string.Equals(d.Id, gameDevId, StringComparison.OrdinalIgnoreCase))
                            : null) ?? activeDev;
                        _selectedMediaDevice = (!string.IsNullOrEmpty(mediaDevId)
                            ? ActivePlaybackDevices.FirstOrDefault(d => string.Equals(d.Id, mediaDevId, StringComparison.OrdinalIgnoreCase))
                            : null) ?? activeDev;
                        _selectedChatDevice = (!string.IsNullOrEmpty(chatDevId)
                            ? ActivePlaybackDevices.FirstOrDefault(d => string.Equals(d.Id, chatDevId, StringComparison.OrdinalIgnoreCase))
                            : null) ?? activeDev;

                        OnPropertyChanged(nameof(SelectedGameDevice));
                        OnPropertyChanged(nameof(SelectedMediaDevice));
                        OnPropertyChanged(nameof(SelectedChatDevice));

                        EnforceAllChannelRoutes();
                    }
#pragma warning restore MVVMTK0034

                    string masterId = activeDev.Id;
                    Task.Run(async () =>
                    {
                        try
                        {
                            await _routingService.FlushAsync();
                            _mixerService.RebindEndpoint(masterId);
                        }
                        catch { }
                    });
                }
                finally
                {
                    _isInternalDeviceSwitch = false;
                }
            };

            if (disp.CheckAccess()) act();
            else disp.BeginInvoke(act);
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
            RebindSelectedDevices();
            RefreshCategorizedLists();
        }

        public void RebindSelectedDevices()
        {
            string? prevMasterId = SelectedMasterDevice?.Id;
            string? prevGameId = SelectedGameDevice?.Id;
            string? prevMediaId = SelectedMediaDevice?.Id;
            string? prevChatId = SelectedChatDevice?.Id;

            var defOut = ActivePlaybackDevices.FirstOrDefault(d => d.IsDefault)
                         ?? ActivePlaybackDevices.FirstOrDefault(d => string.Equals(d.Id, _deviceService.CurrentDefaultDevice?.Id, StringComparison.OrdinalIgnoreCase))
                         ?? ActivePlaybackDevices.FirstOrDefault()
                         ?? _deviceService.CurrentDefaultDevice
                         ?? PlaybackDevices.FirstOrDefault(d => d.IsOnline)
                         ?? PlaybackDevices.FirstOrDefault();

            var defIn = CaptureDevices.FirstOrDefault(d => d.IsDefault)
                        ?? CaptureDevices.FirstOrDefault(d => string.Equals(d.Id, _deviceService.CurrentDefaultCaptureDevice?.Id, StringComparison.OrdinalIgnoreCase))
                        ?? CaptureDevices.FirstOrDefault();

            string? cfgMasterId, cfgGameId, cfgMediaId, cfgChatId, cfgMicId;
            bool syncAll;
            lock (_configService.SyncRoot)
            {
                var cfg = _configService.Config;
                cfgMasterId = cfg.MasterDeviceId;
                cfgGameId = cfg.GameDeviceId;
                cfgMediaId = cfg.MediaDeviceId;
                cfgChatId = cfg.ChatDeviceId;
                cfgMicId = cfg.MicDeviceId;
                syncAll = cfg.UseSameDeviceOnAllChannels;
            }

            _isInternalDeviceSwitch = true;
            try
            {
                var targetMaster = (!string.IsNullOrEmpty(cfgMasterId)
                    ? ActivePlaybackDevices.FirstOrDefault(d => string.Equals(d.Id, cfgMasterId, StringComparison.OrdinalIgnoreCase))
                    : null) ?? defOut;

                var targetGame = syncAll
                    ? (targetMaster ?? defOut)
                    : ((!string.IsNullOrEmpty(cfgGameId)
                        ? ActivePlaybackDevices.FirstOrDefault(d => string.Equals(d.Id, cfgGameId, StringComparison.OrdinalIgnoreCase))
                        : null) ?? targetMaster ?? defOut);

                var targetMedia = syncAll
                    ? (targetMaster ?? defOut)
                    : ((!string.IsNullOrEmpty(cfgMediaId)
                        ? ActivePlaybackDevices.FirstOrDefault(d => string.Equals(d.Id, cfgMediaId, StringComparison.OrdinalIgnoreCase))
                        : null) ?? targetMaster ?? defOut);

                var targetChat = syncAll
                    ? (targetMaster ?? defOut)
                    : ((!string.IsNullOrEmpty(cfgChatId)
                        ? ActivePlaybackDevices.FirstOrDefault(d => string.Equals(d.Id, cfgChatId, StringComparison.OrdinalIgnoreCase))
                        : null) ?? targetMaster ?? defOut);

                var targetMic = (!string.IsNullOrEmpty(cfgMicId)
                    ? CaptureDevices.FirstOrDefault(d => string.Equals(d.Id, cfgMicId, StringComparison.OrdinalIgnoreCase))
                    : null) ?? defIn;

                bool devicesChanged = !_hasPerformedInitialRebind ||
                    !string.Equals(prevMasterId, targetMaster?.Id, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(prevGameId, targetGame?.Id, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(prevMediaId, targetMedia?.Id, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(prevChatId, targetChat?.Id, StringComparison.OrdinalIgnoreCase);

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

                lock (_configService.SyncRoot)
                {
                    var cfg = _configService.Config;
                    if (SelectedMasterDevice != null && string.IsNullOrEmpty(cfg.MasterDeviceId))
                        cfg.MasterDeviceId = SelectedMasterDevice.Id;
                    if (SelectedGameDevice != null && string.IsNullOrEmpty(cfg.GameDeviceId))
                        cfg.GameDeviceId = SelectedGameDevice.Id;
                    if (SelectedMediaDevice != null && string.IsNullOrEmpty(cfg.MediaDeviceId))
                        cfg.MediaDeviceId = SelectedMediaDevice.Id;
                    if (SelectedChatDevice != null && string.IsNullOrEmpty(cfg.ChatDeviceId))
                        cfg.ChatDeviceId = SelectedChatDevice.Id;
                    if (SelectedMicDevice != null && string.IsNullOrEmpty(cfg.MicDeviceId))
                        cfg.MicDeviceId = SelectedMicDevice.Id;
                }

                if (devicesChanged && targetMaster != null)
                {
                    _hasPerformedInitialRebind = true;
                    if (syncAll)
                    {
                        _routingService.ClearAllPersistedEndpoints();
                    }
                    else
                    {
                        EnforceAllChannelRoutes();
                    }

                    string masterId = targetMaster.Id;
                    Task.Run(async () =>
                    {
                        try
                        {
                            await _routingService.FlushAsync();
                            _mixerService.RebindEndpoint(masterId);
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
                if (string.Equals(currentSaved, value.Id, StringComparison.OrdinalIgnoreCase)) return;

                switch (channel)
                {
                    case AppChannel.Game: cfg.GameDeviceId = value.Id; break;
                    case AppChannel.Media: cfg.MediaDeviceId = value.Id; break;
                    case AppChannel.Chat: cfg.ChatDeviceId = value.Id; break;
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
            if (_isInternalDeviceSwitch || value == null) return;

            lock (_configService.SyncRoot)
            {
                if (string.Equals(_configService.Config.MicDeviceId, value.Id, StringComparison.OrdinalIgnoreCase)) return;
                _configService.Config.MicDeviceId = value.Id;
            }

            string micId = value.Id;
            QueueSave();

            Task.Run(() =>
            {
                try
                {
                    _deviceService.SwitchCaptureDevice(micId);
                }
                catch { }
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
            lock (_configService.SyncRoot) { _configService.Config.MasterVolume = value; }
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

        public void SetChatMixFromHardware(float balance)
        {
            float clamped = Math.Clamp(balance, -1f, 1f);
            if (Math.Abs(ChatMixBalance - clamped) < 0.001f) return;
            _isExternalUpdate = true;
            try
            {
                ChatMixBalance = clamped;
                _mixerService.ChatMixBalance = clamped;
                lock (_configService.SyncRoot) { _configService.Config.ChatMixBalance = clamped; }
                QueueSave();
            }
            finally
            {
                _isExternalUpdate = false;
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

        public void MoveAppToChannel(AppSessionModel app, AppChannel targetChannel)
        {
            if (app == null || string.IsNullOrEmpty(app.ProcessName) || !AllSessions.Contains(app) || app.Channel == targetChannel) return;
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

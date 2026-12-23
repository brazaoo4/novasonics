using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NovaSonics.Models;
using NovaSonics.Services;
using NovaSonics.Services.Interop;

namespace NovaSonics.ViewModels
{
    public partial class DeviceManagerViewModel : ObservableObject
    {
        private readonly IDeviceSwitchService _deviceService;
        private readonly IConfigService _configService;
        private readonly INotificationService? _notificationService;
        private readonly IAudioRoutingService? _routingService;
        private bool _isReloadingConfig;

        public ObservableCollection<AudioDeviceModel> PriorityDevices { get; } = new();
        public ObservableCollection<AudioDeviceModel> ExcludedDevices { get; } = new();

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(PriorityHint))]
        private bool _autoSwitchEnabled;

        public string PriorityHint => AutoSwitchEnabled
            ? "Drag to reorder. The first available output plays immediately."
            : "Drag to reorder. Turn on Auto-switch to follow this order.";

        [ObservableProperty]
        private bool _autoSwitchAtBoot;

        [ObservableProperty]
        private bool _autoSwitchOnPowerOff;

        [ObservableProperty]
        private bool _useSameDeviceOnAllChannels;

        public DeviceManagerViewModel(
            IDeviceSwitchService deviceService,
            IConfigService configService,
            INotificationService? notificationService = null,
            IAudioRoutingService? routingService = null)
        {
            _deviceService = deviceService;
            _configService = configService;
            _notificationService = notificationService;
            _routingService = routingService;

            lock (_configService.SyncRoot)
            {
                var cfg = _configService.Config;
                _autoSwitchEnabled = cfg.AutoSwitchEnabled;
                _autoSwitchAtBoot = cfg.AutoSwitchAtBoot;
                _autoSwitchOnPowerOff = cfg.AutoSwitchOnPowerOff;
                _useSameDeviceOnAllChannels = cfg.UseSameDeviceOnAllChannels;
            }

            _deviceService.DefaultDeviceChanged += (s, dev) => SyncListsFromService();
            _deviceService.DevicesRefreshed += (s, e) => SyncListsFromService();

            _configService.UseSameDeviceOnAllChannelsChanged += (s, newVal) =>
            {
                System.Windows.Application.Current?.Dispatcher?.BeginInvoke(() =>
                {
                    _isReloadingConfig = true;
                    try { UseSameDeviceOnAllChannels = newVal; }
                    finally { _isReloadingConfig = false; }
                });
            };

            SyncListsFromService();
        }

        public void ReloadFromConfig()
        {
            _isReloadingConfig = true;
            try
            {
                lock (_configService.SyncRoot)
                {
                    var cfg = _configService.Config;
                    AutoSwitchEnabled = cfg.AutoSwitchEnabled;
                    AutoSwitchAtBoot = cfg.AutoSwitchAtBoot;
                    AutoSwitchOnPowerOff = cfg.AutoSwitchOnPowerOff;
                    UseSameDeviceOnAllChannels = cfg.UseSameDeviceOnAllChannels;
                }
            }
            finally
            {
                _isReloadingConfig = false;
            }

            RefreshLists();
        }

        [RelayCommand]
        public void CleanVolumeMixer()
        {
            _ = CleanVolumeMixerAsync();
        }

        internal async Task CleanVolumeMixerAsync()
        {
            try
            {
                await Task.Run(async () =>
                {
                    if (_routingService != null)
                    {
                        _routingService.ClearAllPersistedEndpoints();
                        await _routingService.FlushAsync();
                    }
                    else
                    {
                        AudioPolicyConfigInterop.ClearAllPersistedEndpoints();
                    }

                    int purged = _deviceService.PurgeStalePropertyStoreKeys();
                    _notificationService?.ShowCustomToast("Volume Mixer Cleaned", $"Purged {purged} duplicate / ghost audio entries from Windows and reset per-app routing.");
                    _deviceService.RefreshDevices();
                });
            }
            catch (Exception ex)
            {
                App.LogCrash("CleanVolumeMixer", ex);
            }
        }

        public void RefreshLists()
        {
            SyncListsFromService();
            Task.Run(() => _deviceService.RefreshDevices());
        }

        public void SyncListsFromService()
        {
            void Update()
            {
                var sorted = _deviceService.PlaybackDevices.OrderBy(d => d.PriorityOrder).ToList();
                var newPriority = sorted.Where(d => !d.IsExcluded).ToList();
                var newExcluded = sorted.Where(d => d.IsExcluded).ToList();

                CoreAudioHelper.SyncDeviceCollection(PriorityDevices, newPriority);
                CoreAudioHelper.SyncDeviceCollection(ExcludedDevices, newExcluded);
            }

            if (System.Windows.Application.Current?.Dispatcher?.CheckAccess() == false)
            {
                System.Windows.Application.Current.Dispatcher.BeginInvoke(Update);
            }
            else
            {
                Update();
            }
        }

        private void SyncPriorityOrdersAcrossCollections()
        {
            for (int i = 0; i < PriorityDevices.Count; i++)
            {
                PriorityDevices[i].PriorityOrder = i;
            }

            void ApplyToCollection(ObservableCollection<AudioDeviceModel> target)
            {
                foreach (var d in target)
                {
                    for (int i = 0; i < PriorityDevices.Count; i++)
                    {
                        if (CoreAudioHelper.IsSameDevice(d, PriorityDevices[i]))
                        {
                            d.PriorityOrder = i;
                            break;
                        }
                    }
                }
            }

            ApplyToCollection(_deviceService.PlaybackDevices);
            ApplyToCollection(_deviceService.ActivePlaybackDevices);
        }

        [RelayCommand]
        public void MoveUp(AudioDeviceModel device)
        {
            int index = PriorityDevices.IndexOf(device);
            if (index > 0)
            {
                PriorityDevices.Move(index, index - 1);
                SavePriorityList();
            }
        }

        [RelayCommand]
        public void MoveDown(AudioDeviceModel device)
        {
            int index = PriorityDevices.IndexOf(device);
            if (index >= 0 && index < PriorityDevices.Count - 1)
            {
                PriorityDevices.Move(index, index + 1);
                SavePriorityList();
            }
        }

        public void ReorderPriorityDevice(AudioDeviceModel source, AudioDeviceModel target)
        {
            if (source == null || target == null || ReferenceEquals(source, target)) return;
            int newIndex = PriorityDevices.IndexOf(target);
            if (newIndex < 0) return;
            if (source.IsExcluded)
            {
                // Save and evaluate Auto-switch only once, at the actual drop position.
                RestoreAt(source, newIndex);
                return;
            }
            int oldIndex = PriorityDevices.IndexOf(source);
            if (oldIndex >= 0 && oldIndex != newIndex)
            {
                PriorityDevices.Move(oldIndex, newIndex);
                SavePriorityList();
            }
        }

        [RelayCommand]
        public void ExcludeDevice(AudioDeviceModel device)
        {
            if (device == null || device.IsExcluded) return;
            device.IsExcluded = true;
            PriorityDevices.Remove(device);
            ExcludedDevices.Add(device);

            lock (_configService.SyncRoot)
            {
                if (!_configService.Config.ExcludedDevices.Contains(device.Name, StringComparer.OrdinalIgnoreCase))
                {
                    _configService.Config.ExcludedDevices.Add(device.Name);
                }
            }
            SavePriorityList();
        }

        [RelayCommand]
        public void RestoreDevice(AudioDeviceModel device) => RestoreAt(device, PriorityDevices.Count);

        private void RestoreAt(AudioDeviceModel device, int index)
        {
            if (device == null || !device.IsExcluded || !ExcludedDevices.Remove(device)) return;
            device.IsExcluded = false;
            PriorityDevices.Insert(index, device);

            lock (_configService.SyncRoot)
            {
                _configService.Config.ExcludedDevices.RemoveAll(n => MatchesDeviceOrAlias(device, n));
            }
            SavePriorityList();
        }

        [RelayCommand]
        public void RemoveOfflineDevice(AudioDeviceModel device)
        {
            if (device == null || device.IsOnline || !device.CanRemove) return;

            PriorityDevices.Remove(device);
            ExcludedDevices.Remove(device);

            lock (_configService.SyncRoot)
            {
                _configService.Config.PriorityDevices.RemoveAll(n => MatchesDeviceOrAlias(device, n));
                _configService.Config.ExcludedDevices.RemoveAll(n => MatchesDeviceOrAlias(device, n));
            }

            SyncPriorityOrdersAcrossCollections();
            _configService.Save();
            Task.Run(() => _deviceService.RefreshDevices());
        }

        private static bool MatchesDeviceOrAlias(AudioDeviceModel device, string configName)
        {
            if (string.IsNullOrWhiteSpace(configName)) return false;

            if (string.Equals(device.Name, configName, StringComparison.OrdinalIgnoreCase) ||
                DeviceSwitchService.NormalizedDeviceNameEquals(device.Name, configName))
            {
                return true;
            }

            if (device.AliasNames != null)
            {
                foreach (var alias in device.AliasNames)
                {
                    if (string.Equals(alias, configName, StringComparison.OrdinalIgnoreCase) ||
                        DeviceSwitchService.NormalizedDeviceNameEquals(alias, configName))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        [RelayCommand]
        public void SetDefault(AudioDeviceModel device)
        {
            if (device == null || !device.IsOnline || string.IsNullOrWhiteSpace(device.Id)) return;

            int oldIdx = PriorityDevices.IndexOf(device);
            if (oldIdx > 0)
            {
                PriorityDevices.Move(oldIdx, 0);
            }
            else if (oldIdx < 0)
            {
                PriorityDevices.Insert(0, device);
            }

            SyncPriorityOrdersAcrossCollections();

            var newOrder = PriorityDevices.Select(d => d.Name).ToList();
            lock (_configService.SyncRoot)
            {
                _configService.Config.PriorityDevices = newOrder;
            }
            _configService.Save();

            string targetId = device.Id;
            SyncListsFromService();

            // Offload COM PolicyConfig switch off the WPF UI thread
            Task.Run(() => _deviceService.SwitchToDevice(targetId));
        }

        [RelayCommand]
        public void SwitchNextDevice()
        {
            Task.Run(() => _deviceService.SwitchNextDevice());
        }

        [RelayCommand]
        public void SwitchPreviousDevice()
        {
            Task.Run(() => _deviceService.SwitchPreviousDevice());
        }

        internal void SwitchNextDeviceFromHotkey(bool showNotification)
        {
            Task.Run(() =>
            {
                if (_deviceService.SwitchNextDevice() && showNotification)
                {
                    string name = _deviceService.CurrentDefaultDevice?.Name ?? "next output";
                    _notificationService?.ShowCustomToast("Audio Output", $"Switched to {name}.");
                }
            });
        }

        internal void SwitchPreviousDeviceFromHotkey(bool showNotification)
        {
            Task.Run(() =>
            {
                if (_deviceService.SwitchPreviousDevice() && showNotification)
                {
                    string name = _deviceService.CurrentDefaultDevice?.Name ?? "previous output";
                    _notificationService?.ShowCustomToast("Audio Output", $"Switched to {name}.");
                }
            });
        }

        private void SavePriorityList()
        {
            SyncPriorityOrdersAcrossCollections();

            var newOrder = PriorityDevices.Select(d => d.Name).ToList();
            bool autoSwitchEnabled;
            lock (_configService.SyncRoot)
            {
                _configService.Config.PriorityDevices = newOrder;
                autoSwitchEnabled = _configService.Config.AutoSwitchEnabled;
            }
            _configService.Save();

            string? switchTargetId = null;
            string? switchTargetName = null;

            if (autoSwitchEnabled)
            {
                var topAvailable = PriorityDevices.FirstOrDefault(d => !d.IsExcluded && d.IsOnline);
                string? targetId = topAvailable?.Id;
                if (string.IsNullOrEmpty(targetId) && topAvailable != null)
                {
                    targetId = _deviceService.PlaybackDevices
                        .FirstOrDefault(p => p.IsOnline && !p.IsExcluded &&
                                             (string.Equals(p.Name, topAvailable.Name, StringComparison.OrdinalIgnoreCase) ||
                                              p.Name.Contains(topAvailable.Name, StringComparison.OrdinalIgnoreCase) ||
                                              topAvailable.Name.Contains(p.Name, StringComparison.OrdinalIgnoreCase)))?.Id;
                }

                if (!string.IsNullOrEmpty(targetId) &&
                    !string.Equals(targetId, _deviceService.CurrentDefaultDevice?.Id, StringComparison.OrdinalIgnoreCase))
                {
                    switchTargetId = targetId;
                    switchTargetName = topAvailable?.Name;
                }
            }

            SyncListsFromService();

            if (!string.IsNullOrEmpty(switchTargetId))
            {
                string id = switchTargetId;
                string name = switchTargetName ?? "Priority Device";
                Task.Run(() =>
                {
                    if (_deviceService.SwitchToDevice(id))
                    {
                        _notificationService?.ShowCustomToast("Audio Output Switched", $"Switched to {name} (Priority Device).");
                    }
                    else
                    {
                        _deviceService.RefreshDevices();
                    }
                });
            }
            else
            {
                Task.Run(() => _deviceService.RefreshDevices());
            }
        }

        partial void OnAutoSwitchEnabledChanged(bool value)
        {
            if (_isReloadingConfig) return;
            lock (_configService.SyncRoot) { _configService.Config.AutoSwitchEnabled = value; }
            _configService.Save();
            if (value)
            {
                SavePriorityList();
            }
        }

        partial void OnAutoSwitchAtBootChanged(bool value)
        {
            if (_isReloadingConfig) return;
            lock (_configService.SyncRoot) { _configService.Config.AutoSwitchAtBoot = value; }
            _configService.Save();
        }

        partial void OnAutoSwitchOnPowerOffChanged(bool value)
        {
            if (_isReloadingConfig) return;
            lock (_configService.SyncRoot) { _configService.Config.AutoSwitchOnPowerOff = value; }
            _configService.Save();
        }

        partial void OnUseSameDeviceOnAllChannelsChanged(bool value)
        {
            if (_isReloadingConfig) return;
            lock (_configService.SyncRoot)
            {
                _configService.Config.UseSameDeviceOnAllChannels = value;
                if (value && _deviceService.CurrentDefaultDevice != null)
                {
                    string defId = _deviceService.CurrentDefaultDevice.Id;
                    string? defName = string.IsNullOrWhiteSpace(_deviceService.CurrentDefaultDevice.Name)
                        ? null
                        : DeviceSwitchService.NormalizeDeviceName(_deviceService.CurrentDefaultDevice.Name);
                    _configService.Config.MasterDeviceId = defId;
                    _configService.Config.GameDeviceId = defId;
                    _configService.Config.MediaDeviceId = defId;
                    _configService.Config.ChatDeviceId = defId;
                    if (!string.IsNullOrEmpty(defName))
                    {
                        _configService.Config.MasterDeviceName = defName;
                        _configService.Config.GameDeviceName = defName;
                        _configService.Config.MediaDeviceName = defName;
                        _configService.Config.ChatDeviceName = defName;
                    }
                }
            }
            if (value)
            {
                if (_routingService != null)
                {
                    _routingService.ClearAllPersistedEndpoints();
                }
                else
                {
                    Task.Run(() => AudioPolicyConfigInterop.ClearAllPersistedEndpoints());
                }
            }
            _configService.Save();
            _configService.NotifyUseSameDeviceChanged(value);
        }
    }
}

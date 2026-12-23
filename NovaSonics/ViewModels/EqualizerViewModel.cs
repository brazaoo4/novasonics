using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NovaSonics.Models;
using NovaSonics.Services;

namespace NovaSonics.ViewModels
{
    public partial class EqualizerViewModel : ObservableObject
    {
        private readonly IHeadsetService _headsetService;
        private readonly IConfigService _configService;
        private readonly INotificationService _notificationService;
        private bool _isApplyingPreset;
        private (string Preset, float[] Gains)? _undo;
        private bool _editing;
        private bool _captured;
        private int _revision;

        public bool CanUndo => _undo.HasValue;

        public void BeginEdit()
        {
            _editing = true;
            _captured = false;
        }

        public void EndEdit() => _editing = false;

        private void CaptureUndo()
        {
            if (_isApplyingPreset || (_editing && _captured)) return;
            _undo = (SelectedPreset, Bands.Select(b => b.GainDb).ToArray());
            _captured = true;
            OnPropertyChanged(nameof(CanUndo));
            UndoCommand.NotifyCanExecuteChanged();
        }

        private void ClearUndo()
        {
            EndEdit();
            _undo = null;
            OnPropertyChanged(nameof(CanUndo));
            UndoCommand.NotifyCanExecuteChanged();
        }

        [RelayCommand(CanExecute = nameof(CanUndo))]
        private void Undo()
        {
            if (_undo is not { } last) return;
            ClearUndo();
            _isApplyingPreset = true;
            try
            {
                if (AvailablePresets.Contains(last.Preset))
                {
                    SelectedPreset = last.Preset;
                }
                else
                {
                    SelectedPreset = "Custom";
                }
                for (int i = 0; i < Bands.Count; i++) Bands[i].GainDb = last.Gains[i];
            }
            finally { _isApplyingPreset = false; }
            NotifyPresetStateChanged();
            AutoApplyToHeadset();
        }

        public event Action? MicGainReset;

        private static readonly string[] FrequencyLabels = new[]
        {
            "31 Hz", "62 Hz", "125 Hz", "250 Hz", "500 Hz",
            "1 kHz", "2 kHz", "4 kHz", "8 kHz", "16 kHz"
        };

        public ObservableCollection<EqualizerBandModel> Bands { get; } = new();

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(SelectedTargetLabel))]
        [NotifyPropertyChangedFor(nameof(IsWireless24GTarget))]
        [NotifyPropertyChangedFor(nameof(TargetDescription))]
        private EqualizerTarget _selectedTarget = EqualizerTarget.Wireless24G;

        public string SelectedTargetLabel => SelectedTarget switch
        {
            EqualizerTarget.Bluetooth => "Bluetooth",
            EqualizerTarget.Microphone => "Mic",
            _ => "2.4 GHz"
        };

        public bool IsWireless24GTarget => SelectedTarget == EqualizerTarget.Wireless24G;

        public string TargetDescription => SelectedTarget switch
        {
            EqualizerTarget.Bluetooth => "Bluetooth hardware EQ stored on your headset.",
            EqualizerTarget.Microphone => "Microphone hardware EQ stored on your headset.",
            _ => "One EQ for all sound on your headset."
        };

        [ObservableProperty]
        private string _selectedProfile = "Game";

        [ObservableProperty]
        private ObservableCollection<string> _availablePresets = new();

        [ObservableProperty]
        private string _selectedPreset = "Smiley (FPS)";

        public bool CanDeleteSelectedPreset => IsNamedCustomPreset(SelectedPreset);

        [ObservableProperty]
        private string _statusMessage = string.Empty;

        public bool HasStatusMessage => !string.IsNullOrEmpty(StatusMessage);

        partial void OnStatusMessageChanged(string value)
        {
            OnPropertyChanged(nameof(HasStatusMessage));
        }

        [ObservableProperty]
        private bool _isSaving;

        [ObservableProperty]
        private bool _isCommitted;

        public void ClearStatus()
        {
            IsCommitted = false;
            StatusMessage = string.Empty;
        }

        public EqualizerViewModel(
            IHeadsetService headsetService,
            IConfigService configService,
            INotificationService notificationService)
        {
            _headsetService = headsetService;
            _configService = configService;
            _notificationService = notificationService;

            for (int i = 0; i < 10; i++)
            {
                var band = new EqualizerBandModel
                {
                    Index = i,
                    FrequencyLabel = FrequencyLabels[i],
                    GainDb = 0f
                };
                band.PropertyChanging += (_, e) =>
                {
                    if (e.PropertyName == nameof(EqualizerBandModel.GainDb)) CaptureUndo();
                };
                band.PropertyChanged += (s, e) =>
                {
                    if (e.PropertyName == nameof(EqualizerBandModel.GainDb) && !_isApplyingPreset)
                    {
                        if (SelectedPreset != "Custom")
                        {
                            _isApplyingPreset = true;
                            SelectedPreset = "Custom";
                            _isApplyingPreset = false;
                            NotifyPresetStateChanged();
                        }
                        AutoApplyToHeadset();
                    }
                };
                Bands.Add(band);
            }

            _headsetService.Status.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(HeadsetStatusModel.IsGen2PeqSupported) &&
                    !_headsetService.Status.IsGen2PeqSupported &&
                    SelectedTarget != EqualizerTarget.Wireless24G)
                {
                    var disp = System.Windows.Application.Current?.Dispatcher;
                    if (disp != null && !disp.CheckAccess())
                    {
                        disp.BeginInvoke(() => SelectTargetInternal(EqualizerTarget.Wireless24G, applyToHeadset: false));
                    }
                    else
                    {
                        SelectTargetInternal(EqualizerTarget.Wireless24G, applyToHeadset: false);
                    }
                }
            };

            string initialProfile;
            lock (_configService.SyncRoot)
            {
                initialProfile = string.IsNullOrWhiteSpace(_configService.Config.SelectedEqualizerProfile)
                    ? "Game"
                    : _configService.Config.SelectedEqualizerProfile;
            }

            // Restore last selected profile on startup without writing unsolicited HID packets
            LoadProfile(initialProfile);
        }

        private void NotifyPresetStateChanged()
        {
            OnPropertyChanged(nameof(CanDeleteSelectedPreset));
            DeleteSelectedPresetCommand.NotifyCanExecuteChanged();
        }

        public bool IsNamedCustomPreset(string? presetName)
        {
            if (string.IsNullOrWhiteSpace(presetName) || NovaSonicsConfig.IsBuiltInEqualizerPreset(presetName))
            {
                return false;
            }
            lock (_configService.SyncRoot)
            {
                return _configService.Config.CustomEqualizerPresets.Keys
                    .Any(k => string.Equals(k, presetName, StringComparison.OrdinalIgnoreCase));
            }
        }

        public IReadOnlyList<string> GetCustomPresetNames()
        {
            lock (_configService.SyncRoot)
            {
                return _configService.Config.CustomEqualizerPresets.Keys
                    .OrderBy(k => k, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
        }

        public void ReloadFromConfig()
        {
            string savedProfile;
            lock (_configService.SyncRoot)
            {
                savedProfile = string.IsNullOrWhiteSpace(_configService.Config.SelectedEqualizerProfile)
                    ? "Game"
                    : _configService.Config.SelectedEqualizerProfile;
            }

            if (SelectedTarget == EqualizerTarget.Wireless24G)
            {
                LoadProfile(savedProfile);
            }
            else
            {
                LoadTarget(SelectedTarget);
            }
            AutoApplyToHeadset();
        }

        [RelayCommand]
        public void SelectTarget(string targetName)
        {
            EqualizerTarget target = targetName switch
            {
                "Bluetooth" => EqualizerTarget.Bluetooth,
                "Mic" or "Microphone" => EqualizerTarget.Microphone,
                _ => EqualizerTarget.Wireless24G
            };

            if (target != EqualizerTarget.Wireless24G && !_headsetService.Status.IsGen2PeqSupported)
            {
                return;
            }

            SelectTargetInternal(target, applyToHeadset: false);
        }

        private void SelectTargetInternal(EqualizerTarget target, bool applyToHeadset)
        {
            if (target == SelectedTarget) return;
            SaveCurrentBandsToConfig();
            SelectedTarget = target;
            if (target == EqualizerTarget.Wireless24G)
            {
                LoadProfile(SelectedProfile);
            }
            else
            {
                LoadTarget(target);
            }

            if (applyToHeadset)
            {
                AutoApplyToHeadset();
            }
            else
            {
                ClearStatus();
            }
        }

        [RelayCommand]
        public void SelectProfile(string profile)
        {
            if (string.IsNullOrWhiteSpace(profile)) return;
            if (SelectedTarget != EqualizerTarget.Wireless24G)
            {
                SaveCurrentBandsToConfig();
                SelectedTarget = EqualizerTarget.Wireless24G;
            }
            else if (profile == SelectedProfile)
            {
                return;
            }
            else
            {
                SaveCurrentBandsToConfig();
            }

            lock (_configService.SyncRoot)
            {
                _configService.Config.SelectedEqualizerProfile = profile;
            }

            LoadProfile(profile);
            AutoApplyToHeadset();
        }

        public void SelectNamedPresetFromTray(string presetName)
        {
            if (!IsNamedCustomPreset(presetName)) return;
            if (SelectedTarget != EqualizerTarget.Wireless24G)
            {
                SaveCurrentBandsToConfig();
                SelectedTarget = EqualizerTarget.Wireless24G;
                LoadProfile(SelectedProfile);
            }
            if (AvailablePresets.Contains(presetName))
            {
                SelectedPreset = presetName;
            }
        }

        private static string GetTargetConfigKey(EqualizerTarget target) => target switch
        {
            EqualizerTarget.Bluetooth => "Bluetooth",
            EqualizerTarget.Microphone => "Mic",
            _ => "Wireless24G"
        };

        private void SaveCurrentBandsToConfig()
        {
            float[] gains = Bands.Select(b => b.GainDb).ToArray();
            lock (_configService.SyncRoot)
            {
                if (SelectedTarget == EqualizerTarget.Wireless24G)
                {
                    _configService.Config.SelectedEqualizerProfile = SelectedProfile;
                    _configService.Config.ChannelEqualizerBands[SelectedProfile] = gains;
                    _configService.Config.ChannelEqualizerPresets[SelectedProfile] = SelectedPreset;
                }
                else
                {
                    string key = GetTargetConfigKey(SelectedTarget);
                    _configService.Config.TargetEqualizerBands[key] = gains;
                    _configService.Config.TargetEqualizerPresets[key] = SelectedPreset;
                }
            }
            _configService.Save();
        }

        private void PopulateAvailablePresets(IEnumerable<string> builtInPresets)
        {
            AvailablePresets.Clear();
            foreach (var p in builtInPresets)
            {
                AvailablePresets.Add(p);
            }

            foreach (var customName in GetCustomPresetNames())
            {
                if (!AvailablePresets.Contains(customName))
                {
                    AvailablePresets.Add(customName);
                }
            }
        }

        private void LoadTarget(EqualizerTarget target)
        {
            ClearUndo();
            string key = GetTargetConfigKey(target);

            List<string> builtIns = target switch
            {
                EqualizerTarget.Microphone => new List<string> { "Flat", "Voice Clarity", "Warm Voice", "Podcast / Broadcast", "Custom" },
                _ => new List<string> { "Flat", "Music Bass", "Smiley (FPS)", "Movie Immersion", "Vocal Clarity", "Custom" }
            };

            PopulateAvailablePresets(builtIns);

            float[]? saved = null;
            string preset = "Flat";

            lock (_configService.SyncRoot)
            {
                if (_configService.Config.TargetEqualizerBands.TryGetValue(key, out var b) && b.Length == 10)
                {
                    saved = b.ToArray();
                }

                if (_configService.Config.TargetEqualizerPresets.TryGetValue(key, out var pr) && AvailablePresets.Contains(pr))
                {
                    preset = pr;
                }
            }

            ApplyLoadedPresetOrBands(preset, saved);
        }

        private void LoadProfile(string profile)
        {
            ClearUndo();
            SelectedProfile = profile;

            List<string> presets = profile switch
            {
                "Media" => new List<string> { "Music Bass", "Movie Immersion", "Vocal Clarity", "Flat", "Custom" },
                "Voice" or "Chat" => new List<string> { "Voice Clarity", "Warm Voice", "Podcast / Broadcast", "Flat", "Custom" },
                "Custom" => new List<string> { "Custom", "Flat", "Smiley (FPS)", "Music Bass" },
                _ => new List<string> { "Smiley (FPS)", "Deep Bass", "Focus / Footsteps", "Flat", "Custom" }
            };

            PopulateAvailablePresets(presets);

            float[]? saved = null;
            string preset = profile switch
            {
                "Media" => "Music Bass",
                "Voice" or "Chat" => "Voice Clarity",
                "Custom" => "Custom",
                _ => "Smiley (FPS)"
            };

            lock (_configService.SyncRoot)
            {
                if (_configService.Config.ChannelEqualizerBands.TryGetValue(profile, out var b))
                {
                    saved = b.ToArray();
                }
                else if (profile == "Game" && _configService.Config.EqualizerBands != null && _configService.Config.EqualizerBands.Length == 10)
                {
                    saved = _configService.Config.EqualizerBands.ToArray();
                }

                if (_configService.Config.ChannelEqualizerPresets.TryGetValue(profile, out var pr) && AvailablePresets.Contains(pr))
                {
                    preset = pr;
                }
                else if (profile == "Game" && _configService.Config.ChannelEqualizerPresets.Count == 0 &&
                         _configService.Config.EqualizerPreset is { } legacy && legacy != "Flat" && AvailablePresets.Contains(legacy))
                {
                    // Legacy files only had a global preset. "Flat" is also
                    // the default for a fresh config, which starts on Smiley.
                    preset = legacy;
                }
            }

            ApplyLoadedPresetOrBands(preset, saved);
        }

        private void ApplyLoadedPresetOrBands(string preset, float[]? saved)
        {
            _isApplyingPreset = true;
            try
            {
                // Re-select even when both profiles use e.g. Custom. Clearing
                // AvailablePresets also clears the ComboBox's current item.
                if (SelectedPreset == preset) OnPropertyChanged(nameof(SelectedPreset));
                else SelectedPreset = preset;

                if (saved != null && saved.Length == 10 && SelectedPreset == "Custom")
                {
                    for (int i = 0; i < 10; i++)
                    {
                        Bands[i].GainDb = Math.Clamp(saved[i], -10f, 10f);
                    }
                }
                else
                {
                    ApplyPresetValues(SelectedPreset);
                }
            }
            finally
            {
                _isApplyingPreset = false;
            }
            NotifyPresetStateChanged();
        }

        partial void OnSelectedPresetChanging(string value)
        {
            if (!string.IsNullOrEmpty(value)) CaptureUndo();
        }

        partial void OnSelectedPresetChanged(string value)
        {
            NotifyPresetStateChanged();
            if (_isApplyingPreset || string.IsNullOrEmpty(value)) return;
            ApplyPresetValues(value);
            AutoApplyToHeadset();
        }

        private void ApplyPresetValues(string presetName)
        {
            float[]? gains = presetName switch
            {
                "Flat" => new float[10] { 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 },
                "Smiley (FPS)" => new float[10] { 5.0f, 4.0f, 2.0f, -1.0f, -2.0f, -1.0f, 1.0f, 2.5f, 4.0f, 5.0f },
                "Deep Bass" or "Music Bass" => new float[10] { 7.0f, 6.0f, 4.0f, 2.0f, 0.5f, 0f, 0f, 0f, 0f, 0f },
                "Focus / Footsteps" => new float[10] { -2.0f, -1.0f, 0.0f, 2.0f, 4.0f, 5.0f, 4.0f, 2.5f, 1.0f, 0f },
                "Movie Immersion" => new float[10] { 6.0f, 4.5f, 2.0f, 0.0f, 1.0f, 1.5f, 3.0f, 4.5f, 5.0f, 4.0f },
                "Vocal Clarity" or "Voice Clarity" => new float[10] { -3.0f, -2.0f, 0.0f, 1.5f, 3.5f, 4.5f, 4.0f, 2.0f, 0.5f, 0f },
                "Warm Voice" or "Deep Voice" => new float[10] { 3.5f, 4.0f, 3.0f, 1.5f, 0.0f, 0.0f, 0.0f, 1.0f, 1.5f, 1.0f },
                "Podcast / Broadcast" or "Broadcast" => new float[10] { 2.5f, 3.0f, 1.0f, 0.0f, 1.0f, 2.5f, 3.5f, 2.0f, 1.0f, 0.5f },
                _ => null
            };

            if (gains == null)
            {
                lock (_configService.SyncRoot)
                {
                    foreach (var kvp in _configService.Config.CustomEqualizerPresets)
                    {
                        if (string.Equals(kvp.Key, presetName, StringComparison.OrdinalIgnoreCase) && kvp.Value.Length == 10)
                        {
                            gains = kvp.Value.ToArray();
                            break;
                        }
                    }
                }
            }

            if (gains != null)
            {
                bool prevApplying = _isApplyingPreset;
                _isApplyingPreset = true;
                try
                {
                    for (int i = 0; i < 10; i++)
                    {
                        Bands[i].GainDb = Math.Clamp(gains[i], -10f, 10f);
                    }
                }
                finally
                {
                    _isApplyingPreset = prevApplying;
                }
            }
        }

        public bool SaveCustomPreset(string rawName, out string error)
        {
            error = string.Empty;
            string name = (rawName ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(name))
            {
                error = "Enter a preset name.";
                return false;
            }
            if (name.Length > 40)
            {
                error = "Preset name must be 40 characters or fewer.";
                return false;
            }
            if (NovaSonicsConfig.IsBuiltInEqualizerPreset(name))
            {
                error = $"\"{name}\" is a built-in preset name. Choose a different name.";
                return false;
            }

            float[] gains = Bands.Select(b => Math.Clamp(b.GainDb, -10f, 10f)).ToArray();

            lock (_configService.SyncRoot)
            {
                var presets = _configService.Config.CustomEqualizerPresets;
                string? existingKey = presets.Keys.FirstOrDefault(k => string.Equals(k, name, StringComparison.OrdinalIgnoreCase));
                if (existingKey != null && !string.Equals(existingKey, name, StringComparison.Ordinal))
                {
                    presets.Remove(existingKey);
                }
                presets[name] = gains;

                if (SelectedTarget == EqualizerTarget.Wireless24G)
                {
                    _configService.Config.EqualizerPreset = name;
                    _configService.Config.ChannelEqualizerPresets[SelectedProfile] = name;
                    _configService.Config.ChannelEqualizerBands[SelectedProfile] = gains.ToArray();
                }
                else
                {
                    string key = GetTargetConfigKey(SelectedTarget);
                    _configService.Config.TargetEqualizerPresets[key] = name;
                    _configService.Config.TargetEqualizerBands[key] = gains.ToArray();
                }
            }
            _configService.Save();

            if (!AvailablePresets.Contains(name))
            {
                string? oldCaseVariant = AvailablePresets.FirstOrDefault(p => string.Equals(p, name, StringComparison.OrdinalIgnoreCase));
                if (oldCaseVariant != null) AvailablePresets.Remove(oldCaseVariant);
                AvailablePresets.Add(name);
            }

            _isApplyingPreset = true;
            try
            {
                if (SelectedPreset == name) OnPropertyChanged(nameof(SelectedPreset));
                else SelectedPreset = name;
            }
            finally
            {
                _isApplyingPreset = false;
            }

            NotifyPresetStateChanged();
            IsCommitted = false;
            StatusMessage = $"Saved preset \"{name}\".";
            return true;
        }

        [RelayCommand(CanExecute = nameof(CanDeleteSelectedPreset))]
        public void DeleteSelectedPreset()
        {
            string target = SelectedPreset;
            if (!IsNamedCustomPreset(target)) return;

            lock (_configService.SyncRoot)
            {
                var presets = _configService.Config.CustomEqualizerPresets;
                string? keyToRemove = presets.Keys.FirstOrDefault(k => string.Equals(k, target, StringComparison.OrdinalIgnoreCase));
                if (keyToRemove != null)
                {
                    presets.Remove(keyToRemove);
                }

                foreach (var k in _configService.Config.ChannelEqualizerPresets.Keys.ToList())
                {
                    if (string.Equals(_configService.Config.ChannelEqualizerPresets[k], target, StringComparison.OrdinalIgnoreCase))
                    {
                        _configService.Config.ChannelEqualizerPresets[k] = "Custom";
                    }
                }
                foreach (var k in _configService.Config.TargetEqualizerPresets.Keys.ToList())
                {
                    if (string.Equals(_configService.Config.TargetEqualizerPresets[k], target, StringComparison.OrdinalIgnoreCase))
                    {
                        _configService.Config.TargetEqualizerPresets[k] = "Custom";
                    }
                }
                if (string.Equals(_configService.Config.EqualizerPreset, target, StringComparison.OrdinalIgnoreCase))
                {
                    _configService.Config.EqualizerPreset = "Custom";
                }
            }
            _configService.Save();

            _isApplyingPreset = true;
            try
            {
                AvailablePresets.Remove(target);
                SelectedPreset = "Custom";
            }
            finally
            {
                _isApplyingPreset = false;
            }

            NotifyPresetStateChanged();
            IsCommitted = false;
            StatusMessage = $"Deleted preset \"{target}\".";
        }

        public bool ImportAutoEqFromFile(string filePath)
        {
            if (!AutoEqParser.TryParseFile(filePath, out float[] parsedBands, out string error))
            {
                IsCommitted = false;
                StatusMessage = error;
                return false;
            }

            return ApplyImportedAutoEq(parsedBands, Path.GetFileName(filePath));
        }

        internal bool ApplyImportedAutoEq(float[] parsedBands, string sourceLabel)
        {
            if (parsedBands == null || parsedBands.Length != 10) return false;

            CaptureUndo();
            _isApplyingPreset = true;
            try
            {
                SelectedPreset = "Custom";
                for (int i = 0; i < 10; i++)
                {
                    Bands[i].GainDb = Math.Clamp(parsedBands[i], -10f, 10f);
                }
            }
            finally
            {
                _isApplyingPreset = false;
            }

            NotifyPresetStateChanged();
            AutoApplyToHeadset();
            StatusMessage = $"Imported AutoEQ ({sourceLabel}).";
            return true;
        }

        private void AutoApplyToHeadset()
        {
            _revision++;
            ClearStatus();
            float[] gains = Bands.Select(b => b.GainDb).ToArray();
            lock (_configService.SyncRoot)
            {
                if (SelectedTarget == EqualizerTarget.Wireless24G)
                {
                    _configService.Config.SelectedEqualizerProfile = SelectedProfile;
                    _configService.Config.EqualizerBands = gains;
                    _configService.Config.EqualizerPreset = SelectedPreset;
                    _configService.Config.ChannelEqualizerBands[SelectedProfile] = gains.ToArray();
                    _configService.Config.ChannelEqualizerPresets[SelectedProfile] = SelectedPreset;
                }
                else
                {
                    string key = GetTargetConfigKey(SelectedTarget);
                    _configService.Config.TargetEqualizerBands[key] = gains.ToArray();
                    _configService.Config.TargetEqualizerPresets[key] = SelectedPreset;
                }
            }
            _configService.Save();

            _ = _headsetService.SetEqualizerBandsAsync(gains, SelectedTarget);
        }

        [RelayCommand]
        public async Task ApplyToHeadsetAsync()
        {
            if (IsSaving) return;
            IsSaving = true;
            IsCommitted = false;
            try
            {
                float[] gains = Bands.Select(b => b.GainDb).ToArray();
                SaveCurrentBandsToConfig();

                if (!_headsetService.Status.IsHeadsetOnline)
                {
                    StatusMessage = "Headset offline. EQ saved locally.";
                    return;
                }

                int revision = _revision;
                StatusMessage = "Saving to headset…";
                await _headsetService.SetEqualizerBandsAsync(gains, SelectedTarget);
                bool committed = await _headsetService.CommitToFlashAsync();

                if (revision != _revision) return;
                bool saved = committed && _headsetService.Status.IsHeadsetOnline;
                IsCommitted = saved;
                StatusMessage = !_headsetService.Status.IsHeadsetOnline
                    ? "Headset offline. EQ saved locally."
                    : saved ? "Committed to headset" : "Headset save failed. EQ saved locally.";
            }
            catch (Exception ex)
            {
                App.LogCrash("EqualizerViewModel.ApplyToHeadset", ex);
                StatusMessage = "Failed to commit EQ profile to headset.";
            }
            finally
            {
                IsSaving = false;
            }
        }

        [RelayCommand]
        public void ResetFlat()
        {
            CaptureUndo();
            _isApplyingPreset = true;
            try
            {
                SelectedPreset = "Flat";
                ApplyPresetValues("Flat");
            }
            finally
            {
                _isApplyingPreset = false;
            }

            NotifyPresetStateChanged();
            AutoApplyToHeadset();
            lock (_configService.SyncRoot)
            {
                _configService.Config.HardwareMicVolume = 7;
            }
            _configService.Save();
            MicGainReset?.Invoke();

            _ = _headsetService.ResetMicrophoneDspAndGainAsync();
            StatusMessage = _headsetService.Status.IsHeadsetOnline
                ? "EQ flat. Mic DSP and gain reset requested."
                : "EQ flat locally. Headset offline.";
        }
    }
}

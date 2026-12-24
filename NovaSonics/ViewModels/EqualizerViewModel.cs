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
                        disp.BeginInvoke(() => SelectTargetInternal(EqualizerTarget.Wireless24G));
                    }
                    else
                    {
                        SelectTargetInternal(EqualizerTarget.Wireless24G);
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
                return _configService.Config.CustomEqualizerPresets.ContainsKey(presetName);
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
                SelectedProfile = savedProfile;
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

            SelectTargetInternal(target);
        }

        private void SelectTargetInternal(EqualizerTarget target)
        {
            if (target == SelectedTarget) return;
            SaveCurrentBandsToConfig();
            _revision++;
            ClearStatus();
            SelectedTarget = target;
            if (target == EqualizerTarget.Wireless24G)
            {
                LoadProfile(SelectedProfile);
            }
            else
            {
                LoadTarget(target);
            }
        }

        [RelayCommand]
        public void SelectProfile(string profile)
        {
            if (string.IsNullOrWhiteSpace(profile)) return;
            if (IsWireless24GTarget && profile == SelectedProfile) return;
            SaveCurrentBandsToConfig();
            SelectedTarget = EqualizerTarget.Wireless24G;
            LoadProfile(profile);
            AutoApplyToHeadset();
        }

        public void SelectNamedPresetFromTray(string presetName)
        {
            if (!IsNamedCustomPreset(presetName)) return;
            SelectTargetInternal(EqualizerTarget.Wireless24G);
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

        private float[] SaveCurrentBandsToConfig(string? customName = null)
        {
            float[] gains = Bands.Select(b => Math.Clamp(b.GainDb, -10f, 10f)).ToArray();
            var preset = customName ?? SelectedPreset;
            lock (_configService.SyncRoot)
            {
                var cfg = _configService.Config;
                if (customName != null)
                {
                    if (cfg.CustomEqualizerPresets.Remove(customName))
                        ReplacePresetReferences(cfg, customName, customName);
                    cfg.CustomEqualizerPresets[customName] = gains.ToArray();
                }
                if (SelectedTarget == EqualizerTarget.Wireless24G)
                {
                    cfg.SelectedEqualizerProfile = SelectedProfile;
                    cfg.EqualizerBands = gains.ToArray();
                    cfg.EqualizerPreset = preset;
                    cfg.ChannelEqualizerBands[SelectedProfile] = gains;
                    cfg.ChannelEqualizerPresets[SelectedProfile] = preset;
                }
                else
                {
                    string key = GetTargetConfigKey(SelectedTarget);
                    cfg.TargetEqualizerBands[key] = gains;
                    cfg.TargetEqualizerPresets[key] = preset;
                }
            }
            _configService.Save();
            return gains;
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
            string preset = presets[0];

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

                if (SelectedPreset == "Custom")
                {
                    for (int i = 0; i < 10; i++)
                    {
                        Bands[i].GainDb = saved is { Length: 10 } ? Math.Clamp(saved[i], -10f, 10f) : 0f;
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
                "Flat" => new float[10],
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
                    if (_configService.Config.CustomEqualizerPresets.TryGetValue(presetName, out var saved) && saved.Length == 10)
                        gains = saved.ToArray();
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

            SaveCurrentBandsToConfig(name);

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

        private static void ReplacePresetReferences(NovaSonicsConfig cfg, string target, string replacement)
        {
            void Replace(Dictionary<string, string> slots)
            {
                foreach (var (key, preset) in slots)
                    if (string.Equals(preset, target, StringComparison.OrdinalIgnoreCase)) slots[key] = replacement;
            }
            Replace(cfg.ChannelEqualizerPresets);
            Replace(cfg.TargetEqualizerPresets);
            if (string.Equals(cfg.EqualizerPreset, target, StringComparison.OrdinalIgnoreCase))
                cfg.EqualizerPreset = replacement;
        }

        [RelayCommand(CanExecute = nameof(CanDeleteSelectedPreset))]
        public void DeleteSelectedPreset()
        {
            string target = SelectedPreset;
            if (!IsNamedCustomPreset(target)) return;

            lock (_configService.SyncRoot)
            {
                _configService.Config.CustomEqualizerPresets.Remove(target);
                ReplacePresetReferences(_configService.Config, target, "Custom");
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
            var gains = SaveCurrentBandsToConfig();
            _ = _headsetService.SetEqualizerBandsAsync(gains, SelectedTarget);
        }

        [RelayCommand]
        public async Task ApplyToHeadsetAsync()
        {
            if (IsSaving) return;
            IsSaving = true;
            IsCommitted = false;
            int revision = _revision;
            try
            {
                var gains = SaveCurrentBandsToConfig();

                if (!_headsetService.Status.IsHeadsetOnline)
                {
                    StatusMessage = "Headset offline. EQ saved locally.";
                    return;
                }

                StatusMessage = "Saving to headset…";
                bool written = await _headsetService.SetEqualizerBandsAsync(gains, SelectedTarget);
                if (revision != _revision) return;
                bool committed = written && await _headsetService.CommitToFlashAsync();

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
                if (revision == _revision) StatusMessage = "Failed to commit EQ profile to headset.";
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

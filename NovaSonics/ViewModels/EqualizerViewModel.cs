using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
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
                SelectedPreset = last.Preset;
                for (int i = 0; i < Bands.Count; i++) Bands[i].GainDb = last.Gains[i];
            }
            finally { _isApplyingPreset = false; }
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
        private string _selectedProfile = "Game";

        [ObservableProperty]
        private ObservableCollection<string> _availablePresets = new();

        [ObservableProperty]
        private string _selectedPreset = "Smiley (FPS)";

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
                        }
                        AutoApplyToHeadset();
                    }
                };
                Bands.Add(band);
            }

            LoadProfile("Game");
        }

        public void ReloadFromConfig()
        {
            LoadProfile(SelectedProfile);
            AutoApplyToHeadset();
        }

        [RelayCommand]
        public void SelectProfile(string profile)
        {
            if (string.IsNullOrWhiteSpace(profile) || profile == SelectedProfile) return;
            SaveCurrentProfileBands();
            LoadProfile(profile);
            AutoApplyToHeadset();
        }

        private void SaveCurrentProfileBands()
        {
            float[] gains = Bands.Select(b => b.GainDb).ToArray();
            lock (_configService.SyncRoot)
            {
                _configService.Config.ChannelEqualizerBands[SelectedProfile] = gains;
                _configService.Config.ChannelEqualizerPresets[SelectedProfile] = SelectedPreset;
            }
            _configService.Save();
        }

        private void LoadProfile(string profile)
        {
            ClearUndo();
            SelectedProfile = profile;

            AvailablePresets.Clear();
            List<string> presets = profile switch
            {
                "Media" => new List<string> { "Music Bass", "Movie Immersion", "Vocal Clarity", "Flat", "Custom" },
                "Voice" or "Chat" => new List<string> { "Voice Clarity", "Warm Voice", "Podcast / Broadcast", "Flat", "Custom" },
                "Custom" => new List<string> { "Custom", "Flat", "Smiley (FPS)", "Music Bass" },
                _ => new List<string> { "Smiley (FPS)", "Deep Bass", "Focus / Footsteps", "Flat", "Custom" }
            };

            foreach (var p in presets)
            {
                AvailablePresets.Add(p);
            }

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
        }

        partial void OnSelectedPresetChanging(string value)
        {
            if (!string.IsNullOrEmpty(value)) CaptureUndo();
        }

        partial void OnSelectedPresetChanged(string value)
        {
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

            if (gains != null)
            {
                bool prevApplying = _isApplyingPreset;
                _isApplyingPreset = true;
                try
                {
                    for (int i = 0; i < 10; i++)
                    {
                        Bands[i].GainDb = gains[i];
                    }
                }
                finally
                {
                    _isApplyingPreset = prevApplying;
                }
            }
        }

        private void AutoApplyToHeadset()
        {
            _revision++;
            ClearStatus();
            float[] gains = Bands.Select(b => b.GainDb).ToArray();
            lock (_configService.SyncRoot)
            {
                _configService.Config.EqualizerBands = gains;
                _configService.Config.EqualizerPreset = SelectedPreset;
                _configService.Config.ChannelEqualizerBands[SelectedProfile] = gains.ToArray();
                _configService.Config.ChannelEqualizerPresets[SelectedProfile] = SelectedPreset;
            }
            _configService.Save();

            _ = _headsetService.SetEqualizerBandsAsync(gains);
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
                SaveCurrentProfileBands();

                if (!_headsetService.Status.IsHeadsetOnline)
                {
                    StatusMessage = "Headset offline. EQ saved locally.";
                    return;
                }

                int revision = _revision;
                StatusMessage = "Saving to headset…";
                await _headsetService.SetEqualizerBandsAsync(gains);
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

using System.Collections.Generic;

namespace NovaSonics.Models
{
    public class NovaSonicsConfig
    {
        public float MasterVolume { get; set; } = 1.0f;
        public float GameVolume { get; set; } = 1.0f;
        public float MediaVolume { get; set; } = 1.0f;
        public float ChatVolume { get; set; } = 1.0f;
        public float MicVolume { get; set; } = 1.0f;

        public bool MasterMuted { get; set; }
        public bool GameMuted { get; set; }
        public bool MediaMuted { get; set; }
        public bool ChatMuted { get; set; }
        public bool MicMuted { get; set; }

        public float ChatMixBalance { get; set; }

        public int BatteryAlertThreshold { get; set; } = 30; // 30% default

        public int SidetoneLevel { get; set; } = 1; // 0=Off, 1=Low, 2=Med, 3=High
        public int InactiveTimerMinutes { get; set; } = 30; // 0, 5, 15, 30, 60
        public int MicMuteBrightness { get; set; } = 2; // 0=Off, 1=Low, 2=Med, 3=High
        public int HardwareMicVolume { get; set; } = 7; // 1..7 hardware mic level
        public bool VolumeLimiterEnabled { get; set; } = true; // 0=105dB max, 1=99dB max

        public float[] EqualizerBands { get; set; } = new float[10]; // -10 to +10 dB
        public string EqualizerPreset { get; set; } = "Flat";
        public string SelectedEqualizerProfile { get; set; } = "Game";
        public Dictionary<string, float[]> CustomEqualizerPresets { get; set; } = new(System.StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, float[]> TargetEqualizerBands { get; set; } = new(System.StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> TargetEqualizerPresets { get; set; } = new(System.StringComparer.OrdinalIgnoreCase);

        public bool AutoSwitchEnabled { get; set; } = true;
        public bool AutoSwitchAtBoot { get; set; } = true;
        public bool AutoSwitchOnPowerOff { get; set; } = true;
        public bool UseSameDeviceOnAllChannels { get; set; } = true;
        public bool RememberVolumePerDevice { get; set; } = true;
        public bool StartMinimizedToTray { get; set; } = true;
        public bool? LaunchAtStartup { get; set; }
        public bool GlobalHotkeysEnabled { get; set; } = true;
        public bool ShowHotkeyNotifications { get; set; } = true;
        public string? DismissedUpdateVersion { get; set; }
        public Dictionary<string, HotkeyBinding>? HotkeyBindings { get; set; }

        public Dictionary<string, float> DeviceMasterVolumes { get; set; } = new(System.StringComparer.OrdinalIgnoreCase);

        public List<string> PriorityDevices { get; set; } = new()
        {
            "Headphones (Arctis Nova 7)"
        };

        public List<string> ExcludedDevices { get; set; } = new();

        public string? MasterDeviceId { get; set; }
        public string? GameDeviceId { get; set; }
        public string? MediaDeviceId { get; set; }
        public string? ChatDeviceId { get; set; }
        public string? MicDeviceId { get; set; }

        public string? MasterDeviceName { get; set; }
        public string? GameDeviceName { get; set; }
        public string? MediaDeviceName { get; set; }
        public string? ChatDeviceName { get; set; }
        public string? MicDeviceName { get; set; }

        public Dictionary<string, float[]> ChannelEqualizerBands { get; set; } = new(System.StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> ChannelEqualizerPresets { get; set; } = new(System.StringComparer.OrdinalIgnoreCase);

        public Dictionary<string, string> AppChannelAssignments { get; set; } = new(System.StringComparer.OrdinalIgnoreCase);

        private static float ClampVolume(float value) => float.IsFinite(value) ? System.Math.Clamp(value, 0f, 1f) : 1f;

        public void ValidateAndSanitize()
        {
            MasterVolume = ClampVolume(MasterVolume);
            GameVolume = ClampVolume(GameVolume);
            MediaVolume = ClampVolume(MediaVolume);
            ChatVolume = ClampVolume(ChatVolume);
            MicVolume = ClampVolume(MicVolume);
            ChatMixBalance = System.Math.Clamp(float.IsFinite(ChatMixBalance) ? ChatMixBalance : 0.0f, -1.0f, 1.0f);

            BatteryAlertThreshold = System.Math.Clamp(BatteryAlertThreshold, 5, 90);
            DismissedUpdateVersion = string.IsNullOrWhiteSpace(DismissedUpdateVersion)
                ? null
                : DismissedUpdateVersion.Trim().TrimStart('v', 'V');
            SidetoneLevel = System.Math.Clamp(SidetoneLevel, 0, 3);
            InactiveTimerMinutes = System.Math.Clamp(InactiveTimerMinutes, 0, 255);
            MicMuteBrightness = System.Math.Clamp(MicMuteBrightness, 0, 3);
            if (HardwareMicVolume <= 0 || HardwareMicVolume > 7)
            {
                HardwareMicVolume = 7;
            }

            if (EqualizerBands is not { Length: 10 }) EqualizerBands = new float[10];
            else ClampBands(EqualizerBands);

            if (string.IsNullOrWhiteSpace(EqualizerPreset))
            {
                EqualizerPreset = "Flat";
            }

            SelectedEqualizerProfile = NormalizeEqualizerProfile(SelectedEqualizerProfile);

            PriorityDevices ??= new List<string>();
            PriorityDevices.RemoveAll(string.IsNullOrWhiteSpace);
            DeduplicateDeviceNames(PriorityDevices);

            ExcludedDevices ??= new List<string>();
            ExcludedDevices.RemoveAll(string.IsNullOrWhiteSpace);
            DeduplicateDeviceNames(ExcludedDevices);

            ChannelEqualizerBands = SanitizeBandDictionary(ChannelEqualizerBands, rejectBuiltInNames: false);
            ChannelEqualizerPresets = IgnoreCase(ChannelEqualizerPresets);
            CustomEqualizerPresets = SanitizeBandDictionary(CustomEqualizerPresets, rejectBuiltInNames: true);
            TargetEqualizerBands = SanitizeBandDictionary(TargetEqualizerBands, rejectBuiltInNames: false);
            TargetEqualizerPresets = IgnoreCase(TargetEqualizerPresets);

            SanitizeDeviceMasterVolumes();
            MasterDeviceName = NormalizeOptionalDeviceName(MasterDeviceName);
            GameDeviceName = NormalizeOptionalDeviceName(GameDeviceName);
            MediaDeviceName = NormalizeOptionalDeviceName(MediaDeviceName);
            ChatDeviceName = NormalizeOptionalDeviceName(ChatDeviceName);
            MicDeviceName = NormalizeOptionalDeviceName(MicDeviceName);

            SanitizeHotkeyBindings();

            // JSON dictionaries default to case-sensitive keys. Merge aliases before
            // the mixer takes its case-insensitive snapshot (last assignment wins).
            AppChannelAssignments = IgnoreCase(AppChannelAssignments);
            AppChannelAssignments.Remove("audiodg");
            AppChannelAssignments.Remove("audiodg.exe");
        }

        private static readonly HashSet<string> BuiltInPresetNames = new(System.StringComparer.OrdinalIgnoreCase)
        {
            "Flat",
            "Custom",
            "Smiley (FPS)",
            "Deep Bass",
            "Music Bass",
            "Focus / Footsteps",
            "Movie Immersion",
            "Vocal Clarity",
            "Voice Clarity",
            "Warm Voice",
            "Deep Voice",
            "Podcast / Broadcast",
            "Broadcast"
        };

        public static bool IsBuiltInEqualizerPreset(string? name) =>
            !string.IsNullOrWhiteSpace(name) && BuiltInPresetNames.Contains(name.Trim());

        private static string NormalizeEqualizerProfile(string? profile)
        {
            if (string.IsNullOrWhiteSpace(profile)) return "Game";
            return profile.Trim() switch
            {
                var p when p.Equals("Game", System.StringComparison.OrdinalIgnoreCase) => "Game",
                var p when p.Equals("Media", System.StringComparison.OrdinalIgnoreCase) => "Media",
                var p when p.Equals("Voice", System.StringComparison.OrdinalIgnoreCase) => "Voice",
                var p when p.Equals("Chat", System.StringComparison.OrdinalIgnoreCase) => "Voice",
                var p when p.Equals("Custom", System.StringComparison.OrdinalIgnoreCase) => "Custom",
                _ => "Game"
            };
        }

        private static Dictionary<string, T> IgnoreCase<T>(Dictionary<string, T>? source)
        {
            if (source?.Comparer == System.StringComparer.OrdinalIgnoreCase) return source;
            var result = new Dictionary<string, T>(source?.Count ?? 0, System.StringComparer.OrdinalIgnoreCase);
            if (source != null)
                foreach (var (key, value) in source) result[key] = value;
            return result;
        }

        private static void ClampBands(float[] bands)
        {
            for (int i = 0; i < bands.Length; i++)
                bands[i] = float.IsFinite(bands[i]) ? System.Math.Clamp(bands[i], -10f, 10f) : 0f;
        }

        private static Dictionary<string, float[]> SanitizeBandDictionary(Dictionary<string, float[]>? source, bool rejectBuiltInNames)
        {
            // Reuse already normalized maps and arrays during debounced saves.
            var result = source?.Comparer == System.StringComparer.OrdinalIgnoreCase &&
                         !source.Keys.Any(static k => k.Length != k.Trim().Length)
                ? source : new Dictionary<string, float[]>(System.StringComparer.OrdinalIgnoreCase);
            if (source == null) return result;

            foreach (var (name, bands) in source)
            {
                string key = name.Trim();
                if (key.Length == 0 || bands is not { Length: 10 } || (rejectBuiltInNames && IsBuiltInEqualizerPreset(key)))
                {
                    if (result == source) result.Remove(name);
                    continue;
                }
                ClampBands(bands);
                if (result != source) result[key] = bands;
            }
            return result;
        }

        private static string? NormalizeOptionalDeviceName(string? name)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;
            string normalized = Services.DeviceSwitchService.NormalizeDeviceName(name);
            return string.IsNullOrEmpty(normalized) ? null : normalized;
        }

        private void SanitizeDeviceMasterVolumes()
        {
            if (DeviceMasterVolumes?.Comparer == System.StringComparer.OrdinalIgnoreCase &&
                DeviceMasterVolumes.All(static p => p.Key.Length != 0 && p.Value is >= 0f and <= 1f &&
                    p.Key == Services.DeviceSwitchService.NormalizeDeviceName(p.Key))) return;
            var sanitized = new Dictionary<string, float>(DeviceMasterVolumes?.Count ?? 0, System.StringComparer.OrdinalIgnoreCase);
            if (DeviceMasterVolumes != null)
            {
                foreach (var kvp in DeviceMasterVolumes)
                {
                    string normalized = Services.DeviceSwitchService.NormalizeDeviceName(kvp.Key);
                    if (string.IsNullOrEmpty(normalized)) continue;
                    sanitized[normalized] = ClampVolume(kvp.Value);
                }
            }
            DeviceMasterVolumes = sanitized;
        }

        public bool TryGetRememberedDeviceVolume(string? deviceName, out float volume)
        {
            volume = 0f;
            if (!RememberVolumePerDevice || string.IsNullOrWhiteSpace(deviceName) || DeviceMasterVolumes == null)
            {
                return false;
            }

            string normalized = Services.DeviceSwitchService.NormalizeDeviceName(deviceName);
            if (string.IsNullOrEmpty(normalized)) return false;

            if (DeviceMasterVolumes.TryGetValue(normalized, out float exact))
            {
                volume = ClampVolume(exact);
                return true;
            }

            foreach (var kvp in DeviceMasterVolumes)
            {
                if (Services.DeviceSwitchService.NormalizedDeviceNameEquals(kvp.Key, normalized))
                {
                    volume = ClampVolume(kvp.Value);
                    return true;
                }
            }

            return false;
        }

        public bool SetRememberedDeviceVolume(string? deviceName, float volume)
        {
            if (!RememberVolumePerDevice || string.IsNullOrWhiteSpace(deviceName)) return false;
            string normalized = Services.DeviceSwitchService.NormalizeDeviceName(deviceName);
            if (string.IsNullOrEmpty(normalized)) return false;

            float clamped = ClampVolume(volume);
            DeviceMasterVolumes ??= new Dictionary<string, float>(System.StringComparer.OrdinalIgnoreCase);

            if (DeviceMasterVolumes.TryGetValue(normalized, out float prev))
            {
                if (System.MathF.Abs(prev - clamped) < 0.001f) return false;
            }
            else
            {
                // Only search for pre-normalization aliases on a miss, never on every slider tick.
                foreach (string key in DeviceMasterVolumes.Keys)
                {
                    if (!Services.DeviceSwitchService.NormalizedDeviceNameEquals(key, normalized)) continue;
                    DeviceMasterVolumes.Remove(key);
                    break;
                }
            }

            DeviceMasterVolumes[normalized] = clamped;
            return true;
        }

        private void SanitizeHotkeyBindings()
        {
            var bindings = IgnoreCase(HotkeyBindings);
            Dictionary<string, HotkeyBinding>? defaults = null;
            var sanitized = new Dictionary<string, HotkeyBinding>(HotkeyActions.OrderedKeys.Length, System.StringComparer.OrdinalIgnoreCase);
            var used = new HashSet<(uint Modifiers, uint Key)>();

            foreach (var action in HotkeyActions.OrderedKeys)
            {
                HotkeyBinding candidate = bindings.TryGetValue(action, out var raw)
                    ? (raw?.Clone() ?? new HotkeyBinding())
                    : (defaults ??= HotkeyActions.CreateDefaults())[action];

                sanitized[action] = candidate.IsValid && used.Add((candidate.Modifiers, candidate.VirtualKey))
                    ? candidate : new HotkeyBinding();
            }

            HotkeyBindings = sanitized;
        }

        private static void DeduplicateDeviceNames(List<string> names)
        {
            if (names.Count == 0) return;

            var seenNormalized = new HashSet<string>(System.StringComparer.OrdinalIgnoreCase);
            int writeIdx = 0;
            for (int i = 0; i < names.Count; i++)
            {
                string trimmed = names[i].Trim();
                string normalized = Services.DeviceSwitchService.NormalizeDeviceName(trimmed);
                if (string.IsNullOrEmpty(normalized)) continue;
                if (seenNormalized.Add(normalized))
                {
                    names[writeIdx++] = trimmed;
                }
            }

            if (writeIdx < names.Count)
            {
                names.RemoveRange(writeIdx, names.Count - writeIdx);
            }
        }
    }
}

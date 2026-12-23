using CommunityToolkit.Mvvm.ComponentModel;

namespace NovaSonics.Models
{
    public partial class AudioDeviceModel : ObservableObject, System.IEquatable<AudioDeviceModel>
    {
        [ObservableProperty]
        private string _id = string.Empty;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(DisplayName), nameof(DisplayDetail))]
        private string _name = string.Empty;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(DisplayDetail))]
        private string _description = string.Empty;

        [ObservableProperty]
        private bool _isDefault;

        [ObservableProperty]
        private bool _isExcluded;

        [ObservableProperty]
        private int _priorityOrder;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(DisplayDetail))]
        private bool _isOnline = true;

        [ObservableProperty]
        private bool _isNextDevice;

        [ObservableProperty]
        private bool _canRemove;

        internal System.Collections.Generic.IReadOnlyList<string> AliasNames { get; set; } = System.Array.Empty<string>();

        // Windows often reports "Headphones (Arctis Nova 7)" and "Arctis Nova 7".
        // Keep Name intact for endpoint matching, persistence and tooltips.
        public string DisplayName => DisplayParts().Title;
        public string DisplayDetail => DisplayParts().Detail;

        private static readonly string[] OutputTypes =
            ["Headphones", "Headset", "Headset Earphone", "Speakers", "Speaker", "Earphones"];

        private (string Title, string Detail) DisplayParts()
        {
            string name = Name.Trim();
            int split = name.IndexOf(" (", System.StringComparison.Ordinal);
            if (split > 0 && name.EndsWith(')') && !name.Contains(") (", System.StringComparison.Ordinal))
            {
                string label = name[..split].TrimEnd();
                string device = name[(split + 2)..^1].Trim();
                if (device.Length == 0 || label.Equals(device, System.StringComparison.OrdinalIgnoreCase))
                    return (label, string.Empty);
                return OutputTypes.Contains(label, System.StringComparer.OrdinalIgnoreCase)
                    ? (device, label)
                    : (label, device);
            }

            string detail = Description.Trim();
            bool redundant = name.Contains(detail, System.StringComparison.OrdinalIgnoreCase)
                || (!IsOnline && detail.EndsWith("Offline", System.StringComparison.OrdinalIgnoreCase));
            return (name, redundant ? string.Empty : detail);
        }

        public bool IsNovaHeadset => IsNovaHeadsetName(Name, Description);

        public static bool IsNovaHeadsetName(string? friendlyName, string? deviceFriendlyName = null)
        {
            string name = friendlyName ?? string.Empty;
            if (name.Contains("SteelSeries Sonar", System.StringComparison.OrdinalIgnoreCase))
                return false;

            string devName = deviceFriendlyName ?? string.Empty;
            return name.Contains("Nova", System.StringComparison.OrdinalIgnoreCase) ||
                   name.Contains("Arctis", System.StringComparison.OrdinalIgnoreCase) ||
                   devName.Contains("Nova", System.StringComparison.OrdinalIgnoreCase) ||
                   devName.Contains("Arctis", System.StringComparison.OrdinalIgnoreCase);
        }

        public override bool Equals(object? obj) => obj is AudioDeviceModel other && Equals(other);

        public bool Equals(AudioDeviceModel? other)
        {
            if (other is null) return false;
            if (ReferenceEquals(this, other)) return true;

            if (!string.IsNullOrEmpty(Id) && !string.IsNullOrEmpty(other.Id))
            {
                return string.Equals(Id, other.Id, System.StringComparison.OrdinalIgnoreCase);
            }

            if (string.IsNullOrEmpty(Id) && string.IsNullOrEmpty(other.Id) && !string.IsNullOrEmpty(Name))
            {
                return string.Equals(Name, other.Name, System.StringComparison.OrdinalIgnoreCase);
            }

            return false;
        }

        public override int GetHashCode()
        {
            if (!string.IsNullOrEmpty(Id))
                return System.StringComparer.OrdinalIgnoreCase.GetHashCode(Id);
            if (!string.IsNullOrEmpty(Name))
                return System.StringComparer.OrdinalIgnoreCase.GetHashCode(Name);
            return 0;
        }

        public override string ToString() => Name;
    }
}

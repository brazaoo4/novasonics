using CommunityToolkit.Mvvm.ComponentModel;

namespace NovaSonics.Models
{
    public partial class AudioDeviceModel : ObservableObject, System.IEquatable<AudioDeviceModel>
    {
        [ObservableProperty]
        private string _id = string.Empty;

        [ObservableProperty]
        private string _name = string.Empty;

        [ObservableProperty]
        private string _description = string.Empty;

        [ObservableProperty]
        private bool _isDefault;

        [ObservableProperty]
        private bool _isExcluded;

        [ObservableProperty]
        private int _priorityOrder;

        [ObservableProperty]
        private bool _isOnline = true;

        [ObservableProperty]
        private bool _isNextDevice;

        [ObservableProperty]
        private bool _canRemove;

        internal System.Collections.Generic.IReadOnlyList<string> AliasNames { get; set; } = System.Array.Empty<string>();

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

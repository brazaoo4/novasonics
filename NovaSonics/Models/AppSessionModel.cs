using System;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;

namespace NovaSonics.Models
{
    public partial class AppSessionModel : ObservableObject
    {
        [ObservableProperty]
        private int _processId;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(DisplayLabel))]
        private string _processName = string.Empty;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(DisplayLabel))]
        private string _displayName = string.Empty;

        [ObservableProperty]
        private ImageSource? _icon;

        [ObservableProperty]
        private AppChannel _channel = AppChannel.Game;

        public string DisplayLabel => string.IsNullOrWhiteSpace(DisplayName) ? ProcessName : DisplayName;
    }
}

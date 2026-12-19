using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using NovaSonics.Models;
using NovaSonics.ViewModels;

namespace NovaSonics.Views
{
    public partial class MixerView : UserControl
    {
        private Point _dragStartPoint;
        private bool _isDragCandidate;

        public MixerView()
        {
            InitializeComponent();
            Loaded += (s, e) =>
            {
                if (DataContext is MixerViewModel vm)
                {
                    vm.RebindSelectedDevices();
                }
            };
        }

        private static bool HasAncestorOfType<T>(DependencyObject? current) where T : DependencyObject
        {
            while (current != null)
            {
                if (current is T) return true;
                current = (current is Visual || current is System.Windows.Media.Media3D.Visual3D)
                    ? VisualTreeHelper.GetParent(current)
                    : LogicalTreeHelper.GetParent(current);
            }
            return false;
        }

        private void AppPill_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (HasAncestorOfType<ButtonBase>(e.OriginalSource as DependencyObject))
            {
                _isDragCandidate = false;
                return;
            }
            _dragStartPoint = e.GetPosition(null);
            _isDragCandidate = true;
        }

        private void AppPill_MouseMove(object sender, MouseEventArgs e)
        {
            if (!_isDragCandidate || e.LeftButton != MouseButtonState.Pressed)
            {
                _isDragCandidate = false;
                return;
            }

            Vector diff = e.GetPosition(null) - _dragStartPoint;
            if (Math.Abs(diff.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(diff.Y) < SystemParameters.MinimumVerticalDragDistance)
            {
                return;
            }

            _isDragCandidate = false;
            if (sender is FrameworkElement element && element.DataContext is AppSessionModel app)
            {
                try
                {
                    var data = new DataObject("AppSessionModel", app);
                    DragDrop.DoDragDrop(element, data, DragDropEffects.Move);
                }
                catch { }
            }
        }

        private void ChannelApps_Drop(object sender, DragEventArgs e)
        {
            if (sender is FrameworkElement fe &&
                fe.Tag is string channelTag &&
                Enum.TryParse<AppChannel>(channelTag, true, out var targetChannel) &&
                e.Data.GetDataPresent("AppSessionModel") &&
                e.Data.GetData("AppSessionModel") is AppSessionModel app &&
                DataContext is MixerViewModel vm)
            {
                vm.MoveAppToChannel(app, targetChannel);
            }
        }

        private void MoveToGame_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is AppSessionModel app && DataContext is MixerViewModel vm)
            {
                vm.MoveAppToChannel(app, AppChannel.Game);
            }
        }

        private void MoveToMedia_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is AppSessionModel app && DataContext is MixerViewModel vm)
            {
                vm.MoveAppToChannel(app, AppChannel.Media);
            }
        }

        private void MoveToChat_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is AppSessionModel app && DataContext is MixerViewModel vm)
            {
                vm.MoveAppToChannel(app, AppChannel.Chat);
            }
        }

        private void Channel_MouseWheel(object sender, MouseWheelEventArgs e)
        {
            if (HasAncestorOfType<ComboBox>(e.OriginalSource as DependencyObject) ||
                HasAncestorOfType<ComboBoxItem>(e.OriginalSource as DependencyObject))
            {
                return;
            }

            if (sender is FrameworkElement fe &&
                fe.Tag is string channelTag &&
                DataContext is MixerViewModel vm)
            {
                float step = e.Delta > 0 ? 0.02f : -0.02f;
                switch (channelTag)
                {
                    case "Master": vm.MasterVolume = Math.Clamp(vm.MasterVolume + step, 0f, 1f); break;
                    case "Game": vm.GameVolume = Math.Clamp(vm.GameVolume + step, 0f, 1f); break;
                    case "Media": vm.MediaVolume = Math.Clamp(vm.MediaVolume + step, 0f, 1f); break;
                    case "Chat": vm.ChatVolume = Math.Clamp(vm.ChatVolume + step, 0f, 1f); break;
                    case "Mic": vm.MicVolume = Math.Clamp(vm.MicVolume + step, 0f, 1f); break;
                    default: return;
                }
                e.Handled = true;
            }
        }
    }
}

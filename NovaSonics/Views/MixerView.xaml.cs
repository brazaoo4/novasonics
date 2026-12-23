using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using NovaSonics.Models;
using NovaSonics.ViewModels;

namespace NovaSonics.Views
{
    public partial class MixerView : UserControl
    {
        public const double AppRowHeight = 28;
        public static readonly DependencyProperty AppsExpandedProperty =
            DependencyProperty.Register(nameof(AppsExpanded), typeof(bool), typeof(MixerView));
        public static readonly DependencyProperty AppListHeightProperty =
            DependencyProperty.Register(nameof(AppListHeight), typeof(double), typeof(MixerView),
                new PropertyMetadata(4 * AppRowHeight));

        public bool AppsExpanded
        {
            get => (bool)GetValue(AppsExpandedProperty);
            private set => SetValue(AppsExpandedProperty, value);
        }

        public double AppListHeight
        {
            get => (double)GetValue(AppListHeightProperty);
            private set => SetValue(AppListHeightProperty, value);
        }

        private Point _dragStartPoint;
        private bool _isDragCandidate;
        private readonly TranslateTransform _balanceOffset = new();

        public MixerView()
        {
            InitializeComponent();
            IsVisibleChanged += (_, _) => StopBalanceMotion();
            Loaded += (s, e) =>
            {
                if (DataContext is MixerViewModel vm)
                {
                    vm.RebindSelectedDevices();
                }
            };
        }

        private static T? Ancestor<T>(DependencyObject? current) where T : DependencyObject
        {
            while (current != null)
            {
                if (current is T found) return found;
                current = (current is Visual || current is System.Windows.Media.Media3D.Visual3D)
                    ? VisualTreeHelper.GetParent(current)
                    : LogicalTreeHelper.GetParent(current);
            }
            return null;
        }

        private void AppPill_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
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
                    element.ReleaseMouseCapture();
                    var data = new DataObject("AppSessionModel", app);
                    DragDrop.DoDragDrop(element, data, DragDropEffects.Move);
                }
                catch { }
            }
        }

        private void ChannelApps_Drop(object sender, DragEventArgs e)
        {
            if (Ancestor<ChannelStrip>(e.OriginalSource as DependencyObject)?.Tag is string channelTag &&
                Enum.TryParse<AppChannel>(channelTag, true, out var targetChannel) &&
                e.Data.GetDataPresent("AppSessionModel") &&
                e.Data.GetData("AppSessionModel") is AppSessionModel app &&
                DataContext is MixerViewModel vm)
            {
                vm.MoveAppToChannel(app, targetChannel);
            }
        }

        private MainWindow Shell => (MainWindow)Window.GetWindow(this);

        private void ToggleApps_Click(object sender, RoutedEventArgs e)
        {
            AppsExpanded = !AppsExpanded;
            UpdateAppListHeight();
        }

        private void Channels_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (e.HeightChanged) UpdateAppListHeight();
        }

        internal static int CalculateAppRowCount(double channelsHeight, bool expanded) =>
            (int)(expanded
                ? 5 + Math.Floor(Math.Max(0, channelsHeight - 430) / 40)
                : 3 + Math.Floor(Math.Max(0, channelsHeight - 400) / 80));

        private void UpdateAppListHeight()
        {
            // Share one whole-row budget across the strips. Opening or closing
            // an app must never move a fader under the pointer.
            AppListHeight = CalculateAppRowCount(Channels.ActualHeight, AppsExpanded) * AppRowHeight;
        }

        private void Routing_Click(object sender, RoutedEventArgs e) => Shell.ShowPanel("App routing", new RoutingPanel());

        private void Assign_Click(object sender, RoutedEventArgs e)
        {
            if (Ancestor<ChannelStrip>((Button)sender)?.Tag is string name && Enum.TryParse<AppChannel>(name, out var channel))
                Shell.ShowPanel($"{name} apps", new RoutingPanel(channel));
        }

        private void Move_Click(object sender, RoutedEventArgs e)
        {
            if (((Button)sender).DataContext is AppSessionModel app)
                Shell.ShowPanel($"Move {app.DisplayLabel}", new RoutingPanel(app: app));
        }

        private async void Picker_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            // Items removal can produce a null selection. The one-way target
            // also raises this event when the VM rebinds an equal device.
            if (sender is not ComboBox { TemplatedParent: ChannelStrip strip, SelectedItem: AudioDeviceModel choice } picker
                || choice.Equals(strip.Device) || DataContext is not MixerViewModel vm) return;

            if (strip.Tag is "Master")
            {
                await vm.SwitchMasterDeviceAsync(choice);
                picker.GetBindingExpression(Selector.SelectedValueProperty)?.UpdateTarget();
            }
            else strip.SetCurrentValue(ChannelStrip.DeviceProperty, choice);
        }

        private void Balance_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            var slider = (Slider)sender;
            if (DataContext is not MixerViewModel { IsApplyingHardwareBalance: true } ||
                !slider.IsVisible || !SystemParameters.ClientAreaAnimation ||
                Window.GetWindow(slider)?.WindowState == WindowState.Minimized ||
                slider.Template?.FindName("PART_Track", slider) is not Track { Thumb: { IsDragging: false } thumb } track)
            {
                StopBalanceMotion();
                return;
            }

            // Only the handle glides. The slider, mixer and saved value are
            // already at the target. Retarget from the current visual position.
            double travel = track.ActualWidth - thumb.ActualWidth;
            if (travel <= 0)
            {
                StopBalanceMotion();
                return;
            }
            double from = _balanceOffset.X + (e.OldValue - e.NewValue) * travel / (slider.Maximum - slider.Minimum);
            thumb.RenderTransform = _balanceOffset;
            // WPF won't tick a new clock until the next render. Seed the
            // offset now so two reports in one frame share the same origin.
            _balanceOffset.BeginAnimation(TranslateTransform.XProperty, null);
            _balanceOffset.X = from;
            _balanceOffset.BeginAnimation(TranslateTransform.XProperty,
                new DoubleAnimation(0, TimeSpan.FromMilliseconds(145))
                {
                    DecelerationRatio = .4
                });
        }

        private void StopBalanceMotion()
        {
            _balanceOffset.BeginAnimation(TranslateTransform.XProperty, null);
            _balanceOffset.X = 0;
        }

        private void Balance_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            double offset = _balanceOffset.X;
            if (offset == 0) return;
            StopBalanceMotion();
            var slider = (Slider)sender;
            // A grab mid-motion should pick up the handle where it was drawn.
            if (slider.Template?.FindName("PART_Track", slider) is Track { Thumb: { IsMouseOver: true } thumb })
            {
                thumb.RaiseEvent(new DragDeltaEventArgs(offset, 0));
                slider.UpdateLayout();
            }
        }

        // Center can be pressed while a wheel report is already heading to zero.
        private void Center_Click(object sender, RoutedEventArgs e) => StopBalanceMotion();

        private void Balance_DoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton != MouseButton.Left) return;
            StopBalanceMotion();
            if (DataContext is MixerViewModel vm) vm.CenterBalance();
            e.Handled = true;
        }

        private void Channel_MouseWheel(object sender, MouseWheelEventArgs e)
        {
            if (Ancestor<ComboBox>(e.OriginalSource as DependencyObject) != null ||
                Ancestor<ScrollViewer>(e.OriginalSource as DependencyObject) != null)
            {
                return;
            }

            if (Ancestor<ChannelStrip>(e.OriginalSource as DependencyObject)?.Tag is string channelTag &&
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

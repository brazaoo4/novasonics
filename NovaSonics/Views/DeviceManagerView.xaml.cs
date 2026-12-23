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
    public partial class DeviceManagerView : UserControl
    {
        private Point _dragStartPoint;
        private bool _isDragCandidate;

        public DeviceManagerView()
        {
            InitializeComponent();
        }

        private MainWindow Shell => (MainWindow)Window.GetWindow(this);

        private void Actions_Click(object sender, RoutedEventArgs e)
        {
            if (((Button)sender).DataContext is AudioDeviceModel device)
                Shell.ShowPanel(device.Name, new DeviceActionsPanel(device));
        }

        private void ShowExcluded_Click(object sender, RoutedEventArgs e)
        {
            bool open = ExcludedList.Visibility != Visibility.Visible;
            ExcludedList.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            ShowExcluded.Tag = open ? "Chevron" : "Right";
        }

        private void Shortcuts_Click(object sender, RoutedEventArgs e) => Shell.OpenSettings("Windows");

        private void Clean_Click(object sender, RoutedEventArgs e)
        {
            if (DataContext is DeviceManagerViewModel vm)
                Shell.Confirm("Clean Windows mixer?",
                    "This clears stale entries and resets Windows app output choices to the default device. NovaSonics keeps your channel assignments.",
                    "Clean mixer", vm.CleanVolumeMixerCommand);
        }

        private static bool IsInsideButton(DependencyObject? current)
        {
            while (current != null)
            {
                if (current is ButtonBase) return true;
                current = (current is Visual || current is System.Windows.Media.Media3D.Visual3D)
                    ? VisualTreeHelper.GetParent(current)
                    : LogicalTreeHelper.GetParent(current);
            }
            return false;
        }

        private void DeviceCard_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (IsInsideButton(e.OriginalSource as DependencyObject))
            {
                _isDragCandidate = false;
                return;
            }
            _dragStartPoint = e.GetPosition(null);
            _isDragCandidate = true;
        }

        private void DeviceCard_MouseMove(object sender, MouseEventArgs e)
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
            if (sender is FrameworkElement element && element.DataContext is AudioDeviceModel dev)
            {
                try
                {
                    var data = new DataObject("AudioDeviceModel", dev);
                    DragDrop.DoDragDrop(element, data, DragDropEffects.Move);
                }
                catch { }
            }
        }

        private void PriorityCard_Drop(object sender, DragEventArgs e)
        {
            if (e.Data.GetDataPresent("AudioDeviceModel") &&
                e.Data.GetData("AudioDeviceModel") is AudioDeviceModel source &&
                sender is FrameworkElement element &&
                element.DataContext is AudioDeviceModel { IsExcluded: false } target &&
                DataContext is DeviceManagerViewModel vm)
            {
                vm.ReorderPriorityDevice(source, target);
                e.Handled = true;
            }
        }

        private void PriorityPanel_Drop(object sender, DragEventArgs e)
        {
            if (e.Data.GetDataPresent("AudioDeviceModel") &&
                e.Data.GetData("AudioDeviceModel") is AudioDeviceModel source &&
                source.IsExcluded &&
                DataContext is DeviceManagerViewModel vm)
            {
                vm.RestoreDevice(source);
                e.Handled = true;
            }
        }

        private void ExcludedPanel_Drop(object sender, DragEventArgs e)
        {
            if (e.Data.GetDataPresent("AudioDeviceModel") &&
                e.Data.GetData("AudioDeviceModel") is AudioDeviceModel source &&
                !source.IsExcluded &&
                DataContext is DeviceManagerViewModel vm)
            {
                vm.ExcludeDevice(source);
                e.Handled = true;
            }
        }
    }
}

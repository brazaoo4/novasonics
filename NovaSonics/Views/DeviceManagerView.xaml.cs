using System;
using System.Windows;
using System.Windows.Automation;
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
            AutomationProperties.SetItemStatus(ShowExcluded, open ? "Expanded" : "Collapsed");
            if (open)
            {
                // Reveal the expanded group without scrolling past its heading on long lists.
                DeviceList.UpdateLayout();
                double top = ExcludedGroup.TranslatePoint(default, DeviceList).Y;
                double overflow = top + ExcludedGroup.ActualHeight - DeviceList.ViewportHeight;
                if (overflow > 0) DeviceList.ScrollToVerticalOffset(DeviceList.VerticalOffset + Math.Min(top, overflow));
            }
        }

        private void DeviceList_PreviewDragOver(object sender, DragEventArgs e)
        {
            if (DeviceList.ScrollableHeight <= 0 || !e.Data.GetDataPresent("AudioDeviceModel")) return;
            double y = e.GetPosition(DeviceList).Y;
            if (y < 28) DeviceList.LineUp();
            else if (y > DeviceList.ActualHeight - 28) DeviceList.LineDown();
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
            if (IsInsideButton(e.OriginalSource as DependencyObject)) return;
            _dragStartPoint = e.GetPosition(null);
            // Keep the original row even when a fast drag crosses a row boundary.
            ((UIElement)sender).CaptureMouse();
        }

        private void DeviceCard_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            ((UIElement)sender).ReleaseMouseCapture();
        }

        private void DeviceCard_MouseMove(object sender, MouseEventArgs e)
        {
            if (sender is not FrameworkElement { IsMouseCaptured: true } element) return;
            if (e.LeftButton != MouseButtonState.Pressed)
            {
                element.ReleaseMouseCapture();
                return;
            }

            Vector diff = e.GetPosition(null) - _dragStartPoint;
            if (Math.Abs(diff.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(diff.Y) < SystemParameters.MinimumVerticalDragDistance)
            {
                return;
            }

            element.ReleaseMouseCapture();
            if (element.DataContext is AudioDeviceModel dev)
            {
                try
                {
                    var data = new DataObject("AudioDeviceModel", dev);
                    DragDrop.DoDragDrop(element, data, DragDropEffects.Move);
                }
                catch (System.Runtime.InteropServices.COMException ex) { App.LogCrash("Device drag", ex); }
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

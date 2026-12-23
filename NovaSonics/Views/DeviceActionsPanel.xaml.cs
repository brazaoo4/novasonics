using System;
using System.Collections.Specialized;
using System.Windows;
using NovaSonics.Models;
using NovaSonics.ViewModels;

namespace NovaSonics.Views;

public partial class DeviceActionsPanel : UserControl
{
    private readonly AudioDeviceModel _device;
    private DeviceManagerViewModel? _vm;

    public DeviceActionsPanel(AudioDeviceModel device)
    {
        InitializeComponent();
        DataContext = _device = device;
        Loaded += (_, _) =>
        {
            _vm = ((MainViewModel)Window.GetWindow(this).DataContext).DeviceManagerVM;
            _vm.PriorityDevices.CollectionChanged += Refresh;
            _vm.ExcludedDevices.CollectionChanged += Refresh;
            Refresh(null, null);
        };
        Unloaded += (_, _) =>
        {
            if (_vm == null) return;
            _vm.PriorityDevices.CollectionChanged -= Refresh;
            _vm.ExcludedDevices.CollectionChanged -= Refresh;
            _vm = null;
        };
    }

    private void Refresh(object? sender, NotifyCollectionChangedEventArgs? e)
    {
        if (_vm == null) return;
        int index = _vm.PriorityDevices.IndexOf(_device);
        IsEnabled = index >= 0 || _vm.ExcludedDevices.Contains(_device);
        Priority.Visibility = _device.IsExcluded ? Visibility.Collapsed : Visibility.Visible;
        Up.IsEnabled = index > 0;
        Down.IsEnabled = index >= 0 && index < _vm.PriorityDevices.Count - 1;
    }

    private void Action_Click(object sender, RoutedEventArgs e)
    {
        // Let Button execute its bound command before removing its DataContext.
        var window = (MainWindow)Window.GetWindow(this);
        Dispatcher.BeginInvoke(new Action(window.ClosePanel));
    }
}

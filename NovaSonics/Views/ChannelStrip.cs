using System.Collections;
using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using NovaSonics.Models;
using Control = System.Windows.Controls.Control;

namespace NovaSonics.Views;

// WPF drops the selection when a device leaves the eligible list. Restoring
// the same endpoint doesn't change its bound ID, so re-read it on insertion.
public sealed class EndpointPicker : ComboBox
{
    protected override void OnItemsChanged(NotifyCollectionChangedEventArgs e)
    {
        base.OnItemsChanged(e);
        if (SelectedIndex < 0 && HasItems && e.Action != NotifyCollectionChangedAction.Remove)
            GetBindingExpression(SelectedValueProperty)?.UpdateTarget();
    }
}

// Each strip is a template over explicit VM bindings. AppChannel order is
// intentionally independent of both column position and the binding names.
public sealed class ChannelStrip : Control
{
    private ScaleTransform? _signalScale;

    public static readonly DependencyProperty VolumeProperty = DependencyProperty.Register(nameof(Volume), typeof(float), typeof(ChannelStrip));
    public static readonly DependencyProperty PeakProperty = DependencyProperty.Register(
        nameof(Peak), typeof(float), typeof(ChannelStrip), new PropertyMetadata(0f, OnPeakChanged));
    public static readonly DependencyProperty MutedProperty = DependencyProperty.Register(nameof(Muted), typeof(bool), typeof(ChannelStrip));
    public static readonly DependencyProperty MuteCommandProperty = DependencyProperty.Register(nameof(MuteCommand), typeof(ICommand), typeof(ChannelStrip));
    public static readonly DependencyProperty DeviceProperty = DependencyProperty.Register(nameof(Device), typeof(AudioDeviceModel), typeof(ChannelStrip));
    public static readonly DependencyProperty DevicesProperty = DependencyProperty.Register(nameof(Devices), typeof(IEnumerable), typeof(ChannelStrip));
    public static readonly DependencyProperty SessionsProperty = DependencyProperty.Register(nameof(Sessions), typeof(IEnumerable), typeof(ChannelStrip));

    public float Volume { get => (float)GetValue(VolumeProperty); set => SetValue(VolumeProperty, value); }
    public float Peak { get => (float)GetValue(PeakProperty); set => SetValue(PeakProperty, value); }
    public bool Muted { get => (bool)GetValue(MutedProperty); set => SetValue(MutedProperty, value); }
    public ICommand MuteCommand { get => (ICommand)GetValue(MuteCommandProperty); set => SetValue(MuteCommandProperty, value); }
    public AudioDeviceModel? Device { get => (AudioDeviceModel?)GetValue(DeviceProperty); set => SetValue(DeviceProperty, value); }
    public IEnumerable Devices { get => (IEnumerable)GetValue(DevicesProperty); set => SetValue(DevicesProperty, value); }
    public IEnumerable Sessions { get => (IEnumerable)GetValue(SessionsProperty); set => SetValue(SessionsProperty, value); }

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        _signalScale = GetTemplateChild("SignalScale") as ScaleTransform;
        if (_signalScale != null)
        {
            _signalScale.ScaleY = Peak;
        }
    }

    private static void OnPeakChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is ChannelStrip { _signalScale: { } scale })
        {
            scale.ScaleY = (float)e.NewValue;
        }
    }
}

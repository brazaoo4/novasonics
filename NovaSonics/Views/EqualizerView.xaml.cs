using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using NovaSonics.Models;
using NovaSonics.ViewModels;

namespace NovaSonics.Views
{
    public partial class EqualizerView : UserControl
    {
        private object? _editSource;

        public EqualizerView()
        {
            InitializeComponent();
        }

        private void BeginBandEdit(object sender)
        {
            if (DataContext is not EqualizerViewModel vm) return;
            _editSource = sender;
            vm.BeginEdit();
        }

        private void EndBandEdit(object sender)
        {
            if (!ReferenceEquals(_editSource, sender)) return;
            _editSource = null;
            if (DataContext is EqualizerViewModel vm) vm.EndEdit();
        }

        private void Preset_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (sender is ComboBox { SelectedItem: string preset } && DataContext is EqualizerViewModel vm)
                vm.SelectedPreset = preset;
        }

        private void Reset_Click(object sender, RoutedEventArgs e)
        {
            if (DataContext is EqualizerViewModel vm && Window.GetWindow(this) is MainWindow window)
                window.Confirm("Reset to flat?",
                    "This sets all bands to 0 dB, requests a headset mic DSP reset and sets hardware mic gain to 7. Undo restores only the EQ. To leave the microphone unchanged, select the Flat preset.",
                    "Reset to flat", vm.ResetFlatCommand);
        }

        private void SavePreset_Click(object sender, RoutedEventArgs e)
        {
            if (DataContext is EqualizerViewModel vm && Window.GetWindow(this) is MainWindow window)
            {
                string? initial = vm.IsNamedCustomPreset(vm.SelectedPreset) ? vm.SelectedPreset : null;
                window.ShowPanel("Save EQ preset", new SavePresetPanel(vm, initial));
            }
        }

        private void ImportAutoEq_Click(object sender, RoutedEventArgs e)
        {
            if (DataContext is not EqualizerViewModel vm) return;
            var ofd = new OpenFileDialog
            {
                Title = "Import AutoEQ file",
                Filter = "AutoEQ text files (*.txt)|*.txt|All files (*.*)|*.*"
            };
            if (ofd.ShowDialog() == true)
            {
                vm.ImportAutoEqFromFile(ofd.FileName);
            }
        }

        private void Band_Changed(object sender, RoutedPropertyChangedEventArgs<double> e) => Plot?.InvalidateVisual();

        private void Band_Down(object sender, MouseButtonEventArgs e) => BeginBandEdit(sender);

        private void Band_DoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton == MouseButton.Left && sender is Slider { DataContext: EqualizerBandModel band })
            {
                EndBandEdit(sender);
                band.GainDb = 0;
                e.Handled = true;
            }
        }

        private void Band_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            if (!e.IsRepeat) BeginBandEdit(sender);
        }

        private void Band_KeyUp(object sender, System.Windows.Input.KeyEventArgs e) => EndBandEdit(sender);

        private void Band_Up(object sender, MouseButtonEventArgs e) => EndBandEdit(sender);

        private void Band_LostCapture(object sender, MouseEventArgs e) => EndBandEdit(sender);

        private void Band_LostFocus(object sender, KeyboardFocusChangedEventArgs e) => EndBandEdit(sender);

        private void Slider_MouseWheel(object sender, MouseWheelEventArgs e)
        {
            if (sender is Slider slider && slider.DataContext is EqualizerBandModel band)
            {
                float step = e.Delta > 0 ? 0.5f : -0.5f;
                band.GainDb = Math.Clamp(band.GainDb + step, -10.0f, 10.0f);
                e.Handled = true;
            }
        }
    }
}

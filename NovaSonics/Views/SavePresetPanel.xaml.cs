using System.Windows;
using System.Windows.Input;
using NovaSonics.ViewModels;

namespace NovaSonics.Views;

public partial class SavePresetPanel : UserControl
{
    private readonly EqualizerViewModel _viewModel;

    public SavePresetPanel(EqualizerViewModel viewModel, string? initialName = null)
    {
        InitializeComponent();
        _viewModel = viewModel;
        if (!string.IsNullOrWhiteSpace(initialName))
        {
            PresetNameBox.Text = initialName;
            PresetNameBox.SelectAll();
        }
        Loaded += (_, _) => PresetNameBox.Focus();
    }

    private void TrySave()
    {
        if (_viewModel.SaveCustomPreset(PresetNameBox.Text, out string error))
        {
            if (Window.GetWindow(this) is MainWindow window) window.ClosePanel();
        }
        else
        {
            ErrorText.Text = error;
            ErrorText.Visibility = Visibility.Visible;
            PresetNameBox.Focus();
        }
    }

    private void Save_Click(object sender, RoutedEventArgs e) => TrySave();

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is MainWindow window) window.ClosePanel();
    }

    private void PresetNameBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            TrySave();
        }
    }
}

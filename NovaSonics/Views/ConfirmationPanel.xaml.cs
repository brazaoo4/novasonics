using System.Windows;
using System.Windows.Input;

namespace NovaSonics.Views;

public partial class ConfirmationPanel : UserControl
{
    public ConfirmationPanel(string message, string action, ICommand command)
    {
        InitializeComponent();
        Message.Text = message;
        ConfirmButton.Content = action;
        ConfirmButton.Command = command;
    }

    private void Close_Click(object sender, RoutedEventArgs e) => ((MainWindow)Window.GetWindow(this)).ClosePanel();
}

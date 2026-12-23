using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using NovaSonics.Models;
using NovaSonics.ViewModels;

namespace NovaSonics.Views;

public partial class RoutingPanel : UserControl
{
    public static IReadOnlyList<AppChannel> Channels { get; } =
        [AppChannel.Master, AppChannel.Game, AppChannel.Media, AppChannel.Chat];

    public AppChannel? Destination { get; }
    public bool IsAssigning => Destination.HasValue;

    public RoutingPanel(AppChannel? destination = null, AppSessionModel? app = null)
    {
        Destination = destination;
        InitializeComponent();
        MoveOptions.DataContext = app;
        if (app == null) return;
        Routing.Visibility = Visibility.Collapsed;
        Routing.DataContext = null;
        MoveOptions.Visibility = Visibility.Visible;
    }

    private void Channel_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (sender is ComboBox { DataContext: AppSessionModel app, SelectedItem: AppChannel target }
            && app.Channel != target && DataContext is MainViewModel vm)
            vm.MixerVM.MoveAppToChannel(app, target);
    }

    private void Assign_Click(object sender, RoutedEventArgs e)
    {
        if (Destination is AppChannel target) Assign((Button)sender, target);
    }

    private void Move_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button button && Enum.TryParse<AppChannel>(button.Content?.ToString(), out var target))
            Assign(button, target);
    }

    private void Assign(Button button, AppChannel channel)
    {
        if (button.DataContext is AppSessionModel app && DataContext is MainViewModel vm)
            vm.MixerVM.MoveAppToChannel(app, channel);
        ((MainWindow)Window.GetWindow(this)).ClosePanel();
    }

    private void Done_Click(object sender, RoutedEventArgs e) => ((MainWindow)Window.GetWindow(this)).ClosePanel();
}

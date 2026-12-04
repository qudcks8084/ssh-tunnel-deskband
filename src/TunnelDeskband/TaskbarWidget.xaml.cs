using System;
using System.Windows;

namespace TunnelDeskband;

public partial class TaskbarWidget : Window
{
    private readonly Action _openDashboard;

    public TaskbarWidget(MainViewModel model, Action openDashboard)
    {
        _openDashboard = openDashboard;
        InitializeComponent();
        DataContext = model;
    }

    private void OpenDashboard_Click(object sender, RoutedEventArgs e) => _openDashboard();
}

using System;
using System.Windows;
using System.Windows.Automation.Peers;

namespace TunnelDeskband;

public partial class DashboardWindow : Window
{
    public DashboardWindow(MainViewModel model)
    {
        InitializeComponent();
        DataContext = model;
    }

    internal event EventHandler? ExitRequested;

    internal void SetTaskbarStatus(string status)
    {
        TaskbarStatusText.Text = status;
        UIElementAutomationPeer.FromElement(TaskbarStatusText)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private void Exit_Click(object sender, RoutedEventArgs e) => ExitRequested?.Invoke(this, EventArgs.Empty);
}

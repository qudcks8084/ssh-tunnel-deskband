using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Deskband11Lib.Core;
using Deskband11Lib.Wpf;

namespace TunnelDeskband;

public partial class App : Application
{
    private readonly CancellationTokenSource _shutdown = new();
    private Mutex? _instance;
    private MainViewModel? _model;
    private DashboardWindow? _dashboard;
    private TaskbarWidget? _widget;
    private TaskbarContentHost? _host;
    private Task _taskbarOperation = Task.CompletedTask;
    private bool _exiting;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        try
        {
            _instance = new Mutex(false, @"Local\TunnelDeskband.SshTunnelManager", out bool firstInstance);
            if (!firstInstance)
            {
                Shutdown();
                return;
            }

            var model = new MainViewModel();
            _model = model;

            var dashboard = new DashboardWindow(model);
            _dashboard = dashboard;
            MainWindow = dashboard;
            dashboard.Closing += OnDashboardClosing;
            dashboard.ExitRequested += OnExitRequested;
            OpenDashboard();
            _taskbarOperation = AttachTaskbarAsync(model);

            try
            {
                await model.InitializeAsync();
            }
            catch (Exception error)
            {
                Trace.TraceError("SSH catalog initialization failed: {0}", error);
                if (!_exiting)
                {
                    MessageBox.Show(dashboard, "SSH 설정을 불러오지 못했습니다. 별칭 새로 고침으로 다시 시도할 수 있습니다.",
                        "SSH 터널 관리자", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            }
        }
        catch (Exception error)
        {
            Trace.TraceError("Application startup failed: {0}", error);
            MessageBox.Show("SSH 터널 관리자를 시작하지 못했습니다.", "SSH 터널 관리자",
                MessageBoxButton.OK, MessageBoxImage.Error);
            await ExitAsync();
        }
    }

    private void OpenDashboard()
    {
        if (_exiting || _dashboard is not { } dashboard)
        {
            return;
        }

        if (!dashboard.IsVisible)
        {
            dashboard.Show();
        }

        if (dashboard.WindowState == WindowState.Minimized)
        {
            dashboard.WindowState = WindowState.Normal;
        }

        dashboard.Activate();
    }

    private void OnDashboardClosing(object? sender, CancelEventArgs e)
    {
        if (_exiting || _dashboard is not { } dashboard)
        {
            return;
        }

        e.Cancel = true;
        dashboard.WindowState = WindowState.Minimized;
    }

    private async Task AttachTaskbarAsync(MainViewModel model)
    {
        Task? attachment = null;
        bool shown = false;
        try
        {
            var widget = new TaskbarWidget(model, OpenDashboard);
            _widget = widget;
            var host = new TaskbarContentHost(widget, (FrameworkElement)widget.Content, new TaskbarContentHostOptions
            {
                PreferredWidth = 220,
                PreferredHeight = 40,
                AnimateLayoutChanges = false
            });
            _host = host;
            host.TaskbarWindowRecreationRequired += OnTaskbarWindowRecreationRequired;

            attachment = host.AttachWhenLayoutReadyAsync();
            // Let Deskband11Lib reach its 15-second taskbar button measurement fallback.
            await attachment.WaitAsync(TimeSpan.FromSeconds(20), _shutdown.Token);
            _shutdown.Token.ThrowIfCancellationRequested();
            widget.Show();
            shown = true;
            _dashboard?.SetTaskbarStatus("작업 표시줄에서 SSH 터널 관리자를 열 수 있습니다.");
        }
        catch (OperationCanceledException) when (_exiting)
        {
            // Exit interrupted the wait for Explorer.
        }
        catch (Exception error)
        {
            Trace.TraceError("Taskbar attachment failed: {0}", error);
            _dashboard?.SetTaskbarStatus("작업 표시줄 위젯을 표시할 수 없습니다. 이 창에서 SSH 터널을 관리할 수 있습니다.");
        }
        finally
        {
            if (!shown)
            {
                ReleaseTaskbar();

                if (attachment is not null)
                {
                    _ = ObserveReleasedAttachmentAsync(attachment);
                }
            }
        }
    }

    private void OnTaskbarWindowRecreationRequired(object? sender, EventArgs e)
    {
        // Leave the library's callback before disposing its host.
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (_exiting || !ReferenceEquals(sender, _host) || _model is not { } model)
            {
                return;
            }

            ReleaseTaskbar();
            _dashboard?.SetTaskbarStatus("작업 표시줄 위젯을 다시 연결하는 중입니다.");
            _taskbarOperation = AttachTaskbarAsync(model);
        }, DispatcherPriority.Background);
    }

    private static async Task ObserveReleasedAttachmentAsync(Task attachment)
    {
        // 1.6.1 can resume attaching after disposal. Closing the WPF window prevents
        // that continuation from obtaining a handle, and we observe its exception here.
        try
        {
            await attachment.ConfigureAwait(false);
        }
        catch (Exception error)
        {
            Trace.TraceInformation("Released taskbar attachment ended: {0}", error.Message);
        }
    }

    private void ReleaseTaskbar()
    {
        var host = _host;
        var widget = _widget;
        _host = null;
        _widget = null;

        if (host is not null)
        {
            host.TaskbarWindowRecreationRequired -= OnTaskbarWindowRecreationRequired;
            try
            {
                host.Dispose();
            }
            catch (Exception error)
            {
                Trace.TraceError("Taskbar host disposal failed: {0}", error);
            }
        }

        try
        {
            widget?.Close();
        }
        catch (Exception error)
        {
            Trace.TraceError("Taskbar window close failed: {0}", error);
        }
    }

    private async void OnExitRequested(object? sender, EventArgs e) => await ExitAsync();

    private async Task ExitAsync()
    {
        if (_exiting)
        {
            return;
        }

        _exiting = true;
        if (_dashboard is { } dashboard)
        {
            dashboard.IsEnabled = false;
        }

        _shutdown.Cancel();
        try
        {
            await _taskbarOperation;
        }
        catch (Exception error)
        {
            Trace.TraceError("Taskbar operation failed during exit: {0}", error);
        }
        finally
        {
            ReleaseTaskbar();
        }

        int exitCode = 0;
        try
        {
            if (_model is not null)
            {
                await _model.DisposeAsync();
            }
        }
        catch (Exception error)
        {
            exitCode = 1;
            Trace.TraceError("SSH session shutdown failed: {0}", error);
            MessageBox.Show("SSH 터널을 정리하는 중 오류가 발생했습니다.", "SSH 터널 관리자",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            Shutdown(exitCode);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _instance?.Dispose();
        _shutdown.Dispose();
        base.OnExit(e);
    }
}

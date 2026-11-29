using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using WGS.Models;
using WGS.Services;

namespace WGS.Views;

/// <summary>Shown while WGS closes: stops every running server the way the Stop button does, and waits for them.
/// The window stays responsive on purpose - the stops report their status to the UI thread, so it must not block.</summary>
public partial class StoppingServersWindow : Window
{
    private sealed class Row(GameServer server) : INotifyPropertyChanged
    {
        private string _state = "stopping...";
        public string Id => server.Id;
        public string Name => server.DisplayName;
        public string State
        {
            get => _state;
            set { if (_state != value) { _state = value; Changed(); } }
        }
        public event PropertyChangedEventHandler? PropertyChanged;
        private void Changed([CallerMemberName] string? property = null)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
    }

    private readonly ServerManagerService _manager;
    private readonly TaskCompletionSource _killNow = new();
    private readonly List<Row> _rows;
    private bool _finished;

    public StoppingServersWindow(ServerManagerService manager)
    {
        InitializeComponent();
        _manager = manager;
        _rows = manager.RunningServers.Select(s => new Row(s)).ToList();
        ServerList.ItemsSource = _rows;
    }

    /// <summary>Returns when the servers have stopped, or the user chose not to wait. Closes the window.</summary>
    public async Task StopAllAsync()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        timer.Tick += (_, _) => RefreshRows();
        timer.Start();
        try
        {
            // Twice: a restart that was already under way can have started a server again meanwhile.
            for (var round = 0; round < 2 && !_killNow.Task.IsCompleted; round++)
            {
                var servers = _manager.RunningServers;
                if (servers.Count == 0) break;
                var stops = Task.WhenAll(servers.Select(server => Task.Run(async () =>
                {
                    try { await _manager.StopAsync(server); }
                    catch { /* whatever is left is killed when the app exits */ }
                })));
                await Task.WhenAny(stops, _killNow.Task);
            }
            RefreshRows();
        }
        finally
        {
            timer.Stop();
            _finished = true;
            Close();
        }
    }

    private void RefreshRows()
    {
        foreach (var row in _rows)
            row.State = _manager.IsRunning(row.Id) ? "stopping..." : "stopped";
    }

    private void KillClick(object sender, RoutedEventArgs e) => _killNow.TrySetResult();

    private void DragWindow(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }

    // Alt+F4 must not leave the stop running without a window.
    protected override void OnClosing(CancelEventArgs e)
    {
        e.Cancel = !_finished;
        base.OnClosing(e);
    }
}

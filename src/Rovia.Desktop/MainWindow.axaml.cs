using System.Collections.ObjectModel;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Rovia.Runtime.Diagnostics;
using Rovia.Runtime.Runtime;
using static Rovia.Desktop.Labels;

namespace Rovia.Desktop;

/// <summary>Renders the selected route separately from the detached host's confirmed live session.</summary>
public partial class MainWindow : Window
{
    private readonly RouteLibrary _library;
    private readonly DesktopRuntime _runtime;
    private readonly DesktopLaunch _launch;
    private readonly Func<string?, string, string, CancellationToken, bool, Task> _connect;
    private readonly string _directory;
    private readonly CancellationTokenSource _closed = new();
    private readonly ObservableCollection<LogEntry> _events = [];
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private RouteItem[] _routes = [];
    private RuntimeState? _state;
    private bool _stopping, _initialized, _readOnly;
    private bool _unknown, _transition, _measuring, _editing, _probing, _command, _polling;
    private long _cursor, _generation;
    private string _logLevel = "info";
    private DateTime _nodesUpdated;
    private bool Running => _state is { IsRunning: true };
    private RouteItem? Selected => NodeList.SelectedItem as RouteItem;
    private string Mode => (ModeComboBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "system-proxy";
    private string ModeHint => _readOnly ? ManageHint : Mode switch { "tun" => TunHint, "tun-proxy" => TunProxyHint, _ => ProxyHint };

    public MainWindow() : this(DesktopRuntime.DataDirectory) { }

    internal MainWindow(string directory, string? pipe = null, DesktopLaunch? launch = null,
        Func<string?, string, string, CancellationToken, bool, Task>? connect = null, DesktopRuntime? runtime = null)
    {
        _directory = directory;
        _library = new(directory);
        _runtime = runtime ?? new(directory, pipe);
        _launch = launch ?? new();
        _connect = connect ?? _runtime.ConnectAsync;
        InitializeComponent();
        SelectMode(_launch.Mode);
        SetupTray();
        StartupButton.IsVisible = OperatingSystem.IsWindows();
        StartupButton.Click += async (_, _) => await new SignInSettingsWindow().ShowDialog(this);
        LogList.ItemsSource = _events;
        ModeComboBox.SelectionChanged += (_, _) =>
        {
            if (!Running) SetMessage(ModeHint);
            RenderStatus();
        };
        KeyDown += (_, args) =>
        {
            if (args.Key == Key.F && args.KeyModifiers == KeyModifiers.Control)
            {
                SearchBox.Focus();
                SearchBox.SelectAll();
                args.Handled = true;
            }
            if (args.Key == Key.Escape && SearchBox.IsFocused)
                SearchBox.Clear();
        };
        Closed += (_, _) => { _timer.Stop(); _closed.Cancel(); };
        // Avalonia fires Opened again when a tray click shows the hidden window.
        Opened += async (_, _) => await InitializeSessionAsync();
        _timer.Tick += async (_, _) =>
        {
            if (WindowState != WindowState.Minimized || tray?.IsVisible == true)
                await RefreshAsync();
        };
        RenderStatus();
    }

    private void SelectMode(string? mode)
    {
        if (ModeComboBox.Items.OfType<ComboBoxItem>().FirstOrDefault(item => item.Tag as string == mode) is { } option)
            ModeComboBox.SelectedItem = option;
    }

    internal async Task InitializeSessionAsync()
    {
        if (_initialized || _closed.IsCancellationRequested) return;
        _initialized = true;
        LoadSettings();
        LogLevelComboBox.SelectionChanged += LogLevelChanged;
        await RefreshAsync(reload: true);
        if (_closed.IsCancellationRequested) return;
        _timer.Start();
        // Startup only connects a confirmed idle session. Never toggle an existing
        // connection, override manual input, or convert a missing selection to auto.
        if (!_launch.Connect || Running || _unknown || _generation != 0 || _editing || _transition ||
            Mode != _launch.Mode || Selected != null || !string.IsNullOrWhiteSpace(SearchBox.Text)) return;
        RouteItem? route = _routes.FirstOrDefault(item => _launch.Matches(item.Id));
        if (_routes.Length == 0 || _launch.NodeId != null && route == null)
        {
            Notify(Pick("Startup route unavailable. Check the saved routes.", "无法使用启动线路，请检查已保存的节点。"), true);
            return;
        }
        Filter(route?.Id);
        if (Selected?.Id != route?.Id) return;
        StableToggle.IsChecked = _launch.Stable;
        await ChangeConnectionAsync();
    }

    internal async Task RefreshAsync(bool reload = false)
    {
        if (_polling || _transition || _closed.IsCancellationRequested)
            return;
        _polling = true;
        long generation = _generation;
        try
        {
            if (!_editing && (reload || IsVisible && NodeTimestamp() != _nodesUpdated))
                await ReloadAsync();
            DesktopStatus status = await _runtime.ObserveAsync(_closed.Token);
            if (generation != _generation)
                return;
            ApplyState(status);
            // A hidden tray window needs status, not a second IPC call and virtualized log updates.
            if (!Running || _readOnly || !IsVisible)
                return;
            try
            {
                IReadOnlyList<RuntimeLiveLogEntry> entries = await _runtime.LogsAsync(_cursor, _closed.Token);
                if (generation != _generation || entries.Count == 0)
                    return;
                foreach (RuntimeLiveLogEntry entry in entries)
                    AddEvent(entry.Level, entry.Message, entry.Timestamp.LocalDateTime);
                _cursor = entries[^1].Sequence;
                ScrollToLast();
            }
            catch (Exception ex) when (ex is IOException or TimeoutException or OperationCanceledException or JsonException or UnauthorizedAccessException)
            {
                // Log delivery is independent of connection state. Retry the same cursor on the next tick.
            }
        }
        catch (Exception ex)
        {
            if (generation == _generation && !_closed.IsCancellationRequested)
                UnknownState(ex);
        }
        finally { _polling = false; }
    }

    private void ApplyState(DesktopStatus status)
    {
        RuntimeState? state = status.State;
        bool accessChanged = status.ReadOnly != _readOnly;
        _readOnly = status.ReadOnly;
        if (!_unknown && state is null && _state is null) return;
        if (!accessChanged && !_unknown && _state is not null && state is not null &&
            state == (_state with { UpdatedAt = state.UpdatedAt }))
        {
            if (Running) TimeText.Text = Duration(state.StartedAt);
            return;
        }
        bool changed = accessChanged || _unknown || (state?.IsRunning == true) != Running ||
            state?.StartedAt != _state?.StartedAt || state?.NodeId != _state?.NodeId;
        if (state?.StartedAt != _state?.StartedAt || state?.ProcessId != _state?.ProcessId)
            _cursor = 0;
        _state = state;
        _unknown = false;
        if (Running) SelectMode(state!.TrafficMode);
        if (changed)
        {
            string message = Running ? $"{Online} · {state!.NodeName}" : Offline;
            Notify(message);
            if (Running) SetMessage(ModeHint);
            if (!_readOnly && state?.LastMessage is { Length: > 0 } detail && detail != "Disconnected cleanly.")
            {
                AddEvent(Running ? "INFO" : "WARN", detail);
                ScrollToLast();
            }
        }
        RenderStatus();
    }

    private bool _proxyMismatch;

    private void UnknownState(Exception error)
    {
        bool mismatch = error is ProxyMismatchException;
        if (!_unknown || _proxyMismatch != mismatch)
            Notify($"{Unknown} · {Explain(error)}", true);
        _proxyMismatch = mismatch;
        _unknown = true;
        RenderStatus();
    }

    private async void ActivityClicked(object? sender, RoutedEventArgs args) =>
        await new ActivityWindow(_directory).ShowDialog(this);

    private async void DoctorClicked(object? sender, RoutedEventArgs args) =>
        await new DoctorWindow(_directory).ShowDialog(this);

    private async void ReadinessClicked(object? sender, RoutedEventArgs args) =>
        await new WorkloadWindow(_directory).ShowDialog(this);

    private async void NetworkToolsClicked(object? sender, RoutedEventArgs args) =>
        await new NetworkToolsWindow(_directory).ShowDialog(this);

    private void RenderStatus()
    {
        bool online = Running && !_unknown;
        bool empty = _routes.Length == 0;
        bool locked = online || _transition || _unknown;
        RouteItem? selected = Selected;
        bool choosing = !empty && selected is null && !string.IsNullOrWhiteSpace(SearchBox.Text);
        string modeHint = ModeHint;
        ToolTip.SetTip(ModeComboBox, modeHint);
        var status = ConnectionLabel(_transition, _stopping, _unknown, online, _state?.Switching == true);
        StatusText.Text = status.Text;
        Title = $"Rovia · {status.Text}";
        StatusDot.Fill = Brush.Parse(status.Color);
        UpdateTray();
        RouteText.Text = _unknown && _proxyMismatch ? Pick("Windows proxy settings differ from the saved session.", "系统代理设置与保存的会话不一致。") :
            _unknown ? Pick("Cannot confirm the runtime session.", "无法确认当前后台会话。") : online ? $"{_state!.NodeName}   ·   {_state.BackendName}" :
            empty ? EmptyHint : choosing ? Pick("Select a route or clear the search.", "请选择节点或清空搜索。") :
            selected is null ? $"{Auto}   ·   {Stability}" : $"{selected.Name}   ·   {selected.Protocol}";
        ToolTip.SetTip(RouteText, RouteText.Text);
        PowerText.Text = _transition ? StatusText.Text : _unknown ? Check : _readOnly ? ReadOnlyStatus : online ? Disconnect : empty ? Import : Connect;
        PowerButton.IsEnabled = !_transition && (_unknown || !_readOnly && (online || !_editing && !choosing));
        ToolTip.SetTip(PowerButton, _readOnly ? ManageHint : null);
        ModeComboBox.IsEnabled = !locked;
        StableToggle.IsEnabled = !locked && selected is null && !choosing;
        if (online && _state!.RoutePolicy is "adaptive" or "stable")
            StableToggle.IsChecked = _state.RoutePolicy == "stable";
        AutoButton.IsEnabled = !_transition;
        NodeList.IsEnabled = !_transition;
        SearchBox.IsEnabled = !_transition;
        AutoButton.Classes.Set("active", selected is null && !choosing);
        AutoCheck.IsVisible = selected is null && !choosing;
        DeleteButton.IsVisible = selected is not null;
        DeleteButton.IsEnabled = !_editing && !_transition && !_unknown && (!online || selected?.IsActive(_state?.NodeId) != true);
        ImportActions.IsEnabled = !_editing;
        ProbeButton.IsEnabled = !_probing && !empty && !_editing;
        SpeedButton.IsEnabled = online && !_readOnly && !_state!.Switching && !_measuring && !_transition;
        ToolTip.SetTip(SpeedButton, _readOnly ? ManageHint : TestHint);
        DiagnoseButton.IsEnabled = !_command && !_transition && !_unknown && (online || selected is not null);
        ExportButton.IsEnabled = !_command;
        TimeText.Text = online ? Duration(_state!.StartedAt) : "—";
        LatencyText.Text = online && _state?.ProxyLatencyMs is double ms ? $"{ms:0.#} ms" : "—";
        SpeedText.Text = online && _state?.DownloadMbps is double mbps ? $"{mbps:0.#} Mbps" : "—";
        EndpointText.Text = online && Uri.TryCreate(_state?.LocalEndpoint, UriKind.Absolute, out Uri? endpoint)
            ? $"{LocalProxy}  {endpoint.Authority}" : string.Empty;
        if (string.IsNullOrEmpty(MessageText.Text) || MessageText.Text == ProxyHint || MessageText.Text == TunHint || MessageText.Text == TunProxyHint)
            SetMessage(modeHint);
    }

    private static string Duration(DateTimeOffset started)
    {
        TimeSpan elapsed = DateTimeOffset.UtcNow - started;
        return elapsed < TimeSpan.Zero || started == default ? "—" :
            $"{(int)elapsed.TotalHours:00}:{elapsed.Minutes:00}:{elapsed.Seconds:00}";
    }

    private async void PowerClicked(object? sender, RoutedEventArgs args)
    {
        if (_unknown) await RefreshAsync();
        else if (!Running && _routes.Length == 0) await ImportAsync(false);
        else await ChangeConnectionAsync();
    }

    private async void ConnectSelectedClicked(object? sender, RoutedEventArgs args)
    {
        if (Running) Notify(_readOnly ? ManageHint : ActiveHint);
        else if (Selected is not null) await ChangeConnectionAsync();
    }

    private async Task ChangeConnectionAsync()
    {
        if (_readOnly || _unknown || _transition || (!Running && (!PowerButton.IsEnabled || _editing)))
            return;
        bool stopping = Running;
        _stopping = stopping;
        _transition = true;
        _generation++;
        RenderStatus();
        Notify(stopping ? Stopping : Connecting);
        Exception? failure = null;
        try
        {
            if (stopping)
                await _runtime.DisconnectAsync(_closed.Token);
            else
                await _connect(Selected?.Id, Mode, _logLevel, _closed.Token, StableToggle.IsChecked == true);
        }
        catch (Exception ex) { failure = ex; }
        try
        {
            ApplyState(await _runtime.ObserveAsync(_closed.Token));
            if (failure is not null) Notify(Explain(failure), true);
            else if (Running == stopping) Notify(Pick("The requested state was not reached.", "未达到预期连接状态，请检查日志。"), true);
        }
        catch (Exception ex) { UnknownState(ex); }
        finally { _transition = false; RenderStatus(); }
    }

    private async void SpeedTestClicked(object? sender, RoutedEventArgs args)
    {
        if (_readOnly || _measuring || !Running || _transition) return;
        long generation = _generation;
        _measuring = true;
        RenderStatus();
        Notify(Pick("Measuring latency and download speed…", "正在测试代理延迟和下载速度…"));
        try
        {
            RuntimeState measured = await _runtime.MeasureAsync(_closed.Token);
            if (_readOnly || generation != _generation || measured.StartedAt != _state?.StartedAt || measured.NodeId != _state?.NodeId)
                return;
            bool complete = measured.DownloadMbps.HasValue;
            if (measured.PerformanceAt is not null) ApplyState(new(measured));
            Notify(complete ? Measured : measured.LastMessage ?? Unknown, !complete);
        }
        catch (Exception ex)
        {
            if (generation == _generation && Running)
                Notify(Explain(ex), true);
        }
        finally { _measuring = false; RenderStatus(); }
    }

    private async void RefreshClicked(object? sender, RoutedEventArgs args) => await RefreshAsync(reload: true);

    private static string Explain(Exception error) => error switch
    {
        OperationCanceledException or TimeoutException => Pick("Timed out. Check the runtime and retry.", "响应超时，请检查后台状态后重试。"),
        ProxyMismatchException => Pick("Proxy settings differ. Right-click Rovia and select Run as administrator to check the connection before switching clients.",
            "系统代理设置不一致。右键点击 Rovia，选择「以管理员身份运行」，断开后再切换客户端。"),
        UnauthorizedAccessException => Pick("Access denied. Check permissions.", "访问被拒绝，请检查权限。"),
        JsonException => Pick("Unable to read local data.", "无法读取本地数据。"),
        _ => error.Message
    };

    private void SetMessage(string text, bool error = false)
    {
        MessageText.Text = text;
        MessageText.Foreground = Brush.Parse(error ? "#FFAF9B" : "#A8BCD3");
        ToolTip.SetTip(MessageText, text);
    }

    private void Notify(string text, bool error = false)
    {
        SetMessage(text, error);
        AddEvent(error ? "ERROR" : "INFO", text);
        ScrollToLast();
    }

    private void AddEvent(string level, string message, DateTime? time = null)
    {
        // Hosts started before the desktop upgrade can still send colored lines.
        if (message.AsSpan().IndexOfAny('\x1b', '\x9b') >= 0)
            (level, message) = Rovia.Backends.BackendLogLevel.Normalize(level, message);
        if (string.IsNullOrWhiteSpace(message)) return;
        string tag = level.ToUpperInvariant();
        string color = tag switch { "ERROR" => "#FFAC97", "WARN" or "WARNING" => "#FFCD77", _ => "#68D3F5" };
        _events.Add(new((time ?? DateTime.Now).ToString("HH:mm:ss"), tag, message, color));
        while (_events.Count > 1000) _events.RemoveAt(0);
        EmptyLog.IsVisible = false;
    }

    private void ScrollToLast()
    {
        if (_events.Count > 0) LogList.ScrollIntoView(_events[^1]);
    }

    private void ClearLogClicked(object? sender, RoutedEventArgs args)
    {
        _events.Clear();
        EmptyLog.IsVisible = true;
    }

    /// <summary>A single transient line shown in the activity panel.</summary>
    public sealed record LogEntry(string Time, string Level, string Message, string Color);
}

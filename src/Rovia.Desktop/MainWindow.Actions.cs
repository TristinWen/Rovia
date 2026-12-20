using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Rovia.Config.Parsing;
using Rovia.Runtime.Runtime;
using static Rovia.Desktop.Labels;

namespace Rovia.Desktop;

/// <summary>Route library actions, diagnostics and preferences for the control center.</summary>
public partial class MainWindow
{
    private bool _reloading;
    private DateTime NodeTimestamp() => File.GetLastWriteTimeUtc(Path.Combine(_directory, "nodes.json"));

    private async Task ReloadAsync(string? newSelection = null)
    {
        if (_reloading)
            return;
        _reloading = true;
        try
        {
            DateTime before = NodeTimestamp();
            _routes = await _library.LoadAsync();
            _nodesUpdated = before;
            if (newSelection is not null)
                SearchBox.Clear();
            Filter(newSelection ?? Selected?.Id);
        }
        catch (Exception ex) { Notify(Explain(ex), true); }
        finally { _reloading = false; }
    }

    private void Filter(string? selectedId)
    {
        string search = SearchBox.Text?.Trim() ?? string.Empty;
        RouteItem[] shown = search.Length == 0 ? _routes : _routes.Where(route => route.Matches(search)).ToArray();
        NodeList.ItemsSource = shown;
        NodeList.SelectedItem = shown.FirstOrDefault(route => route.Id == selectedId);
        NodeCountText.Text = search.Length == 0 ? $"{shown.Length}" : $"{shown.Length} / {_routes.Length}";
        EmptyLibrary.IsVisible = shown.Length == 0;
        EmptyText.Text = search.Length == 0 ? NoRoute : NoResults;
        ResetButton.IsVisible = search.Length > 0;
        RenderStatus();
    }

    private void SearchChanged(object? sender, TextChangedEventArgs args) => Filter(Selected?.Id);
    private void ClearSearchClicked(object? sender, RoutedEventArgs args) => SearchBox.Clear();
    private void NodeSelectionChanged(object? sender, SelectionChangedEventArgs args) => RenderStatus();
    private void AutoClicked(object? sender, RoutedEventArgs args)
    {
        SearchBox.Clear();
        NodeList.SelectedItem = null;
        RenderStatus();
    }

    private async void ImportLinkClicked(object? sender, RoutedEventArgs args) => await ImportAsync(false);
    private async void SubscriptionClicked(object? sender, RoutedEventArgs args) => await ImportAsync(true);

    private async Task ImportAsync(bool subscription)
    {
        if (_editing) return;
        _editing = true;
        RenderStatus();
        try
        {
            InputDialog.Entry? entry = await InputDialog.ShowAsync(this, subscription);
            if (entry is null) return;
            if (!subscription)
            {
                RouteItem item = await _library.ImportLinkAsync(entry.Value);
                await ReloadAsync(item.Id);
                Notify(Pick($"Imported {item.Name}", $"已导入 {item.Name}"));
                return;
            }
            if (!Uri.TryCreate(entry.Value, UriKind.Absolute, out Uri? source) || source.Scheme is not ("http" or "https"))
            {
                Notify(FeedHint, true);
                return;
            }
            Notify(Pick("Downloading subscription…", "正在下载订阅…"));
            var (count, skipped) = await _library.ImportSubscriptionAsync(source, entry.Schedule, _closed.Token);
            SearchBox.Clear();
            await ReloadAsync();
            Notify(Pick($"Imported {count} routes, skipped {skipped}.", $"已导入 {count} 个节点，跳过 {skipped} 条。"));
        }
        catch (ProxyLinkParseException)
        {
            Notify(Pick("Invalid share link. Check the protocol and address.", "分享链接无效，请检查协议和地址。"), true);
        }
        catch (Exception ex)
        {
            Notify(subscription ? Pick("Subscription failed. Verify the URL and response.", "订阅导入失败，请检查地址和返回内容。") : Explain(ex), true);
        }
        finally { _editing = false; RenderStatus(); }
    }

    private async void DeleteClicked(object? sender, RoutedEventArgs args) => await DeleteSelectedAsync();
    private async void NodeListKeyDown(object? sender, KeyEventArgs args)
    {
        if (args.Key is not (Key.Delete or Key.Enter)) return;
        args.Handled = true;
        if (args.Key == Key.Delete) await DeleteSelectedAsync();
        else if (!Running && Selected is not null) await ChangeConnectionAsync();
    }

    private async Task DeleteSelectedAsync()
    {
        if (Selected is not { } item || _editing || _transition || _unknown) return;
        if (Running && item.IsActive(_state?.NodeId)) { Notify(ActiveHint); return; }
        _editing = true;
        RenderStatus();
        try
        {
            if (!await ConfirmationDialog.ShowAsync(this, DeleteTitle,
                Pick($"Delete “{item.Name}” from Rovia?", $"确定从 Rovia 删除“{item.Name}”吗？"), Delete))
                return;
            RuntimeState? live = await _runtime.StatusAsync(_closed.Token);
            if (live is { IsRunning: true } && item.IsActive(live.NodeId)) { Notify(ActiveHint); return; }
            await _library.RemoveAsync(item.Id);
            await ReloadAsync();
            Notify(Pick($"Deleted {item.Name}", $"已删除 {item.Name}"));
        }
        catch (Exception ex) { Notify(Explain(ex), true); }
        finally { _editing = false; RenderStatus(); }
    }

    private async void ProbeClicked(object? sender, RoutedEventArgs args)
    {
        if (_probing) return;
        _probing = true;
        RenderStatus();
        Notify(Pick("Checking TCP and QUIC latency…", "正在测试节点 TCP 和 QUIC 延迟…"));
        try
        {
            var results = (await _runtime.RunAsync(_closed.Token, "probe")).ProbeResults();
            _routes = _routes.Select(item => item with { Probe = results.GetValueOrDefault(item.Id) }).ToArray();
            Filter(Selected?.Id);
            int reachable = _routes.Count(item => item.Reachable);
            Notify(Pick($"{reachable} of {_routes.Length} routes responded to TCP or QUIC checks.",
                $"TCP 和 QUIC 测试完成，{reachable} / {_routes.Length} 个节点可达。"));
        }
        catch (Exception ex) { Notify(Explain(ex), true); }
        finally { _probing = false; RenderStatus(); }
    }

    private async void DiagnoseClicked(object? sender, RoutedEventArgs args)
    {
        if (_unknown || _transition) return;
        if (Running) await RunToolAsync(Diagnose, "diagnose");
        else if (Selected is { } item) await RunToolAsync(Diagnose, "network-diagnose", item.Host, item.Port.ToString());
    }

    private async void ExportDiagnosticsClicked(object? sender, RoutedEventArgs args)
    {
        string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        await RunToolAsync(Export, "export-diagnostics", Path.Combine(desktop, $"rovia-diagnostics-{DateTime.Now:yyyyMMdd-HHmmss}.zip"));
    }

    private async Task RunToolAsync(string title, params string[] arguments)
    {
        if (_command) return;
        _command = true;
        RenderStatus();
        Notify($"{title}…");
        try
        {
            CommandResult result = await _runtime.RunAsync(_closed.Token, arguments);
            foreach (string line in result.Output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                AddEvent("INFO", line.Replace("\t", "   "));
            if (result.ExitCode == 0) Notify(Pick($"{title} complete", $"{title}已完成"));
            else Notify(string.IsNullOrEmpty(result.Error) ? Pick($"{title} failed. See activity.", $"{title}失败，请查看运行日志。") : result.Error, true);
        }
        catch (Exception ex) { Notify(Explain(ex), true); }
        finally { _command = false; RenderStatus(); }
    }

    private string SettingsPath => Path.Combine(_directory, "settings.json");
    private void LoadSettings()
    {
        try
        {
            if (!File.Exists(SettingsPath)) return;
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(SettingsPath));
            string? level = doc.RootElement.GetProperty("LogLevel").GetString();
            foreach (ComboBoxItem item in LogLevelComboBox.Items.OfType<ComboBoxItem>())
            {
                if (level is null || item.Tag as string != level) continue;
                LogLevelComboBox.SelectedItem = item;
                _logLevel = level;
            }
        }
        catch (Exception) { Notify(Pick("Using default log level.", "无法读取设置，使用默认日志级别。"), true); }
    }

    private async void LogLevelChanged(object? sender, SelectionChangedEventArgs args)
    {
        if (LogLevelComboBox.SelectedItem is not ComboBoxItem { Tag: string level } || level == _logLevel) return;
        LogLevelComboBox.IsEnabled = false;
        try
        {
            Directory.CreateDirectory(_directory);
            await File.WriteAllTextAsync(SettingsPath, JsonSerializer.Serialize(new { LogLevel = level }));
            _logLevel = level;
            Notify(LogHint);
        }
        catch (Exception ex) { Notify(Explain(ex), true); }
        finally { LogLevelComboBox.IsEnabled = true; }
    }
}

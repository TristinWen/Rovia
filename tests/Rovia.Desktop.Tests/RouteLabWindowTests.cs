using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Rovia.Config.Storage;

namespace Rovia.Desktop.Tests;

/// <summary>Compare a draft with the active policy and capture the saved state without applying it.</summary>
public sealed class RouteLabWindowTests
{
    [AvaloniaFact]
    public void DraftDiffDoesNotActivateThePolicy()
    {
        var dir = Directory.CreateTempSubdirectory();
        RouteLabWindow window = new(dir.FullName, RuleProfiles.Preset(false));
        try
        {
            window.Show();
            window.Network.SelectedIndex = 1;
            window.Preview.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Contains("#1", window.Proposed.Text);
            Assert.NotEqual(window.Current.Text, window.Proposed.Text);
            window.Network.SelectedIndex = 0;
            Assert.Equal("—", window.Proposed.Text);
            Assert.False(window.Restore.IsEnabled);
            window.Capture.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(window.Restore.IsEnabled);
            Assert.Single(new RuleSnapshots(dir.FullName).List());
            Assert.False(File.Exists(Path.Combine(dir.FullName, "routing.json")));
        }
        finally
        {
            window.Close();
            dir.Delete(true);
        }
    }
}

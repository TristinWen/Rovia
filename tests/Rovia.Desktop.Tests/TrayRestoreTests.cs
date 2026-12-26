using Avalonia.Headless.XUnit;

namespace Rovia.Desktop.Tests;

/// <summary>Showing an already initialized window must never write settings during reactivation.</summary>
public sealed class TrayRestoreTests
{
    [AvaloniaFact]
    public async Task RestoringAHiddenWindowLeavesExternalPreferencesUntouched()
    {
        var folder = Directory.CreateTempSubdirectory();
        var window = new MainWindow(folder.FullName, $"rovia-tray-{Guid.NewGuid():N}");
        try
        {
            window.Show();
            window.Hide();
            var settings = Path.Combine(folder.FullName, "settings.json");
            const string external = """{"LogLevel":"debug","Fixture":true}""";
            File.WriteAllText(settings, external);
            window.Show();
            await Task.Yield();
            Assert.Equal(external, File.ReadAllText(settings));
        }
        finally
        {
            window.Close();
            folder.Delete(true);
        }
    }
}

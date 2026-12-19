namespace Rovia.Config.Tests;

/// <summary>Keeps each storage test in its own disposable directory.</summary>
internal sealed class TemporaryDirectory : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("rovia-config-");
    public string Path => _directory.FullName;
    public void Dispose() => _directory.Delete(recursive: true);
}

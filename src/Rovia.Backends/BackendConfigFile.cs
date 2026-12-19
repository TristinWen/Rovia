using System.Text;

namespace Rovia.Backends;

/// <summary>Owns one short-lived file from exclusive creation through confirmed backend readiness.</summary>
internal sealed class BackendConfigFile(string directory, string name)
{
    private readonly string _path = Path.GetFullPath(Path.Combine(directory, name));
    private bool _owned;

    public async Task<string> WriteAsync(string content, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        FileStreamOptions options = new()
        {
            Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
            Options = FileOptions.Asynchronous
        };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        await using FileStream file = new(_path, options);
        // Let startup cleanup retry even after a partial write or cancellation.
        _owned = true;
        await using StreamWriter writer = new(file, new UTF8Encoding(false), leaveOpen: true);
        await writer.WriteAsync(content.AsMemory(), cancellationToken);
        return _path;
    }

    public void Remove()
    {
        if (!_owned) return;
        try { File.Delete(_path); }
        catch (DirectoryNotFoundException) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // A locked config cannot be treated as a working session. Stop and retry.
            throw new IOException("Unable to remove the temporary transport configuration.", error);
        }
        _owned = false;
    }
}

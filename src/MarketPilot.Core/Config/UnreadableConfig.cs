namespace MarketPilot.Core.Config;

/// <summary>
/// Keeps a settings file that could not be read (D-130, audit A-015). The plugin starts with default settings, and the
/// next save would replace the file, so it is copied beside itself first.
/// </summary>
public static class UnreadableConfig
{
    /// <summary>Copies the file and returns the copy's path, or null when there is no file with anything in it.</summary>
    /// <exception cref="IOException">The copy could not be made or does not match. The caller must not save over the original.</exception>
    public static string? SetAside(string path, DateTimeOffset now)
    {
        var original = new FileInfo(path);
        if (!original.Exists || original.Length == 0) return null;
        var stem = Path.Combine(original.DirectoryName!, Path.GetFileNameWithoutExtension(path));
        var copy = $"{stem}.unreadable-{now:yyyyMMdd-HHmmss}{original.Extension}";
        for (var n = 2; File.Exists(copy); n++) copy = $"{stem}.unreadable-{now:yyyyMMdd-HHmmss}-{n}{original.Extension}";
        File.Copy(path, copy, overwrite: false);
        if (new FileInfo(copy).Length != original.Length) throw new IOException("The copy of the settings file is incomplete.");
        return copy;
    }
}

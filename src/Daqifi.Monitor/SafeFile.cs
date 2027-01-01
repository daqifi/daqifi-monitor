namespace Daqifi.Monitor;

/// <summary>Files that stay whole when the computer loses its power at any moment.</summary>
public static class SafeFile
{
    /// <summary>
    /// Puts the new content in the place of the old one. The system can carry out the move before it writes the bytes, and after a
    /// loss of power the file would be empty or full of zeros then. So the bytes go to the disk first.
    /// </summary>
    public static void Replace(string path, Action<Stream> write, UnixFileMode? mode = null)
    {
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (mode is not null && !OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = mode;
        }

        // The rest of a write that a stop cut off could have other rights.
        File.Delete(path + ".new");
        using (var stream = new FileStream(path + ".new", options))
        {
            write(stream);
            stream.Flush(flushToDisk: true);
        }

        File.Move(path + ".new", path, overwrite: true);
    }
}

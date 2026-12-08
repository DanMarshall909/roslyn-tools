namespace RoslynTools.Tests;

/// <summary>
/// Filesystem cleanup helpers shared by test fixtures.
/// </summary>
public static class TestDirectories
{
    /// <summary>
    /// Deletes a directory tree, clearing read-only attributes first. Git writes
    /// object and pack files read-only, and Windows refuses to delete read-only
    /// files, so a plain recursive delete of a test repository fails there.
    /// </summary>
    public static void DeleteRecursive(string path)
    {
        if (!Directory.Exists(path))
            return;

        // Skip reparse points so a symlink into a directory outside the tree is never touched.
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint
        };
        foreach (var entry in Directory.EnumerateFileSystemEntries(path, "*", options))
        {
            var attributes = File.GetAttributes(entry);
            if ((attributes & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(entry, attributes & ~FileAttributes.ReadOnly);
        }

        Directory.Delete(path, recursive: true);
    }
}

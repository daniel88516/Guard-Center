using System;
using System.IO;
using System.Text.RegularExpressions;

// Every build extracts to its own folder of about 240 MB. Only the current version is kept, because
// earlier versions can be built again from Git.
internal static class PackageCleanup
{
    private const string RemovingSuffix = ".removing";

    internal static void RemoveOldVersions(string root, string currentDirectory)
    {
        string current = Path.GetFileName(currentDirectory);
        foreach (DirectoryInfo directory in new DirectoryInfo(root).GetDirectories())
        {
            if (Regex.IsMatch(directory.Name, "^[0-9A-F]{24}\\.removing$"))
            {
                TryDelete(directory.FullName);
            }
            else if (Regex.IsMatch(directory.Name, "^[0-9A-F]{24}$")
                && !string.Equals(directory.Name, current, StringComparison.OrdinalIgnoreCase)
                && File.Exists(Path.Combine(directory.FullName, "Guard Center.exe")))
            {
                Remove(directory.FullName);
            }
        }
    }

    private static void Remove(string directory)
    {
        string removing = directory + RemovingSuffix;
        try
        {
            // Windows refuses to rename a folder with an open file, so a version in use stays whole.
            Directory.Move(directory, removing);
        }
        catch (Exception error) when (error is IOException || error is UnauthorizedAccessException)
        {
            return;
        }
        TryDelete(removing);
    }

    private static void TryDelete(string directory)
    {
        try
        {
            Directory.Delete(directory, true);
        }
        catch (Exception error) when (error is IOException || error is UnauthorizedAccessException)
        {
            // The next start tries again.
        }
    }
}
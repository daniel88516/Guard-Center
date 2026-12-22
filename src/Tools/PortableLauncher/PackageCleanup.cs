using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;

// Every build extracts to its own folder of about 240 MB. The current version and the newest earlier
// one are kept, so going back to the previous exe does not need another extraction.
internal static class PackageCleanup
{
    private const string RemovingSuffix = ".removing";

    internal static void RemoveOldVersions(string root, string currentDirectory)
    {
        string current = Path.GetFileName(currentDirectory);
        var earlier = new List<DirectoryInfo>();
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
                earlier.Add(directory);
            }
        }

        earlier.Sort(delegate(DirectoryInfo left, DirectoryInfo right)
        {
            return right.CreationTimeUtc.CompareTo(left.CreationTimeUtc);
        });
        for (int i = 1; i < earlier.Count; i++)
        {
            string removing = earlier[i].FullName + RemovingSuffix;
            try
            {
                // Windows refuses to rename a folder with an open file, so a version in use stays whole.
                Directory.Move(earlier[i].FullName, removing);
            }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException)
            {
                continue;
            }
            TryDelete(removing);
        }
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
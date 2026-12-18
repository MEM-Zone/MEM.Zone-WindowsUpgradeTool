using System;
using System.IO;
using System.Security;

namespace WindowsUpgradeTool.Platform
{
    internal static class SetupLeftovers
    {
        /// <summary>Remove an earlier Setup tree, returning the first entry that couldn't be removed and why.</summary>
        internal static string Remove(FileSystemInfo entry)
        {
            try
            {
                var attributes = File.GetAttributes(entry.FullName);
                // Setup images can contain junctions into the running Windows. Unlink them even when the root is a junction.
                if ((attributes & FileAttributes.ReparsePoint) == 0)
                {
                    if (entry is DirectoryInfo directory)
                    {
                        string firstFailure = null;
                        foreach (var child in directory.EnumerateFileSystemInfos())
                        {
                            var failure = Remove(child);
                            firstFailure ??= failure;
                        }
                        if (firstFailure != null) return firstFailure;
                    }
                    else if ((attributes & FileAttributes.ReadOnly) != 0)
                    {
                        entry.Attributes = attributes & ~FileAttributes.ReadOnly;
                    }
                }
                entry.Delete();
                return null;
            }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
            // .NET Framework can report a denied attribute change as ArgumentException.
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is SecurityException)
            {
                return $"{entry.FullName}: {ex.Message}";
            }
        }
    }
}

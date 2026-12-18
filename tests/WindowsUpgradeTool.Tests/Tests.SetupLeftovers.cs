using System;
using System.IO;
using WindowsUpgradeTool.Platform;

namespace WindowsUpgradeTool.Tests
{
    public static partial class Tests
    {
        private sealed class DeniedEntry : FileSystemInfo
        {
            public DeniedEntry(string path) { FullPath = path; }
            public override string Name => Path.GetFileName(FullPath);
            public override bool Exists => File.Exists(FullPath);
            public override void Delete() => throw new ArgumentException("Access to the path is denied.");
        }

        public static void LeftoverCleanupReportsAnArgumentExceptionWithItsPath()
        {
            var root = Directory.CreateTempSubdirectory();
            try
            {
                string path = Path.Combine(root.FullName, "protected.log");
                File.WriteAllText(path, "protected");
                string error = SetupLeftovers.Remove(new DeniedEntry(path));
                Assert.True(error != null && error.Contains(path) && error.Contains("Access to the path is denied."),
                    "the repair can record the failing path and continue");
            }
            finally { root.Delete(true); }
        }

        public static void LeftoverCleanupRemovesOtherFilesWhenWindowsLocksOne()
        {
            if (!OperatingSystem.IsWindows()) return;
            var root = Directory.CreateTempSubdirectory();
            try
            {
                var locked = Path.Combine(root.FullName, "locked.log");
                var other = Path.Combine(root.FullName, "other.log");
                using (File.Open(locked, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    File.WriteAllText(other, "removable");
                    var failure = SetupLeftovers.Remove(root);
                    Assert.True(failure != null && failure.Contains(locked), "the locked file is recorded");
                    Assert.True(!File.Exists(other), "other entries are removed");
                }
            }
            finally { root.Delete(true); }
        }

        public static void LeftoverCleanupRemovesNestedReadOnlyFiles()
        {
            var root = Directory.CreateTempSubdirectory();
            var file = Path.Combine(root.CreateSubdirectory("nested").FullName, "setup.log");
            try
            {
                File.WriteAllText(file, "earlier setup");
                File.SetAttributes(file, File.GetAttributes(file) | FileAttributes.ReadOnly);
                Assert.Equal(null, SetupLeftovers.Remove(root));
                Assert.True(!Directory.Exists(root.FullName), "the entire leftover tree was removed");
            }
            finally
            {
                if (File.Exists(file)) File.SetAttributes(file, FileAttributes.Normal);
                if (Directory.Exists(root.FullName)) root.Delete(true);
            }
        }

        public static void LeftoverCleanupPreservesLinkTargetsAtEveryLevel()
        {
            var root = Directory.CreateTempSubdirectory();
            try
            {
                var target = root.CreateSubdirectory("outside");
                var sentinel = Path.Combine(target.FullName, "keep.txt");
                File.WriteAllText(sentinel, "keep");
                var tree = root.CreateSubdirectory("leftover");
                var link = Path.Combine(tree.FullName, "link");
                try { Directory.CreateSymbolicLink(link, target.FullName); }
                catch (UnauthorizedAccessException) when (OperatingSystem.IsWindows()) { return; }
                catch (IOException ex) when (OperatingSystem.IsWindows() && (ex.HResult & 0xffff) == 1314) { return; }

                Assert.Equal(null, SetupLeftovers.Remove(new DirectoryInfo(link)));
                Assert.True(!Directory.Exists(link), "root link removed");
                Assert.Equal("keep", File.ReadAllText(sentinel));
                Directory.CreateSymbolicLink(link, target.FullName);
                Assert.Equal(null, SetupLeftovers.Remove(tree));
                Assert.True(!Directory.Exists(tree.FullName), "tree containing the link removed");
                Assert.Equal("keep", File.ReadAllText(sentinel));
            }
            finally { root.Delete(true); }
        }
    }
}

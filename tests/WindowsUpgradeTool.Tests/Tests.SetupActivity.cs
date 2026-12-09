using WindowsUpgradeTool.Core;

namespace WindowsUpgradeTool.Tests
{
    public static partial class Tests
    {
        public static void SetupActivityReadsSetupactLines()
        {
            var line = SetupActivity.Parse("2026-12-09 16:45:12, Info                  MOUPG  CSetupManager::Execute: Executing phase [SetupPhaseInstall]");
            Assert.Equal("Info", line.Level);
            Assert.Equal("MOUPG", line.Component);
            Assert.Equal("CSetupManager::Execute: Executing phase [SetupPhaseInstall]", line.Message);
            var error = SetupActivity.Parse("2026-12-09 16:45:13, Error                 CONX   Failed to read value [0x80070002]");
            Assert.True(error.IsError, "error level");
            var plain = SetupActivity.Parse("2026-12-09 16:45:14, Info                  Overall progress: [42%]");
            Assert.Equal("", plain.Component, "no component named");
            Assert.Equal(42, SetupActivity.OverallProgress(plain.Message).Value);
            Assert.Equal(null, SetupActivity.OverallProgress("Copying files"), "no percentage");
            Assert.Equal(null, SetupActivity.Parse("    continuation of the line above"), "not a setupact line");
            Assert.Equal(null, SetupActivity.Parse(""), "blank");
            Assert.Equal(10, SetupActivity.Short("0123456789abc", 10).Length, "shortened for the list");
        }
    }
}

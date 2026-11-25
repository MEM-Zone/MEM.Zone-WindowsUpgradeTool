using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Xml.Linq;
using WindowsUpgradeTool.Core;

namespace WindowsUpgradeTool.Tests
{
    // Setup command lines (approved in the schema)
    public static partial class Tests
    {
        public static void SetupUpgradeCommandIsPinned()
        {
            var args = SetupCommand.Upgrade(new SetupParameters { ImageIndex = 3, ProductKey = Keys.ProGvlk, WorkDir = WorkDir });
            Assert.Equal(
                @"/Auto Upgrade /Quiet /NoReboot /DynamicUpdate Disable /ImageIndex 3 /PKey W269N-WFGWX-YVC9B-4J6C9-T83GX " +
                @"/BitLocker AlwaysSuspend /ShowOOBE None /Telemetry Disable /PostOOBE C:\ProgramData\WindowsUpgradeTool\PostOOBE " +
                @"/PostRollback C:\ProgramData\WindowsUpgradeTool\Rollback /PostRollbackContext System /CopyLogs C:\ProgramData\WindowsUpgradeTool\Logs\Setup",
                args, "upgrade command");
        }

        public static void SetupUpgradeCommandWithOptions()
        {
            var args = SetupCommand.Upgrade(new SetupParameters
                { ImageIndex = 1, ProductKey = HomeKey.ToLowerInvariant(), WorkDir = WorkDir, IgnoreWarnings = true, TempDrive = "d:" });
            Assert.True(args.Contains("/PKey " + HomeKey + " /Compat IgnoreWarning /BitLocker"), "key normalised, IgnoreWarning after /PKey: " + args);
            Assert.True(args.EndsWith(" /TempDrive D"), "TempDrive letter: " + args);
        }

        public static void SetupScanCommandIsPinned()
        {
            var args = SetupCommand.ScanOnly(new SetupParameters { ImageIndex = 3, ProductKey = Keys.EnterpriseGvlk, WorkDir = WorkDir });
            Assert.Equal(
                @"/Auto Upgrade /Quiet /Compat ScanOnly /NoReboot /DynamicUpdate Disable /ImageIndex 3 /PKey NPPR9-FWDCX-D2C8J-H872K-2YT43 " +
                @"/Telemetry Disable /CopyLogs C:\ProgramData\WindowsUpgradeTool\Logs\Setup",
                args, "scan command");
        }

        public static void SetupCommandMaskHidesKey()
        {
            var args = SetupCommand.Upgrade(new SetupParameters { ImageIndex = 1, ProductKey = HomeKey, WorkDir = WorkDir });
            var masked = SetupCommand.Mask(args, HomeKey);
            Assert.True(!masked.Contains("ABCDE"), "key prefix must not survive masking");
            Assert.True(masked.Contains("XXXXX-XXXXX-XXXXX-XXXXX-VWXYZ"), "masked key: " + masked);
        }
    }
}

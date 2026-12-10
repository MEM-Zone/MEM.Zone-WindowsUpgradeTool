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
    // Exit codes
    public static partial class Tests
    {
        public static void ExitCodeMapping()
        {
            Assert.True(SetupExitCodes.Describe(unchecked((int)0xC1900210), true).Success, "scan pass");
            var upgradeScan = SetupExitCodes.Describe(unchecked((int)0xC1900210), false);
            Assert.True(!upgradeScan.Success && upgradeScan.CompatPassed, "0xC1900210 from an upgrade run isn't success");
            Assert.True(SetupExitCodes.Describe(0, false).Success, "staged");
            Assert.True(SetupExitCodes.Describe(3, false).Success, "CONTINUE_REBOOT is staged");
            Assert.True(!SetupExitCodes.Describe(5, false).Success && SetupExitCodes.Describe(5, false).ShowCompatBlocks, "RESUME_AT_COMPAT_REPORT is a block");
            Assert.True(!SetupExitCodes.Describe(7, false).Success, "AUTO_INSTALL_FAIL isn't staged");
            Assert.True(!SetupExitCodes.Describe(2, false).Success, "unknown positive code isn't staged");
            Assert.True(!SetupExitCodes.Describe(0, true).Success, "scan with 0 is unexpected");
            Assert.True(SetupExitCodes.Describe(unchecked((int)0xC1900208), false).ShowCompatBlocks, "compat block");
            Assert.True(!SetupExitCodes.Describe(unchecked((int)0x80070005), false).Success, "access denied fails");
            Assert.Equal("0xC190020E", SetupExitCodes.Describe(unchecked((int)0xC190020E), false).Hex, "hex");
            Assert.Equal("A required privilege isn't held", SetupExitCodes.Describe(unchecked((int)0x80070522), true).Title, "privilege not held, in the scan too");
        }
    }
}

namespace WindowsUpgradeTool.Core
{
    public sealed class SetupOutcome
    {
        public bool Success { get; set; }
        public bool CompatPassed { get; set; }
        public bool ShowCompatBlocks { get; set; }
        /// <summary>The hard blocks Setup's compatibility report lists, once it was read.</summary>
        public System.Collections.Generic.List<string> Blocks { get; } = new System.Collections.Generic.List<string>();
        public string Hex { get; set; }
        public string Title { get; set; }
        public string Detail { get; set; }

        public override string ToString() => $"{Title} ({Hex}){(string.IsNullOrEmpty(Detail) ? "" : " — " + Detail)}";
    }

    public static class SetupExitCodes
    {
        public static SetupOutcome Describe(int exitCode, bool scanOnly)
        {
            uint code = unchecked((uint)exitCode);
            var o = new SetupOutcome { Hex = "0x" + code.ToString("X8") };
            switch (code)
            {
                case 0xC1900210:
                    o.CompatPassed = true;
                    o.Success = scanOnly;
                    o.Title = "No compatibility issues found";
                    return o;
                case 0xC1900208:
                    o.ShowCompatBlocks = true;
                    o.Title = "Compatibility block";
                    o.Detail = "An app, driver or feature blocks the upgrade. Remove it, or rerun with /IgnoreWarnings if the message is dismissible.";
                    return o;
                case 0xC1900204:
                    o.Title = "Keeping apps and files isn't possible";
                    o.Detail = "Edition, language or architecture of the image doesn't fit this device, or the product key doesn't match the image.";
                    return o;
                case 0xC1900200:
                    o.Title = "Hardware requirements not met";
                    return o;
                case 0xC190020E:
                case 0x80070070:
                    o.Title = "Not enough free disk space";
                    o.Detail = "Run 'WindowsUpgradeTool cleanup' or pass /TempDrive <letter>.";
                    return o;
                case 0xC1900215:
                    o.Title = "More than one image matches";
                    o.Detail = "The product key fits several images; the image index should prevent this, so check the media.";
                    return o;
                case 0xC1900107:
                    o.Title = "A previous upgrade attempt is still pending cleanup";
                    o.Detail = "Restart the device and try again.";
                    return o;
                case 0xC1900101:
                    o.Title = "Driver error during the upgrade";
                    o.Detail = "Setup rolled back. Update or remove the failing driver; see SetupDiag results in the logs.";
                    return o;
                case 0xC190010E:
                    o.Title = "Setup wants EULA acceptance";
                    o.Detail = "Windows 11 Setup needs /EULA accept, which the tool passes for the Windows 11 target; check that the media matches the target.";
                    return o;
                case 0x80070522: // ERROR_PRIVILEGE_NOT_HELD
                    o.Title = "A required privilege isn't held";
                    o.Detail = "Setup's token lacks a user right one of its steps needs. Setup's log names the step; " +
                               "'whoami /priv' in an elevated prompt lists the rights the token holds.";
                    return o;
            }

            if (scanOnly)
            {
                o.Title = "Compatibility scan didn't complete";
                o.Detail = "Unexpected exit code; see the Setup logs.";
                return o;
            }

            // setup.exe's own result codes (CONX_SETUP_EXITCODE_*). Microsoft doesn't document them; the names come from
            // third-party lists, and the caller also checks that Setup staged its files before anyone restarts.
            switch (code)
            {
                case 0x0:
                case 0x3: // CONTINUE_REBOOT
                    o.Success = true;
                    o.Title = "Upgrade staged, restart to continue";
                    return o;
                case 0x5: // RESUME_AT_COMPAT_REPORT
                    o.ShowCompatBlocks = true;
                    o.Title = "Compatibility issues stopped Setup";
                    o.Detail = "Resolve them, or rerun with /IgnoreWarnings if they are dismissible.";
                    return o;
                case 0x7: // AUTO_INSTALL_FAIL
                    o.Title = "Keeping apps and files isn't possible";
                    o.Detail = "Edition, language or architecture of the image doesn't fit this device, or the key doesn't match the image.";
                    return o;
            }

            o.Title = "Setup failed";
            o.Detail = "Unexpected exit code; see the Setup logs.";
            return o;
        }
    }
}

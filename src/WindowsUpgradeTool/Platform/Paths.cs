using System;
using System.IO;

namespace WindowsUpgradeTool.Platform
{
    internal static class Paths
    {
        public static readonly string WorkDir =
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "WindowsUpgradeTool");

        public static string Logs => Path.Combine(WorkDir, "Logs");
        public static string PostOobe => Path.Combine(WorkDir, "PostOOBE");
        public static string Rollback => Path.Combine(WorkDir, "Rollback");
        public static string Packages => Path.Combine(WorkDir, "Packages");
        public static string MediaCache => Path.Combine(WorkDir, "Media");
        public static string EsuDownload => Path.Combine(WorkDir, "EsuDownload");
        public static string State => Path.Combine(WorkDir, "state.json");
        /// <summary>The run a restart interrupted (ResumePlan).</summary>
        public static string Resume => Path.Combine(WorkDir, "resume.json");
        public static string Result => Path.Combine(WorkDir, "result.json");
        public static string Readiness => Path.Combine(WorkDir, "readiness.json");
        public static string PreflightCache => Path.Combine(WorkDir, "preflight-cache.json");
        public static string Esu => Path.Combine(WorkDir, "esu.dat");
        public static string ExeCopy => Path.Combine(WorkDir, "WindowsUpgradeTool.exe");
        public static string VerifiedCache => Path.Combine(WorkDir, "verified.txt");
        public static string Lock => Path.Combine(WorkDir, "upgrade.lock");
        /// <summary>Vendor tools prepare-win11 downloads (Dell Command | Configure and its catalog).</summary>
        public static string Tools => Path.Combine(WorkDir, "Tools");
        /// <summary>Left by prepare-win11's MBR2GPT conversion while BitLocker is suspended; its next run renews the protector.</summary>
        public static string Mbr2GptMarker => Path.Combine(WorkDir, "mbr2gpt.converted");
        public static string Mbr2Gpt => Path.Combine(System32, "mbr2gpt.exe");
        public static string ManageBde => Path.Combine(System32, "manage-bde.exe");

        /// <summary>Folder inside the media that holds packages.json and Packages\ (the post-install updates).</summary>
        public const string MediaToolFolder = "WindowsUpgradeTool";
        public const string TaskName = "WindowsUpgradeTool-Finish";
        public const string ConfirmTaskName = "WindowsUpgradeTool-Confirm";
        public const string ResumeTaskName = "WindowsUpgradeTool-Resume";
        /// <summary>Runs Windows Setup as SYSTEM for the length of one Setup run; removed when it ends.</summary>
        public const string SetupTaskName = "WindowsUpgradeTool-Setup";
        public static string SetupTaskFolder => Path.Combine(WorkDir, "SetupTask");
        public static string Cmd => Path.Combine(System32, "cmd.exe");

        public static string System32 => Environment.SystemDirectory;
        public static string Dism => Path.Combine(System32, "dism.exe");
        public static string PowerShell => Path.Combine(System32, @"WindowsPowerShell\v1.0\powershell.exe");
        public static string Schtasks => Path.Combine(System32, "schtasks.exe");
        public static string Shutdown => Path.Combine(System32, "shutdown.exe");
        public static string SystemDriveRoot => Path.GetPathRoot(System32);
        public static string WindowsBt => Path.Combine(SystemDriveRoot, "$WINDOWS.~BT");
        public static string SetupDiagResults =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), @"Logs\SetupDiag\SetupDiagResults.xml");

        public static string RunningExe => System.Diagnostics.Process.GetCurrentProcess().MainModule.FileName;
    }
}

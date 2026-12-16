using System;
using System.Security;

namespace WindowsUpgradeTool.Core
{
    /// <summary>Scheduled task that resumes the post-upgrade stage: at boot, then hourly, as SYSTEM.</summary>
    public static class TaskXml
    {
        public static string FinishTask(string exePath, DateTime startLocal) =>
$@"<?xml version=""1.0"" encoding=""UTF-16""?>
<Task version=""1.2"" xmlns=""http://schemas.microsoft.com/windows/2004/02/mit/task"">
  <RegistrationInfo>
    <Description>Windows Upgrade Tool post-upgrade stage: updates, KMS and ESU activation. Removes itself when done.</Description>
  </RegistrationInfo>
  <Triggers>
    <BootTrigger>
      <Enabled>true</Enabled>
      <Delay>PT2M</Delay>
    </BootTrigger>
    <TimeTrigger>
      <StartBoundary>{startLocal.ToString("yyyy-MM-dd'T'HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture)}</StartBoundary>
      <Enabled>true</Enabled>
      <Repetition>
        <Interval>PT1H</Interval>
        <StopAtDurationEnd>false</StopAtDurationEnd>
      </Repetition>
    </TimeTrigger>
  </Triggers>
  <Principals>
    <Principal id=""System"">
      <UserId>S-1-5-18</UserId>
      <RunLevel>HighestAvailable</RunLevel>
    </Principal>
  </Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <StartWhenAvailable>true</StartWhenAvailable>
    <ExecutionTimeLimit>PT2H</ExecutionTimeLimit>
    <Enabled>true</Enabled>
  </Settings>
  <Actions Context=""System"">
    <Exec>
      <Command>{SecurityElement.Escape(exePath)}</Command>
      <Arguments>finish /Yes</Arguments>
    </Exec>
  </Actions>
</Task>
";

        /// <summary>
        /// Opens the window at every logon of an administrator, elevated, so the upgrade can be confirmed and the rollback files
        /// removed. Standard users never see it. 'confirm' removes the task once Windows.old is gone.
        /// </summary>
        public static string ConfirmTask(string exePath) =>
$@"<?xml version=""1.0"" encoding=""UTF-16""?>
<Task version=""1.2"" xmlns=""http://schemas.microsoft.com/windows/2004/02/mit/task"">
  <RegistrationInfo>
    <Description>Windows Upgrade Tool: asks an administrator to confirm the Windows 10 22H2 upgrade and remove the rollback files. Removes itself when done.</Description>
  </RegistrationInfo>
  <Triggers>
    <LogonTrigger>
      <Enabled>true</Enabled>
      <Delay>PT30S</Delay>
    </LogonTrigger>
  </Triggers>
  <Principals>
    <Principal id=""Administrators"">
      <GroupId>S-1-5-32-544</GroupId>
      <RunLevel>HighestAvailable</RunLevel>
    </Principal>
  </Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
    <Enabled>true</Enabled>
  </Settings>
  <Actions Context=""Administrators"">
    <Exec>
      <Command>{SecurityElement.Escape(exePath)}</Command>
      <Arguments>confirm</Arguments>
    </Exec>
  </Actions>
</Task>
";

        /// <summary>
        /// Goes on with the run a restart interrupted ('resume'). At the device: in the window, when an administrator signs in.
        /// Unattended: as SYSTEM at startup, and hourly until then, to restart the device once its policy allows.
        /// </summary>
        public static string ResumeTask(string exePath, bool unattended, DateTime hourlyFromLocal) =>
$@"<?xml version=""1.0"" encoding=""UTF-16""?>
<Task version=""1.2"" xmlns=""http://schemas.microsoft.com/windows/2004/02/mit/task"">
  <RegistrationInfo>
    <Description>Windows Upgrade Tool: goes on with the upgrade after the restart its repairs needed. Removes itself when it does.</Description>
  </RegistrationInfo>
  <Triggers>{(unattended ? $@"
    <BootTrigger>
      <Enabled>true</Enabled>
      <Delay>PT2M</Delay>
    </BootTrigger>
    <TimeTrigger>
      <StartBoundary>{hourlyFromLocal.ToString("yyyy-MM-dd'T'HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture)}</StartBoundary>
      <Enabled>true</Enabled>
      <Repetition>
        <Interval>PT1H</Interval>
        <StopAtDurationEnd>false</StopAtDurationEnd>
      </Repetition>
    </TimeTrigger>" : @"
    <LogonTrigger>
      <Enabled>true</Enabled>
      <Delay>PT30S</Delay>
    </LogonTrigger>")}
  </Triggers>
  <Principals>
    <Principal id=""Runner"">
      {(unattended ? "<UserId>S-1-5-18</UserId>" : "<GroupId>S-1-5-32-544</GroupId>")}
      <RunLevel>HighestAvailable</RunLevel>
    </Principal>
  </Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
    <Priority>4</Priority>
    <Enabled>true</Enabled>
  </Settings>
  <Actions Context=""Runner"">
    <Exec>
      <Command>{SecurityElement.Escape(exePath)}</Command>
      <Arguments>resume</Arguments>
    </Exec>
  </Actions>
</Task>
";

        /// <summary>
        /// Runs Windows Setup as SYSTEM, on demand: SYSTEM's rights are its own, so a policy that takes rights from Administrators
        /// can't fail Setup (0x80070522), and it's how ConfigMgr and Intune run upgrades. On battery too, with no time limit, at
        /// normal priority (a task's default is below normal).
        /// </summary>
        public static string SetupTask(string cmdPath, string wrapperPath) =>
$@"<?xml version=""1.0"" encoding=""UTF-16""?>
<Task version=""1.2"" xmlns=""http://schemas.microsoft.com/windows/2004/02/mit/task"">
  <RegistrationInfo>
    <Description>Windows Upgrade Tool: runs Windows Setup as SYSTEM for the upgrade started from the tool. Removed when Setup ends.</Description>
  </RegistrationInfo>
  <Triggers />
  <Principals>
    <Principal id=""System"">
      <UserId>S-1-5-18</UserId>
      <RunLevel>HighestAvailable</RunLevel>
    </Principal>
  </Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <AllowStartOnDemand>true</AllowStartOnDemand>
    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
    <Priority>4</Priority>
    <Enabled>true</Enabled>
  </Settings>
  <Actions Context=""System"">
    <Exec>
      <Command>{SecurityElement.Escape(cmdPath)}</Command>
      <Arguments>/c ""{SecurityElement.Escape(wrapperPath)}""</Arguments>
    </Exec>
  </Actions>
</Task>
";

        /// <summary>
        /// The task's script: Setup's exit code goes to <paramref name="exitFile"/>, or "missing" when SYSTEM can't see setup.exe
        /// (then Setup starts as the administrator instead). The redirect comes first: "echo 3>file" would redirect handle 3.
        /// A '%' in a path or argument is doubled so cmd keeps it.
        /// </summary>
        public static string SetupCmd(string setupPath, string arguments, string mediaRoot, string exitFile)
        {
            string Keep(string s) => (s ?? "").Replace("%", "%%");
            return "@echo off\r\nchcp 65001 >nul\r\nsetlocal DisableDelayedExpansion\r\n" +
                   $"if not exist \"{Keep(setupPath)}\" (\r\n  >\"{Keep(exitFile)}\" echo missing\r\n  exit /b 2\r\n)\r\n" +
                   $"cd /d \"{Keep(mediaRoot)}\"\r\n" +
                   $"\"{Keep(setupPath)}\" {Keep(arguments)}\r\n" +
                   $">\"{Keep(exitFile)}\" echo %errorlevel%\r\n";
        }

        public static string SetupCompleteCmd(string exePath) =>
            "@echo off\r\nchcp 65001 >nul\r\nsetlocal DisableDelayedExpansion\r\n\"" + (exePath ?? "").Replace("%", "%%") + "\" register-finish\r\nexit /b 0\r\n";

        public static string SetupRollbackCmd(string exePath) =>
            "@echo off\r\nchcp 65001 >nul\r\nsetlocal DisableDelayedExpansion\r\n\"" + (exePath ?? "").Replace("%", "%%") + "\" rollback\r\nexit /b 0\r\n";
    }
}

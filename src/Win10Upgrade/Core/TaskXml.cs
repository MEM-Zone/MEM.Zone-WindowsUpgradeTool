using System;
using System.Security;

namespace Win10Upgrade.Core
{
    /// <summary>Scheduled task that resumes the post-upgrade stage: at boot, then hourly, as SYSTEM.</summary>
    public static class TaskXml
    {
        public static string FinishTask(string exePath, DateTime startLocal) =>
$@"<?xml version=""1.0"" encoding=""UTF-16""?>
<Task version=""1.2"" xmlns=""http://schemas.microsoft.com/windows/2004/02/mit/task"">
  <RegistrationInfo>
    <Description>Win10Upgrade post-upgrade stage: updates, KMS and ESU activation. Removes itself when done.</Description>
  </RegistrationInfo>
  <Triggers>
    <BootTrigger>
      <Enabled>true</Enabled>
      <Delay>PT2M</Delay>
    </BootTrigger>
    <TimeTrigger>
      <StartBoundary>{startLocal:yyyy-MM-ddTHH:mm:ss}</StartBoundary>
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

        public static string SetupCompleteCmd(string exePath) =>
            "@echo off\r\n\"" + exePath + "\" register-finish\r\nexit /b 0\r\n";

        public static string SetupRollbackCmd(string exePath) =>
            "@echo off\r\n\"" + exePath + "\" rollback\r\nexit /b 0\r\n";
    }
}

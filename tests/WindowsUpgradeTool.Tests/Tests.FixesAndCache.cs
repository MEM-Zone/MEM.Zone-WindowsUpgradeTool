using System;
using System.Collections.Generic;
using System.Linq;
using WindowsUpgradeTool.Core;

namespace WindowsUpgradeTool.Tests
{
    public static partial class Tests
    {
        public static void OnlyCompletedRepairCanReplaceLongUpgradeMaintenance()
        {
            var now = new DateTime(2026, 12, 4, 12, 0, 0, DateTimeKind.Utc);
            var recent = FinishPlanner.FormatUtc(now.AddHours(-2));
            var legacy = Json.Deserialize<RepairMarker>("{\"ScansUtc\":\"" + recent + "\"}");
            Assert.True(!Health.RepairRecent(legacy, now), "old unverified scan stamps cannot skip maintenance");
            var marker = new RepairMarker { ScansUtc = recent };
            Assert.True(!Health.RepairRecent(marker, now), "cleanup must have completed too");
            marker.CleanupUtc = recent;
            Assert.True(Health.RepairRecent(marker, now), "passed scans and cleanup are reusable");
            Assert.True(!Health.RepairRecent(marker, now.AddDays(1)), "old repairs are repeated");
        }

        public static void PreflightCacheHoldsAndInvalidation()
        {
            var boot = new DateTime(2026, 12, 3, 8, 0, 0, DateTimeKind.Utc);
            var checkedAt = boot.AddHours(1);
            var now = checkedAt.AddHours(2);
            var d = new DeviceFacts
            {
                ComputerName = "PC01",
                IsAdmin = true,
                EditionId = "Professional",
                InstallationType = "Client",
                Build = 19045,
                Ubr = 6575,
                Architecture = "x64",
                UiLanguage = "en-US",
                PendingFileRename = true,
                VolumeDirty = false,
                Uptime = TimeSpan.FromHours(5),
                MissingPrivileges = new List<string> { "SeBackupPrivilege" },
                DisabledServices = new List<string> { "WIMMount" },
                SystemPartitionFreeBytes = 50_000_000,
                SystemPartitionEfi = true,
            };
            var snap = CachedDeviceSnapshot.From(d);
            var back = snap.ToDeviceFacts();
            Assert.Equal(TimeSpan.FromHours(5), back.Uptime.Value, "uptime preserved");
            Assert.Equal("SeBackupPrivilege", back.MissingPrivileges.Single(), "privileges preserved");
            Assert.True(back.IsAdmin && back.SystemPartitionEfi == true, "admin and efi preserved");

            var cache = new PreflightCache
            {
                CheckedUtc = FinishPlanner.FormatUtc(checkedAt),
                ToolVersion = "3.27.1",
                Target = "Win11",
                Windows = "19045.6575",
                MediaFingerprint = "C:\\win11.iso|100:1|abc",
                TempDrive = "D",
                ReflectDrivers = "C:\\Drivers",
                IgnoreWarnings = false,
                Ready = true,
                ScanPassed = true,
                ScanUtc = FinishPlanner.FormatUtc(checkedAt.AddMinutes(10)),
                ScanResult = "Passed: ok",
                Checks = new List<ReadinessCheck> { new ReadinessCheck { Id = "os", Severity = "Pass", Title = "Windows 10" } },
                Device = snap,
            };

            Assert.True(PreflightCache.Holds(cache, "3.27.1", "19045.6575", Target.Win11, "C:\\win11.iso|100:1|abc", "D", "C:\\Drivers", now, boot), "exact hit");
            Assert.True(!PreflightCache.Holds(cache, "3.27.2", "19045.6575", Target.Win11, "C:\\win11.iso|100:1|abc", "D", "C:\\Drivers", now, boot), "version mismatch");
            Assert.True(!PreflightCache.Holds(cache, "3.27.1", "19045.6600", Target.Win11, "C:\\win11.iso|100:1|abc", "D", "C:\\Drivers", now, boot), "ubr mismatch");
            Assert.True(!PreflightCache.Holds(cache, "3.27.1", "19045.6575", Target.Win10, "C:\\win11.iso|100:1|abc", "D", "C:\\Drivers", now, boot), "target mismatch");
            Assert.True(!PreflightCache.Holds(cache, "3.27.1", "19045.6575", Target.Win11, "C:\\other.iso|100:1|abc", "D", "C:\\Drivers", now, boot), "media mismatch");
            Assert.True(!PreflightCache.Holds(cache, "3.27.1", "19045.6575", Target.Win11, "C:\\win11.iso|100:1|abc", "E", "C:\\Drivers", now, boot), "temp drive mismatch");
            Assert.True(!PreflightCache.Holds(cache, "3.27.1", "19045.6575", Target.Win11, "C:\\win11.iso|100:1|abc", "D", null, now, boot), "drivers mismatch");
            Assert.True(!PreflightCache.Holds(cache, "3.27.1", "19045.6575", Target.Win11, "C:\\win11.iso|100:1|abc", "D", "C:\\Drivers", now, checkedAt.AddSeconds(1)), "rebooted after check");
            Assert.True(!PreflightCache.Holds(cache, "3.27.1", "19045.6575", Target.Win11, "C:\\win11.iso|100:1|abc", "D", "C:\\Drivers", checkedAt.AddHours(25), boot), "older than 1 day");
            Assert.True(!PreflightCache.Holds(cache, "3.27.1", "19045.6575", Target.Win11, "C:\\win11.iso|100:1|abc", "D", "C:\\Drivers", checkedAt.AddMinutes(-1), boot), "future check rejected");

            Assert.True(PreflightCache.ScanHolds(cache, "3.27.1", "19045.6575", Target.Win11, "C:\\win11.iso|100:1|abc", "D", "C:\\Drivers", false, now, boot), "strict scan holds");
            cache.IgnoreWarnings = true;
            Assert.True(!PreflightCache.ScanHolds(cache, "3.27.1", "19045.6575", Target.Win11, "C:\\win11.iso|100:1|abc", "D", "C:\\Drivers", false, now, boot), "permissive scan cannot satisfy strict scan");
            Assert.True(PreflightCache.ScanHolds(cache, "3.27.1", "19045.6575", Target.Win11, "C:\\win11.iso|100:1|abc", "D", "C:\\Drivers", true, now, boot), "permissive scan holds for permissive request");

            Assert.True(PreflightCache.Win11PrereqHolds(cache, "3.27.1", "19045.6575", now, boot), "win11 prereq holds");
            cache.Ready = false;
            Assert.True(!PreflightCache.Holds(cache, "3.27.1", "19045.6575", Target.Win11, "C:\\win11.iso|100:1|abc", "D", "C:\\Drivers", now, boot), "failed check never holds");
            Assert.True(!PreflightCache.Win11PrereqHolds(cache, "3.27.1", "19045.6575", now, boot), "failed win11 check never holds");
        }

        public static void SetupCommandAndTaskXmlEscaping()
        {
            var args = SetupCommand.Upgrade(new SetupParameters { ImageIndex = 1, WorkDir = WorkDir, ReflectDrivers = @"D:\Drivers&Tools(x64)" });
            Assert.True(!args.Contains("/PKey"), "empty product key omits /PKey: " + args);
            Assert.True(args.Contains("/ReflectDrivers \"D:\\Drivers&Tools(x64)\""), "metacharacters quoted: " + args);

            var nullWork = SetupCommand.ScanOnly(new SetupParameters { ImageIndex = 1 });
            Assert.True(nullWork.Contains("/CopyLogs \\Logs\\Setup"), "null WorkDir safe");

            var setupCmd = TaskXml.SetupCmd(@"E:\setup.exe", "/Auto Upgrade", @"E:\", @"C:\100%\exit.txt");
            Assert.True(setupCmd.Contains("setlocal DisableDelayedExpansion"), "SetupCmd disables delayed expansion");
            Assert.True(setupCmd.Contains("C:\\100%%\\exit.txt"), "SetupCmd escapes %");

            var complete = TaskXml.SetupCompleteCmd(@"C:\100%\tool.exe");
            Assert.True(complete.Contains("chcp 65001 >nul") && complete.Contains("setlocal DisableDelayedExpansion") && complete.Contains("C:\\100%%\\tool.exe"),
                "SetupCompleteCmd hardened");
            var rollback = TaskXml.SetupRollbackCmd(@"C:\100%\tool.exe");
            Assert.True(rollback.Contains("chcp 65001 >nul") && rollback.Contains("setlocal DisableDelayedExpansion") && rollback.Contains("C:\\100%%\\tool.exe"),
                "SetupRollbackCmd hardened");
        }

        public static void ShareFolderRejectsDoubleBackslashAndBadChars()
        {
            Assert.True(DeploymentRules.ShareFolderProblem(@"C:\\Windows", true) != null, "double backslash Windows rejected");
            Assert.True(DeploymentRules.ShareFolderProblem(@"C:\\ProgramData", true) != null, "double backslash ProgramData rejected");
            Assert.True(DeploymentRules.ShareFolderProblem(@"C:\Share<Bad>", true) != null, "invalid NTFS characters rejected");
            Assert.Equal(null, DeploymentRules.ShareFolderProblem(@"C:\WindowsUpgradeTool", true), "valid path accepted");
        }

        public static void FinishPlannerEsuPrepAndRetryGuards()
        {
            var i = Inputs(ubr: 6456);
            i.EsuPrepInstalled = false;
            i.EsuPrepDone = true;
            i.WindowsActivated = true;
            var d = FinishPlanner.Next(i);
            Assert.Equal(FinishAction.Complete, d.Action, "ESU prep done but missing blocks ESU activation");
            Assert.True(d.EsuBlockedReason != null && d.EsuBlockedReason.Contains(Thresholds.EsuPrepKb), "names missing ESU prep: " + d.EsuBlockedReason);

            var retry = Inputs(ubr: 6456);
            retry.WindowsActivated = true;
            retry.EsuActivated = true;
            retry.HasLatestLcuPackage = true;
            retry.LatestLcuUbr = 7850;
            retry.LatestLcuDone = true;
            retry.LatestLcuAttempted = true;
            Assert.Equal(FinishAction.Complete, FinishPlanner.Next(retry).Action, "already attempted this run: wait for next run instead of back-to-back retry");
        }

        public static void ReadinessKeepScanUpdatesReadyAndCheckCacheRollover()
        {
            var prev = new ReadinessResult { Target = "Win11", ScanResult = "Failed: compat block", ScanUtc = "2026-12-03T10:00:00Z" };
            var check = new ReadinessResult { Target = "Win11", Ready = true };
            check.KeepScan(prev);
            Assert.True(!check.Ready, "carrying a failed scan marks Ready = false");

            var bootUtc = new DateTime(2026, 10, 13, 8, 0, 0, DateTimeKind.Utc);
            var checkedLocal = new DateTime(2026, 10, 13, 23, 0, 0, DateTimeKind.Local);
            var sameDayUtc = checkedLocal.ToUniversalTime().AddMinutes(10);
            Assert.True(CheckCache.EsuHolds(checkedLocal, "3.27.1", "19045.6575", sameDayUtc, bootUtc, "3.27.1", "19045.6575"), "same day holds");

            var year2Local = new DateTime(2026, 10, 14, 0, 5, 0, DateTimeKind.Local);
            Assert.True(!CheckCache.EsuHolds(checkedLocal, "3.27.1", "19045.6575", year2Local.ToUniversalTime(), bootUtc, "3.27.1", "19045.6575"),
                "ESU year rollover invalidates cache at midnight");
        }

        public static void NullDeserializationAndParserGuards()
        {
            Assert.Throws<FormatException>(() => EsuBlob.Unprotect("null"), "null json");
            Assert.Throws<FormatException>(() => EsuBlob.Years("{\"Version\":2,\"Years\":null}"), "null years");
            Assert.Throws<FormatException>(() => EsuBlob.Unprotect("{\"Version\":2,\"Years\":[1]}"), "missing cipher fields");

            var state = Json.Deserialize<FinishState>("{\"Lane\":\"Iso\"}");
            Assert.True(!state.IsDone("BaseLcu"), "null Done safe on IsDone");
            state.MarkDone("BaseLcu");
            Assert.True(state.IsDone("BaseLcu"), "MarkDone allocates Done");

            var manifest = Json.Deserialize<MediaManifest>("{\"ImageUbr\":6575}");
            Assert.True(manifest.Summary().Contains("0 updates"), "null UpdatesApplied safe in Summary");

            var idx = Json.Deserialize<PackageIndex>("{}");
            Assert.True(idx.Find("BaseLcu") == null && idx.FindAll("BaseLcu").Count == 0, "null Packages safe");

            var parsed = CatalogParser.ParseSearch("<a id='11111111-1111-1111-1111-111111111111_link'>Update (KB5000001)</a><table><tr><td id='11111111-1111-1111-1111-111111111111_C4_R0'>13/99/2026</td></tr></table>");
            Assert.Equal(DateTime.MinValue, parsed.Single().LastUpdated, "bad date falls back to MinValue");

            Assert.True(!UpdatePicker.FitsTarget(new PackageEntry { Role = PackageRoles.LatestLcu, File = @"KB5132061\windows11.0-kb5132061-x64.msu" }, Target.Win10),
                "Win11 package under backslash subfolder rejected for Win10");

            var privs = Health.ParseWhoamiPrivileges("\"SeBackupPrivilege\",\"Enabled\"\n\"SeBroken");
            Assert.Equal(1, privs.Count, "truncated whoami line skipped safely");

            var nowUtc = new DateTime(2026, 12, 3, 12, 0, 0, DateTimeKind.Utc);
            var future = new RepairMarker { ScansUtc = FinishPlanner.FormatUtc(nowUtc.AddHours(1)) };
            Assert.True(!Health.ScansRecent(future, nowUtc), "future timestamp not treated as recent");

            var verdict = Win11Rules.Evaluate(Tweak(f => f.Sse42 = false));
            Assert.True(!verdict.LikelyEligible && verdict.Missing.Any(m => m.Contains("SSE4.2")), "Evaluate checks Sse42");

            var tpmUnknown = PrereqPlanner.Plan(new PrereqInputs { Hardware = Tweak(f => f.TpmMajorVersion = 0), Firmware = new FirmwareSnapshot(), Fix = PrereqFix.Tpm });
            Assert.True(tpmUnknown.Refusals.Count > 0 && !tpmUnknown.Notes.Any(n => n.Contains("ready")), "TpmMajorVersion == 0 refused");

            var locked = PrereqPlanner.Plan(new PrereqInputs
            {
                Hardware = CapableHardware(),
                Firmware = Firmware(Vendor.Hp, true, Setting("Secure Boot", "Disable", "Disable", "Enable")),
                Fix = PrereqFix.All,
                ConvertedEarlier = true,
            });
            Assert.True(locked.Steps.Count == 1 && locked.Steps[0].Kind == StepKind.ResumeBitLocker,
                "ResumeBitLocker kept when firmware writes need BIOS password");
            var pwPlan = PrereqPlanner.Plan(new PrereqInputs
            {
                Hardware = Tweak(f => f.SecureBootOn = false),
                Firmware = Firmware(Vendor.Hp, true, Setting("Secure Boot", "Disable", "Disable", "Enable")),
                Fix = PrereqFix.SecureBoot,
                ConvertedEarlier = true,
            });
            Assert.True(pwPlan.PasswordNeeded && pwPlan.Steps.Count == 1 && pwPlan.Steps[0].Kind == StepKind.ResumeBitLocker,
                "PasswordNeeded keeps ResumeBitLocker");

            var longLine = new string('x', 420) + " 0xC1900208";
            var excerpt = Parsers.SetupLogExcerpt(Array.Empty<string>(), new[] { "before", longLine }, "0xC1900208", 5);
            Assert.Equal(2, excerpt.Failure.Count, "HRESULT past char 400 still found");
        }
    }
}

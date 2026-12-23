# Changelog

All notable changes to this project are documented here.
The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and versions follow [Semantic Versioning](https://semver.org/).

## [3.50.1] - 2026-12-23

### Changed

- Replaced the fixed-column list in the Log Viewer (`LogWindow`) with a `ListView` + `GridView` featuring column headers (**Time**, **Level**, **Source**, **Message**), drag-resizable columns, an adaptive **Source** column that hides automatically when a log has no component names, horizontal scrolling when widened, and a vertical splitter between the log list and detail pane.

### Fixed

- Bounded the **Results** (`TxtDetailLog`) and **This Device** (`TxtLog`) log heights to the actual displayable viewport of their scroll panes so the entire Logs section always fits on screen regardless of window or display size.

## [3.50.0] - 2026-12-23

### Added

- Added immediate **Cancel** during remote connection attempts (`ReachProbe`, SMB/SCM/DNS, and remote loops) with exact device cleanup reporting (`RemoteLeftovers`) stating what remains on the target device (or confirming nothing was copied or started).
- Added a **Retry** button on `RunCard` for cancelled or failed runs, automatically re-prompting for credentials when access was denied.
- Added regression tests for `AppleCombo` `ItemTemplateSelector` & `TextSearch.TextPath` parity, `PageScroll` ClearType preservation, `Options.Clone`, and `RemoteLeftovers` summaries.

### Changed

- Replaced PowerShell spawning in `HealthProbe.SystemDisk` with direct WMI queries (`root\Microsoft\Windows\Storage` `MSFT_Partition`, `MSFT_PhysicalDisk`, and `MSFT_PhysicalDiskToStorageReliabilityCounter`).
- Cached hotfix/ESU queries briefly in `Licensing` (invalidated per run and after installation), switched `BtnEsuInstall_Click` and status/log dropdown refreshes to async, bounded the `ReadRemoteOsDescription` Remote Registry fallback to 3 seconds, reused single read-only SCM handles (`AttachReadOnly`) during remote probes, and used `/Compress:fast` for intermediate ISO WIM exports.
- Replaced `PageScroll` `OpacityMask` with a top-edge fade overlay and replaced the `Switch` thumb `DropShadowEffect` with a border stroke so ClearType stays active across all scrollable pages.
- Made bulk log collection parallel (`SemaphoreSlim(8)`) and preserved `ItemsSource` in place during refreshes.

### Fixed

- Fixed dropdowns bound via `DisplayMemberPath` (including **Settings › Updates & Upgrades › Target release** and log selectors) rendering `[key, value]` square brackets by binding `ContentTemplateSelector="{TemplateBinding ItemTemplateSelector}"` in `AppleCombo` and adding matching `TextSearch.TextPath` attributes; removed the `[Selected]` prefix in Maintenance full-list view.
- Fixed `BatchFlow` pilot configuration forwarding (`pilotCount`, `manualPilot`, `isUpdate`, `noRestart`), stateful UTF-8 remote log tailing, incremental resilient log collection (`restart.log` included), `FetchPending` concurrency/access-denied handling, `RestartByPolicy` cleanup/cancellation, and `Watch` credential prompting.
- Hardened offline/online update fallbacks (`UpgradeFlow`, `PatchIsoFlow`, `EsuFlow`), `DeployFlow` free-space checks, atomic manifest writes, `bootsect.exe` checks, and `BCD.BAK` restoration; hardened `WinSetup` log parsing, `ClearStagedWork` task cleanup, `mountvol /d` diagnostics, `SheetWindow.DragMove`, `LogWindow` clipboard/process guards, WMI/service handle disposal, and singular/plural wording (`1 second`, `1 log file`).

## [3.49.1] - 2026-12-22

### Fixed

- Isolated `remote-restart` output to `Remote\restart.log` (never appending to `Remote\run.log` or bumping its timestamp), and stopped untimestamped legacy lines in `run.log` from replaying with current timestamps.
- Preserved `OnlineUpdates`, `UpdateMonth`, and `NoDotNet` across `ResumePlan` restarts.
- Reused the `RemoteServiceControl` connection between `WatchThere` and `FollowRemoteRun` to eliminate the duplicate ~21s SCM timeout.

### Added

- Added SMB port-445 live remote boot-time verification (`NetStatisticsGet`) and restart-loop detection across **Follow**, **Restart**, and **Check Connectivity**.
- Surfaced exact pending-reboot registry flags (`Windows servicing` / `Windows Update`) and last boot time in Preflight checks and remote logs.
- Added a **Dismiss** action on **In Progress** remote rows so stale waiting entries never block starting a fresh run.
- Added unit tests for `RemoteRun.IsRestartCall` / `RestartOutputFile`, `RemoteRestartCheck.Assess`, `ResumePlan` online-update field persistence, and pending-reboot flags with last boot time.

## [3.49.0] - 2026-12-22

### Added

- Added the **Use online updates** switch on **Upgrade** and **Updates** (**This Device**, **Another Device**, and **Settings**), alongside `/OnlineUpdates` and `/UpdateMonth` support for `upgrade` (both local and remote via `RemoteRun.DeviceArgs`).
- Added CLI and remote argument tests for `upgrade /OnlineUpdates` and `/UpdateMonth` validation and forwarding.

### Changed

- Consolidated target release selection into a single **Target release** setting in **Settings › Updates & Upgrades**, using the build-first `19045.xxxx · yyyy-MM Month` format (no brackets, no `"Cumulative Update"`), shared by **Updates**, **Upgrade** online updates, and **Build ISO**.
- Standardized UI names and action labels across every page: **Update Media**, **Installation Media**, **Choose Media…**, **Results Path**, **Choose Location…**, **Output Folder**, **Local Updates Folder**, **Update boot image**, **Latest available**, and clean **Settings** headers without redundant `Defaults`.
- Updated `HelpContent` tours and quoted labels (including pointing the `esu-page` tour at `RowEsuOnline`) and updated `UpdatePickerTargetReleasesAndMonths` assertions for the build-first format.

### Fixed

- Scoped `RunCard` and remote batch banners to their respective pages so local restart/run banners only appear where their actions can be taken.
- Scaled **Results** and **Status** log box heights dynamically when the window is resized, maximized, or fullscreen.

## [3.48.1] - 2026-12-22

### Fixed

- Moved the **Copy Device Name** `ContextMenu` on **Results** (`LstDevices`) out of `<Setter Property="ContextMenu">` into the item's `DataTemplate` (`<DockPanel Background="Transparent">`), avoiding a `PresentationBuildTasks` BAML compiler bug on .NET Framework 4.6 that corrupted `connectionId` mappings and caused startup/runtime crashes.
- Hardened null-safety for deserialized collections and optional objects across `PendingDevices` (including `Pending.Read`), `DeletedDevices`, `EsuStatus.NewestIn`, `MainWindow.Timeline`, `ShowEsuHero`/`ShowEsuChecks`, and `ReachProbe.AnswersArp`.
- Updated the unhandled UI exception dialog to guard `Branding.Current` and show the saved `WindowsUpgradeTool-window.log` path.

### Added

- Added regression test `NoEventHandlersInStyleSetters` to fail if any `Gui/*.xaml` `<Setter>` contains an event handler attribute inside its value.
- Added `NullSafetyForDeserializedCollections` covering null collections, null elements, and missing computer names in `PendingDevices`, `DeletedDevices`, and `EsuStatus.NewestIn`.

## [3.48.0] - 2026-12-22

### Added

- Added a **Target release** selector on **Updates** (both **This Device** and **Another Device**), **Build ISO** (Windows 10 22H2), and **Settings › Updates & Upgrades** to choose **Latest available (Microsoft Update)**, **ISO updates only (offline)**, or pin a specific monthly Cumulative Update down to `2025-10` (October 2025 Baseline `19045.6456`).
- Added `/UpdateMonth YYYY-MM` support to `esu`, `patch-iso`, and `update-iso` (and remote `esu` runs via `RemoteRun.DeviceArgs`).
- Added a **Clear** button beside **Choose Build ISO…** on **Updates › This Device** to reset a custom Build ISO selection.
- Added unit tests for `UpdatePicker` target release parsing/formatting, `/UpdateMonth` CLI validation, remote `/UpdateMonth` forwarding, and `RemoteRun.IsShareOnThisComputer`.

### Changed

- Replaced the 2-way **Selected Build Only** / **Latest from Microsoft** toggle with the **Target release** dropdown across **Updates** and **Settings**, and persisted `EsuUpdateMonth` and `BuildUpdateMonth` in `WindowSettings`.
- Clarified the Build ISO row label as **Build ISO (keys & offline)** across **Updates › This Device**, **Updates › Another Device**, and Help content, with explicit mode badges (`Online · Latest`, `Online · YYYY-MM`, `Offline · ISO Only`) and clear status messages when a device is already newer than a pinned month or no update exists for a month.

### Fixed

- Ignored deleted local `\\<THIS-PC>\WindowsUpgradeTool$` shares recorded in older ISO manifests when resolving `KitResultShare` on **Results** and `RemoteShare()` on **Another Device**, falling back cleanly to local results.

## [3.47.2] - 2026-12-22

### Changed

- Made device names selectable and 1-click copiable (plus right-click **Copy Device Name** in device lists) across Upgrade, Updates, Maintenance, Remote, and Results.

### Fixed

- Enabled `Ideal` text formatting, `ClearType` text rendering, and `ClearTypeHint` across all windows and embedded fonts (`Archia`, `JetBrains Mono`, `Segoe UI`) for smooth font rendering on Windows and RDP.
- Fixed the **Start with pilot wave** switch hiding without its label on single-device remote runs, kept inline path copy icons docked beside their path text on wide screens, hid single-device unprobed filter chips, and updated **Updates › Another Device** to show the shield icon, **Choose Build ISO…**, and target build version when **Selected Build Only** is active.

## [3.47.1] - 2026-12-22

### Fixed

- Fixed a startup crash (`System.ArgumentException: Illegal characters in path`) in `UpdateOutPreview` when rendering the `<ubr>` output filename placeholder on .NET Framework 4.6.
- Guarded UI language, architecture, output folder drive lookup, kit ISO discovery, and `Windows.old` uninstall window registry reads against unexpected runtime exceptions during window startup.

## [3.47.0] - 2026-12-22

### Added

- Settings: reorganized into 4 panes — **General**, **Updates & Upgrades**, **Remote**, and **Branding** — with the **Ctrl+,** shortcut.
- Tools › **Maintenance**: dedicated workspace with local actions (**Post-Install Cleanup** removing `Windows.old` plus cached and downloaded ISOs, **Repair Windows**, **Free Up Space**, **Roll Back…**, **Remove…**, and **Open Location…**) and bulk remote actions (**Post-Install Cleanup**, **Repair Windows**, **Restart Devices**, **Collect Logs**) with contextual **Quick Select** chips and **Load from Results…**.
- Another Device: CSV import (**Import CSV…**), parallel connectivity pre-checks (**Check Connectivity**), customizable pilot wave count (1–50), and manual pilot selection checkboxes.
- Updates: live step list while updates and ESU activation run, and per-year **ESU Licenses** rows under **System Information**.
- Full copiable **Results Path** and **Logs** paths with **Local** / **Remote** badges across pages.

### Changed

- Renamed **ESU and Updates** to **Updates** with explicit version and month targeting (`Update to 19045.xxxx · YYYY-MM (Latest)` or `(Selected Build)`).
- Separated **Update** / **Updated** / **Updating** terminology from **Upgrade** / **Upgraded** / **Upgrading** across status labels, Results, and Remote runs.
- Displayed full operating system names (**Windows 10** / **Windows 11**) consistently across cards and headers.
- Structured Readiness into 3 tiers (**Action Required**, **System Information**, and **Passed Checks**) with **Re-run Checks** on both check lists.
- Split Remote **Credentials** (**Current Account** / **Alternate Account**) from **Run Overrides**, and updated **Build ISO** with a **Configure** / **Current Build** switcher, **Deployment Kit Output Folder**, **Local Updates Folder (Optional)**, and **Unattended Restart**.
- Renamed previous Windows actions to **Roll Back…** and a bordered red **Remove…**, and updated ComboBox, CheckBox, RadioButton, and password field styling to match the rest of the window.

### Fixed

- ESU runs no longer enter a 3-day retry loop when ESU is already active with an older `esu.dat`, no longer miss `.NET Framework` ESU updates or the `ubr == 0` fallback, and no longer require an already-active Year 1 key when adding Year 2.
- Windows 11 devices no longer show `"Windows 10 build 26100"` on the **Updates** page.
- Remote collection no longer drops devices from `Pending` on transient copy errors, replays stale `Remote\run.log` instead of live local runs, or clobbers remote logs and ISOs before checking active local runs.
- Completed remote devices are no longer marked failed after quiet log lines append, and remote update/fast-lane restarts no longer say `"Setup is ready"`, skip `logs-wanted.txt`, or ignore waiting states.
- Stale `readiness.json` files no longer trigger false **Restart Now** prompts, bad cached remote passwords are cleared on access denied, and local 15-second restarts no longer force `/f`.
- Active run cards and restart countdowns stay visible on Settings and About, remote runs no longer hide local status, and `RepairFlow` no longer clears `resume.json` while Setup is active.
- **Build ISO** honors the kit's `ResultShare` and Windows 10 / Windows 11 target filter, and CLI `/ResultShare` and `/NoResultShare` options are preserved on device runs.
- Fixed horizontal clipping at 1000 px width, missing company name in Branding **Live Preview**, keyboard focus rings and `JetBrains Mono` font in Log and Help windows, and updated cleanup to remove `EsuDownload` alongside `Media`.

## [3.46.1] - 2026-12-21

### Changed

- Replaced the collapsible sidebar menu with a single-row footer bar keeping Settings, Help, and About (with an update dot) always visible.
- Another Device: the Computers input stays single-line for one device and expands into a scrollable multi-line box only when entering multiple devices or pasting a CSV list.
- Another Device: Follow and Restart credential prompts now let you switch to a different account or use your signed-in Windows credentials instead of requiring the original operator's password.

### Fixed

- Remote runs no longer adopt another operator's `WindowsUpgradeTool$` share from a copied ISO's manifest, and pass `/NoResultShare` when collecting results locally so the device doesn't try to report to another computer's share.
- Remote restarts now force-close blocking applications (`/f`), sanitize long comments, confirm scheduling on the remote service (using a separate copy if the tool exe is locked), reject targeting this computer, and show the device as restarting (and **Upgrading** in Results while waiting to resume) instead of stale status.
- Connecting remotely while a local run is already active before `state.json` exists now follows the local log live instead of stopping as blocked.
- System checks now log which pending-restart registry flag (CBS or Windows Update) triggered and the device's last boot time.
- Update checks bypass HTTP caches so newly published releases appear immediately on Check Now.

## [3.46.0] - 2026-12-21

### Added

- Another Device: restarting a remote device falls back to the tool's own remote service (running as SYSTEM) when the signed-in account doesn't have remote shutdown rights.
- Another Device: a contextual action button switches between **Upgrade Now…**, **Follow Upgrade**, and **Restart Now**, with a **Restart Now** button on the outcome card whenever a remote device waits for a restart.
- Another Device: connecting to a device with an upgrade already running (started remotely or locally) follows it automatically and replays the latest run's steps and messages from its log.
- Another Device: entering more than 50 devices warns and runs them automatically in batches of 50, with a multi-line input box for pasting CSV lists.
- Results: a **Try Again…** / **Upgrade Remotely…** button on each device's details (and **Try These Again…** on Needs Attention) opens Another Device pre-filled with those devices.

### Changed

- Remote runs always keep a local copy of results and logs on the launcher computer, and Results shows the local copy when the configured share can't be reached.
- Settings, Help, and About are grouped in a collapsible **More** menu at the bottom of the sidebar, the tool version is shown on About rather than the main sidebar, and the run progress banner stays hidden on About and Settings.

### Fixed

- Go Back treated DISM's `0x00000BC2` (restart required) exit code from `/Initiate-OSUninstall /NoRestart` as a failure instead of completing the rollback and restarting.
- Publishing collected remote results to a share used the `/User` credentials instead of the operator's own account, and Open Log / Export Logs on a remote run opened the local computer's logs instead of the remote device's collected logs.
- Following a remote upgrade that had already finished replayed the old `3010` exit code instead of showing the device's final `result.json` outcome.
- Unsharing a deployment folder left the removed share path in its ISO's `.manifest.json`.
- ESU and Updates now logs which pending-restart registry flag blocked the run, and running a check or blocked upgrade no longer wipes a pending repair resume or masks an earlier successful upgrade on the same Windows target.

## [3.45.1] - 2026-12-18

### Fixed

- Repair Windows now continues when Windows denies permission to change file attributes while removing an earlier upgrade attempt's files.

## [3.45.0] - 2026-12-16

### Added

- The checks repair WMI and disabled services when they find them broken, then check again.
- When the device keeps Windows from mounting the ISO, the full repair runs before the ISO is opened, and the ISO is tried again. The upgrade doesn't repeat it if that fixed the problem.
- The run continues after a restart that a repair or Windows needs, also for remote upgrades.
- The log lists the cause of every repair, what was tried, and what worked or failed.
- ESU and Updates: a switch to install only the updates in the build instead of downloading newer ones from Microsoft. The choice is remembered. On the command line: `esu /NoCatalog`.

### Changed

- The upgrade doesn't clean up again within a day of a successful Free Up Space.

### Fixed

- "The ISO mounted without a drive letter" on devices where WMI doesn't report volumes. The tool now finds the drive letter without WMI, and assigns one if Windows didn't.

## [3.44.2] - 2026-12-11

### Fixed

- Adding the newest ESU updates to a built ISO kept the replaced updates in its `updates` folder, about 1 GB a month. They're now deleted, as Build ISO already does.

## [3.44.1] - 2026-12-11

### Fixed

- ESU and Updates installed nothing new when the build next to the tool was older than Microsoft's newest update. Newer updates are now downloaded from Microsoft; the keys still come from the build.

## [3.44.0] - 2026-12-11

### Changed

- ESU and Updates shows the next step at the top: install ESU, install the newest update, or nothing when up to date.
- When ESU is already active, Install Updates installs the newest updates without asking for the ESU keys. The `esu` command does the same.

### Fixed

- ESU and Updates said newer updates were ready when Microsoft's newest update couldn't be checked.

## [3.43.2] - 2026-12-11

### Fixed

- Titles in Archia looked jagged.
- The Upgrade page offered Upgrade Now on a device already on Windows 10 22H2. It now says so and opens ESU and Updates.

## [3.43.1] - 2026-12-11

### Fixed

- The MEM.Zone icon on the About page was blurry.
- ESU and Updates said the ESU preparation update (KB5072653) was missing on devices that have it, or whose ESU is already active.
- ESU and Updates now shows the build a missing update brings next to the device's own.

## [3.43.0] - 2026-12-11

### Added

- Branding: an app icon for the title bar and taskbar, and the brand's dark colour.
- Branding: Export and Import, to give another copy of the tool the same branding in one file.

### Changed

- MEM.Zone's own look by default: its turquoise, logo, icon and fonts (Archia for titles, JetBrains Mono for logs).
- The brand colour is used for the main button, progress, the selected page and links, each in a shade that stays readable. Light colours are allowed now; their text turns dark.
- Red brand colours aren't used for links or focus, which would look like errors and Delete.
- The sidebar icons are grey for every brand; the selected page is marked in the brand colour.
- A wide logo is shown on its own in the sidebar, a square one with the company name.
- Support contacts are listed one per line, with their labels.

### Fixed

- Results: hovering over a computer no longer moves its text, and dates are short.
- A start time in a check showed as 2026-11-26T09:38:28Z.
- The restart notice on a device showed the Teams address before the email.
- ESU and Updates said Microsoft's newest update was missing on a device that already had it, or a newer one.

## [3.42.0] - 2026-12-10

### Added

- Upgrade up to 50 remote devices in parallel. Enter or paste a list of names, or choose **Upgrade These…** for the devices listed as ready in Results. 3 devices go first as a test, and after 3 failures no more are started. Offline devices are tried again every 10 minutes.
- Upgrade to any Windows version that is newer than the installed one, not only Windows 11 26H2. The checks warn if it no longer gets security updates. Older versions are refused.
- Results show what blocks an upgrade: failed checks, and the apps, drivers and hardware Windows Setup reports.
- The checks warn if Microsoft holds the Windows version back on the device (safeguard hold).
- Results and the list of remote upgrades tell you to check a device that has been offline for over an hour during its upgrade.

### Changed

- The ISO is copied to remote devices with BITS, which continues after a network interruption.
- An upgraded device that only waits for activation or an update is shown as upgraded, with the reason, instead of "Upgrade in progress".
- A remote device restarts, and notifies its users, only after its logs are copied.
- After a remote upgrade, the firewall rules for File and Printer Sharing that were enabled before are enabled again if Windows Setup turned them off. Otherwise the results couldn't be collected.

### Fixed

- Upgrades with Windows Setup stopped with "Cannot access a closed file" a few seconds after Setup started. This affected 3.40.0 and 3.41.0.
- A remote device whose checks fail is listed in Results, and the message names the problem.
- Remote upgrade: the steps are listed in the order they ran.
- Results: the tool log of a device that is being upgraded remotely is its own, not the log of the computer that started the upgrade.
- Results: computers you deleted no longer come back when you change the results location.
- Damaged or unreadable installation media is reported with the reason instead of XML.
- An upgrade that Windows undid is listed as "Rolled back" even if Setup did not report it.

## [3.41.0] - 2026-12-10

### Added

- The update dialog lists the changes of every version since the installed one.
- About shows what's new in the installed version, and the changes of earlier versions.

### Fixed

- Remote upgrade: a device that is online behind Windows' default firewall is reported as "online, but port 445 is closed" instead of "isn't responding", if it is on the same subnet.
- Remote upgrade: a wrong password is reported as such, instead of missing administrator rights.
- The dialog for choosing a logo opens next to the tool.
- `SHA256SUMS.txt` can be checked with `shasum -c` on macOS and Linux.

## [3.40.0] - 2026-12-10

First public release.

### Added

- Upgrade Windows 10 devices in place to Windows 10 22H2 with ESU or to Windows 11 26H2. Apps, files and settings are kept.
- Upgrade this device or a remote one. A connection check names the problem if a device can't be reached.
- Results and logs of all devices in one list, whether they were upgraded remotely, from a share, from a USB stick or unattended.
- Build ISO with the latest updates, and ESU keys stored next to it.
- ESU and updates for devices that are already on Windows 10 22H2.
- Branding: company name, tool name, logo, colour and support contact.
- Signed updates from GitHub releases, installed only after confirmation.
- Command line for ConfigMgr, Intune and scripts, and built-in help.

[3.44.2]: https://github.com/MEM-Zone/MEM.Zone-WindowsUpgradeTool/compare/v3.44.1...v3.44.2
[3.44.1]: https://github.com/MEM-Zone/MEM.Zone-WindowsUpgradeTool/compare/v3.44.0...v3.44.1
[3.44.0]: https://github.com/MEM-Zone/MEM.Zone-WindowsUpgradeTool/compare/v3.43.2...v3.44.0
[3.43.2]: https://github.com/MEM-Zone/MEM.Zone-WindowsUpgradeTool/compare/v3.43.1...v3.43.2
[3.43.1]: https://github.com/MEM-Zone/MEM.Zone-WindowsUpgradeTool/compare/v3.43.0...v3.43.1
[3.43.0]: https://github.com/MEM-Zone/MEM.Zone-WindowsUpgradeTool/compare/v3.42.0...v3.43.0
[3.42.0]: https://github.com/MEM-Zone/MEM.Zone-WindowsUpgradeTool/compare/v3.41.0...v3.42.0
[3.41.0]: https://github.com/MEM-Zone/MEM.Zone-WindowsUpgradeTool/compare/v3.40.0...v3.41.0
[3.40.0]: https://github.com/MEM-Zone/MEM.Zone-WindowsUpgradeTool/releases/tag/v3.40.0

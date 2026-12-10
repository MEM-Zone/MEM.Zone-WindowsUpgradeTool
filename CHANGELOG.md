# Changelog

All notable changes to this project are documented here.
The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and versions follow [Semantic Versioning](https://semver.org/).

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

[3.41.0]: https://github.com/MEM-Zone/MEM.Zone-WindowsUpgradeTool/compare/v3.40.0...v3.41.0
[3.40.0]: https://github.com/MEM-Zone/MEM.Zone-WindowsUpgradeTool/releases/tag/v3.40.0

[![Latest release][release-version-badge]][release-version]
[![Release date][release-date-badge]][release-version]
[![Build][build-badge]][build]
[![Commits since release][commits-since-badge]][commits-since]
[![Open issues][issues-badge]][issues]
[![License][license-badge]][license]
[![Discord][discord-badge]][discord]
[![Follow on X][x-badge]][x]

# Windows Upgrade Tool

Upgrades Windows 10 devices in place to **Windows 10 22H2 with Extended Security Updates (ESU)** or **Windows 11**, in the version your media has. Apps, files and settings are kept. After the upgrade it installs the latest updates and activates Windows and ESU.

One portable `.exe` for .NET Framework 4.6, which is part of every Windows 10. No installation, no agent.

## Features

- **Upgrade** this device, a remote one or up to 50 at a time, with readiness checks, automatic fixes and live progress
- **Any Windows version** that is newer than the installed one; the tool warns if it no longer gets security updates
- **Results** and logs of all devices in one list, whichever way they were upgraded
- **Build ISO** with the latest updates, and ESU keys stored next to it
- **ESU and Updates** for devices that are already on Windows 10 22H2
- Command line for ConfigMgr, Intune and scripts
- Your own branding: name, logo, colour and support contact
- Built-in help: press F1

## Get started

1. Download `WindowsUpgradeTool.exe` from [Releases](https://github.com/MEM-Zone/MEM.Zone-WindowsUpgradeTool/releases) and [verify it](#verify-a-download).
2. Open **Build ISO** and create the installation media from a Microsoft ISO.
3. Open **Upgrade** and choose **Upgrade Now…**

The tool needs administrator rights. `WindowsUpgradeTool help` lists all commands and exit codes.

## Choose how to run upgrades

Every device keeps its own logs in `C:\ProgramData\WindowsUpgradeTool\Logs`. They are lost if the device is reinstalled, so each option also keeps a copy elsewhere.

| Option | Best for | Where you find results and logs |
|---|---|---|
| Remotely | Domain-joined devices, unattended | Collected on your computer when the device finishes, or on your server share |
| From a share | Devices on the network | `Results\<computer>` on the share |
| From a USB stick | Sites without a network | `Results\<computer>` on the stick; imported when you plug it into your computer |
| On the device | A single device or a test | Only on that device; the tool reminds you to save a copy |
| ConfigMgr, Intune | Large rollouts, unattended | The server share you select before you build the ISO |

If you use several options or several computers, select the same server share under **Results** on each computer.

### Remote upgrades

The device must be domain-joined and online, with TCP 445 (File and Printer Sharing) allowed and administrative shares enabled. You need administrator rights on it. The tool checks the connection first and tells you whether the device can't be found, isn't responding, blocks port 445, is restarting or denies access.

```
WindowsUpgradeTool upgrade /ISO D:\Build\Win11.iso /Target Win11 /Computer PC-0181
WindowsUpgradeTool upgrade /ISO D:\Build\Win11.iso /Target Win11 /Computer PC-0181,PC-0182,PC-0183
```

With several devices, the upgrades run in parallel. The ISO is copied by BITS, to 5 devices at a time from your computer or 20 from a share. The first 3 devices go ahead as a test: the others start when Setup is ready on these, and after 3 failures no more are started. Offline devices are tried again every 10 minutes. Devices restart when no user is signed in. If one stays offline for over an hour during its upgrade, **Results** tells you to check it.

A device restarts only after its logs are copied. Windows Setup turns off locally enabled File and Printer Sharing firewall rules; the tool enables the ones that were on before the upgrade again, so it can collect the results. Rules set by Group Policy aren't affected.

## Repairs and restarts

The checks repair WMI and disabled services by themselves. If these or other Windows problems keep the ISO from mounting, the tool runs its full repair (disk, cleanup, component store, system files) and tries again. Repairs that worked aren't repeated by the upgrade.

If a repair or Windows needs a restart, the run continues afterwards: when an administrator signs in, or at startup for remote upgrades. ConfigMgr and Intune get exit code 3010 and run the tool again. The log lists the cause of every repair, what was tried and what worked.

## Branding

Set it under **Settings**: company and tool name, a logo (wide or square), an app icon, your main colour and, optionally, your dark colour, and the support contacts. The tool makes the shades it needs from your colour, each readable on the window; error, warning and success colours never change. It is stored in `branding.json` next to the tool and included in shares, USB sticks, builds and remote upgrades. **Export…** and **Import…** move it to another copy of the tool. The **About** page always shows MEM.Zone.

## Updates

The tool checks GitHub for new versions at startup. You can turn this off under **Settings**. Updates are only installed when you confirm them, under **About** or with `WindowsUpgradeTool update`.

Before it replaces itself, the tool verifies:

1. the release signature, with the MEM.Zone public key built into the tool
2. the SHA-256 hash and size from the signed manifest
3. that the version is newer than the installed one
4. the Windows signature, if the release has one

**Review the code before you update.** The tool runs with administrator rights. The update dialog links to all changes since your version.

### Verify a download

```powershell
Get-FileHash .\WindowsUpgradeTool.exe -Algorithm SHA256   # compare with SHA256SUMS.txt
gh attestation verify .\WindowsUpgradeTool.exe --repo MEM-Zone/MEM.Zone-WindowsUpgradeTool
```

## Security

- **ESU keys:** the `.esu.dat` file next to a built ISO is obfuscated, not encrypted. Anyone who can read it can recover the keys. Limit read access to the deployment share and remove the share when the rollout is complete.
- **Passwords** for remote connections and firmware are never saved or logged.
- Report vulnerabilities as described in [SECURITY.md](SECURITY.md).

## Privacy

The tool sends no telemetry. It connects to:

- GitHub, to check for and download updates of the tool
- Microsoft, to download Windows updates and activate Windows and ESU. **ESU and Updates** has a switch to install only the updates in your build; on the command line it's `esu /NoCatalog`
- Dell, to download its firmware tool when you prepare a Dell device for Windows 11
- devices and shares on your own network that you select

## Code signing policy

Once the project is accepted, releases are signed for Windows: free code signing provided by [SignPath.io](https://about.signpath.io/), certificate by [SignPath Foundation](https://signpath.org/).

- Committer, reviewer and approver: [Ioan Popovici](https://github.com/Ioan-Popovici)
- Every release is built by GitHub Actions from a tag on `main` and approved manually.

## Build

Needs the .NET SDK from `global.json`. It builds on Windows, macOS and Linux.

```
dotnet run --project tests/WindowsUpgradeTool.Tests -c Release
dotnet build src/WindowsUpgradeTool -c Release
```

[CHANGELOG.md](CHANGELOG.md) lists the changes of each version. [docs/releasing.md](docs/releasing.md) describes how releases are made.

## License

[GNU General Public License v3.0](LICENSE) · © [MEM.Zone](https://mem.zone)

[release-version-badge]: https://img.shields.io/github/v/release/MEM-Zone/MEM.Zone-WindowsUpgradeTool
[release-version]: https://github.com/MEM-Zone/MEM.Zone-WindowsUpgradeTool/releases/latest
[release-date-badge]: https://img.shields.io/github/release-date-pre/MEM-Zone/MEM.Zone-WindowsUpgradeTool
[build-badge]: https://github.com/MEM-Zone/MEM.Zone-WindowsUpgradeTool/actions/workflows/build.yml/badge.svg
[build]: https://github.com/MEM-Zone/MEM.Zone-WindowsUpgradeTool/actions/workflows/build.yml
[commits-since-badge]: https://img.shields.io/github/commits-since/MEM-Zone/MEM.Zone-WindowsUpgradeTool/latest.svg
[commits-since]: https://github.com/MEM-Zone/MEM.Zone-WindowsUpgradeTool/commits/main
[issues-badge]: https://img.shields.io/github/issues/MEM-Zone/MEM.Zone-WindowsUpgradeTool
[issues]: https://github.com/MEM-Zone/MEM.Zone-WindowsUpgradeTool/issues?q=is%3Aopen+is%3Aissue
[license-badge]: https://img.shields.io/github/license/MEM-Zone/MEM.Zone-WindowsUpgradeTool.svg
[license]: LICENSE
[discord-badge]: https://img.shields.io/discord/666618982844989460?logo=discord
[discord]: https://discord.gg/6kesbCzzQh
[x-badge]: https://img.shields.io/twitter/follow/ioanpopovici?style=social&logo=x
[x]: https://x.com/intent/follow?screen_name=ioanpopovici

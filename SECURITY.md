# Security

Report a vulnerability privately through [GitHub security advisories](https://github.com/MEM-Zone/MEM.Zone-WindowsUpgradeTool/security/advisories/new). Please don't open a public issue.

Only the latest release is supported.

## Known limits

- `.esu.dat` files are obfuscated with a key that is part of the source code. Protect them with file permissions.
- Remote upgrades copy the tool to the device over its administrative share and start it as a service under the SYSTEM account. Anyone with administrator rights on a device can do the same without this tool.
- Updates are trusted through the release key. If it is ever exposed, a release signed with the old key replaces it ([docs/releasing.md](docs/releasing.md)).

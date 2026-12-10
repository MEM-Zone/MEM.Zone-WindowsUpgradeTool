# Releasing

## Set up once

1. **Make the repository public.** The updater reads releases without signing in, so it can't work with a private repository. Check `.esu.dat` access on your shares first: the key that obfuscates them is in the source code.
2. **Protect `main`** and tags `v*` with a ruleset: only you can push them.
3. **Create the `release` environment** (Settings › Environments) with yourself as required reviewer, limited to tags `v*`.
4. **Create the release key** (needs the GitHub and 1Password command line tools):
   ```
   ./tools/new-release-key.sh <1Password vault>
   ```
   It stores the private key in 1Password and in the `release` environment, never on disk, and writes the public key to `ReleaseKey.cs`. Commit that file. Until then the tool doesn't offer updates.
5. **Optional, Windows signature:** publish a first release, then [apply to SignPath Foundation](https://signpath.org/apply). When accepted, add to the `release` environment:
   - secret `SIGNPATH_API_TOKEN`
   - variables `SIGNPATH_ORGANIZATION_ID`, `SIGNPATH_PROJECT_SLUG`, `SIGNPATH_POLICY_SLUG`

   Without them, releases have no Windows signature and Windows shows "Unknown publisher". Updates are verified with the release key either way.

## Release a version

1. Set `<Version>` in `WindowsUpgradeTool.csproj`, describe the changes in `CHANGELOG.md` and merge to `main`. The changelog becomes the release notes, the list in the update dialog and What's New on the About page. A test fails if the version has no entry.
2. Tag it:
   ```
   git tag -a v3.41.0 -m "3.41.0"
   git push origin v3.41.0
   ```
3. Approve the `release` job in GitHub Actions.
4. Check the draft release and publish it. The tool offers it from then on.

## Change the release key

Copies of the tool only trust the keys they were built with.

1. Add the new public key to `ReleaseKey.cs` next to the old one and release that version, **signed with the old key**.
2. Replace `RELEASE_SIGNING_KEY` with the new key.
3. Remove the old public key in a later release. Copies that skipped the first release then have to be updated manually.

If the old key was exposed, do all three at once and ask users to update manually.

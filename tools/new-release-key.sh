#!/usr/bin/env bash
# Creates the key releases are signed with. The private key goes to GitHub's "release" environment and to a document in
# 1Password, and is never shown or left on disk. The public key goes into ReleaseKey.cs, to commit.
set -euo pipefail

repo="MEM-Zone/MEM.Zone-WindowsUpgradeTool"
root="$(cd "$(dirname "$0")/.." && pwd)"
key_file="$root/src/WindowsUpgradeTool/Core/ReleaseKey.cs"
title="Windows Upgrade Tool release key"
vault="${1:-}"

[[ -n "$vault" ]] || { echo "Usage: $0 <1Password vault>" >&2; exit 1; }
has_key() { perl -0ne 'exit(/"[A-Za-z0-9+\/=]{300,}"/ ? 0 : 1)' "$key_file"; }
if has_key; then
    echo "ReleaseKey.cs already has a key. To change it, see docs/releasing.md." >&2
    exit 1
fi
gh api "repos/$repo/environments/release" --silent 2>/dev/null || { echo "Create the 'release' environment with a required reviewer first (docs/releasing.md)." >&2; exit 1; }
op vault get "$vault" >/dev/null || { echo "1Password has no vault '$vault', or isn't signed in." >&2; exit 1; }

# In memory only: a file, even a deleted one, may have been synced or backed up.
key="$(openssl genpkey -algorithm RSA -pkeyopt rsa_keygen_bits:3072 2>/dev/null)"
modulus="$(openssl rsa -noout -modulus <<< "$key" | sed 's/^Modulus=//' | xxd -r -p | base64 | tr -d '\n')"

if op document get "$title" --vault "$vault" >/dev/null 2>&1; then
    op document edit "$title" - --vault "$vault" --file-name release-key.pem <<< "$key" >/dev/null
else
    op document create - --title "$title" --vault "$vault" --file-name release-key.pem --tags WindowsUpgradeTool <<< "$key" >/dev/null
fi
[[ "$(op document get "$title" --vault "$vault")" == "$key" ]] || { echo "The copy in 1Password doesn't match; GitHub and ReleaseKey.cs weren't changed." >&2; exit 1; }
gh secret set RELEASE_SIGNING_KEY --repo "$repo" --env release <<< "$key"

MODULUS="$modulus" perl -0pi -e 's/(Moduli =\s*\{\n)/$1            "$ENV{MODULUS}",\n/' "$key_file"
has_key || { echo "ReleaseKey.cs couldn't be changed. Add this public key to it: $modulus" >&2; exit 1; }
echo "Done. The private key is in 1Password ($vault) and in GitHub's release environment. Commit $key_file."

#!/usr/bin/env bash
# Creates the key releases are signed with. Run it once, yourself: the private key goes to GitHub's "release" environment
# and to a backup file you choose, and is never shown. The public key goes into ReleaseKey.cs, to commit.
set -euo pipefail

repo="MEM-Zone/MEM.Zone-WindowsUpgradeTool"
root="$(cd "$(dirname "$0")/.." && pwd)"
key_file="$root/src/WindowsUpgradeTool/Core/ReleaseKey.cs"
backup="${1:-}"

if [[ -z "$backup" ]]; then
    echo "Usage: $0 <backup file outside the repository, e.g. an encrypted disk image or password manager folder>" >&2
    exit 1
fi
backup_dir="$(cd "$(dirname "$backup")" && pwd)"
case "$backup_dir/" in "$root"/*) echo "The backup can't be inside the repository." >&2; exit 1 ;; esac
[[ ! -e "$backup" ]] || { echo "$backup already exists; nothing was changed." >&2; exit 1; }
if grep -qE '"[A-Za-z0-9+/=]{300,}"' "$key_file"; then
    echo "ReleaseKey.cs already has a key. To change it, see docs/releasing.md." >&2
    exit 1
fi
gh api "repos/$repo/environments/release" --silent 2>/dev/null || { echo "Create the 'release' environment with a required reviewer first (docs/releasing.md)." >&2; exit 1; }

umask 077
openssl genpkey -algorithm RSA -pkeyopt rsa_keygen_bits:3072 -out "$backup" 2>/dev/null
modulus="$(openssl rsa -in "$backup" -noout -modulus | sed 's/^Modulus=//' | xxd -r -p | base64 | tr -d '\n')"
gh secret set RELEASE_SIGNING_KEY --repo "$repo" --env release < "$backup"

MODULUS="$modulus" perl -0pi -e 's/(Moduli =\s*\{\n)/$1            "$ENV{MODULUS}",\n/' "$key_file"
grep -qF "$modulus" "$key_file" || { echo "ReleaseKey.cs couldn't be changed. Add this public key to it: $modulus" >&2; exit 1; }
echo "Done. Commit $key_file, and keep $backup offline: without it and GitHub's copy, no update can be released."

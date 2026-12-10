<#
.SYNOPSIS
    Writes update.json (the manifest the tool's updater trusts) and SHA256SUMS.txt for a release.
.DESCRIPTION
    The private key comes from the RELEASE_SIGNING_KEY environment variable (PEM) and is never written anywhere. The result
    is checked against the public key in ReleaseKey.cs, the one compiled into the tool: a release no copy of the tool would
    accept fails here.
#>
[CmdletBinding()]
param (
    [Parameter(Mandatory)] [string]$Exe,
    [Parameter(Mandatory)] [ValidatePattern('^\d+\.\d+\.\d+$')] [string]$Version,
    [Parameter(Mandatory)] [string]$Commit,
    [Parameter(Mandatory)] [string]$NotesFile,
    [Parameter(Mandatory)] [string]$Out,
    [string]$KeyFile = (Join-Path $PSScriptRoot '../src/WindowsUpgradeTool/Core/ReleaseKey.cs'),
    [switch]$RequireSigned
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

if ([string]::IsNullOrWhiteSpace($env:RELEASE_SIGNING_KEY)) { throw 'RELEASE_SIGNING_KEY is empty: add it to the release environment (docs/releasing.md).' }

$signer = $null
if ($IsWindows) {
    $signature = Get-AuthenticodeSignature -LiteralPath $Exe
    if ($signature.Status -eq 'Valid') { $signer = $signature.SignerCertificate.GetNameInfo([System.Security.Cryptography.X509Certificates.X509NameType]::SimpleName, $false) }
    elseif ($signature.Status -ne 'NotSigned') { throw "The exe's Windows signature is $($signature.Status): $($signature.StatusMessage)" }
}
if ($RequireSigned -and -not $signer) { throw 'SignPath is set up, but the exe has no valid Windows signature.' }

$notes = (Get-Content -LiteralPath $NotesFile -Raw).Trim()
if ($notes.Length -gt 4000) { $notes = $notes.Substring(0, 4000) + '…' }
$sha256 = (Get-FileHash -LiteralPath $Exe -Algorithm SHA256).Hash.ToLowerInvariant()
$manifest = [ordered]@{
    Product = 'WindowsUpgradeTool'; Version = $Version; Sha256 = $sha256; Size = (Get-Item -LiteralPath $Exe).Length
    Commit = $Commit; PublishedUtc = [DateTime]::UtcNow.ToString('yyyy-MM-ddTHH:mm:ssZ'); Notes = $notes; Signer = $signer
}
$payload = [System.Text.Encoding]::UTF8.GetBytes(($manifest | ConvertTo-Json -Compress))

$hash = [System.Security.Cryptography.HashAlgorithmName]::SHA256
$padding = [System.Security.Cryptography.RSASignaturePadding]::Pkcs1
$private = [System.Security.Cryptography.RSA]::Create()
$private.ImportFromPem($env:RELEASE_SIGNING_KEY)
$signed = $private.SignData($payload, $hash, $padding)
$private.Dispose()

$moduli = [regex]::Matches((Get-Content -LiteralPath $KeyFile -Raw), '"([A-Za-z0-9+/=]{300,})"') | ForEach-Object { $PSItem.Groups[1].Value }
$accepted = $false
foreach ($modulus in $moduli) {
    $public = [System.Security.Cryptography.RSA]::Create()
    $parameters = [System.Security.Cryptography.RSAParameters]::new()
    $parameters.Modulus = [Convert]::FromBase64String($modulus)
    $parameters.Exponent = [byte[]](1, 0, 1)
    $public.ImportParameters($parameters)
    if ($public.VerifyData($payload, $signed, $hash, $padding)) { $accepted = $true }
    $public.Dispose()
}
if (-not $accepted) { throw "RELEASE_SIGNING_KEY doesn't belong to a public key in ReleaseKey.cs: no copy of the tool would accept this release." }

[ordered]@{ payload = [Convert]::ToBase64String($payload); signature = [Convert]::ToBase64String($signed) } | ConvertTo-Json | Out-File (Join-Path $Out 'update.json') -Encoding utf8NoBOM
"$sha256  WindowsUpgradeTool.exe" | Out-File (Join-Path $Out 'SHA256SUMS.txt') -Encoding utf8NoBOM
"WindowsUpgradeTool $Version, SHA-256 $sha256, Windows signature: $(if ($signer) { $signer } else { 'none' })"

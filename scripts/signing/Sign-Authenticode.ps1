<#
.SYNOPSIS
    Signs one or more files with the active Authenticode certificate.
#>
param(
    [Parameter(Mandatory, ValueFromRemainingArguments = $true)]
    [string[]]$Path
)

$ErrorActionPreference = "Stop"
$signTool = & (Join-Path $PSScriptRoot "Find-SignTool.ps1")

# Pin the code-signing certificate explicitly: signtool's /a auto-selection can pick
# unrelated self-signed certificates (no EKU) from Cert:\CurrentUser\My.
$cert = Get-ChildItem Cert:\CurrentUser\My -CodeSigningCert -ErrorAction SilentlyContinue |
    Where-Object { $_.HasPrivateKey -and $_.NotAfter -gt (Get-Date) } |
    Sort-Object NotAfter -Descending |
    Select-Object -First 1

if (-not $cert) {
    throw "No code-signing certificate found in Cert:\CurrentUser\My."
}

Write-Host "Using certificate: $($cert.Subject) ($($cert.Thumbprint))"

foreach ($file in $Path) {
    if (-not (Test-Path $file)) {
        throw "File not found: $file"
    }

    Write-Host "Signing $file"
    & $signTool sign /tr http://time.certum.pl /td sha256 /fd sha256 /s My /sha1 $cert.Thumbprint $file
    if ($LASTEXITCODE -ne 0) {
        throw "signtool failed for $file"
    }

    $signature = Get-AuthenticodeSignature $file
    if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Thumbprint -ne $cert.Thumbprint) {
        throw "Signature verification failed for ${file}: $($signature.Status) $($signature.StatusMessage)"
    }
}
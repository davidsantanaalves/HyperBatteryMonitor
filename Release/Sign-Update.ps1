#requires -Version 7.4
# Offline only. This script never provisions a production key or publishes an asset.
[CmdletBinding(DefaultParameterSetName = 'Sign')]
param(
    [Parameter(Mandatory, ParameterSetName='Test')][switch]$SelfTest,
    [Parameter(Mandatory, ParameterSetName='Sign')][string]$Installer,
    [Parameter(Mandatory, ParameterSetName='Sign')][ValidatePattern('^[0-9a-fA-F]{64}\z')][string]$AuthorizeSetupSha256,
    [Parameter(Mandatory, ParameterSetName='Sign')][long]$Sequence,
    [Parameter(Mandatory, ParameterSetName='Sign')][long]$Expires,
    [Parameter(ParameterSetName='Sign')][string]$RollbackFrom
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$issued = [DateTimeOffset]::UtcNow.ToUnixTimeSeconds()
$key = $signer = $source = $null
try {
    if ($SelfTest) {
        $signer = [Security.Cryptography.ECDsa]::Create([Security.Cryptography.ECCurve+NamedCurves]::nistP256)
        $ExpectedPublicKey = [Convert]::ToBase64String($signer.ExportSubjectPublicKeyInfo())
        $source = [IO.MemoryStream]::new([byte[]](1,2,3))
        $name = 'HyperBatteryMonitor-Setup-v0.0.1.exe'
        $Sequence = 1
        $Expires = $issued + 60
    } else {
        $file = Get-Item -LiteralPath $Installer
        $name = $file.Name
        $source = $file.OpenRead()
        if (Test-Path -LiteralPath ($file.FullName + '.hbm')) { throw 'Manifest already exists.' }
        [xml]$project = Get-Content -LiteralPath (Join-Path $PSScriptRoot '..\HyperXBatteryMonitor.csproj') -Raw
        $ExpectedPublicKey = $project.SelectSingleNode("//AssemblyMetadata[@Include='HBMSigningSpki']").Value
        $recovery = $project.SelectSingleNode("//AssemblyMetadata[@Include='HBMRecoverySpki']").Value
        if (!$ExpectedPublicKey -or !$recovery -or $ExpectedPublicKey -ceq $recovery) { throw 'Invalid role pins.' }
        $key = [Security.Cryptography.CngKey]::Open('HBM.Update.Signing.v2')
        if ($key.IsMachineKey -or $key.IsEphemeral -or $key.ExportPolicy -ne 0 -or
            $key.KeyUsage -ne [Security.Cryptography.CngKeyUsages]::Signing -or $key.Algorithm.Algorithm -cne 'ECDSA_P256') {
            throw 'Expected a non-exportable ECDSA P-256 key.'
        }
        $signer = [Security.Cryptography.ECDsaCng]::new($key)
    }
    if ([Convert]::ToBase64String($signer.ExportSubjectPublicKeyInfo()) -cne $ExpectedPublicKey) { throw 'Pin mismatch.' }
    $version = '(?:0|[1-9][0-9]*)(?:\.(?:0|[1-9][0-9]*)){2}'
    if ($name -cnotmatch "^HyperBatteryMonitor-Setup-(v$version(-beta\.[1-9][0-9]*)?)\.exe\z") { throw 'Invalid Setup name.' }
    $tag = $Matches[1]
    $channel = if ($tag.Contains('-beta.')) { 'Beta' } else { 'Stable' }
    if ($Sequence -lt 1 -or $Expires -le $issued -or $Expires -gt 253402300799 -or
        ($RollbackFrom -and ($channel -ne 'Stable' -or $RollbackFrom -cnotmatch "^v$version-beta\.[1-9][0-9]*\z")) -or
        $source.Length -lt 1 -or $source.Length -gt 512MB) { throw 'Invalid signing terms.' }
    $manifest = [ordered]@{
        Schema = 1
        Product = 'Hyper Battery Monitor'
        Repository = '/davidsantanaalves/HyperBatteryMonitor/releases/download/'
        Tag = $tag
        Channel = $channel
        Name = $name
        SizeBytes = $source.Length
        Sha256 = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($source)).ToLowerInvariant()
        Sequence = $Sequence
        Issued = $issued
        Expires = $Expires
        OfflineUntil = 0
        RollbackFrom = if ($RollbackFrom) { $RollbackFrom } else { $null }
    }
    if (!$SelfTest -and $manifest.Sha256 -ne $AuthorizeSetupSha256) { throw 'Setup SHA-256 not authorized.' }
    $body = [Text.Encoding]::UTF8.GetBytes(($manifest | ConvertTo-Json -Compress))
    $sha = [Security.Cryptography.HashAlgorithmName]::SHA256
    $signature = $signer.SignData($body, $sha)
    if ($signature.Length -ne 64 -or $body.Length -gt 4032 -or !$signer.VerifyData($body, $signature, $sha)) {
        throw 'Signature self-check failed.'
    }
    if ($SelfTest) {
        $body[0] = 0
        if ($signer.VerifyData($body, $signature, $sha)) { throw 'Altered message accepted.' }
        'PASS ephemeral signer, no files or keys persisted'
        return
    }
    $output = [IO.File]::Open($file.FullName + '.hbm', 'CreateNew', 'Write', 'None')
    try {
        $output.Write($signature)
        $output.Write($body)
        $output.Flush($true)
    } finally { $output.Dispose() }
} finally {
    if ($source) { $source.Dispose() }
    if ($signer) { $signer.Dispose() }
    if ($key) { $key.Dispose() }
}

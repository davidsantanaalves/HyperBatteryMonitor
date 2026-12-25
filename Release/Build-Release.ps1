[CmdletBinding(DefaultParameterSetName='Build')]
param(
    [Parameter(Mandatory,ParameterSetName='Sign')][switch]$SignExistingSetup,
    [Parameter(Mandatory,ParameterSetName='Sign')][string]$AuthorizeSetupSha256,
    [Parameter(Mandatory,ParameterSetName='Sign')][long]$Sequence,
    [Parameter(Mandatory,ParameterSetName='Sign')][long]$Expires,
    [Parameter(ParameterSetName='Sign')][string]$RollbackFrom,
    [Parameter(ParameterSetName='Build')][switch]$BuildStorePackage,
    [Parameter(ParameterSetName='Build')][string]$Prerelease,
    [Parameter(ParameterSetName='Build')][switch]$ValidateInstallerBranding,
    [Parameter(ParameterSetName='Build')][string]$DotNetRoot = $env:DOTNET_ROOT_X64,
    [Parameter(ParameterSetName='Build')][string]$SigningFingerprint,
    [Parameter(ParameterSetName='Build')][string]$RecoveryFingerprint,
    [Parameter(ParameterSetName='Build')][switch]$CheckToolchainOnly
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root 'HyperXBatteryMonitor.csproj'
$installer = Join-Path $root 'Installer\HyperXBatteryTray.iss'

if ($ValidateInstallerBranding -and $BuildStorePackage) {
    throw 'Installer branding validation cannot be combined with Store package creation.'
}

[xml]$projectXml = Get-Content -LiteralPath $project -Raw
$versionNodes = @(
    $projectXml.SelectNodes('/Project/PropertyGroup/Version') |
        ForEach-Object { $_.InnerText.Trim() } |
        Where-Object { -not [string]::IsNullOrWhiteSpace($_) }
)

if ($versionNodes.Count -ne 1) {
    throw "Expected exactly one <Version> element in $project, but found $($versionNodes.Count)."
}

$baseVersion = ([string]$versionNodes[0]).Trim()
if ($baseVersion -notmatch '^\d+\.\d+\.\d+(?:\.\d+)?$') {
    throw "The project version '$baseVersion' is not a numeric release version supported by the installer."
}

$versionParts = @($baseVersion.Split('.') | ForEach-Object { [int]$_ })
if ($versionParts.Count -eq 3) {
    $versionParts += 0
}

if ($versionParts.Count -ne 4 -or @($versionParts | Where-Object { $_ -lt 0 -or $_ -gt 65535 }).Count -ne 0) {
    throw "The project version '$baseVersion' cannot be converted to a valid four-part MSIX version."
}

$numericVersion = ($versionParts -join '.')

$channelNodes = @(
    $projectXml.SelectNodes('/Project/PropertyGroup/ReleaseChannel') |
        ForEach-Object { $_.InnerText.Trim() } |
        Where-Object { -not [string]::IsNullOrWhiteSpace($_) }
)
if ($channelNodes.Count -ne 1) {
    throw "Expected exactly one <ReleaseChannel> property in $project."
}
$releaseChannel = ([string]$channelNodes[0]).Trim()
if ($releaseChannel -cnotin @('Stable', 'Beta')) {
    throw "Invalid ReleaseChannel '$releaseChannel'. Expected Stable or Beta."
}

$releaseVersion = $baseVersion
if ($releaseChannel -ceq 'Beta') {
    $betaNodes = @(
        $projectXml.SelectNodes('/Project/PropertyGroup/BetaNumber') |
            ForEach-Object { $_.InnerText.Trim() } |
            Where-Object { -not [string]::IsNullOrWhiteSpace($_) }
    )
    if ($betaNodes.Count -ne 1) {
        throw "Expected exactly one <BetaNumber> property in $project."
    }
    $betaNumber = ([string]$betaNodes[0]).Trim()
    if ($betaNumber -cnotmatch '^[1-9][0-9]*$') {
        throw "Invalid BetaNumber '$betaNumber'. Use 1, 2, 3, ... without leading zeros."
    }
    if ($baseVersion.Split('.').Count -ne 3) {
        throw 'Beta builds require a three-part SemVer base version.'
    }
    $releaseVersion = "$baseVersion-beta.$betaNumber"
}

# Preserve the historical -Prerelease option as a consistency check only.
# It must not override the .csproj source of truth.
if ($PSBoundParameters.ContainsKey('Prerelease') -and
    "$baseVersion-$Prerelease" -cne $releaseVersion) {
    throw "-Prerelease '$Prerelease' conflicts with ReleaseChannel/BetaNumber in the .csproj ($releaseVersion)."
}

$storePackageVersion = $numericVersion
$packageProject = Join-Path $root 'Packaging\HyperXBatteryMonitor.Package.wapproj'
$packageManifest = Join-Path $root 'Packaging\Package.appxmanifest'
# A fresh publish directory prevents stale assets from earlier builds entering the installer.
$publish = Join-Path $root ("bin\Release\release-staging\" + [Guid]::NewGuid().ToString('N') + '\publish')
$release = Join-Path $root 'Releases'

# A separate, explicitly authorized invocation signs frozen bytes without rebuilding.
if ($PSCmdlet.ParameterSetName -eq 'Sign') {
    if (!$SignExistingSetup) { throw 'Explicit signing authorization required.' }
    $setup = Join-Path $release "HyperBatteryMonitor-Setup-v$releaseVersion.exe"
    & "$PSScriptRoot\Sign-Update.ps1" -Installer $setup -AuthorizeSetupSha256 $AuthorizeSetupSha256 -Sequence $Sequence -Expires $Expires -RollbackFrom $RollbackFrom
    return
}

# Resolve before touching staging, Releases or the Store manifest. Keep overrides process-local.
if (!$DotNetRoot) { $DotNetRoot = Split-Path (Get-Command dotnet.exe -CommandType Application).Source }
$DotNetRoot = (Get-Item -LiteralPath $DotNetRoot).FullName.TrimEnd('\')
$dotnet = Join-Path $DotNetRoot 'dotnet.exe'
$sdk = Join-Path $DotNetRoot 'sdk\10.0.405'
$sdks = Join-Path $sdk 'Sdks'
$overrides = @{
    DOTNET_ROOT = $DotNetRoot
    DOTNET_ROOT_X64 = $DotNetRoot
    DOTNET_MSBUILD_SDK_RESOLVER_CLI_DIR = $DotNetRoot
    MSBuildSDKsPath = $sdks
    HBMDistributionSdk = $sdks
    NUGET_PACKAGES = Join-Path (Split-Path $publish) 'packages'
    NUGET_HTTP_CACHE_PATH = Join-Path (Split-Path $publish) 'http'
    PATH = "$DotNetRoot;$env:PATH"
}
$previous = @{}
function Assert-DistributionSdk([string]$engine, [string[]]$prefix) {
    $json = & $engine @prefix $project -nologo -nr:false -p:Configuration=Release -p:Platform=x64 -getProperty:NETCoreSdkVersion,MSBuildSDKsPath,NetCoreRoot,MicrosoftNETBuildTasksDirectory,MSBuildToolsPath
    if ($LASTEXITCODE) { throw "SDK evaluation failed: $engine" }
    $p = (($json -join [Environment]::NewLine) | ConvertFrom-Json).Properties
    if ($p.NETCoreSdkVersion -cne '10.0.405' -or $p.MSBuildSDKsPath -ne $sdks -or
        $p.NetCoreRoot.TrimEnd('\') -ne $DotNetRoot -or
        ![IO.Path]::GetFullPath($p.MicrosoftNETBuildTasksDirectory).StartsWith("$sdks\", [StringComparison]::OrdinalIgnoreCase) -or
        ($engine -eq $dotnet -and $p.MSBuildToolsPath -ne $sdk)) {
        throw "Unexpected SDK or build tasks: $json"
    }
    Write-Host "$engine resolved $($p.NETCoreSdkVersion) in $($p.MSBuildSDKsPath)"
}

Push-Location -LiteralPath $root
try {
    foreach ($name in $overrides.Keys) {
        $previous[$name] = [Environment]::GetEnvironmentVariable($name)
        [Environment]::SetEnvironmentVariable($name, $overrides[$name])
    }
    if (!(Test-Path -LiteralPath "$sdks\Microsoft.NET.Sdk\Sdk\Sdk.props" -PathType Leaf) -or
        (& $dotnet --version) -cne '10.0.405' -or $LASTEXITCODE) { throw 'Expected .NET SDK 10.0.405.' }
    Assert-DistributionSdk $dotnet @('msbuild')
if ($BuildStorePackage) {
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
    if (-not (Test-Path $vswhere)) {
        $vswhere = Join-Path $env:ProgramFiles 'Microsoft Visual Studio\Installer\vswhere.exe'
    }

    $msbuildCandidates = @(
        "$env:ProgramFiles\Microsoft Visual Studio\18\Community\MSBuild\Current\Bin\MSBuild.exe",
        "$env:ProgramFiles\Microsoft Visual Studio\18\Community\MSBuild\Current\Bin\amd64\MSBuild.exe",
        "$env:ProgramFiles\Microsoft Visual Studio\2022\Community\MSBuild\Current\Bin\MSBuild.exe",
        "$env:ProgramFiles\Microsoft Visual Studio\2022\Community\MSBuild\Current\Bin\amd64\MSBuild.exe"
    ) | Where-Object { $_ -and (Test-Path $_) }

    $msbuild = $msbuildCandidates | Select-Object -First 1

    if (-not $msbuild -and (Test-Path $vswhere)) {
        $msbuild = & $vswhere -latest -products * -requires Microsoft.Component.MSBuild -find MSBuild\**\Bin\MSBuild.exe |
            Where-Object { $_ -and (Test-Path $_) } |
            Select-Object -First 1
    }

    if (-not $msbuild) {
        $msbuildCommand = Get-Command msbuild.exe -ErrorAction SilentlyContinue
        if ($msbuildCommand) {
            $msbuild = $msbuildCommand.Source
        }
    }

    if (-not $msbuild -or -not (Test-Path $msbuild)) {
        throw 'MSBuild.exe was not found. Install Visual Studio with the Windows Application Packaging Project workload.'
    }

    if (-not (Test-Path $packageManifest)) {
        throw "Package manifest was not found: $packageManifest"
    }
    Assert-DistributionSdk $msbuild @()
    $graph = & $msbuild $packageProject -nologo -nr:false -p:Configuration=Release -p:Platform=x64 -getItem:ProjectReference
    if ($LASTEXITCODE) { throw 'Store project evaluation failed.' }
    $refs = @((($graph -join [Environment]::NewLine) | ConvertFrom-Json).Items.ProjectReference)
    if ($refs.Count -ne 1 -or $refs[0].FullPath -ne $project) { throw 'Unexpected Store project reference.' }
}
if ($CheckToolchainOnly) { return }

# Only compiled public keys establish trust. The two independent confirmations cannot set pins.
function Confirm-ReleaseKey([string]$role, [string]$expected) {
    $nodes = $projectXml.SelectNodes("/Project/ItemGroup/AssemblyMetadata[@Include='HBM${role}Spki']")
    if ($nodes.Count -ne 1 -or !$nodes[0].Value -or $expected -notmatch '^[a-fA-F0-9]{64}\z') {
        throw "Missing public $role key or independent SHA-256 confirmation."
    }
    $der = [Convert]::FromBase64String($nodes[0].Value)
    $key = [Security.Cryptography.ECDsa]::Create()
    try {
        $used = 0
        $key.ImportSubjectPublicKeyInfo($der, [ref]$used)
        $hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($der))
        if ($used -ne $der.Length -or $key.ExportParameters($false).Curve.Oid.Value -ne '1.2.840.10045.3.1.7' -or
            [Convert]::ToBase64String($key.ExportSubjectPublicKeyInfo()) -cne $nodes[0].Value -or $hash -ne $expected) {
            throw "Invalid or unconfirmed $role public key."
        }
        return $hash
    } finally { $key.Dispose() }
}
if (!$ValidateInstallerBranding) {
    $signing = Confirm-ReleaseKey Signing $SigningFingerprint
    $recovery = Confirm-ReleaseKey Recovery $RecoveryFingerprint
    if ($signing -eq $recovery) { throw 'Signing and recovery require distinct keys.' }
}
if (!$ValidateInstallerBranding -and
    ((Test-Path -LiteralPath "$release\HyperBatteryMonitor-Setup-v$releaseVersion.exe") -or
     (Test-Path -LiteralPath "$release\HyperBatteryMonitor-Setup-v$releaseVersion.exe.hbm"))) {
    throw 'Existing distribution found. Use a fresh staging tree to avoid overwriting frozen bytes.'
}
New-Item -ItemType Directory -Force -Path $release | Out-Null

$installerOutputDirectory = $release
if ($ValidateInstallerBranding) {
    # Isolate visual test builds from published-version installers in Releases.
    $validationId = (Get-Date -Format 'yyyyMMdd-HHmmss') + '-' + [Guid]::NewGuid().ToString('N').Substring(0, 8)
    $installerOutputDirectory = Join-Path $release (Join-Path 'BrandingValidation' $validationId)
    $requiredBrandingAssets = @(
        'Assets\Branding\hxbm-logo.ico',
        'Assets\Branding\setup-wizard-sidebar.png',
        'Assets\Branding\setup-wizard-header.png'
    )
    foreach ($relativePath in $requiredBrandingAssets) {
        $asset = Join-Path $root $relativePath
        if (-not (Test-Path -LiteralPath $asset -PathType Leaf)) {
            throw "Branding asset is missing: $asset"
        }
        if ((Get-Item -LiteralPath $asset).Length -eq 0) {
            throw "Branding asset is empty: $asset"
        }
    }
    New-Item -ItemType Directory -Force -Path $installerOutputDirectory | Out-Null
}

Write-Host "Publishing Hyper Battery Monitor $releaseVersion..." -ForegroundColor Cyan
$versionProperties = @(
    "-p:Version=$baseVersion",
    "-p:InformationalVersion=$releaseVersion",
    "-p:AssemblyVersion=$numericVersion",
    "-p:FileVersion=$numericVersion",
    '-p:IncludeSourceRevisionInInformationalVersion=false'
)
& $dotnet publish $project --disable-build-servers -c Release -r win-x64 --self-contained true --output $publish -p:DebugType=None -p:DebugSymbols=false @versionProperties
if ($LASTEXITCODE -ne 0) {
    throw "Application publish failed with exit code $LASTEXITCODE."
}

$exe = Join-Path $publish 'Hyper Battery Monitor.exe'
if (-not (Test-Path $exe)) {
    throw "Published executable was not found: $exe"
}

# Locate Inno Setup without dereferencing a null Get-Command result.
$isccCommand = Get-Command iscc.exe -ErrorAction SilentlyContinue
$isccCandidates = @()
if ($isccCommand) {
    $isccCandidates += $isccCommand.Source
}
$isccCandidates += @(
    "$env:ProgramFiles\Inno Setup 7\ISCC.exe",
    "${env:ProgramFiles(x86)}\Inno Setup 7\ISCC.exe",
    "$env:ProgramFiles\Inno Setup 6\ISCC.exe",
    "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe"
) | Where-Object { $_ -and (Test-Path $_) }
$isccCandidates = @($isccCandidates)

if ($isccCandidates.Count -eq 0) {
    throw 'Inno Setup (ISCC.exe) was not found. Expected Inno Setup 7 or 6.'
}

Write-Host 'Building installer...' -ForegroundColor Cyan
$isccArgs = @(
    "/DMyAppVersion=$releaseVersion",
    "/DMyAppNumericVersion=$numericVersion",
    "/DMyPublishDir=$publish"
)
if ($ValidateInstallerBranding) {
    # /O overrides only OutputDir in Inno Setup 6/7; normal builds are unchanged.
    $isccArgs += "/O$installerOutputDirectory"
}
$isccArgs += $installer
& $isccCandidates[0] @isccArgs
if ($LASTEXITCODE -ne 0) {
    throw "Installer build failed with exit code $LASTEXITCODE."
}

$installerOutput = Join-Path $installerOutputDirectory "HyperBatteryMonitor-Setup-v$releaseVersion.exe"
if (-not (Test-Path -LiteralPath $installerOutput) -or (Get-Item -LiteralPath $installerOutput).Length -eq 0) {
    throw "Expected installer was not generated: $installerOutput"
}

if ($BuildStorePackage) {
    Write-Host "Building Microsoft Store MSIX package $storePackageVersion..." -ForegroundColor Cyan
    # Store-only content outside publish. Never rebuild Setup to embed its own digest.
    $trustRecord = Join-Path (Split-Path $publish) 'HBM-Trust.txt'
    $setupDigest = (Get-FileHash -LiteralPath $installerOutput -Algorithm SHA256).Hash
    @(
        "Hyper Battery Monitor $releaseVersion ($releaseChannel)"
        "Signing SPKI SHA-256: $signing"
        "Recovery SPKI SHA-256: $recovery"
        "Setup: $([IO.Path]::GetFileName($installerOutput))"
        "Setup SHA-256: $setupDigest"
    ) | Set-Content -LiteralPath $trustRecord -Encoding ascii

    # Package.appxmanifest requires a four-part numeric Identity version.
    # HyperXBatteryMonitor.csproj remains the single version source; the manifest is
    # updated only for the duration of this build and restored byte-for-byte afterwards.
    $originalManifestBytes = [System.IO.File]::ReadAllBytes($packageManifest)
    try {
        [xml]$manifestXml = Get-Content -LiteralPath $packageManifest -Raw
        $identityNode = $manifestXml.Package.Identity
        if (-not $identityNode) {
            throw "The package manifest does not contain a Package/Identity element: $packageManifest"
        }

        $identityNode.Version = $storePackageVersion

        $writerSettings = [System.Xml.XmlWriterSettings]::new()
        $writerSettings.Indent = $true
        $writerSettings.Encoding = [System.Text.UTF8Encoding]::new($false)
        $writerSettings.NewLineChars = "`r`n"
        $writerSettings.NewLineHandling = [System.Xml.NewLineHandling]::Replace

        $writer = [System.Xml.XmlWriter]::Create($packageManifest, $writerSettings)
        try {
            $manifestXml.Save($writer)
        }
        finally {
            $writer.Dispose()
        }

        # Rebuild to prevent cached upload manifests from retaining a previous release version.
        # AppxPackageVersion is passed explicitly as an additional guard so MSBuild and the
        # manifest agree on the exact version being packaged.
        & $msbuild $packageProject "/p:HBMTrustRecord=$trustRecord" /nr:false /restore /t:Rebuild /p:Configuration=Release /p:Platform=x64 /p:SolutionDir="$root\" /p:AppxPackageVersion=$storePackageVersion /p:Version=$baseVersion /p:InformationalVersion=$releaseVersion /p:AssemblyVersion=$numericVersion /p:FileVersion=$numericVersion /p:IncludeSourceRevisionInInformationalVersion=false
        if ($LASTEXITCODE -ne 0) {
            throw "Store package build failed with exit code $LASTEXITCODE."
        }
        if ((Get-FileHash -LiteralPath $installerOutput -Algorithm SHA256).Hash -ne $setupDigest) {
            throw 'Setup changed during Store packaging. Discard this build.'
        }
    }
    finally {
        [System.IO.File]::WriteAllBytes($packageManifest, $originalManifestBytes)
    }
}

Write-Host ''
Write-Host "Published application: $publish"
if ($ValidateInstallerBranding) {
    $installerSha256 = (Get-FileHash -LiteralPath $installerOutput -Algorithm SHA256).Hash.ToLowerInvariant()
    Write-Host "Branding validation installer: $installerOutput" -ForegroundColor Green
    Write-Host "Installer SHA-256: $installerSha256"
    Write-Host "Visual inspection on Windows is required; installer was not executed."
} else {
    Write-Host "Release artifacts are in: $release" -ForegroundColor Green
}
} finally {
    foreach ($name in $previous.Keys) {
        # PowerShell can coerce null to an empty string, which disables subsequent SDK resolution.
        if ($null -eq $previous[$name]) { Remove-Item -LiteralPath "Env:$name" -ErrorAction SilentlyContinue }
        else { [Environment]::SetEnvironmentVariable($name, $previous[$name]) }
    }
    Pop-Location
}

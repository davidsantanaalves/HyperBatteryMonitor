# Security Policy

## Supported Versions

Hyper Battery Monitor is a Windows desktop application for monitoring battery information and supported status indicators of compatible HyperX wireless headsets.

Security maintenance is focused on the latest stable release.

| Version | Security Support |
|---|---|
| Latest stable release | Supported |
| Older stable releases | Not actively maintained |
| Beta and pre-release versions | Testing only; no guaranteed security maintenance |

## Verify a GitHub Setup

New versions are published on GitHub first and in the Microsoft Store afterwards. HBM 2.5.1 and later check the signed manifest before installing an update from within the app, so the steps below are for a first installation, an upgrade from an older client or a manual download.

The [official Store package](https://apps.microsoft.com/detail/9N4G6WKMM4QJ) contains `HBM-Trust.txt`, a record of the public key fingerprints and of the Setup for its own version. The signing key normally stays the same between versions. This lets the record from an earlier Store version verify a newer GitHub Setup before that version reaches the Store. You can read the record on another trusted Windows machine or a separate profile with the Store edition installed. Avoid running two editions against the same data.

1. In Windows PowerShell, locate the installed Store package and read its record. Use the installed package, never a file copied from GitHub or a sideloaded upload bundle.

   ```powershell
   & {
     $p = @(Get-AppxPackage -Name DaveSantana.HyperXBatteryMonitor)
     if ($p.Count -ne 1 -or $p[0].SignatureKind -ne 'Store' -or $p[0].Status -ne 'Ok' -or
         $p[0].Publisher -ne 'CN=4F48EFAA-3E79-407D-BF62-E7DB9145457C' -or
         $p[0].Version -lt [version]'2.5.1.0' -or $p[0].Architecture -ne 'X64') { throw 'Store identity unavailable' }
     Get-Content -LiteralPath (Join-Path $p[0].InstallLocation 'HBM-Trust.txt') -ErrorAction Stop
   }
   ```

2. **If the record names the Setup you downloaded,** run `Get-FileHash -Algorithm SHA256 -LiteralPath '.\<Setup file name>'` in its download folder. Compare all 64 hex digits to **Setup SHA-256** in the record.
3. **If the record is for an earlier version,** verify the signed manifest instead. Download the Setup and the `.exe.hbm` file with the same name from the same release into one folder. Open Windows PowerShell there. Fill in the first three values: the exact Setup file name, the **Signing SPKI SHA-256** from the Store record and the `HBMSigningSpki` value from [the project file](HyperXBatteryMonitor.csproj). The script rejects the public key unless it matches the Store fingerprint.

   ```powershell
   & {
     $setup = '<Setup file name>'
     $storeSigning = '<Signing SPKI SHA-256 from the Store record>'
     $publicKey = '<HBMSigningSpki value>'
     $der = [Convert]::FromBase64String($publicKey)
     $sha = [Security.Cryptography.SHA256]::Create()
     $print = [BitConverter]::ToString($sha.ComputeHash($der)) -replace '-'
     if ($der.Length -ne 91 -or $print -ne $storeSigning) { throw 'Public key does not match the Store record' }
     $p = New-Object Security.Cryptography.ECParameters
     $p.Curve = [Security.Cryptography.ECCurve]::CreateFromFriendlyName('nistP256')
     $q = New-Object Security.Cryptography.ECPoint
     $q.X = [byte[]]$der[27..58]; $q.Y = [byte[]]$der[59..90]; $p.Q = $q
     $key = [Security.Cryptography.ECDsa]::Create($p)
     $proof = [IO.File]::ReadAllBytes((Resolve-Path -LiteralPath "$setup.hbm"))
     $body = [byte[]]$proof[64..($proof.Length - 1)]
     if (!$key.VerifyData($body, [byte[]]$proof[0..63], [Security.Cryptography.HashAlgorithmName]::SHA256)) { throw 'Invalid manifest signature' }
     $m = [Text.Encoding]::UTF8.GetString($body) | ConvertFrom-Json
     if ($m.Name -cne $setup -or $m.Sha256 -ne (Get-FileHash -Algorithm SHA256 -LiteralPath $setup).Hash) { throw 'Setup does not match the signed manifest' }
     "Verified: $($m.Name) $($m.Sha256)"
   }
   ```

   Paste the whole block at once. Continue only if there is no error, the result starts with `Verified:` and it names the version you intended to install.
4. Open the same unmodified Setup file. Stop if the package, record, signature or any value is unavailable or inconsistent. Never use an old updater, GitHub checksums alone or a key that does not match the Store record to establish initial trust. If the signing key changes, wait for the Store version that records the new key. Keep Windows security checks enabled.

## Recovery

Exit all HBM copies before copying the entire `%LOCALAPPDATA%\Hyper Battery Monitor` directory to a private local backup. Preserve older profiles and backups separately. Do not share logs or profile contents publicly. If registration is mixed, access is blocked or legacy diagnostic state is ambiguous, keep the original files and contact support. Monitoring may be available in read-only mode. Do not delete consent files, restore an old capture grant, force migration or extend a capture deadline.

A late failure can leave files, shortcuts or uninstall registration partially updated. Cancellation does not guarantee a complete rollback. A marker alone cannot confirm success. If the outcome is uncertain, keep HBM closed. Preserve the backup and Setup log. Retry only a verified, same-scope installer after resolving the cause, with **Clean Installation** off. If scope or data integrity is uncertain, stop and report the problem privately. Do not force relaunch, downgrade or remove the existing installation.

## Release trust procedure for maintainers

- Use distinct non-exportable, per-user Windows CNG P-256 keys. The maintainer approved custody on one Windows machine under one user. Only the signing key can authorize routine updates. The recovery key is reserved for recovery and revocation. Neither role can be selected by a key-name argument in the release script. Compromise of the Windows account may allow use of both keys. Export restrictions do not prevent signing by a process with access to the account.
- Set only the confirmed public values in `HBMSigningSpki` and `HBMRecoverySpki` in the application project. The regular verifier accepts only the signing key. Recovery is reserved for a separately authenticated replacement client. Use PowerShell 7.4+ with `Release/Build-Release.ps1 -DotNetRoot <approved-sdk-root> -BuildStorePackage -SigningFingerprint <hex> -RecoveryFingerprint <hex>`. Use an isolated, hash-verified feed. Inspect the compiled public metadata in **both** payloads. Confirm the Store-only `HBM-Trust.txt` exactly matches the independently confirmed fingerprints, version, channel, filename and final Setup digest. Freeze the installer. A change to its bytes invalidates the Store record and signature.
- Request explicit approval for each exact Setup filename, SHA-256, channel, sequence, expiry and any rollback source. A normal build never signs. From the same frozen release tree run `Release/Build-Release.ps1 -SignExistingSetup -AuthorizeSetupSha256 <approved-hex> -Sequence <increasing-family-number> -Expires <UTC-unix-seconds>` only after approval. Never calculate the approval argument automatically from unreviewed bytes. Omit `-RollbackFrom` unless an exact Beta source tag was approved. The signer locks the input, checks the digest and pinned CNG identity, fixes `OfflineUntil` at zero and refuses to replace a manifest. Verify the resulting `.exe.hbm` with the compiled policy and reject a modified copy. Require fresh online release and proof checks for cached installs. Normal monitoring is independent of connectivity.
- The Store operator must verify that Partner Center sign-in, MFA, recovery, submission roles, automation credentials and build approval are independent of GitHub publishing access. Reject a shared recovery path or a submission controlled by the GitHub publisher. Independently inspect the actual upload and compare the record to the verified public fingerprints and approved Setup bytes. After separate publication approval, publish the signed Setup and its manifest on GitHub first, then submit the matching package to the Store. Confirm the installed Store record once that version is available. A release that changes a signing pin is the exception: distribute it through the Store before offering its GitHub Setup. Local MSIX output alone cannot establish that trust. [Microsoft Store package signing](https://learn.microsoft.com/en-us/windows/msix/package/signing-package-overview) does not sign the GitHub executable.
- For a planned rotation, ship an authenticated bridge trusting the old and new signing pins before switching signers. Then remove the retired pin and raise the sequence floor. For compromise, stop distribution, withdraw affected offers and use the independent Store channel to authenticate a replacement client with a higher floor and the compromised pin removed. Verify recovery authorization against the previously authenticated recovery fingerprint. Old clients do not automatically learn pin revocations. Per-user replay receipts cannot resist restoration of a whole profile. Never authorize recovery through a compromised key alone.

## Encrypted archival and recovery

The maintainer keeps separate encrypted PKCS#8 backups and distinct passwords in one personal vault. Loss or compromise of that vault can affect both roles. A shared vault cannot provide independent recovery after a vault compromise. Treat a suspected shared compromise as affecting both keys. Suspend releases and use independently secured Store distribution to replace trust. Do not restore a suspected compromised key.

For an authorized recovery after loss, use only the correct role’s verified archive on a trusted local Windows session. Obtain the expected SPKI SHA-256 from the previously authenticated Store record. Enter the password through masked local input. Restore in memory and require an exact P-256 public fingerprint match before persisting. For Windows CNG, import the encrypted PKCS#8 into an unused key name without overwrite, set export policy None and signing usage before finalization, then reopen and verify the role, policy and fingerprint. Never redirect routine signing to the recovery key. Preserve the last working key until verification succeeds.

During new provisioning, archive only once from a disposable in-memory key. Use encrypted PKCS#8 with AES-256-CBC, PBKDF2-HMAC-SHA256 and 600,000 iterations. Verify an independent in-memory restoration of each file and the corresponding non-exportable operational key. Keep temporary archives in a user-only local folder outside synchronized paths. Remove those files after confirmed vault storage and verification. Never put secrets in scripts, command arguments, chat, evidence or build output.

## Reporting a Vulnerability

If you discover a potential security vulnerability in Hyper Battery Monitor, please report it privately through GitHub's **Private Vulnerability Reporting** feature:

[Report a vulnerability through GitHub Security Advisories](https://github.com/davidsantanaalves/HyperBatteryMonitor/security/advisories)

Please do not disclose security vulnerabilities in public GitHub Issues, Pull Requests, or Discussions before they have been assessed.

### What to Include

When submitting a report, please provide:

- A clear description of the vulnerability and its potential impact.
- The affected application version and Windows version.
- Steps to reproduce the issue, when available.
- Relevant logs, screenshots, or proof-of-concept details.
- Any suggested mitigation or remediation.

Please avoid including passwords, access tokens, personal information, or other sensitive data unless strictly necessary.

## Vulnerability Handling

Reports will be reviewed and assessed according to their severity, reproducibility, and potential security impact.

Confirmed vulnerabilities may be addressed through a security fix, a new application release, or documented mitigation guidance.

Response and resolution times may vary depending on the complexity and severity of the issue. No fixed response or remediation timeline is guaranteed.

We encourage coordinated disclosure so users have a reasonable opportunity to apply available fixes before technical details are publicly released.

## Scope

This policy covers security vulnerabilities in the Hyper Battery Monitor application's source code, build and distribution processes, and official release artifacts.

Vulnerabilities in third-party software, headset firmware, device drivers, or vendor services should generally be reported to their respective maintainers.

Hyper Battery Monitor is an independent open-source project and is not affiliated with or endorsed by HyperX or HP.

## Hyper Battery Monitor 2.5.1 Stable

**First installation and upgrades from older clients** — The maintainer authorized GitHub publication ahead of Microsoft Store certification. Independent verification of the initial trust record is pending until the official Store package becomes available. For a verified first installation, wait for Store version 2.5.1.0 and compare Setup against its installed HBM-Trust.txt before running it. The digests below help detect transfer errors. The Store provides the independent reference. [Verification instructions](https://github.com/davidsantanaalves/HyperBatteryMonitor/blob/v2.5.1/SECURITY.md#first-github-installation-or-upgrade-to-251)

### What's improved

- **Security.** The GitHub updater checks an ECDSA P-256 signed manifest against an embedded public key and verifies the installer’s size and SHA-256. It rejects stale or altered offers and requires online verification even for cached installers. Battery monitoring works offline. The manifest authenticates HBM updates within the client. Windows may still show an unknown publisher warning.
- **Stability.** Setup checks for running copies, installation scope and profile conflicts. Settings and history have additional safeguards against interrupted writes and incompatible data. Diagnostic capture respects its consent deadline across restarts.
- **Responsiveness.** Settings navigation and tray updates do less repeated work. Device detection handles reconnections and late responses more consistently.
- **Optimization.** Compatible receivers can use Listen-only monitoring without scheduled battery polls while the event stream is healthy. HBM still reads battery status at startup and during recovery.

### Upgrading

Exit HBM from the tray and back up your profile. Run Setup as the current user and leave **Clean installation** unchecked to keep settings and battery history. All-users installations and upgrades are blocked in 2.5.1. Keep an existing machine-wide installation in place. [Installation and recovery](https://github.com/davidsantanaalves/HyperBatteryMonitor/blob/v2.5.1/SECURITY.md#recovery)

### SHA-256

```text
68AC41B41F48CB2BD45C9E575A4E566C7D8B8ACFDD6598E94F26E00659B55AD0  HyperBatteryMonitor-Setup-v2.5.1.exe
A0E812105B4021517DD593B6020A1A9B1B84FE134A0949FCE1C604170C10B7BF  HyperBatteryMonitor-Setup-v2.5.1.exe.hbm
```

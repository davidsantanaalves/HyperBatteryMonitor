## Hyper Battery Monitor 2.5.2 Stable

### What's fixed

- **Updating all-users installations.** Setup 2.5.1 stopped with "Setup cannot verify the pre-elevation token for maintenance" when HBM was installed for all users. This affected installations that started with version 2.4.1 or earlier and kept that scope in 2.5.0. Setup 2.5.2 can update them.
- **Clearer Setup messages.** If a current-user installation is started as administrator, Setup now explains how to open it.
- **One HBM at a time.** Opening HBM while it is already running now shows its Settings window instead of starting a second copy. This also applies when the Setup and Microsoft Store editions are both installed.

### Upgrading

Exit HBM from the tray and back up your profile. Open Setup with a normal double-click. Setup keeps the existing installation scope.

- **Installed for all users:** approve the Windows prompt with the account you are signed in to. A different administrator account may be refused. When Setup finishes, open HBM from the Start menu. **Clean installation** is not available in this mode.
- **Installed for the current user:** leave **Clean installation** unchecked to keep settings and battery history. Do not use **Run as administrator**.

[Installation and recovery](https://github.com/davidsantanaalves/HyperBatteryMonitor/blob/v2.5.2/SECURITY.md#recovery)

### SHA-256

```text
FE04B118B42B5D8DCC91B73BE74EA2EEEA8FB2D6DEF4959098F4F77E39363AB1  HyperBatteryMonitor-Setup-v2.5.2.exe
CC6E1CF79C5172BB4BB9AC37E748AF43062A7EE4F851381DB623737C35D7CF85  HyperBatteryMonitor-Setup-v2.5.2.exe.hbm
```

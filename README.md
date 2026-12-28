<div align="center">

<img src="Assets/Packaging/Square150x150Logo.png" alt="" width="92" height="92">

# Hyper Battery Monitor

**See your HyperX headset’s battery level in the Windows system tray.<br>Check charging and mic mute status on supported models.**

[![Latest stable release](https://img.shields.io/github/v/release/davidsantanaalves/HyperBatteryMonitor?label=Stable&color=238636)](https://github.com/davidsantanaalves/HyperBatteryMonitor/releases/latest)
[![Latest beta release](https://img.shields.io/github/v/release/davidsantanaalves/HyperBatteryMonitor?include_prereleases&filter=*beta*&sort=date&label=Beta&color=cd6200)](https://github.com/davidsantanaalves/HyperBatteryMonitor/releases?q=beta)
[![Total GitHub downloads](https://img.shields.io/github/downloads/davidsantanaalves/HyperBatteryMonitor/total?label=Downloads&color=0969da)](https://github.com/davidsantanaalves/HyperBatteryMonitor/releases)
[![MIT license](https://img.shields.io/badge/License-MIT-8250df)](LICENSE)
[![Windows 10 or later](https://img.shields.io/badge/Windows-10%20%7C%2011-0078D4)](#requirements)

<!-- The installer name includes the version. Update the URL, accessible text and installation link together for each stable release. -->
<a href="https://github.com/davidsantanaalves/HyperBatteryMonitor/releases/download/v2.5.2/HyperBatteryMonitor-Setup-v2.5.2.exe" title="Download Hyper Battery Monitor v2.5.2 for Windows (.exe)"><img src="Assets/Branding/download-windows.svg" alt="Download Hyper Battery Monitor v2.5.2 for Windows (.exe)" width="204" height="56"></a> &nbsp; <a href="https://apps.microsoft.com/detail/9N4G6WKMM4QJ"><img src="Assets/Branding/download-microsoft-store.svg" alt="Get Hyper Battery Monitor from the Microsoft Store" width="204" height="56"></a>

[Supported devices](#supported-devices) · [Installation](#installation) · [Screenshots](#screenshots) · [Release notes](https://github.com/davidsantanaalves/HyperBatteryMonitor/releases/latest)

</div>

Hyper Battery Monitor (HBM) is a lightweight Windows app for HyperX wireless headsets. You can close HyperX NGENUITY and keep monitoring your headset.

## Features

- **Plan your next charge.** HBM estimates the time left on your battery from the discharge history it saves locally for each headset model.
- **Spot a muted mic.** On supported headsets, the tray icon alternates between the battery and a muted microphone until you unmute.
- **Get a warning before the battery runs out.** Set a critical level, make the tray icon blink or turn on a notification when charging finishes.
- **Make the tray icon easy to read.** Choose a static icon, a color glow or your own thresholds and gradient.
- **Control idle shutdown.** Supported headsets let you set Auto Power-Off to 10, 20 or 30 minutes, or choose *Never*.

<details>
<summary>Detection, personalization and updates</summary>

- **Device detection.** HBM checks USB receiver interfaces automatically. Selected models can also use the battery percentage reported by Windows over Bluetooth.
- **Windows integration.** Start HBM with Windows, follow the system theme or select Light or Dark. The interface supports high-DPI displays and includes dedicated icons for headsets, notifications and tray states.
- **Language.** New profiles follow the Windows language when supported. Choose from English, Portuguese (Brazil), Spanish, Ukrainian, German, French, Polish, Russian, Simplified Chinese, Japanese and Korean.
- **Updates.** The GitHub edition offers Stable and Beta channels with built-in release notes. Normal updates retain settings and battery history. You can also opt into a clean installation.

</details>

## Downloads

| Channel | Where to get it |
| --- | --- |
| **Stable** | [Latest stable release](https://github.com/davidsantanaalves/HyperBatteryMonitor/releases/latest) · [Microsoft Store](https://apps.microsoft.com/detail/9N4G6WKMM4QJ) |
| **Beta** | [Browse beta releases](https://github.com/davidsantanaalves/HyperBatteryMonitor/releases?q=beta) for testing. Check the version and date before installing. |

## Requirements

The desktop build targets Windows 10 version 1809 or later with x64 support. You need a [supported HyperX wireless headset](#supported-devices) with a compatible receiver or connection. The Windows installer includes .NET 10.

## Installation

**Version 2.5.2 is available on GitHub.** New versions are published on GitHub first and reach the Microsoft Store afterwards.

1. Use the [Microsoft Store](https://apps.microsoft.com/detail/9N4G6WKMM4QJ) for Store installations and updates. For your first GitHub installation or upgrade from an older client, [verify Setup with the official Store package](SECURITY.md#verify-a-github-setup) before running it.
2. **Open Setup with a normal double-click** from your Windows desktop. For a first installation, choose the current user unless you need HBM for every account. Upgrades keep the existing scope. If HBM is installed for all users, use Setup 2.5.2 or later and approve the Windows prompt with the account you are signed in to. Setup 2.5.1 refuses all-users installations. Do not uninstall, change scope or use **Run as administrator** to work around a refusal.
3. Exit all copies from the tray, including older or portable copies. Back up your profile before upgrading. Leave **Clean Installation** unchecked to keep settings and battery history. Selecting it requests deletion of those data. Diagnostic capture still requires consent.
4. After successful Setup, open HBM and check the tray icon and your startup preference. If Setup stops or the result is uncertain, follow the [recovery instructions](SECURITY.md#recovery) before launching HBM.

Monitoring works offline. GitHub updates require a fresh online check even when the installer is already cached. The HBM update signature authenticates the update within the app. It does not provide Windows Authenticode signing or remove Windows security warnings.

## Usage

**Double-click** the tray icon to open Settings. Use automatic detection or select your model manually. If HBM finds several compatible headsets, choose the one you want to monitor. Check the preview, then select **Apply** or **OK**.

**Right-click** the icon for device status and quick actions. Hover over it to see the tooltip. If the headset disconnects, the tooltip shows the selected model, connection state and monitoring mode.

In **Settings**, choose your [tray icon](#battery-monitor-modes), [notifications](#notifications), microphone indicator, language, theme and startup preference. Options for unavailable microphone features are disabled.

On compatible headsets, open **Device Settings** to change Auto Power-Off. Only **Save** in that dialog writes the setting to the headset. **Apply** and **OK** in the main window save your app preferences.

## Supported Devices

Find your headset and receiver in the table. A check mark means HBM implements the feature. Results can vary by firmware, receiver and connection type. Some combinations still need hardware testing.

### Feature availability

| Device | Battery | Charging | Microphone Mute |
|---|:---:|:---:|:---:|
| HyperX Cloud III Wireless | ✅ | ✅ | ✅ |
| HyperX Cloud III S **(Dedicated Dongle)** | ✅ | ✅ | ✅ |
| HyperX Cloud 2 Core | ✅ | ✅ | ✅ |
| HyperX Cloud Alpha | ✅ | ✅ | ✅ |
| HyperX Cloud Stinger 2 | ✅ | ✅ | ⛔ |
| HyperX Cloud Flight S | ✅ | ✅ | ⛔ |
| HyperX Cloud Flight Wireless | ✅ | ✅ | ⛔ |
| HyperX Cloud Stinger Core Wireless + 7.1 (original / PlayStation receivers) | ✅ | ✅ | ⛔ |
| HyperX Cloud Stinger Core Wireless DTS | ✅ | ✅ | ✅² |
| HyperX Cloud Flight 2 **(Dedicated Dongle)** | ✅ | ✅ | ✅ |
| HyperX Cloud Mix 2 | ✅ | ⛔ | ✅ |
| HyperX Cloud III Wireless (receiver `03F0:0FCC`) | ✅ | ✅ | ✅ |
| HyperX Cloud III S Wireless (receiver `03F0:02CC`) | ✅ | ✅ | ✅ |
| HyperX Cloud Alpha 2 Wireless | ✅ | ✅ | ✅ |
| HyperX Cloud Stinger 3 Wireless (PC) | ✅ | ⚠️¹ | ✅ |
| HyperX Cloud Stinger 3 Wireless (PlayStation) | ✅ | ⚠️¹ | ✅ |
| HyperX Cloud Stinger 3 Wireless (Xbox) | ✅ | ⚠️¹ | ✅ |
| HyperX Cloud Flight 2 (Xbox receiver) | ✅ | ✅ | ✅ |
| HyperX Cloud III S Wireless (TIO receiver) | ✅ | ✅ | ✅ |
| HyperX Cloud Flight 2 (TIO receiver) | ✅ | ✅ | ✅ |

**¹ Cloud Stinger 3** may need device notifications to report charging.

**² Cloud Stinger Core Wireless DTS microphone state** depends on boom events. After starting monitoring, reconnecting or recovering the microphone listener, it remains **N/A** until the microphone boom is raised or lowered. If this optional listener fails, battery/charging monitoring continues and the microphone returns to **N/A**. Recovery is attempted during an existing successful battery poll, no sooner than ten seconds after failure. There is no extra microphone polling or query traffic. The original Kingston and PlayStation receiver variants do not have verified mute support. Automated regression checks are documented in [Tests/StingerCore](Tests/StingerCore/README.md).

**Cloud III S and Cloud Flight 2** work with their dedicated dongles. Selected Cloud III S and Cloud Flight 2 variants can also be monitored through a compatible HyperX Three-In-One (TIO) receiver, one headset at a time. TIO slot selection and other new hardware combinations may vary by device and firmware.

On selected Cloud III S, Cloud Alpha 2, Cloud Flight 2, Cloud Stinger 3 and Cloud MIX 2 configurations, HBM can use the **Bluetooth battery percentage** reported by Windows. Valid USB/HID values take precedence. Bluetooth-only fallback does not establish microphone mute, charging status or estimated runtime. Some headset/adapter combinations do not expose battery percentage.

<details>
<summary>Hardware checks, receiver IDs and calibration limits</summary>

The maintainer checked the **Cloud III Wireless** on physical hardware. A tester confirmed the Cloud III S receiver `03F0:02CC` in Beta 4. A tester also confirmed Cloud Stinger Core PlayStation `03F0:0A93` using the official Beta 5 installer, including detection and recovery after receiver reconnect and headset power-cycle. Battery readings during charging may be overestimated for this PlayStation receiver because its voltage curve has not been calibrated separately.

The **Cloud Stinger Core Wireless DTS** receiver `03F0:0A8E` uses `MI_03&Col03` for battery queries and is grouped under **HyperX Cloud Stinger Core Wireless + 7.1** in the device selector. Automatic detection, manual selection and repeated battery readings were verified on this receiver on Windows. The existing voltage curves and charging parser are reused. Charging transitions and voltage calibration have not been separately validated on DTS hardware. Microphone mute events are read passively from the same receiver's `MI_03&Col02` collection (`FFC0:0001`). The event `65 00` means unmuted and `65 04` means muted. No initial-state query is established. Configurable auto power-off remains unsupported. The headset's built-in idle shutdown works independently.

</details>

## Screenshots

These screenshots illustrate earlier versions.

### Device selection and configuration

<p align="center">
<img width="762" alt="Headset selection in HBM Settings" src="https://github.com/user-attachments/assets/1f09c2af-b58f-427c-bb1d-4fbe0a71d7e5" />
</p>

<details>
<summary>Automatic detection and device selection</summary>

<img width="440" alt="Automatic headset detection" src="https://github.com/user-attachments/assets/6c605a78-12ce-4b5a-90d4-d8e01cd11cc4" />

<img width="556" alt="Detected headset options" src="https://github.com/user-attachments/assets/1fd2375f-38bb-40a8-9954-ca6a5e74915c" />

</details>

<details>
<summary>Interface options</summary>

<img width="762" alt="Language and theme settings" src="https://github.com/user-attachments/assets/fe0b1da0-2997-476b-ba7f-19e4549522bc" />

</details>

<details>
<summary>Battery monitor options</summary>

<img width="762" alt="Battery monitor settings" src="https://github.com/user-attachments/assets/0bf53fad-a60b-4560-bf3a-041b128f9b7b" />

<img width="500" alt="Custom battery colors and thresholds" src="https://github.com/user-attachments/assets/322c20c8-7a1d-481d-b730-bd8d4ae13fc6" />

</details>

<details>
<summary>Notification options</summary>

<img width="762" alt="Notification preferences" src="https://github.com/user-attachments/assets/88310ad0-7fe8-436b-94de-2c4634dcc339" />

</details>

<details>
<summary>About, Auto-update and Diagnostics</summary>

<img width="762" alt="About and update settings" src="https://github.com/user-attachments/assets/b728b691-16a8-4e9f-a347-29c8d8e28d52" />

<img width="680" alt="Diagnostics settings" src="https://github.com/user-attachments/assets/a76a0278-864f-4bb1-b9a1-5246ce6c9a55" />

</details>

<details>
<summary>System Tray</summary>

<img width="190" alt="HBM tray menu" src="https://github.com/user-attachments/assets/98b5f177-6d42-4778-8d08-9f0d58e882c4" />

<img width="156" alt="Headset status in the notification area" src="https://github.com/user-attachments/assets/4b21ff72-4b1b-4c9b-8dc3-56cd113e5998" />

</details>

## Headset Status Monitoring

The Settings sidebar, tray menu and tooltip show the readings your headset provides. Supported models offer two ways to refresh those readings.

- **Polling** requests battery readings at regular intervals.
- **Listen-only** uses device events while the listener is healthy. HBM still sends initial, recovery and on-demand queries. If the firmware stops sending events, the last reading can become stale. This mode is the default for the original Cloud III Wireless receiver (`03F0:05B7`).

## Battery Monitor Modes

| Tray icon | What you see |
| --- | --- |
| **Static icon** | The standard headset icon with a separate charging indicator when available. |
| **Dynamic glow icon** | A green glow at 50% or above, yellow at 30–49%, orange at 15–29% and red below 15%. Charging has its own indicator. |
| **Custom dynamic icon** | Your own battery thresholds and colors, with an optional gradient between levels. |

## Microphone Monitoring

On [supported models](#feature-availability), the microphone state appears as **Open**, **Muted** or **N/A**. HBM shows **N/A** until it receives a valid reading or whenever the state is unavailable.

**Show muted microphone in the system tray** is on by default for supported models. While muted, the tray alternates between the battery and microphone icons. Unmute to return to the battery icon.

## Charging Status

When your headset reports charging, HBM updates the battery icon in the Settings sidebar and tray menu. The tray shows a charging icon or indicator according to your display mode. Cloud Mix 2 does not report charging status to HBM.

## Notifications

In Settings, choose a critical battery percentage and decide whether to display a notification, blink the tray icon or both. You can also enable a separate alert for a full charge on supported headsets.

## What's New in Version 2.5.2

Setup can update installations made for all users again, which 2.5.1 refused. Opening HBM while it is already running now shows its Settings window instead of starting a second copy. See the [v2.5.2 release notes](Release/ReleaseNotes-v2.5.2.md).

Version 2.5.1 added signed GitHub update manifests and strengthened protection for settings and battery history during upgrades. Settings and tray updates do less repeated work. Compatible devices can use Listen-only monitoring without scheduled polling while events are healthy.

See the [v2.5.1 release notes](Release/ReleaseNotes-v2.5.1.md) for details and hardware limitations.

<details>
<summary>Previous releases · v2.4.1 and v2.4.0</summary>

### What's New in Version 2.4.1

This security update refreshed the bundled .NET 10 and Windows Desktop runtimes from **10.0.12** to **10.0.15**. It preserved headset support, monitoring, notifications and the interface. No separate .NET installation is required.

For more information, see the [v2.4.1 release notes](Release/ReleaseNotes-v2.4.1.md).

### What's New in Version 2.4.0

Version 2.4.0 consolidates the changes from the 2.4.0 beta series, expanding HyperX headset/receiver compatibility and improving detection, update delivery, and installation reliability.

* HBM added support for additional Cloud III / Cloud III S receivers, Cloud Alpha 2 Wireless, Cloud Stinger 3 Wireless (PC, PlayStation, Xbox), Cloud Flight 2 (Xbox), and supported Cloud III S / Cloud Flight 2 setups using a HyperX Three-In-One (TIO) receiver.
* The **Cloud Stinger Core PlayStation** implementation supports `03F0:0A93` (`MI_03&Col03`) with receiver-specific battery response validation and retries, preserving the behavior of the original `0951:170B` receiver. This variant was tested successfully by [@pvpiv](https://github.com/pvpiv) ([PR #6](https://github.com/davidsantanaalves/HyperBatteryMonitor/pull/6)).
* **Adaptive HID discovery** validates candidate control interfaces using battery responses, remembers working interface preferences, and revalidates them after reconnection. This release also fixes a Windows SetupAPI HID path extraction issue.
* **Windows Bluetooth fallback** reads the battery level on selected models when Windows provides a valid percentage. Working USB/HID reporting takes priority.
* The **updater** adds Stable/Beta channels, contextual *See what's new* release notes, themed dialogs, more responsive Auto Detect, and better control over returning to an older Stable release.
* Installing a downloaded update requires an internet connection. HBM checks the selected channel’s latest eligible GitHub release again and verifies the installer’s version, size and SHA-256 before starting Setup.
* For a **clean installation**, the updater stages a validated installer under the current user's `%TEMP%`, away from the user-data directory, and handles an older cached installer that is still running during cleanup. Normal updates preserve settings and history. A selected clean installation removes them.

Some hardware/firmware combinations and Bluetooth/TIO scenarios still need field validation. Battery percentage for the Cloud Stinger Core PlayStation receiver may be overestimated while charging. For more information, see the [v2.4.0 release notes](Release/ReleaseNotes-v2.4.0.md).

</details>

## Project Status

HBM is under active development. [Version 2.5.2](https://github.com/davidsantanaalves/HyperBatteryMonitor/releases/tag/v2.5.2) is a stable release. See [all releases](https://github.com/davidsantanaalves/HyperBatteryMonitor/releases) for updates and beta builds.

## Technology

HBM uses C#, .NET 10, Windows Forms, Windows APIs, the Windows Registry and Microsoft.Toolkit.Uwp.Notifications. It communicates with supported headsets through Windows HID interfaces.

The project does not distribute third-party proprietary HyperX software or require HyperX NGENUITY to remain open.

## Independent Project

Hyper Battery Monitor is an independent, community-developed utility.

It is **not affiliated with, endorsed by, sponsored by, or officially associated with HyperX or HP Inc.**

HyperX and the respective headset names are trademarks of their respective owners.

## License

This project is licensed under the **MIT License**.

See the [LICENSE](LICENSE) file for the complete license text.

## Author

**David Santana (Dave Santana)**

Independent developer.

## Support the Project

☕ [Buy Me a Coffee](https://buymeacoffee.com/davesantana)

## Contributing

Suggestions, bug reports, and contributions are welcome.

[Open an issue](https://github.com/davidsantanaalves/HyperBatteryMonitor/issues) for a bug or feature request. For security concerns, follow the [private reporting instructions](SECURITY.md#reporting-a-vulnerability).

## Disclaimer

This software is provided "as is", without warranty of any kind.

The developer is not responsible for any damage, data loss, hardware issues, or other consequences resulting from the use of this software.

Use the application at your own discretion.

## Special Thanks

- auto94 — for making the HyperX-Cloud-2-Battery-Monitor project available to the community. It served as a historical reference during earlier development of HyperX Battery Monitor. The applicable historical provenance and license notice are preserved in [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) and the project history.

- minoga11 — for active participation in testing and for suggesting new improvements.

- sladkOy — for the suggestion and help with the Ukrainian translation.

- [@pvpiv](https://github.com/pvpiv) — for [PR #6](https://github.com/davidsantanaalves/HyperBatteryMonitor/pull/6), including identification of the Cloud Stinger Core Wireless PlayStation receiver, HID descriptors, 52 battery-query diagnostic samples, response/retry findings, and real-hardware confirmation of detection and reconnection. The contribution was incorporated locally without merging the PR.

- Buda1973 — for helping identify the Cloud III S Wireless receiver and its HID descriptors, as well as validating device detection and reconnection on real hardware.

- Ordinary_Raise_59 — for helping identify the Cloud Stinger 3 Wireless receiver and its HID descriptors, as well as validating device detection and reconnection on real hardware.

- [@shapkees](https://github.com/shapkees) — for the Cloud Stinger Core Wireless DTS implementation, hardware testing, microphone event captures and regression tests in [PR #16](https://github.com/davidsantanaalves/HyperBatteryMonitor/pull/16).

Thank you to everyone who has tested HBM, reported problems and suggested improvements.

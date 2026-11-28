# Hyper Battery Monitor v2.5.0

This Stable release adds event-driven monitoring and device controls for supported headsets, a clearer tray and Settings experience, and improved Windows installation and updates.

## New features

- Event-driven headset status, selectable monitoring modes, Auto Power-Off controls on compatible devices, and optional local diagnostics.

## Headset compatibility

- Added battery monitoring and passive boom-microphone mute events for the **Cloud Stinger Core Wireless DTS** receiver (03F0:0A8E). It appears under **Cloud Stinger Core Wireless + 7.1** in the device selector.
- Thanks to [@shapkees](https://github.com/shapkees) for the DTS implementation, hardware validation, event captures, and regression tests in [PR #16](https://github.com/davidsantanaalves/HyperBatteryMonitor/pull/16).

## Monitoring and device settings

- Compatible headsets can receive status updates from device events. **Listen-only** skips scheduled battery polling while a supported listener is healthy. Initial and recovery queries and supported on-demand reads still occur.
- Listen-only is the default for the original **Cloud III Wireless** receiver (03F0:05B7). **Polling** remains available for that receiver and is the default for other eligible models.
- Selecting a headset in Settings previews its battery percentage, estimated remaining time where enough history exists, and verified Auto Power-Off setting where supported. The preview works before applying the device selection.
- On compatible headsets, **Device Settings** offers **Never**, **10 minutes**, **20 minutes**, and **30 minutes** for Auto Power-Off. Only **Save** in Device Settings writes the setting, and the device must confirm the change. **Apply** and **OK** in the main Settings window leave the hardware value untouched.

## Resolved issues

- Addressed the reported Cloud III Wireless Auto Power-Off behavior by introducing Listen-only monitoring, an alternative that removes scheduled battery polling during healthy supported HID sessions. Listen-only is the default monitoring mode for the original Cloud III Wireless receiver. [GitHub Issue #13](https://github.com/davidsantanaalves/HyperBatteryMonitor/issues/13)

## Diagnostics and privacy

- **Settings → About → Diagnostics** offers optional local logging for significant errors and time-limited detailed capture with explicit consent.
- HBM stores the logs locally and does not upload them. Detailed reports and device paths can contain identifiers. Review the logs before sharing them.

## System tray and interface improvements

- The Settings sidebar and tray popup show the applicable battery, estimated runtime, microphone, Auto Power-Off, and monitoring information. When a selected headset is disconnected, the native tooltip shows its model, connection state, and selected monitoring mode.
- Device Settings and Diagnostics handle high-DPI text and layout more reliably. The Custom Dynamic Icon renders at the current taskbar scale. The tray menu has updated **Settings** and **Exit** controls, and the Settings window can confirm before exiting.
- Updated labels, controls, and diagnostics messages across all 11 existing languages.

## Installer and update improvements

- Setup offers installation for the current user or for all users. It detects the previous installation scope and location and avoids cleaning up a separate installation when the two scopes point to different folders.
- The GitHub updater launches Setup in the current user context. Windows requests administrator approval when Setup needs it for an all-users installation. The redesigned **About** page shows update status, available actions, and release notes.
- Setup uses a new HBM icon, welcome panel, and wizard header.

## Hardware limitations

- Listen-only and other device capabilities depend on the headset model, receiver, firmware, and transport. If firmware stops emitting events, displayed state can become stale. Bluetooth battery fallback and TIO receivers retain their existing capability limits.
- On DTS, microphone state remains unknown until the first boom event after startup, reconnect, or listener recovery. Configurable Auto Power-Off is unavailable on DTS. Charging and voltage calibration have limited hardware validation.
- Clean Installation is opt-in. The full flow initiated from the GitHub updater remains unverified.

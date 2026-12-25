using HyperXBatteryTray.Diagnostics;

namespace HyperXBatteryTray.Devices;

public sealed class Cloud3WirelessDevice : Cloud66Device
{
    internal new static readonly HyperXDeviceDefinition Definition = new()
    {
        Name = "HyperX Cloud III Wireless",
        VendorId = 0x03F0,
        ProductId = 0x05B7,
        InterfacePattern = "VID_03F0&PID_05B7&MI_03&Col01",
        BatteryCommandBytes = new byte[] { ProtocolReportId, BatteryResponseSelector },
        BatteryByteIndex = 4,
        SupportsMicrophoneMuteMonitoring = true,
        SupportsChargingMonitoring = true,
        NominalBatteryLifeHours = 120
    };

    public Cloud3WirelessDevice() : base(Definition) { }

    public override bool SupportsEventDrivenBattery => true;

    protected override void ProcessInputReport(byte[] report)
    {
        if (report.Length < 2 || report[0] != ProtocolReportId)
            return;

        byte selector = report[1];
        if ((selector is 0x0A or 0x0B or 0x0C or 0x0D || (ListenOnlyMonitoring && selector == 0x0F)) &&
            BetaDiagnostics.IsDetailedCaptureActive)
        {
            // Protocol metadata only; never write arbitrary HID payloads or paths.
            BetaDiagnostics.Write("HID.UnsolicitedReport", new
            {
                Model = Name, Selector = selector.ToString("X2"),
                Byte2 = report.Length > 2 ? (int)report[2] : -1,
                Byte3 = report.Length > 3 ? (int)report[3] : -1,
                Byte4 = report.Length > 4 ? (int)report[4] : -1
            });
        }

        if ((selector == 0x0B || (ListenOnlyMonitoring && selector == 0x0F)) &&
            report.Length >= 3 && report[2] is 0 or 1)
        {
            bool connected = report[2] == 1;
            if (BetaDiagnostics.IsDetailedCaptureActive)
                BetaDiagnostics.Write("HID.ConnectionNotification",
                    new { Model = Name, Connected = connected, Selector = $"66:{selector:X2}" });
            if (ListenOnlyMonitoring && !connected)
                ReportPassiveDisconnect();
            else
                ReportPhysicalConnection(connected);
            return;
        }

        base.ProcessInputReport(report);
    }
}

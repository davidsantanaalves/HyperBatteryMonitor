namespace HyperXBatteryTray.Devices;

public sealed class Cloud3WirelessAlternateReceiverDevice : Cloud66Device
{
    internal new static readonly HyperXDeviceDefinition Definition = new()
    {
        Name = "HyperX Cloud III (Receiver 0FCC)",
        VendorId = 0x03F0,
        ProductId = 0x0FCC,
        InterfacePattern = "VID_03F0&PID_0FCC",
        BatteryCommandBytes = new byte[] { ProtocolReportId, BatteryResponseSelector },
        BatteryByteIndex = 4,
        SupportsMicrophoneMuteMonitoring = true,
        SupportsChargingMonitoring = true,
        NominalBatteryLifeHours = 120
    };

    public Cloud3WirelessAlternateReceiverDevice() : base(Definition) { }
}

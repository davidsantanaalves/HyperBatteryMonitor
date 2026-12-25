namespace HyperXBatteryTray.Devices;

public sealed class HyperXDeviceDefinition
{
    public required string Name { get; init; }

    public required ushort VendorId { get; init; }

    public required ushort ProductId { get; init; }

    public required string InterfacePattern { get; init; }

    public IReadOnlyList<string> AlternateInterfacePatterns { get; init; } = Array.Empty<string>();

    // Set only when a documented HID control collection's Usage Page/Usage is known.
    // Without a descriptor gate only a unique matching path can be used.
    public ushort? ControlUsagePage { get; init; }
    public ushort? ControlUsage { get; init; }


    public required byte[] BatteryCommandBytes { get; init; }

    public required int BatteryByteIndex { get; init; }

    public bool SupportsMicrophoneMuteMonitoring { get; init; }

    public bool SupportsChargingMonitoring { get; init; }

    public bool RequiresDedicatedDongle { get; init; }

    public double? NominalBatteryLifeHours { get; init; }

    public bool Matches(string devicePath)
    {
        if (devicePath.Contains(InterfacePattern, StringComparison.OrdinalIgnoreCase)) return true;
        for (int i = 0; i < AlternateInterfacePatterns.Count; i++)
        {
            string pattern = AlternateInterfacePatterns[i];
            if (!string.IsNullOrWhiteSpace(pattern) &&
                devicePath.Contains(pattern, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }
}

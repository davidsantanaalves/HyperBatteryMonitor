namespace HyperXBatteryTray.Settings;

public sealed class BatteryHistoryData
{
    public const int CurrentVersion = 2;

    internal FileRevision? Revision { get; set; }
    internal string? MissingPath { get; set; }

    public int Version { get; set; }

    public Dictionary<string, List<BatteryDischargeSample>> Devices { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);

    public static BatteryHistoryData CreateCurrent() =>
        new()
        {
            Version = CurrentVersion
        };
}

public sealed class BatteryDischargeSample
{
    public int DropPercent { get; set; }

    public double ElapsedSeconds { get; set; }
}

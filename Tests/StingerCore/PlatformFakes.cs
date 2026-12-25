using HyperXBatteryTray.Devices;

namespace HyperXBatteryTray.Hid
{
    // Scripted HID boundary; no hardware, registry, or OS device discovery.
    public sealed class HidConnection : IDisposable
    {
        public static Func<int, byte[]?> BatteryReply = _ => BatteryPacket();
        public static Func<string, Stream?> OpenMicrophone = _ => null;
        internal static PacketStream? Input;
        private PacketStream? _input;
        public static Action<byte[]>? Output;
        public static int Scans;
        public static int MicrophoneOpens;
        public static int BatteryReads;
        public static int ConnectionReads;
        public static Func<HyperXDeviceDefinition, bool> Present = _ => true;
        public static readonly List<byte[]> Commands = new();
        private bool _batteryRequest;
        private int _attempt;
        public string? DevicePath { get; private set; }

        public static void Reset()
        {
            BatteryReply = _ => BatteryPacket();
            OpenMicrophone = _ => null;
            Scans = MicrophoneOpens = BatteryReads = ConnectionReads = 0;
            Commands.Clear();
            Input = null;
            Output = null;
            Present = _ => true;
        }

        public static byte[] BatteryPacket(byte charge = 3, short millivolts = 3960)
        {
            byte[] packet = new byte[64];
            packet[0] = 0xFF; packet[1] = 0x12; packet[2] = 0x05;
            packet[9] = charge;
            System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(packet.AsSpan(11), millivolts);
            return packet;
        }

        public static string FindDevice(HyperXDeviceDefinition definition) => definition.InterfacePattern;
        public bool Open(string path, bool continuousReader = false) { DevicePath = path; _input = Input; return true; }
        public void Close() => DevicePath = null;
        public void Dispose() => Close();
        public void SetFeatureReport(byte[] command)
        {
            Commands.Add(command.ToArray());
            _batteryRequest = command[5] == 0x0C;
            _attempt = 0;
        }
        public byte[]? GetFeatureReport(byte id)
        {
            if (id != 0xFF) throw new InvalidOperationException("Unexpected feature ID");
            if (_batteryRequest) { BatteryReads++; return BatteryReply(++_attempt); }
            ConnectionReads++;
            byte[] packet = new byte[64]; packet[11] = 1; return packet;
        }
        public static Stream? OpenSiblingInputStream(string path, string pattern, ushort page, ushort usage, ushort length)
        {
            if (!path.Contains("VID_03F0&PID_0A8E") || pattern != "VID_03F0&PID_0A8E&MI_03&Col02" ||
                page != 0xFFC0 || usage != 1 || length != 2)
                throw new InvalidOperationException("Wrong microphone endpoint");
            Interlocked.Increment(ref MicrophoneOpens);
            return OpenMicrophone(path);
        }
        public sealed record EndpointCandidate(string Path, string Collection);
        public static IReadOnlyList<string> EnumerateDevicePaths() => [(++Scans).ToString()];
        public static IReadOnlyList<EndpointCandidate> EnumerateControlEndpoints(
            HyperXDeviceDefinition definition, IReadOnlyList<string> snapshot) =>
            Present(definition) ? new[] { new EndpointCandidate(definition.InterfacePattern, "Col03") } : [];
        public void Write(byte[] command) =>
            (Output ?? throw new InvalidOperationException("Unexpected output report"))(command);
        public void WriteConfigurationReport(byte[] command) => Write(command);
        public async Task<byte[]?> ReadAsync(CancellationToken token)
        {
            byte[] bytes = new byte[64];
            int count = await (_input ?? throw new InvalidOperationException()).ReadAsync(bytes, token);
            return count == 0 ? null : bytes[..count];
        }
    }

    internal static class HidEndpointPreferenceStore
    {
        public static string? Get(string model, ushort vendor, ushort product) => null;
        public static void Remember(string model, ushort vendor, ushort product, string collection) { }
    }
}

namespace HyperXBatteryTray.Diagnostics
{
    internal static class BetaDiagnostics
    {
        public static bool IsDetailedCaptureActive => false;
        public static void Write(string name, object value) { }
        public static void WriteError(string name, Exception error) { }
    }
}

namespace HyperXBatteryTray
{
    internal static class AppReleaseInfo { public static bool IsBeta => true; }
}

namespace HyperXBatteryTray.Settings
{
    // Compile-time settings boundary for the cross-platform driver runner.
    // The Windows audit checks these names/values against the production enum.
    public enum DeviceMonitoringMode { Polling, ListenOnly }
}

namespace HyperXBatteryTray.Devices
{
    internal static class BluetoothBatteryProbe
    {
        public static Func<CancellationToken, Task<int?>> Read = _ => Task.FromResult<int?>(null);
        public static Task<int?> ReadBatteryAsync(string model, CancellationToken token) => Read(token);
    }
}

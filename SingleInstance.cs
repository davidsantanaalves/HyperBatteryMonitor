using System.Runtime.InteropServices;

namespace HyperXBatteryTray;

/// <summary>
/// One HBM per Windows session, shared by the Setup, Store and portable editions.
/// Setup and the updater keep detecting HBM through ApplicationRuntime.MutexName.
/// </summary>
internal sealed class SingleInstance : IDisposable
{
    private readonly EventWaitHandle signal;
    private readonly ManualResetEvent stop = new(false);
    private Thread? listener;

    private SingleInstance(EventWaitHandle signal) => this.signal = signal;

    /// <summary>
    /// Returns false when another instance was asked to show itself and this process must exit.
    /// A true result without an instance means that ownership is unknown: InstallationGate decides.
    /// </summary>
    internal static bool TryStart(string name, out SingleInstance? instance)
    {
        instance = null;
        try
        {
            // Creation is atomic, so simultaneous launches cannot both become the first instance.
            var signal = new EventWaitHandle(false, EventResetMode.AutoReset, name, out bool first);
            if (first)
            {
                instance = new SingleInstance(signal);
                return true;
            }
            using (signal)
            {
                AllowSetForegroundWindow(-1); // The user's launch lets the running instance come forward.
                signal.Set();
            }
            return false;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or WaitHandleCannotBeOpenedException)
        {
            // For example, the other instance is elevated.
            return true;
        }
    }

    /// <summary>Runs on a background thread, including for a launch that came before this call.</summary>
    internal void Listen(Action activated)
    {
        listener = new Thread(() =>
        {
            while (WaitHandle.WaitAny([stop, signal]) == 1) activated();
        }) { IsBackground = true, Name = "HBM launches" };
        listener.Start();
    }

    // Ends the wait first: a pending wait would keep the name alive after Dispose. Callbacks must not block.
    public void Dispose()
    {
        if (listener != null)
        {
            stop.Set();
            listener.Join();
            listener = null;
        }
        stop.Dispose();
        signal.Dispose();
    }

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int processId);
}

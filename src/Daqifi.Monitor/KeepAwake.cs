using System.Runtime.InteropServices;

namespace Daqifi.Monitor;

/// <summary>
/// Keeps a Windows computer from going to sleep by itself, as long as the monitor has work. The display may turn off.
/// A Mac gets this from the script that starts the monitor.
/// </summary>
public class KeepAwake : IDisposable
{
    private const int SystemRequired = 1;
    private const uint SimpleText = 1;

    private readonly nint _request;
    private bool _isOn;

    public KeepAwake()
    {
        if (OperatingSystem.IsWindows())
        {
            var reason = new Reason { Flags = SimpleText, Text = "DAQiFi Monitor collects a recording." };
            _request = PowerCreateRequest(ref reason);
        }
    }

    private bool CanWork => _request is not 0 and not -1;

    public virtual void Set(bool isOn)
    {
        if (CanWork && isOn != _isOn && (isOn ? PowerSetRequest(_request, SystemRequired) : PowerClearRequest(_request, SystemRequired)))
        {
            _isOn = isOn;
        }
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
        if (CanWork)
        {
            CloseHandle(_request);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Reason
    {
        public uint Version;
        public uint Flags;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string Text;

        // The other form of this structure is longer, and Windows may read all of it.
        private readonly nint _unused1;
        private readonly nint _unused2;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint PowerCreateRequest(ref Reason reason);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PowerSetRequest(nint request, int type);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PowerClearRequest(nint request, int type);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint handle);
}

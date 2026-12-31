using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace Daqifi.Monitor;

/// <summary>
/// The time since the computer started. Unlike its clock, nobody can set it, and it goes on while the computer sleeps.
/// Two of them compare only within one <paramref name="Start"/> of the computer.
/// </summary>
/// <param name="Start">Another text after each start of the computer.</param>
public sealed record RunTime(string Start, TimeSpan Passed)
{
    private static readonly Lazy<string> _windowsStart = new(ReadWindowsStart);

    /// <summary>Null when the computer does not tell it.</summary>
    public static RunTime? Read()
    {
        try
        {
            if (OperatingSystem.IsMacOS())
            {
                var name = new byte[64];
                var length = (nuint)name.Length;
                return sysctlbyname("kern.bootsessionuuid", name, ref length, 0, 0) == 0 && length > 1
                    ? new(Encoding.ASCII.GetString(name, 0, (int)length).TrimEnd('\0'), TimeSpan.FromMicroseconds(clock_gettime_nsec_np(MacMonotonicRaw) / 1000))
                    : null;
            }

            if (OperatingSystem.IsLinux() && Environment.Is64BitProcess)
            {
                return clock_gettime(LinuxBootTime, out var time) == 0
                    ? new(File.ReadAllText("/proc/sys/kernel/random/boot_id").Trim(), TimeSpan.FromSeconds(time.Seconds) + TimeSpan.FromMicroseconds(time.Nanoseconds / 1000))
                    : null;
            }

            return OperatingSystem.IsWindows() ? new(_windowsStart.Value, TimeSpan.FromMilliseconds((long)GetTickCount64())) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    /// <summary>
    /// Windows has no documented name for a start. A volatile key of the registry lives in memory only, so the name in it
    /// ends with the start of the computer, or with the login of the user. Without it, the name ends with this program.
    /// </summary>
    private static string ReadWindowsStart()
    {
        var name = Guid.NewGuid().ToString();
        if (OperatingSystem.IsWindows())
        {
            try
            {
                using var key = Registry.CurrentUser.CreateSubKey(@"Software\DAQiFi Monitor\This start", writable: true, RegistryOptions.Volatile);
                if (key.GetValue("Name") is string known)
                {
                    return known;
                }

                key.SetValue("Name", name);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                // As above.
            }
        }

        return name;
    }

    private const int LinuxBootTime = 7;
    private const int MacMonotonicRaw = 4;

    [StructLayout(LayoutKind.Sequential)]
    private struct TimeSpec
    {
        public long Seconds;
        public long Nanoseconds;
    }

    [DllImport("libc")]
    private static extern int clock_gettime(int clock, out TimeSpec time);

    [DllImport("libSystem.dylib")]
    private static extern ulong clock_gettime_nsec_np(int clock);

    [DllImport("libSystem.dylib")]
    private static extern int sysctlbyname([MarshalAs(UnmanagedType.LPStr)] string name, byte[] value, ref nuint length, nint newValue, nuint newLength);

    [DllImport("kernel32.dll")]
    private static extern ulong GetTickCount64();
}

/// <summary>A moment by the clock of the computer, which can be wrong, and by the time since its start.</summary>
public sealed record Moment(DateTimeOffset At, RunTime? Run)
{
    /// <summary>
    /// How long ago an earlier moment was, or null when that is not certain. The longer of both times: a virtual
    /// computer can stand still, and then only its clock is corrected.
    /// </summary>
    public (TimeSpan Least, TimeSpan Most)? Since(Moment earlier) =>
        Run is { } now && earlier.Run is { } then && now.Start == then.Start && now.Passed >= then.Passed
            ? (now.Passed - then.Passed, TimeSpan.FromTicks(Math.Max((now.Passed - then.Passed).Ticks, (At - earlier.At).Ticks)))
            : null;
}

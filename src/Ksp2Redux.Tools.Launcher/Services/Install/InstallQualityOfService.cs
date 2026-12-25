using System.ComponentModel;
using System.Runtime.InteropServices;
using Ksp2Redux.Tools.Launcher.Services.Infrastructure;

namespace Ksp2Redux.Tools.Launcher.Services.Install;

/// <summary>Requests Windows High QoS for the process while an install or its committed cleanup is active.</summary>
public sealed class InstallQualityOfService : IDisposable
{
    private const int ProcessPowerThrottling = 4;
    private const uint CurrentVersion = 1;
    private const uint ExecutionSpeed = 1;
    private const uint StateSize = 3 * sizeof(uint);

    private static readonly Lock Gate = new();
    private static PowerThrottlingState _previous;
    private static int _leases;

    private readonly ILogService? _log;
    private bool _disposed;

    private InstallQualityOfService(ILogService? log) => _log = log;

    /// <summary>Keep the requesting process in High QoS until the last install scope ends.</summary>
    public static InstallQualityOfService? Acquire(ILogService? log)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return null;

        try
        {
            lock (Gate)
            {
                if (_leases == 0)
                {
                    _previous = ReadPolicy();
                    var high = _previous;
                    high.ControlMask |= ExecutionSpeed;
                    high.StateMask &= ~ExecutionSpeed;
                    WritePolicy(high);
                }
                ++_leases;
                return new InstallQualityOfService(log);
            }
        }
        catch (Exception error) when (error is Win32Exception or EntryPointNotFoundException or DllNotFoundException)
        {
            log?.Warn($"Could not request Windows High QoS for installation. {error.Message}");
            return null;
        }
    }

    internal static InstallQualityOfService? Retain(ILogService log)
    {
        lock (Gate)
        {
            if (_leases == 0)
                return null;
            ++_leases;
            return new InstallQualityOfService(log);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        try
        {
            lock (Gate)
            {
                if (_disposed)
                    return;
                _disposed = true;
                if (--_leases != 0)
                    return;

                var current = ReadPolicy();
                // Leave a newer execution-speed override and unrelated throttling settings alone.
                if ((current.ControlMask & ExecutionSpeed) == 0 || (current.StateMask & ExecutionSpeed) != 0)
                    return;
                current.ControlMask = (current.ControlMask & ~ExecutionSpeed) | (_previous.ControlMask & ExecutionSpeed);
                current.StateMask = (current.StateMask & ~ExecutionSpeed) | (_previous.StateMask & ExecutionSpeed);
                WritePolicy(current);
            }
        }
        catch (Exception error) when (error is Win32Exception or EntryPointNotFoundException or DllNotFoundException)
        {
            _log?.Warn($"Could not restore the previous Windows execution-speed policy. {error.Message}");
        }
    }

    private static PowerThrottlingState ReadPolicy()
    {
        var policy = new PowerThrottlingState { Version = CurrentVersion };
        if (!GetProcessInformation(GetCurrentProcess(), ProcessPowerThrottling, ref policy, StateSize))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        return policy;
    }

    private static void WritePolicy(PowerThrottlingState policy)
    {
        if (!SetProcessInformation(GetCurrentProcess(), ProcessPowerThrottling, in policy, StateSize))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PowerThrottlingState
    {
        internal uint Version;
        internal uint ControlMask;
        internal uint StateMask;
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern safe nint GetCurrentProcess();

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern safe bool GetProcessInformation(nint process, int informationClass,
        ref PowerThrottlingState information, uint informationSize);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern safe bool SetProcessInformation(nint process, int informationClass,
        in PowerThrottlingState information, uint informationSize);
}

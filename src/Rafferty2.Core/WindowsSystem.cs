using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace Rafferty2.Core;

public enum ServiceStatus { Missing, Stopped, StartPending, StopPending, Running, ContinuePending, PausePending, Paused }

/// <summary>Thin Win32 helpers: elevation, services, console commands.</summary>
public static partial class WindowsSystem
{
    [StructLayout(LayoutKind.Sequential)]
    private struct PowerThrottling { public uint Version, ControlMask, StateMask; }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetProcessInformation(nint process, int kind, ref PowerThrottling information, int size);

    [LibraryImport("shell32.dll")]
    private static partial int SHQueryUserNotificationState(out int state);

    /// <summary>Raises a process above ordinary programs and keeps Windows from slowing it down as a background one.</summary>
    public static void KeepResponsive(Process process)
    {
        try
        {
            process.PriorityClass = ProcessPriorityClass.High;
            // Version 1; "execution speed" and "ignore timer resolution" are taken under control and turned off.
            var state = new PowerThrottling { Version = 1, ControlMask = 1 | 4, StateMask = 0 };
            SetProcessInformation(process.Handle, 4, ref state, Marshal.SizeOf<PowerThrottling>());
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { }
    }

    /// <summary>A game, a film or a presentation fills the screen, so nothing heavy should be started now.</summary>
    public static bool IsFullScreenBusy() => SHQueryUserNotificationState(out var state) == 0 && state is 2 or 3 or 4;

    public static bool IsAdministrator()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    public static ServiceStatus QueryService(string name)
    {
        var manager = OpenSCManagerW(null, null, 0x0001 /* CONNECT */);
        if (manager == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            var service = OpenServiceW(manager, name, 0x0004 /* QUERY_STATUS */);
            if (service == 0) return ServiceStatus.Missing;
            try
            {
                return QueryServiceStatus(service, out var status) ? (ServiceStatus)status.CurrentState : ServiceStatus.Missing;
            }
            finally
            {
                CloseServiceHandle(service);
            }
        }
        finally
        {
            CloseServiceHandle(manager);
        }
    }

    public static bool StopService(string name)
    {
        var manager = OpenSCManagerW(null, null, 0x0001);
        if (manager == 0) return false;
        try
        {
            var service = OpenServiceW(manager, name, 0x0020 /* STOP */ | 0x0004);
            if (service == 0) return false;
            try
            {
                return ControlService(service, 1 /* STOP */, out _);
            }
            finally
            {
                CloseServiceHandle(service);
            }
        }
        finally
        {
            CloseServiceHandle(manager);
        }
    }

    /// <summary>Runs a console tool with invariant output and returns stdout.</summary>
    public static async Task<(int ExitCode, string Output)> RunAsync(string file, string arguments, CancellationToken token = default)
    {
        var info = new ProcessStartInfo(file, arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using var process = Process.Start(info) ?? throw new InvalidOperationException(L.T($"Не удалось запустить {file}.", $"Couldn’t start {file}."));
        var output = process.StandardOutput.ReadToEndAsync(token);
        var error = process.StandardError.ReadToEndAsync(token);
        await process.WaitForExitAsync(token).ConfigureAwait(false);
        return (process.ExitCode, (await output.ConfigureAwait(false)) + (await error.ConfigureAwait(false)));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatusRecord
    {
        public uint ServiceType;
        public uint CurrentState;
        public uint ControlsAccepted;
        public uint Win32ExitCode;
        public uint ServiceSpecificExitCode;
        public uint CheckPoint;
        public uint WaitHint;
    }

    [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint OpenSCManagerW(string? machine, string? database, uint access);

    [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint OpenServiceW(nint manager, string name, uint access);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool QueryServiceStatus(nint service, out ServiceStatusRecord status);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ControlService(nint service, uint control, out ServiceStatusRecord status);

    [LibraryImport("advapi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseServiceHandle(nint handle);
}

using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace RateTray.E2E;

/// <summary>
/// What an installer does to a running RateTray: the Restart Manager asks it to close and
/// falls back to WM_CLOSE. RateTray stays running, so its icon windows must survive that.
/// </summary>
[Collection("app")]
public class RestartManagerTests
{
    private const int ErrorFailShutdown = 351;

    [DesktopFact]
    public void Icon_windows_survive_a_restart_manager_shutdown_request()
    {
        var host = Path.Combine(AppContext.BaseDirectory, "TrayIconHost.exe");
        var process = Process.Start(new ProcessStartInfo(host) { UseShellExecute = false })
                      ?? throw new InvalidOperationException("could not start the tray icon host");
        try
        {
            var windows = WaitForIconWindows(process.Id, TimeSpan.FromSeconds(30));

            // Blocks until the Restart Manager gives up on the process, about 30 s.
            Assert.Equal(ErrorFailShutdown, Shutdown(host));

            Assert.False(process.HasExited);
            Assert.All(windows, handle => Assert.True(IsWindow(handle)));
        }
        finally
        {
            AppHarness.Kill(process);
        }
    }

    private static List<IntPtr> WaitForIconWindows(int processId, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var found = new List<IntPtr>();
            EnumWindows((handle, _) =>
            {
                GetWindowThreadProcessId(handle, out var owner);
                var name = new StringBuilder(256);
                if (owner == processId && GetClassName(handle, name, name.Capacity) > 0 &&
                    name.ToString().StartsWith("WindowsForms", StringComparison.Ordinal))
                    found.Add(handle);
                return true;
            }, IntPtr.Zero);

            if (found.Count > 0) return found;
            Thread.Sleep(200);
        }

        throw new TimeoutException("the tray icon host created no window");
    }

    /// <summary>Asks the Restart Manager to shut down whatever has <paramref name="file"/> loaded.</summary>
    private static int Shutdown(string file)
    {
        var key = new StringBuilder(64);
        var result = RmStartSession(out var session, 0, key);
        if (result != 0) throw new InvalidOperationException($"RmStartSession failed with {result}");
        try
        {
            result = RmRegisterResources(session, 1, [file], 0, IntPtr.Zero, 0, null);
            return result != 0 ? throw new InvalidOperationException($"RmRegisterResources failed with {result}")
                               : RmShutdown(session, 0, IntPtr.Zero);
        }
        finally
        {
            RmEndSession(session);
        }
    }

    private delegate bool EnumWindowsProc(IntPtr handle, IntPtr param);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr param);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr handle, out int processId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr handle, StringBuilder name, int count);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(IntPtr handle);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmStartSession(out uint session, int flags, StringBuilder key);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmRegisterResources(uint session, uint files, string[] fileNames,
        uint applications, IntPtr processes, uint services, string[]? serviceNames);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmShutdown(uint session, int flags, IntPtr callback);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmEndSession(uint session);
}

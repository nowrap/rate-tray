using RateTray.Ui;

namespace TrayIconHost;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        using var icon = new TrayIcon(TrayIcon.GuidFor("e2e.tray-icon-host"), "RateTray E2E", nativeTooltip: false);
        Application.Run();
    }
}

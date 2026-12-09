using System.Runtime.InteropServices;
using RateTray.Ui;

namespace RateTray.Tests;

/// <summary>The per-icon GUID that gives each tray icon its own persistent Windows identity.</summary>
public class TrayIconTests
{
    [Fact]
    public void The_same_id_always_maps_to_the_same_guid()
    {
        // Stability across runs is the whole point — Windows keys the settings entry on it.
        Assert.Equal(TrayIcon.GuidFor("claude.session"), TrayIcon.GuidFor("claude.session"));
    }

    [Fact]
    public void Different_ids_map_to_different_guids()
    {
        Assert.NotEqual(TrayIcon.GuidFor("claude.session"), TrayIcon.GuidFor("codex.primary"));
    }

    [Fact]
    public void The_guid_is_never_empty()
    {
        Assert.NotEqual(Guid.Empty, TrayIcon.GuidFor("claude.weekly_scoped.fable"));
    }

    [Fact]
    public void WM_CLOSE_does_not_destroy_the_icon_window()
    {
        // An installer's Restart Manager falls back to WM_CLOSE; destroying the window made the
        // shell drop the icon while the process kept running.
        using var icon = new TrayIcon(TrayIcon.GuidFor("test.close"), "test", nativeTooltip: false);
        var handle = icon.WindowHandle;

        SendMessage(handle, 0x0010, IntPtr.Zero, IntPtr.Zero);

        Assert.True(IsWindow(handle));
    }

    [Fact]
    public void Dispose_still_destroys_the_icon_window()
    {
        var icon = new TrayIcon(TrayIcon.GuidFor("test.dispose"), "test", nativeTooltip: false);
        var handle = icon.WindowHandle;

        icon.Dispose();

        Assert.False(IsWindow(handle));
    }

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(IntPtr hWnd);
}

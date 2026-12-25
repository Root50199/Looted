using System.Windows;
using Forms = System.Windows.Forms;

namespace Companion;

internal sealed class TrayController : IDisposable
{
    private readonly Window window;
    private readonly Forms.NotifyIcon icon;
    private readonly System.Drawing.Icon image;
    private WindowState restoreState;
    private bool restoring;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool IsIconic(nint hwnd);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool ShowWindow(nint hwnd, int command);

    internal TrayController(Window window, string name)
    {
        this.window = window;
        restoreState = window.WindowState == WindowState.Maximized ? WindowState.Maximized : WindowState.Normal;
        image = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!)
            ?? throw new InvalidOperationException("The application icon is unavailable.");
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Open", null, (_, _) => Restore());
        menu.Items.Add("Exit", null, (_, _) => { Restore(); window.Close(); });
        icon = new Forms.NotifyIcon { Icon = image, Text = name, ContextMenuStrip = menu };
        icon.DoubleClick += (_, _) => Restore();
        window.StateChanged += StateChanged;
        window.Closed += (_, _) => Dispose();
    }

    private void StateChanged(object? sender, EventArgs e)
    {
        if (restoring) return;
        if (window.WindowState == WindowState.Minimized)
        {
            icon.Visible = true;
            window.Hide();
        }
        else
        {
            restoreState = window.WindowState;
            icon.Visible = false;
        }
    }

    internal WindowState RestoreState => restoreState;

    internal void Restore()
    {
        if (restoring) return;
        restoring = true;
        try
        {
            var target = restoreState;
            if (!window.IsVisible)
            {
                window.ShowActivated = true;
                window.Show();
            }
            // A hidden WPF window can report Normal while its HWND is still minimized.
            var handle = new System.Windows.Interop.WindowInteropHelper(window).Handle;
            if (IsIconic(handle)) ShowWindow(handle, 9); // SW_RESTORE
            if (window.WindowState != target) window.WindowState = target;
            icon.Visible = false;
        }
        finally { restoring = false; }
        if (window.Activate()) return;

        // Raise the window for a tray click even when Windows declines keyboard focus.
        bool topmost = window.Topmost;
        window.SetCurrentValue(Window.TopmostProperty, true);
        window.SetCurrentValue(Window.TopmostProperty, topmost);
    }

    public void Dispose()
    {
        window.StateChanged -= StateChanged;
        icon.Visible = false;
        icon.ContextMenuStrip?.Dispose();
        icon.Dispose();
        image.Dispose();
    }
}

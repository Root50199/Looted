using System.Windows;
using Forms = System.Windows.Forms;

namespace Companion;

internal sealed class TrayController : IDisposable
{
    private readonly Window window;
    private readonly Forms.NotifyIcon icon;
    private readonly System.Drawing.Icon image;
    private WindowState restoreState;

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
        if (window.WindowState == WindowState.Minimized) window.WindowState = restoreState;
        if (!window.IsVisible)
        {
            window.ShowActivated = true;
            window.Show();
        }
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

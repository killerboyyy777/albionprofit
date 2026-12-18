using System.Drawing;
using System.Windows.Forms;

namespace AlbionProfit.App.Services;

/// <summary>Minimal tray icon for minimized startup. No desktop notifications.</summary>
public sealed class TrayService : IDisposable
{
    private readonly NotifyIcon _icon;

    public TrayService(Action show, Action exit)
    {
        var menu = new ContextMenuStrip();
        menu.Items.Add("Show AlbionProfit", null, (_, _) => show());
        menu.Items.Add("Exit", null, (_, _) => exit());
        _icon = new NotifyIcon
        {
            Icon = SystemIcons.Application,
            Text = "AlbionProfit",
            ContextMenuStrip = menu,
            Visible = true
        };
        _icon.DoubleClick += (_, _) => show();
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
    }
}

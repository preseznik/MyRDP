using Microsoft.Win32;
using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace MyRDP;

internal static class HostTheme
{
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

    internal static void Apply(Form form)
    {
        if (SystemInformation.HighContrast) return;
        try
        {
            if (Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                "AppsUseLightTheme", 1) is not 0) return;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or System.IO.IOException) { return; }
        form.HandleCreated += (_, _) =>
        {
            int dark = 1;
            DwmSetWindowAttribute(form.Handle, 20, ref dark, sizeof(int));
        };
        form.BackColor = Color.FromArgb(32, 32, 32);
        form.ForeColor = Color.WhiteSmoke;
        Style(form);
    }

    private static void Style(Control parent)
    {
        foreach (Control child in parent.Controls)
        {
            if (child.BackColor == SystemColors.Info) continue;
            child.ForeColor = Color.WhiteSmoke;
            if (child is Button button)
            {
                button.FlatStyle = FlatStyle.Flat;
                button.FlatAppearance.BorderColor = Color.DimGray;
                button.BackColor = Color.FromArgb(54, 54, 54);
            }
            else if (child is ListControl) child.BackColor = Color.FromArgb(45, 45, 45);
            Style(child);
        }
    }
}

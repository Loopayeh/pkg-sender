using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace PkgSender.Views;

/// <summary>Small Graphite yes/no dialog. Check Confirmed after ShowDialog.</summary>
public partial class ConfirmDialog : Window
{
    public bool Confirmed { get; private set; }

    public ConfirmDialog(string title, string heading, string message, string confirmLabel = "OK")
    {
        AvaloniaXamlLoader.Load(this);
        Title = title;
        this.FindControl<TextBlock>("HeadingText").Text = heading;
        this.FindControl<TextBlock>("MessageText").Text = message;
        var ok = this.FindControl<Button>("ConfirmButton");
        ok.Content = confirmLabel;
        ok.Click += (_, _) => { Confirmed = true; Close(); };
        this.FindControl<Button>("CancelButton").Click += (_, _) => Close();
    }
}

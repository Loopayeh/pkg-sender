using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace PkgSender.Views;

/// <summary>True = switch to the discovered address.</summary>
public partial class SwitchDialog : Window
{
    public bool Switch { get; private set; }

    public SwitchDialog(string savedIp, string foundIp, string source)
    {
        AvaloniaXamlLoader.Load(this);
        string sourceLabel = source switch
        {
            "beacon" => "receiver beacon",
            "sweep" => "LAN sweep",
            "ps4-rpi" => "PS4 Remote Package Installer",
            "ps4-goldhen" => "PS4 GoldHEN",
            _ => source,
        };
        this.FindControl<TextBlock>("DetailText").Text =
            $"Saved: {savedIp} (not answering)\nFound: {foundIp} ({sourceLabel}).";
        this.FindControl<Button>("KeepButton").Click += (_, _) => Close();
        this.FindControl<Button>("SwitchButton").Click += (_, _) => { Switch = true; Close(); };
    }
}

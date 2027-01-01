using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;

namespace PkgSender;

public class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.MainWindow = new MainWindow();
            // Remove ipc.json on any exit path, not only the window's Closed event.
            desktop.Exit += (_, _) => Program.StopHandoff();
        }
        base.OnFrameworkInitializationCompleted();
    }
}

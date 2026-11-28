using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;

namespace AutoDubber.Desktop;

public partial class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            string? startupFile = desktop.Args?
                .FirstOrDefault(arg => !string.IsNullOrWhiteSpace(arg) && File.Exists(arg));
            desktop.MainWindow = new MainWindow(startupFile);
        }

        base.OnFrameworkInitializationCompleted();
    }
}

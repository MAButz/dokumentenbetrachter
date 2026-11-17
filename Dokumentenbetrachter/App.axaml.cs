using System.IO;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Dokumentenbetrachter.ViewModels;
using Dokumentenbetrachter.Views;

namespace Dokumentenbetrachter;

public partial class App : Application
{
    /// <summary>
    /// The one view model of the app. It is shared so that platform code can hand over
    /// documents ("open with") and so that a re-created Android view keeps its document.
    /// </summary>
    public static MainViewModel ViewModel { get; } = new();

    /// <summary>Printing and sharing; null on platforms without an implementation.</summary>
    public static Services.IPlatformServices? Platform { get; set; }

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
#if DEBUG
        this.AttachDeveloperTools();
#endif
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.MainWindow = new MainWindow
            {
                DataContext = ViewModel
            };

            // "Open with" / command line: the first argument is the file to show.
            if (desktop.Args is [var path, ..] && File.Exists(path))
                _ = ViewModel.OpenAsync(() => Task.FromResult<Stream>(File.OpenRead(path)), Path.GetFileName(path));
        }
        else if (ApplicationLifetime is IActivityApplicationLifetime singleViewFactoryApplicationLifetime)
        {
            singleViewFactoryApplicationLifetime.MainViewFactory = () => new MainView { DataContext = ViewModel };
        }
        else if (ApplicationLifetime is ISingleViewApplicationLifetime singleViewPlatform)
        {
            singleViewPlatform.MainView = new MainView
            {
                DataContext = ViewModel
            };
        }

        base.OnFrameworkInitializationCompleted();
    }
}

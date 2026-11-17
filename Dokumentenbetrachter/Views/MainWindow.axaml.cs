using Avalonia.Controls;
using Dokumentenbetrachter.ViewModels;

namespace Dokumentenbetrachter.Views;

public partial class MainWindow : Window
{
    private bool _closeConfirmed;

    public MainWindow()
    {
        InitializeComponent();
    }

    protected override async void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel || _closeConfirmed || DataContext is not MainViewModel { HasUnsavedChanges: true }) return;

        // The question is asked asynchronously, so hold the window open now and
        // close it again once the user has decided to save or discard.
        e.Cancel = true;
        if (await Main.ConfirmLoseChangesAsync())
        {
            _closeConfirmed = true;
            Close();
        }
    }
}

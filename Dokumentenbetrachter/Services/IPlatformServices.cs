using System.Threading.Tasks;
using Avalonia.Controls;
using Dokumentenbetrachter.Documents;

namespace Dokumentenbetrachter.Services;

/// <summary>
/// What Avalonia has no cross-platform API for. Each head project (Desktop, Android)
/// registers its implementation in <see cref="App.Platform"/> before the app starts.
/// </summary>
/// <summary>
/// The app that opens PDF files by default: this app, no app (the system asks each time),
/// or another app, then with its display name.
/// </summary>
public sealed record PdfDefaultApp(bool IsThisApp, string? OtherAppName);

public interface IPlatformServices
{
    bool CanPrint { get; }

    bool CanShare { get; }

    /// <summary>Shows the system print UI and prints the document.</summary>
    Task PrintAsync(IDocument document, string jobName, TopLevel owner);

    /// <summary>Offers a file to other apps through the system share UI.</summary>
    Task ShareAsync(string filePath, string title, TopLevel owner);

    /// <summary>Which app the system opens PDF files with; null where the app cannot tell or change it.</summary>
    PdfDefaultApp? GetPdfDefaultApp() => null;

    /// <summary>
    /// Takes the user to where this app can become the default for PDF files: the system's
    /// app chooser if no default is set, otherwise the settings of the app that holds it.
    /// </summary>
    void RequestPdfDefault()
    {
    }

    /// <summary>Closes the app where there is no main window to close (mobile).</summary>
    void Exit()
    {
    }
}

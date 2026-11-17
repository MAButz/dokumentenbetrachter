using System.Threading.Tasks;
using Avalonia.Controls;
using Dokumentenbetrachter.Documents;

namespace Dokumentenbetrachter.Services;

/// <summary>
/// What Avalonia has no cross-platform API for. Each head project (Desktop, Android)
/// registers its implementation in <see cref="App.Platform"/> before the app starts.
/// </summary>
public interface IPlatformServices
{
    bool CanPrint { get; }

    bool CanShare { get; }

    /// <summary>Shows the system print UI and prints the document.</summary>
    Task PrintAsync(IDocument document, string jobName, TopLevel owner);

    /// <summary>Offers a file to other apps through the system share UI.</summary>
    Task ShareAsync(string filePath, string title, TopLevel owner);

    /// <summary>Closes the app where there is no main window to close (mobile).</summary>
    void Exit()
    {
    }
}

using System;
using System.Threading.Tasks;
using Avalonia.Controls;
using Dokumentenbetrachter.Documents;
using Dokumentenbetrachter.Services;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;

namespace Dokumentenbetrachter.Desktop.Windows;

/// <summary>Printing through the app's own print dialog and GDI, sharing through the Windows share dialog.</summary>
internal sealed class WindowsPlatformServices : IPlatformServices
{
    public bool CanPrint => true;

    public bool CanShare => true;

    public async Task PrintAsync(IDocument document, string jobName, TopLevel owner)
    {
        if (document.PageCount == 0 || owner is not Window window) return;

        var request = await new PrintDialog(document, jobName).ShowDialog<PrintRequest?>(window);
        if (request is null) return; // cancelled

        using (request.Printer)
            await Task.Run(() => request.Printer.Print(document, jobName, request.Pages, request.Copies));
    }

    public async Task ShareAsync(string filePath, string title, TopLevel owner)
    {
        var window = owner.TryGetPlatformHandle()?.Handle ?? throw new InvalidOperationException("Kein Fenster vorhanden.");
        var file = await StorageFile.GetFileFromPathAsync(filePath);

        var manager = DataTransferManagerInterop.GetForWindow(window);
        manager.DataRequested += OnDataRequested;
        DataTransferManagerInterop.ShowShareUIForWindow(window);

        void OnDataRequested(DataTransferManager sender, DataRequestedEventArgs args)
        {
            sender.DataRequested -= OnDataRequested;
            args.Request.Data.Properties.Title = title;
            args.Request.Data.SetStorageItems([file]);
        }
    }
}

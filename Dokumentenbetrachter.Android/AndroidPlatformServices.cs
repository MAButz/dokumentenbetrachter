using System.IO;
using System.Threading.Tasks;
using Android.Content;
using Android.OS;
using Android.Print;
using AndroidX.Core.Content;
using Avalonia.Controls;
using Dokumentenbetrachter.Documents;
using Dokumentenbetrachter.Services;
using Java.IO;

namespace Dokumentenbetrachter.Android;

/// <summary>Printing through the Android print framework, sharing through the system share sheet.</summary>
internal sealed class AndroidPlatformServices : IPlatformServices
{
    public bool CanPrint => true;

    public bool CanShare => true;

    private static MainActivity Activity =>
        MainActivity.Current ?? throw new System.InvalidOperationException("Die App ist nicht im Vordergrund.");

    public async Task PrintAsync(IDocument document, string jobName, TopLevel owner)
    {
        // The print framework renders the PDF itself and cannot ask for a password,
        // so it gets an unprotected copy of the document in its current state.
        var pageCount = document.PageCount;
        var pdf = await Task.Run(() =>
        {
            using var buffer = new MemoryStream();
            document.Save(buffer, removeSecurity: true);
            return buffer.ToArray();
        });

        var activity = Activity;
        if (activity.GetSystemService(Context.PrintService) is not PrintManager manager)
            throw new System.InvalidOperationException("Auf diesem Gerät ist kein Druckdienst verfügbar.");
        manager.Print(jobName, new PdfPrintAdapter(pdf, jobName, pageCount), null);
    }

    public Task ShareAsync(string filePath, string title, TopLevel owner)
    {
        // Other apps cannot read our files directly; the FileProvider (see AndroidManifest.xml
        // and Resources/xml/file_paths.xml) hands out a temporary, read-only content:// URI.
        var activity = Activity;
        var uri = FileProvider.GetUriForFile(activity, activity.PackageName + ".fileprovider", new Java.IO.File(filePath));

        var send = new Intent(Intent.ActionSend);
        send.SetType("application/pdf");
        send.PutExtra(Intent.ExtraStream, uri);
        send.PutExtra(Intent.ExtraSubject, title);
        send.ClipData = ClipData.NewRawUri(title, uri); // lets the share sheet show a preview
        send.AddFlags(ActivityFlags.GrantReadUriPermission);

        activity.StartActivity(Intent.CreateChooser(send, "Teilen"));
        return Task.CompletedTask;
    }

    public void Exit() => MainActivity.Current?.FinishAndRemoveTask();

    /// <summary>Hands the finished PDF to the print framework, which does layout and page selection itself.</summary>
    private sealed class PdfPrintAdapter(byte[] pdf, string name, int pageCount) : PrintDocumentAdapter
    {
        public override void OnLayout(PrintAttributes? oldAttributes, PrintAttributes? newAttributes,
            CancellationSignal? cancellationSignal, LayoutResultCallback? callback, Bundle? extras)
        {
            if (cancellationSignal?.IsCanceled == true)
            {
                callback?.OnLayoutCancelled();
                return;
            }

            var info = new PrintDocumentInfo.Builder(name)
                .SetContentType(PrintContentType.Document)!
                .SetPageCount(pageCount)!
                .Build();
            callback?.OnLayoutFinished(info, changed: !Equals(oldAttributes, newAttributes));
        }

        public override void OnWrite(PageRange[]? pages, ParcelFileDescriptor? destination,
            CancellationSignal? cancellationSignal, WriteResultCallback? callback)
        {
            try
            {
                using var output = new FileOutputStream(destination!.FileDescriptor);
                output.Write(pdf);
                callback?.OnWriteFinished([PageRange.AllPages!]);
            }
            catch (System.Exception ex)
            {
                callback?.OnWriteFailed(ex.Message);
            }
        }
    }
}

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

    // ------------------------------------------------------------ default app for PDF
    //
    // Android has no API to make an app the default for a file type. The default is whatever
    // the user picked with "Always" in the "Open with" dialog, and that dialog only appears
    // while no default is set. So: find out who holds the default, then either trigger the
    // dialog (nobody) or send the user to the holder's settings, where it can be cleared.

    public PdfDefaultApp? GetPdfDefaultApp()
    {
        var activity = Activity;
        var (package, label) = ResolvePdfHandler(activity);
        if (package == activity.PackageName) return new PdfDefaultApp(true, null);
        return new PdfDefaultApp(false, package is null ? null : label ?? package);
    }

    public void RequestPdfDefault()
    {
        var activity = Activity;
        var (package, _) = ResolvePdfHandler(activity);
        if (package == activity.PackageName) return;

        if (package is null)
        {
            // No default yet: opening a PDF brings up the system chooser with "Always".
            activity.StartActivity(PdfProbeIntent(activity));
        }
        else
        {
            var settings = new Intent(global::Android.Provider.Settings.ActionApplicationDetailsSettings,
                global::Android.Net.Uri.Parse("package:" + package));
            activity.StartActivity(settings);
        }
    }

    /// <summary>The app that would open a PDF right now; package null means "the system would ask".</summary>
    private static (string? Package, string? Label) ResolvePdfHandler(MainActivity activity)
    {
        var manager = activity.PackageManager;
#pragma warning disable CA1422 // the flags overload is the one available on all supported Android versions
        var info = manager?.ResolveActivity(PdfProbeIntent(activity), global::Android.Content.PM.PackageInfoFlags.MatchDefaultOnly);
#pragma warning restore CA1422
        var target = info?.ActivityInfo;
        // With several candidates and no default, the system resolves to its own chooser activity.
        if (target?.PackageName is not { } package || package == "android" ||
            target.Name?.Contains("Resolver", System.StringComparison.OrdinalIgnoreCase) == true)
            return (null, null);
        return (package, info!.LoadLabel(manager!)?.ToString());
    }

    /// <summary>A "view this PDF" request for a small PDF of our own, shared like any other file.</summary>
    private static Intent PdfProbeIntent(MainActivity activity)
    {
        var directory = Path.Combine(activity.CacheDir!.AbsolutePath, "shared");
        var path = Path.Combine(directory, "Standard-App.pdf");
        if (!System.IO.File.Exists(path))
        {
            Directory.CreateDirectory(directory);
            System.IO.File.WriteAllBytes(path, BuildProbePdf());
        }

        var uri = FileProvider.GetUriForFile(activity, activity.PackageName + ".fileprovider", new Java.IO.File(path));
        var view = new Intent(Intent.ActionView);
        view.SetDataAndType(uri, "application/pdf");
        view.AddFlags(ActivityFlags.GrantReadUriPermission);
        return view;
    }

    /// <summary>A one-page PDF that confirms the choice when it ends up being opened in this app.</summary>
    private static byte[] BuildProbePdf()
    {
        // Octal escapes are WinAnsi codes: \374 = ü.
        const string content =
            "BT /F1 20 Tf 60 760 Td (Dokumentenbetrachter) Tj ET\n" +
            "BT /F1 12 Tf 60 720 Td (Diese App ist jetzt als Standard-App f\\374r PDF-Dateien ausgew\\344hlt.) Tj ET\n" +
            "BT /F1 12 Tf 60 698 Td (PDF-Dateien aus anderen Apps werden ab sofort hier angezeigt.) Tj ET\n";
        string[] objects =
        [
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Count 1 /Kids [3 0 R] >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 4 0 R >> >> /Contents 5 0 R >>",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>",
            $"<< /Length {content.Length} >>\nstream\n{content}endstream",
        ];

        var pdf = new System.Text.StringBuilder("%PDF-1.4\n");
        var offsets = new int[objects.Length];
        for (var i = 0; i < objects.Length; i++)
        {
            offsets[i] = pdf.Length;
            pdf.Append($"{i + 1} 0 obj\n{objects[i]}\nendobj\n");
        }
        var xref = pdf.Length;
        pdf.Append($"xref\n0 {objects.Length + 1}\n0000000000 65535 f \n");
        foreach (var offset in offsets) pdf.Append($"{offset:D10} 00000 n \n");
        pdf.Append($"trailer\n<< /Size {objects.Length + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return System.Text.Encoding.ASCII.GetBytes(pdf.ToString());
    }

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

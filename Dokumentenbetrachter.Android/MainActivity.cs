using System.IO;
using System.Threading.Tasks;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Provider;
using Avalonia.Android;

namespace Dokumentenbetrachter.Android;

[Activity(
    Label = "Dokumentenbetrachter",
    Theme = "@style/MyTheme.NoActionBar",
    Icon = "@drawable/icon",
    MainLauncher = true,
    Exported = true,
    LaunchMode = LaunchMode.SingleTop,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.UiMode)]
// "Open with": PDFs from file managers, mail attachments, downloads, ...
[IntentFilter(
    [Intent.ActionView],
    Categories = [Intent.CategoryDefault, Intent.CategoryBrowsable],
    DataSchemes = ["content", "file"],
    DataMimeType = "application/pdf")]
[IntentFilter(
    [Intent.ActionView],
    Categories = [Intent.CategoryDefault, Intent.CategoryBrowsable],
    DataSchemes = ["content", "file"],
    DataMimeType = "application/x-pdf")]
// Word documents.
[IntentFilter(
    [Intent.ActionView],
    Categories = [Intent.CategoryDefault, Intent.CategoryBrowsable],
    DataSchemes = ["content", "file"],
    DataMimeType = "application/vnd.openxmlformats-officedocument.wordprocessingml.document")]
[IntentFilter(
    [Intent.ActionView],
    Categories = [Intent.CategoryDefault, Intent.CategoryBrowsable],
    DataSchemes = ["content", "file"],
    DataHost = "*",
    DataMimeType = "*/*",
    DataPathPatterns = [@".*\\.docx", @".*\\..*\\.docx", @".*\\..*\\..*\\.docx", @".*\\..*\\..*\\..*\\.docx",
                        @".*\\.DOCX", @".*\\..*\\.DOCX", @".*\\..*\\..*\\.DOCX", @".*\\..*\\..*\\..*\\.DOCX"])]
// Senders that do not know the type (generic or no MIME type) are recognised by the file name.
// A path pattern stops at the first dot it can match, hence the variants for names with several dots.
[IntentFilter(
    [Intent.ActionView],
    Categories = [Intent.CategoryDefault, Intent.CategoryBrowsable],
    DataSchemes = ["content", "file"],
    DataHost = "*",
    DataMimeType = "*/*",
    DataPathPatterns = [@".*\\.pdf", @".*\\..*\\.pdf", @".*\\..*\\..*\\.pdf", @".*\\..*\\..*\\..*\\.pdf",
                        @".*\\.PDF", @".*\\..*\\.PDF", @".*\\..*\\..*\\.PDF", @".*\\..*\\..*\\..*\\.PDF"])]
[IntentFilter(
    [Intent.ActionView],
    Categories = [Intent.CategoryDefault, Intent.CategoryBrowsable],
    DataSchemes = ["content", "file"],
    DataHost = "*",
    DataPathPatterns = [@".*\\.pdf", @".*\\..*\\.pdf", @".*\\..*\\..*\\.pdf", @".*\\..*\\..*\\..*\\.pdf",
                        @".*\\.PDF", @".*\\..*\\.PDF", @".*\\..*\\..*\\.PDF", @".*\\..*\\..*\\..*\\.PDF"])]
public class MainActivity : AvaloniaMainActivity
{
    /// <summary>The live activity; printing and sharing need one to start system UI from.</summary>
    public static MainActivity? Current { get; private set; }

    protected override void OnDestroy()
    {
        if (ReferenceEquals(Current, this)) Current = null;
        base.OnDestroy();
    }

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        Current = this;
        App.Platform ??= new AndroidPlatformServices();
        base.OnCreate(savedInstanceState);
        // Not on re-creation: the document from the original intent is already open.
        if (savedInstanceState is null) OpenFromIntent(Intent);
    }

    protected override void OnNewIntent(Intent? intent)
    {
        base.OnNewIntent(intent);
        OpenFromIntent(intent);
    }

    private void OpenFromIntent(Intent? intent)
    {
        if (intent?.Action != Intent.ActionView || intent.Data is not { } uri) return;

        var resolver = ContentResolver;
        if (resolver is null) return;

        _ = App.ViewModel.OpenAsync(
            () => Task.FromResult(resolver.OpenInputStream(uri) ?? throw new FileNotFoundException()),
            DisplayName(uri) ?? uri.LastPathSegment ?? "Dokument");
    }

    private string? DisplayName(global::Android.Net.Uri uri)
    {
        try
        {
            using var cursor = ContentResolver?.Query(uri, [IOpenableColumns.DisplayName], null, null, null);
            return cursor is not null && cursor.MoveToFirst() ? cursor.GetString(0) : null;
        }
        catch (System.Exception)
        {
            return null; // providers are free to not support the query; the caller falls back
        }
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Dokumentenbetrachter.Controls;
using Dokumentenbetrachter.Documents;

namespace Dokumentenbetrachter.ViewModels;

/// <summary>One line of the properties page: a name and its value.</summary>
public sealed record PropertyRow(string Label, string Value);

/// <summary>One signature on the signatures page: verdict, what it means, and the details.</summary>
public sealed record SignatureRow(
    string Title,
    string Status,
    Avalonia.Media.IBrush StatusBrush,
    string Explanation,
    IReadOnlyList<PropertyRow> Details);

public partial class MainViewModel : ViewModelBase
{
    private const string AppName = "Dokumentenbetrachter";
    private const double ZoomStep = 1.2;

    private DocumentData? _pendingData;
    private string _pendingName = "";
    private CancellationTokenSource? _searchCancellation;
    private string _documentName = "";
    private string _baseTitle = AppName;

    /// <summary>Form fields were filled in since the document was opened or last saved.</summary>
    [ObservableProperty]
    public partial bool HasUnsavedChanges { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDocument))]
    public partial IDocument? Document { get; set; }

    [ObservableProperty]
    public partial string Title { get; set; } = AppName;

    [ObservableProperty]
    public partial int PageCount { get; set; }

    /// <summary>Zero-based index of the page shown.</summary>
    [ObservableProperty]
    public partial int CurrentPage { get; set; }

    /// <summary>One-based page number as typed into the toolbar.</summary>
    [ObservableProperty]
    public partial string PageNumberText { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ZoomText))]
    public partial double Zoom { get; set; } = 1.0;

    [ObservableProperty]
    public partial SizingMode SizingMode { get; set; } = SizingMode.FitWidth;

    [ObservableProperty]
    public partial int Rotation { get; set; }

    [ObservableProperty]
    public partial bool IsSidebarOpen { get; set; }

    [ObservableProperty]
    public partial IReadOnlyList<PageThumbnail> Thumbnails { get; set; } = [];

    [ObservableProperty]
    public partial PageThumbnail? SelectedThumbnail { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOutline))]
    public partial IReadOnlyList<OutlineItem> Outline { get; set; } = [];

    [ObservableProperty]
    public partial OutlineItem? SelectedOutlineItem { get; set; }

    [ObservableProperty]
    public partial bool IsFindOpen { get; set; }

    [ObservableProperty]
    public partial string SearchText { get; set; } = "";

    [ObservableProperty]
    public partial IReadOnlyList<SearchMatch> SearchMatches { get; set; } = [];

    [ObservableProperty]
    public partial int ActiveMatch { get; set; } = -1;

    [ObservableProperty]
    public partial string SearchStatus { get; set; } = "";

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial string? ErrorMessage { get; set; }

    [ObservableProperty]
    public partial bool IsPasswordPromptOpen { get; set; }

    [ObservableProperty]
    public partial bool IsPasswordWrong { get; set; }

    [ObservableProperty]
    public partial string Password { get; set; } = "";

    [ObservableProperty]
    public partial bool IsAboutOpen { get; set; }

    /// <summary>The app version, e.g. "1.0.0" (without the source revision the build appends).</summary>
    public string AppVersion { get; } =
        (typeof(MainViewModel).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
         ?? typeof(MainViewModel).Assembly.GetName().Version?.ToString(3)
         ?? "").Split('+')[0];

    public string RuntimeInfo { get; } =
        $"{System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription} · {System.Runtime.InteropServices.RuntimeInformation.OSDescription}";

    // --------------------------------------------------------- document properties

    private CancellationTokenSource? _fontsCancellation;

    [ObservableProperty]
    public partial bool IsPropertiesOpen { get; set; }

    [ObservableProperty]
    public partial IReadOnlyList<PropertyRow> PropertyRows { get; set; } = [];

    [ObservableProperty]
    public partial IReadOnlyList<PropertyRow> FontRows { get; set; } = [];

    /// <summary>Shown in place of the font list while it is being collected, or if there is none.</summary>
    [ObservableProperty]
    public partial string FontsStatus { get; set; } = "";

    [RelayCommand]
    private async Task ShowProperties()
    {
        if (Document is not { } document) return;

        DocumentProperties properties;
        try
        {
            properties = await Task.Run(document.GetProperties);
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Die Eigenschaften konnten nicht gelesen werden: {ex.Message}";
            return;
        }

        var rows = new List<PropertyRow>();
        void Add(string label, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value)) rows.Add(new PropertyRow(label, value));
        }
        static string? Date(DateTimeOffset? date) => date is { } d ? $"{d.LocalDateTime:dd.MM.yyyy HH:mm}" : null;
        static string YesNo(bool allowed) => allowed ? "erlaubt" : "nicht erlaubt";

        Add("Datei", _documentName);
        Add("Titel", properties.Title);
        Add("Verfasser", properties.Author);
        Add("Thema", properties.Subject);
        Add("Stichwörter", properties.Keywords);
        Add("Erstellt mit", properties.Creator);
        Add("PDF-Erzeuger", properties.Producer);
        Add("Erstellt am", Date(properties.Created));
        Add("Geändert am", Date(properties.Modified));
        Add("Format", properties.Format);
        Add("Seiten", document.PageCount.ToString());
        if (document.PageCount > 0) Add("Seitengröße", DescribePageSize(document.GetPageSize(0)));
        Add("Dateigröße", DescribeFileSize(properties.FileSize));
        Add("Sicherheit", properties.IsEncrypted
            ? $"Verschlüsselt – Drucken {YesNo(properties.MayPrint)}, Kopieren {YesNo(properties.MayCopy)}, Ändern {YesNo(properties.MayModify)}"
            : "Nicht verschlüsselt");

        PropertyRows = rows;
        FontRows = [];
        FontsStatus = "Schriftarten werden ermittelt …";
        IsPropertiesOpen = true;

        // The fonts take a walk through all pages; fill them in when they are ready.
        _fontsCancellation?.Cancel();
        var cancellation = _fontsCancellation = new CancellationTokenSource();
        try
        {
            var fonts = await Task.Run(() => document.GetFonts(cancellation.Token), cancellation.Token);
            if (cancellation.IsCancellationRequested) return;
            FontRows = fonts.Select(font => new PropertyRow(font.Name,
                !font.IsEmbedded ? "nicht eingebettet" : font.IsSubset ? "eingebettet (Teilmenge)" : "eingebettet")).ToList();
            FontsStatus = fonts.Count == 0 ? "Das Dokument verwendet keine Schriftarten." : "";
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
            FontsStatus = "Die Schriftarten konnten nicht ermittelt werden.";
        }
    }

    [RelayCommand]
    private void CloseProperties()
    {
        _fontsCancellation?.Cancel();
        _fontsCancellation = null;
        IsPropertiesOpen = false;
    }

    /// <summary>E.g. "210 × 297 mm (A4, Hochformat)" for a size in points.</summary>
    private static string DescribePageSize(Avalonia.Size points)
    {
        double width = points.Width * 25.4 / 72, height = points.Height * 25.4 / 72;
        double shortSide = Math.Min(width, height), longSide = Math.Max(width, height);

        (string Name, double Short, double Long)[] formats =
        [
            ("A3", 297, 420), ("A4", 210, 297), ("A5", 148, 210), ("A6", 105, 148),
            ("Letter", 215.9, 279.4), ("Legal", 215.9, 355.6),
        ];
        var name = formats.FirstOrDefault(f => Math.Abs(f.Short - shortSide) < 2 && Math.Abs(f.Long - longSide) < 2).Name;
        var orientation = width > height ? "Querformat" : "Hochformat";
        return $"{width:0} × {height:0} mm ({(name is null ? orientation : $"{name}, {orientation}")})";
    }

    private static string DescribeFileSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} Byte",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        _ => $"{bytes / (1024.0 * 1024.0):0.#} MB",
    };

    // ------------------------------------------------------------------ signatures

    private static readonly Avalonia.Media.IBrush SignatureGood = new Avalonia.Media.Immutable.ImmutableSolidColorBrush(Avalonia.Media.Color.Parse("#43A047"));
    private static readonly Avalonia.Media.IBrush SignatureWarning = new Avalonia.Media.Immutable.ImmutableSolidColorBrush(Avalonia.Media.Color.Parse("#FB8C00"));
    private static readonly Avalonia.Media.IBrush SignatureBad = new Avalonia.Media.Immutable.ImmutableSolidColorBrush(Avalonia.Media.Color.Parse("#E53935"));
    private static readonly Avalonia.Media.IBrush SignatureUnknown = new Avalonia.Media.Immutable.ImmutableSolidColorBrush(Avalonia.Media.Color.Parse("#9E9E9E"));

    [ObservableProperty]
    public partial bool IsSignaturesOpen { get; set; }

    [ObservableProperty]
    public partial IReadOnlyList<SignatureRow> SignatureRows { get; set; } = [];

    /// <summary>Shown above the list: progress, a failure, or a note about unsaved changes.</summary>
    [ObservableProperty]
    public partial string SignaturesStatus { get; set; } = "";

    /// <summary>The open document is signed; only then is the signatures button offered.</summary>
    [ObservableProperty]
    public partial bool HasSignatures { get; set; }

    /// <summary>
    /// Colour of the signatures button: the worst verdict among the signatures
    /// (red invalid, orange signer not confirmed, green valid), grey while checking.
    /// </summary>
    [ObservableProperty]
    public partial Avalonia.Media.IBrush SignatureBrush { get; set; } = SignatureUnknown;

    /// <summary>The overall verdict in words, as the tooltip of the button.</summary>
    [ObservableProperty]
    public partial string SignatureSummary { get; set; } = "Signaturen";

    private string _signaturesResultStatus = "";

    /// <summary>A signed document is checked as soon as it is opened; the result colours the button.</summary>
    partial void OnDocumentChanged(IDocument? value)
    {
        HasSignatures = value?.HasSignatures == true;
        IsSignaturesOpen = false;
        SignatureRows = [];
        SignatureBrush = SignatureUnknown;
        SignatureSummary = "Signaturen werden geprüft …";
        SignaturesStatus = _signaturesResultStatus = "Signaturen werden geprüft …";
        if (HasSignatures) _ = CheckSignaturesAsync(value!);
    }

    private async Task CheckSignaturesAsync(IDocument document)
    {
        IReadOnlyList<SignatureRow> rows = [];
        string status;
        try
        {
            var signatures = await Task.Run(document.GetSignatures);
            rows = signatures.Select((signature, index) => DescribeSignature(signature, index + 1)).ToList();
            status = rows.Count == 0 ? "Die Signaturen dieses Dokuments konnten nicht gelesen werden." : "";
        }
        catch (Exception ex)
        {
            status = $"Die Signaturen konnten nicht geprüft werden: {ex.Message}";
        }
        if (!ReferenceEquals(Document, document)) return; // another document was opened meanwhile

        SignatureRows = rows;
        SignaturesStatus = _signaturesResultStatus = status;
        if (rows.Count == 0)
            (SignatureBrush, SignatureSummary) = (SignatureUnknown, "Signaturen: nicht prüfbar");
        else if (rows.Any(row => row.StatusBrush == SignatureBad))
            (SignatureBrush, SignatureSummary) = (SignatureBad, "Signatur ungültig – Details anzeigen");
        else if (rows.Any(row => row.StatusBrush != SignatureGood))
            (SignatureBrush, SignatureSummary) = (SignatureWarning, "Signatur unverändert, aber nicht voll bestätigt – Details anzeigen");
        else
            (SignatureBrush, SignatureSummary) = (SignatureGood, "Signatur gültig – Details anzeigen");
    }

    [RelayCommand]
    private void ShowSignatures()
    {
        if (Document is not { HasSignatures: true } document) return;
        if (SignatureRows.Count > 0)
            SignaturesStatus = HasUnsavedChanges || document.IsModified
                ? "Geprüft wurde die Datei, wie sie geöffnet wurde. Eine mit ausgefüllten Formularfeldern gespeicherte Kopie verliert die Gültigkeit der Signaturen."
                : _signaturesResultStatus;
        IsSignaturesOpen = true;
    }

    [RelayCommand]
    private void CloseSignatures() => IsSignaturesOpen = false;

    [RelayCommand]
    private void ToggleSignatures()
    {
        if (IsSignaturesOpen) IsSignaturesOpen = false;
        else ShowSignatures();
    }

    private static SignatureRow DescribeSignature(SignatureInfo signature, int number)
    {
        var kind = signature.IsDocumentTimestamp ? "Zeitstempel" : "Signatur";
        var title = signature.SignerName is { } signer ? $"{kind} {number}: {signer}" : $"{kind} {number}";

        string status, explanation;
        Avalonia.Media.IBrush brush;
        if (signature.IsIntact is null)
        {
            (status, brush) = ("Nicht prüfbar", SignatureUnknown);
            explanation = $"Die Signatur konnte nicht geprüft werden: {signature.Error}";
        }
        else if (signature.IsIntact == false)
        {
            (status, brush) = ("Ungültig", SignatureBad);
            explanation = "Der signierte Inhalt wurde nach dem Signieren verändert, oder die Signatur ist beschädigt.";
        }
        else if (!signature.IsCertificateTrusted)
        {
            (status, brush) = ("Unverändert, Unterzeichner nicht bestätigt", SignatureWarning);
            explanation = $"Der signierte Inhalt ist unverändert. {signature.CertificateProblem}";
        }
        else if (!signature.CoversWholeDocument)
        {
            (status, brush) = ("Gültig für einen früheren Stand", SignatureWarning);
            explanation = "Signatur und Zertifikat sind in Ordnung.";
        }
        else
        {
            (status, brush) = ("Gültig", SignatureGood);
            explanation = "Der signierte Inhalt ist unverändert, und das Zertifikat stammt von einem Aussteller, dem dieses Gerät vertraut.";
        }

        if (signature.IsIntact == true && !signature.CoversWholeDocument)
            explanation += signature.Revision > 0 && signature.TotalRevisions > signature.Revision
                ? $" Die Signatur deckt nur Stand {signature.Revision} von {signature.TotalRevisions} ab: Danach wurde das Dokument ergänzt, zum Beispiel um eine weitere Signatur oder ausgefüllte Felder."
                : " Die Signatur deckt nicht das gesamte Dokument ab: Nach dem Signieren wurde etwas angefügt.";

        var details = new List<PropertyRow>();
        void Add(string label, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value)) details.Add(new PropertyRow(label, value));
        }

        if (signature.SignedAt is { } time)
            Add("Zeitpunkt", $"{time.LocalDateTime:dd.MM.yyyy HH:mm:ss} ({(signature.HasTrustedTime ? "Zeitstempel eines Zeitstempeldienstes" : "Uhr des Unterzeichners, nicht bestätigt")})");
        Add("Grund", signature.Reason);
        Add("Ort", signature.Location);
        Add("Aussteller", signature.Issuer);
        if (signature is { CertificateValidFrom: { } from, CertificateValidTo: { } to })
            Add("Zertifikat", $"gültig {from:dd.MM.yyyy} – {to:dd.MM.yyyy}");
        Add("Verfahren", signature.Algorithm);
        Add("Feld", signature.FieldName);

        return new SignatureRow(title, status, brush, explanation, details);
    }

    // ------------------------------------------------------------ default app for PDF

    /// <summary>True where the app can show and change which app opens PDF files (Android).</summary>
    public bool CanManagePdfDefault => App.Platform?.GetPdfDefaultApp() is not null;

    [ObservableProperty]
    public partial bool IsPdfDefaultOpen { get; set; }

    [ObservableProperty]
    public partial string PdfDefaultText { get; set; } = "";

    /// <summary>Label of the button that takes the next step; null if there is nothing to do.</summary>
    [ObservableProperty]
    public partial string? PdfDefaultActionText { get; set; }

    [RelayCommand]
    private void ShowPdfDefault()
    {
        try
        {
            switch (App.Platform?.GetPdfDefaultApp())
            {
                case null:
                    return;
                case { IsThisApp: true }:
                    PdfDefaultText = "Der Dokumentenbetrachter ist die Standard-App für PDF-Dateien.";
                    PdfDefaultActionText = null;
                    break;
                case { OtherAppName: null }:
                    PdfDefaultText = "Für PDF-Dateien ist noch keine Standard-App festgelegt.\n\n" +
                                     "Tippe auf „Auswählen“. Tippe im Dialog zuerst in der Liste auf „Dokumentenbetrachter“ " +
                                     "und erst danach auf „Immer“.\n\n" +
                                     "Achtung: Schlägt Android oben eine andere App vor, legt ein direktes „Immer“ diese fest.";
                    PdfDefaultActionText = "Auswählen";
                    break;
                case { OtherAppName: var other }:
                    PdfDefaultText = $"Zurzeit öffnet „{other}“ PDF-Dateien. Android lässt den Wechsel erst zu, " +
                                     "wenn diese Festlegung gelöscht ist:\n\n" +
                                     $"1. Tippe auf „Einstellungen öffnen“ (Einstellungen von „{other}“).\n" +
                                     "2. Wähle dort „Standardmäßig öffnen“ und dann „Standardeinstellungen löschen“.\n" +
                                     "3. Komm hierher zurück und rufe „Als Standard-App“ noch einmal auf.";
                    PdfDefaultActionText = "Einstellungen öffnen";
                    break;
            }
            IsPdfDefaultOpen = true;
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Die Standard-App konnte nicht ermittelt werden: {ex.Message}";
        }
    }

    [RelayCommand]
    private void RunPdfDefaultAction()
    {
        IsPdfDefaultOpen = false;
        try
        {
            App.Platform?.RequestPdfDefault();
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Das ließ sich nicht öffnen: {ex.Message}";
        }
    }

    [RelayCommand]
    private void ClosePdfDefault() => IsPdfDefaultOpen = false;

    [RelayCommand]
    private void ShowAbout() => IsAboutOpen = true;

    [RelayCommand]
    private void CloseAbout() => IsAboutOpen = false;

    public bool HasDocument => Document is not null;

    public bool HasOutline => Outline.Count > 0;

    public string ZoomText => $"{Zoom * 100:0} %";

    // ------------------------------------------------------------------ opening

    /// <summary>Reads the stream completely and shows the document. The stream is disposed.</summary>
    public async Task OpenAsync(Func<Task<Stream>> openStream, string name)
    {
        if (IsBusy) return;
        // Opening replaces the current document; let the user rescue unsaved form input first.
        if (HasUnsavedChanges && LoseChangesConfirmation is { } confirm && !await confirm()) return;
        IsBusy = true;
        ErrorMessage = null;
        try
        {
            var data = await Task.Run(async () =>
            {
                await using var stream = await openStream();
                return await DocumentData.ReadAsync(stream);
            });
            await OpenDataAsync(data, name, null);
        }
        catch (Exception ex)
        {
            ErrorMessage = $"„{name}“ konnte nicht geöffnet werden: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task OpenDataAsync(DocumentData data, string name, string? password)
    {
        IDocument document;
        IReadOnlyList<OutlineItem> outline;
        try
        {
            (document, outline) = await Task.Run(() =>
            {
                var opened = DocumentFactory.Open(data, password);
                return (opened, opened.GetOutline());
            });
        }
        catch (PasswordRequiredException)
        {
            // Keep the bytes and ask; SubmitPassword retries with them.
            _pendingData = data;
            _pendingName = name;
            IsPasswordWrong = password is not null;
            Password = "";
            IsPasswordPromptOpen = true;
            return;
        }
        catch
        {
            data.Dispose();
            throw;
        }

        var previous = Document;
        CancelSearch();
        SearchMatches = [];
        ActiveMatch = -1;
        SearchStatus = "";
        Rotation = 0;
        SizingMode = SizingMode.FitWidth;
        PageCount = document.PageCount;
        Thumbnails = Enumerable.Range(0, document.PageCount).Select(i => new PageThumbnail(document, i)).ToList();
        Outline = outline;
        _documentName = name;
        _baseTitle = $"{(string.IsNullOrWhiteSpace(document.Title) ? name : document.Title)} – {AppName}";
        Title = _baseTitle;
        HasUnsavedChanges = false;
        Document = document;
        CurrentPage = 0;
        PageNumberText = document.PageCount > 0 ? "1" : "";
        SelectedThumbnail = Thumbnails.FirstOrDefault();
        previous?.Dispose();

        if (SearchText.Length > 0) _ = SearchAsync();
    }

    // --------------------------------------------- forms, saving, printing, sharing

    /// <summary>
    /// Set by the view: asks the user what to do with unsaved form input and returns
    /// true if the current document may be dropped.
    /// </summary>
    public Func<Task<bool>>? LoseChangesConfirmation { get; set; }

    /// <summary>Raised after a form field changed; views must render the pages again.</summary>
    public event EventHandler? ContentChanged;

    /// <summary>Phones have no "quit": apps are left with the back and home gestures of the system.</summary>
    public bool CanExit { get; } = !OperatingSystem.IsAndroid() && !OperatingSystem.IsIOS();

    public bool CanPrint => App.Platform?.CanPrint == true;

    public bool CanShare => App.Platform?.CanShare == true;

    /// <summary>File name to propose when saving or sharing.</summary>
    public string FileName
    {
        get
        {
            var name = string.Join("_", _documentName.Split(Path.GetInvalidFileNameChars(), StringSplitOptions.RemoveEmptyEntries));
            if (name.Length == 0) name = "Dokument";
            return name.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) ? name : name + ".pdf";
        }
    }

    partial void OnHasUnsavedChangesChanged(bool value) => Title = (value ? "● " : "") + _baseTitle;

    /// <summary>Runs a form edit off the UI thread and refreshes the views if it changed anything.</summary>
    public async Task EditFormAsync(Func<IDocument, bool> edit)
    {
        if (Document is not { } document) return;
        try
        {
            if (!await Task.Run(() => edit(document))) return;
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Das Feld konnte nicht geändert werden: {ex.Message}";
            return;
        }
        HasUnsavedChanges = true;
        ContentChanged?.Invoke(this, EventArgs.Empty);
    }

    public Task SaveAsync(Func<Task<Stream>> openTarget) => RunBusyAsync("Speichern fehlgeschlagen", async document =>
    {
        await Task.Run(async () =>
        {
            await using var target = await openTarget();
            document.Save(target);
        });
        if (ReferenceEquals(document, Document)) HasUnsavedChanges = false;
    });

    public Task PrintAsync(Avalonia.Controls.TopLevel owner) => RunBusyAsync("Drucken fehlgeschlagen", document =>
        App.Platform is { CanPrint: true } platform
            ? platform.PrintAsync(document, _documentName, owner)
            : Task.CompletedTask);

    public Task ShareAsync(Avalonia.Controls.TopLevel owner) => RunBusyAsync("Teilen fehlgeschlagen", async document =>
    {
        if (App.Platform is not { CanShare: true } platform) return;

        // Share the current state (including filled-in fields) as a file of its own.
        var directory = Path.Combine(Path.GetTempPath(), "shared");
        var path = Path.Combine(directory, FileName);
        await Task.Run(() =>
        {
            Directory.CreateDirectory(directory);
            using var target = File.Create(path);
            document.Save(target);
        });
        await platform.ShareAsync(path, _documentName, owner);
    });

    private async Task RunBusyAsync(string failure, Func<IDocument, Task> action)
    {
        if (IsBusy || Document is not { } document) return;
        IsBusy = true;
        ErrorMessage = null;
        try
        {
            await action(document);
        }
        catch (Exception ex)
        {
            ErrorMessage = $"{failure}: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task SubmitPassword()
    {
        if (_pendingData is not { } data) return;
        _pendingData = null;
        IsPasswordPromptOpen = false;
        IsBusy = true;
        try
        {
            await OpenDataAsync(data, _pendingName, Password);
        }
        catch (Exception ex)
        {
            ErrorMessage = $"„{_pendingName}“ konnte nicht geöffnet werden: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void CancelPassword()
    {
        _pendingData?.Dispose();
        _pendingData = null;
        IsPasswordPromptOpen = false;
    }

    [RelayCommand]
    private void DismissError() => ErrorMessage = null;

    /// <summary>Closes the current document and returns to the start view.</summary>
    [RelayCommand]
    private void CloseDocument()
    {
        if (Document is not { } document) return;

        CloseProperties();
        IsSignaturesOpen = false;
        CancelSearch();
        IsFindOpen = false;
        SearchText = "";
        SearchMatches = [];
        ActiveMatch = -1;
        SearchStatus = "";
        Thumbnails = [];
        SelectedThumbnail = null;
        Outline = [];
        SelectedOutlineItem = null;
        Document = null;
        PageCount = 0;
        CurrentPage = 0;
        PageNumberText = "";
        _documentName = "";
        _baseTitle = AppName;
        Title = AppName;
        HasUnsavedChanges = false;
        document.Dispose();
    }

    // --------------------------------------------------------------- navigation

    partial void OnCurrentPageChanged(int value)
    {
        if (!HasDocument) return;
        PageNumberText = (value + 1).ToString();
        SelectedThumbnail = value >= 0 && value < Thumbnails.Count ? Thumbnails[value] : null;
    }

    // The list clears its selection whenever its items change; only a real pick navigates.
    partial void OnSelectedThumbnailChanged(PageThumbnail? value)
    {
        if (value is not null && ReferenceEquals(Thumbnails.ElementAtOrDefault(value.Index), value))
            CurrentPage = value.Index;
    }

    [RelayCommand]
    private void GoToTypedPage()
    {
        if (int.TryParse(PageNumberText, out var number) && PageCount > 0)
            CurrentPage = Math.Clamp(number, 1, PageCount) - 1;
        if (HasDocument) PageNumberText = (CurrentPage + 1).ToString();
    }

    [RelayCommand]
    private void NextPage() => CurrentPage = Math.Min(CurrentPage + 1, Math.Max(0, PageCount - 1));

    [RelayCommand]
    private void PreviousPage() => CurrentPage = Math.Max(CurrentPage - 1, 0);

    /// <summary>Asks the view to show a place in the document: page and, if known, the position on it (see <see cref="OutlineItem.Top"/>).</summary>
    public event Action<int, double?>? NavigationRequested;

    partial void OnSelectedOutlineItemChanged(OutlineItem? value)
    {
        if (value is not null) NavigateTo(value);
    }

    /// <summary>Jumps to where an entry of the table of contents points.</summary>
    public void NavigateTo(OutlineItem item)
    {
        if (item.PageIndex < 0 || item.PageIndex >= PageCount) return;
        if (NavigationRequested is { } navigate)
            navigate(item.PageIndex, item.Top);
        else
            CurrentPage = item.PageIndex;
    }

    [RelayCommand]
    private void ToggleSidebar() => IsSidebarOpen = !IsSidebarOpen;

    // --------------------------------------------------------- zoom and rotation

    [RelayCommand]
    private void ZoomIn() => SetZoom(Zoom * ZoomStep);

    [RelayCommand]
    private void ZoomOut() => SetZoom(Zoom / ZoomStep);

    [RelayCommand]
    private void ZoomOriginal() => SetZoom(1.0);

    private void SetZoom(double zoom)
    {
        SizingMode = SizingMode.Free;
        Zoom = Math.Clamp(zoom, DocumentView.MinZoom, DocumentView.MaxZoom);
    }

    [RelayCommand]
    private void FitWidth() => SizingMode = SizingMode.FitWidth;

    [RelayCommand]
    private void FitPage() => SizingMode = SizingMode.FitPage;

    [RelayCommand]
    private void RotateLeft() => Rotation = (Rotation + 3) % 4;

    [RelayCommand]
    private void RotateRight() => Rotation = (Rotation + 1) % 4;

    // ------------------------------------------------------------------- search

    [RelayCommand]
    private void ToggleFind()
    {
        IsFindOpen = !IsFindOpen;
        if (!IsFindOpen) SearchText = "";
    }

    [RelayCommand]
    private void CloseFind()
    {
        IsFindOpen = false;
        SearchText = "";
    }

    partial void OnSearchTextChanged(string value) => _ = SearchAsync();

    private void CancelSearch()
    {
        _searchCancellation?.Cancel();
        _searchCancellation = null;
    }

    private async Task SearchAsync()
    {
        CancelSearch();
        var document = Document;
        var text = SearchText;
        if (document is null || text.Length == 0)
        {
            SearchMatches = [];
            ActiveMatch = -1;
            SearchStatus = "";
            return;
        }

        var cancellation = _searchCancellation = new CancellationTokenSource();
        var token = cancellation.Token;
        try
        {
            await Task.Delay(250, token); // wait for the user to stop typing
            SearchStatus = "Suche …";
            var matches = await Task.Run(() =>
            {
                var found = new List<SearchMatch>();
                for (var page = 0; page < document.PageCount; page++)
                {
                    token.ThrowIfCancellationRequested();
                    found.AddRange(document.FindText(page, text, matchCase: false));
                }
                return found;
            }, token);

            if (token.IsCancellationRequested || !ReferenceEquals(document, Document)) return;

            // Start at the first hit on or after the page being read.
            var first = matches.FindIndex(m => m.PageIndex >= CurrentPage);
            ActiveMatch = -1;
            SearchMatches = matches;
            ActiveMatch = matches.Count == 0 ? -1 : Math.Max(first, 0);
            UpdateSearchStatus();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            SearchStatus = "";
            ErrorMessage = $"Die Suche ist fehlgeschlagen: {ex.Message}";
        }
    }

    private void UpdateSearchStatus() =>
        SearchStatus = SearchMatches.Count == 0 ? "Nicht gefunden" : $"{ActiveMatch + 1} von {SearchMatches.Count}";

    [RelayCommand]
    private void FindNext() => StepMatch(1);

    [RelayCommand]
    private void FindPrevious() => StepMatch(-1);

    private void StepMatch(int direction)
    {
        var count = SearchMatches.Count;
        if (count == 0) return;
        ActiveMatch = ((ActiveMatch < 0 ? 0 : ActiveMatch + direction) % count + count) % count;
        UpdateSearchStatus();
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using Avalonia;
using Avalonia.Media.Imaging;

namespace Dokumentenbetrachter.Documents;

/// <summary>
/// A loaded document, independent of its file format. This is the counterpart of
/// Evince's EvDocument: the view and the shell only talk to this interface, each
/// file format is a backend implementing it.
///
/// Coordinates handed in and out are "normalized": fractions (0..1) of the
/// unrotated page, origin at the top left. All members are thread-safe.
/// </summary>
public interface IDocument : IDisposable
{
    string? Title { get; }

    int PageCount { get; }

    /// <summary>Size of the unrotated page in points (1/72 inch).</summary>
    Size GetPageSize(int pageIndex);

    /// <summary>
    /// Renders <paramref name="region"/> of a page that is scaled to
    /// <paramref name="fullSize"/> pixels (after applying <paramref name="rotation"/>,
    /// in quarter turns clockwise). Returns null if the page cannot be rendered.
    /// With <paramref name="forPrint"/> the page is drawn as it belongs on paper, without
    /// on-screen aids such as the highlighting of form fields.
    /// </summary>
    WriteableBitmap? RenderPage(int pageIndex, PixelSize fullSize, PixelRect region, int rotation, bool forPrint = false);

    IReadOnlyList<OutlineItem> GetOutline();

    IReadOnlyList<SearchMatch> FindText(int pageIndex, string text, bool matchCase);

    DocumentLink? GetLinkAt(int pageIndex, Point normalizedPoint);

    /// <summary>Metadata and technical facts about the file. Quick.</summary>
    DocumentProperties GetProperties();

    /// <summary>
    /// The fonts the document uses. This walks through every page and can take a while
    /// for long documents; cancel it when the result is no longer wanted.
    /// </summary>
    IReadOnlyList<FontInfo> GetFonts(System.Threading.CancellationToken cancellation);

    /// <summary>Whether the document carries digital signatures. Quick; nothing is checked yet.</summary>
    bool HasSignatures { get; }

    /// <summary>
    /// The digital signatures of the document, each one checked. Empty if it is not signed.
    /// Reads the whole file again and can take a moment.
    /// </summary>
    IReadOnlyList<SignatureInfo> GetSignatures();

    /// <summary>Where the links of a page are, for showing that they can be clicked.</summary>
    IReadOnlyList<Rect> GetLinkAreas(int pageIndex);

    // Text selection. Characters of a page are addressed by their index in reading order.

    /// <summary>Index of the character at (or close to) a point, or -1 if there is no text nearby.</summary>
    int GetCharIndexAt(int pageIndex, Point normalizedPoint);

    /// <summary>The word around a character, as a range of character indices.</summary>
    (int Start, int Length) GetWordAt(int pageIndex, int charIndex);

    /// <summary>Boxes covering a run of characters. A negative <paramref name="count"/> means "to the end of the page".</summary>
    IReadOnlyList<Rect> GetTextRects(int pageIndex, int start, int count);

    /// <summary>The text of a run of characters. A negative <paramref name="count"/> means "to the end of the page".</summary>
    string GetText(int pageIndex, int start, int count);

    /// <summary>The fillable (not read-only) form fields on a page.</summary>
    IReadOnlyList<FormField> GetFormFields(int pageIndex);

    /// <summary>These return true if the document was changed; pages must then be rendered again.</summary>
    bool SetFormFieldText(FormField field, string text);

    bool ToggleFormField(FormField field);

    bool SelectFormFieldOption(FormField field, int optionIndex);

    /// <summary>True once form fields were changed, i.e. there is something to save.</summary>
    bool IsModified { get; }

    /// <summary>
    /// Writes the document in its current state. <paramref name="removeSecurity"/> drops
    /// the password protection, for handing the file to consumers that cannot ask for one.
    /// </summary>
    void Save(Stream target, bool removeSecurity = false);
}

/// <summary>What a document says about itself; anything it does not state is null.</summary>
public sealed record DocumentProperties(
    string? Title,
    string? Author,
    string? Subject,
    string? Keywords,
    string? Creator,
    string? Producer,
    DateTimeOffset? Created,
    DateTimeOffset? Modified,
    string Format,
    long FileSize,
    bool IsEncrypted,
    bool MayPrint,
    bool MayCopy,
    bool MayModify);

/// <summary>A font used in a document. A subset font contains only the characters the document needs.</summary>
public sealed record FontInfo(string Name, bool IsEmbedded, bool IsSubset);

/// <summary>
/// A digital signature and the outcome of checking it. <see cref="IsIntact"/> says whether the
/// signed content is unchanged (null: could not be checked, see <see cref="Error"/>);
/// <see cref="IsCertificateTrusted"/> whether the signer's identity is vouched for by a
/// certificate authority this device trusts. A signature that does not cover the whole
/// document was followed by later additions (revision &lt; total revisions).
/// </summary>
public sealed record SignatureInfo(string FieldName)
{
    public bool? IsIntact { get; init; }
    public string? Error { get; init; }
    public bool CoversWholeDocument { get; init; }
    public int Revision { get; init; }
    public int TotalRevisions { get; init; }
    /// <summary>A document timestamp: proves when the document existed, not who signed it.</summary>
    public bool IsDocumentTimestamp { get; init; }
    public string? SignerName { get; init; }
    public string? Issuer { get; init; }
    public string? Reason { get; init; }
    public string? Location { get; init; }
    public DateTimeOffset? SignedAt { get; init; }
    /// <summary>True if <see cref="SignedAt"/> comes from a timestamp authority rather than the signer's clock.</summary>
    public bool HasTrustedTime { get; init; }
    public string? Algorithm { get; init; }
    public DateTime? CertificateValidFrom { get; init; }
    public DateTime? CertificateValidTo { get; init; }
    public bool IsCertificateTrusted { get; init; }
    public string? CertificateProblem { get; init; }
}

public enum FormFieldKind
{
    Text,
    CheckBox,
    RadioButton,
    Choice,
}

/// <summary>Snapshot of a form field; <see cref="Index"/> identifies it on its page.</summary>
public sealed record FormField(
    int PageIndex,
    int Index,
    FormFieldKind Kind,
    Rect Bounds,
    string Name,
    string Value,
    bool IsChecked,
    bool IsMultiline,
    bool IsPassword,
    IReadOnlyList<string> Options,
    int SelectedOption);

/// <summary>
/// An entry of the table of contents. <see cref="Top"/> is where on the page it points to
/// (0 = top edge, 1 = bottom edge), or null for "the page as a whole".
/// </summary>
public sealed record OutlineItem(string Title, int PageIndex, double? Top, IReadOnlyList<OutlineItem> Children);

/// <summary>One search hit; a hit that wraps across lines has several rectangles.</summary>
public sealed record SearchMatch(int PageIndex, IReadOnlyList<Rect> Rects);

/// <summary>
/// A link target: either a place in the same document (page and, if the link says so,
/// the vertical position on it as in <see cref="OutlineItem.Top"/>) or an external URI.
/// </summary>
public sealed record DocumentLink(int PageIndex, string? Uri, double? Top = null);

public class DocumentLoadException(string message) : Exception(message);

public sealed class PasswordRequiredException() : DocumentLoadException("Das Dokument ist passwortgeschützt.");

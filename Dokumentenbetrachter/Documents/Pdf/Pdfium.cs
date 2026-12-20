using System.Runtime.InteropServices;

namespace Dokumentenbetrachter.Documents.Pdf;

/// <summary>
/// Minimal P/Invoke surface of PDFium (public/fpdfview.h, fpdf_text.h, fpdf_doc.h).
/// PDFium is not thread-safe: every call must be made while holding <see cref="Lock"/>.
/// </summary>
internal static unsafe partial class Pdfium
{
    private const string Lib = "pdfium";

    public static readonly object Lock = new();

    public const int ErrPassword = 4;
    public const int BitmapBgra = 4;
    public const int RenderAnnotations = 0x01;
    public const int RenderPrinting = 0x800;
    public const int MatchCase = 0x01;
    public const int ActionGoTo = 1;
    public const int ActionUri = 3;

    private static bool s_initialized;

    /// <summary>Must be called with <see cref="Lock"/> held.</summary>
    public static void EnsureInitialized()
    {
        if (s_initialized) return;
        FPDF_InitLibrary();
        s_initialized = true;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct SizeF
    {
        public float Width;
        public float Height;
    }

    [LibraryImport(Lib)]
    private static partial void FPDF_InitLibrary();

    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial nint FPDF_LoadMemDocument64(nint data, nuint size, string? password);

    [LibraryImport(Lib)]
    public static partial CULong FPDF_GetLastError();

    [LibraryImport(Lib)]
    public static partial void FPDF_CloseDocument(nint document);

    [LibraryImport(Lib)]
    public static partial int FPDF_GetPageCount(nint document);

    [LibraryImport(Lib)]
    public static partial int FPDF_GetPageSizeByIndexF(nint document, int pageIndex, SizeF* size);

    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial CULong FPDF_GetMetaText(nint document, string tag, void* buffer, CULong bufferLength);

    [LibraryImport(Lib)]
    public static partial nint FPDF_LoadPage(nint document, int pageIndex);

    [LibraryImport(Lib)]
    public static partial void FPDF_ClosePage(nint page);

    [LibraryImport(Lib)]
    public static partial nint FPDFBitmap_CreateEx(int width, int height, int format, nint firstScan, int stride);

    [LibraryImport(Lib)]
    public static partial void FPDFBitmap_FillRect(nint bitmap, int left, int top, int width, int height, CULong color);

    [LibraryImport(Lib)]
    public static partial void FPDFBitmap_Destroy(nint bitmap);

    [LibraryImport(Lib)]
    public static partial void FPDF_RenderPageBitmap(nint bitmap, nint page, int startX, int startY, int sizeX, int sizeY, int rotate, int flags);

    [LibraryImport(Lib)]
    public static partial int FPDF_PageToDevice(nint page, int startX, int startY, int sizeX, int sizeY, int rotate, double pageX, double pageY, int* deviceX, int* deviceY);

    [LibraryImport(Lib)]
    public static partial int FPDF_DeviceToPage(nint page, int startX, int startY, int sizeX, int sizeY, int rotate, int deviceX, int deviceY, double* pageX, double* pageY);

    // --- Document properties and fonts (fpdfview.h, fpdf_ext.h, fpdf_edit.h) ---

    public const int PageObjectText = 1;
    public const int PageObjectForm = 5;

    /// <summary>Writes e.g. 14 for PDF 1.4.</summary>
    [LibraryImport(Lib)]
    public static partial int FPDF_GetFileVersion(nint document, int* version);

    /// <summary>The permission bits of the encryption dictionary; all set for an unprotected file.</summary>
    [LibraryImport(Lib)]
    public static partial CULong FPDF_GetDocPermissions(nint document);

    /// <summary>Number of digital signatures, -1 on error (fpdf_signature.h).</summary>
    [LibraryImport(Lib)]
    public static partial int FPDF_GetSignatureCount(nint document);

    [LibraryImport(Lib)]
    public static partial nint FPDF_GetSignatureObject(nint document, int index);

    /// <summary>The signature container (DER), padded with zeros to the size of its placeholder.</summary>
    [LibraryImport(Lib)]
    public static partial CULong FPDFSignatureObj_GetContents(nint signature, void* buffer, CULong length);

    /// <summary>Pairs of offset and length; returns the number of integers.</summary>
    [LibraryImport(Lib)]
    public static partial CULong FPDFSignatureObj_GetByteRange(nint signature, int* buffer, CULong length);

    /// <summary>ASCII with terminator, e.g. "adbe.pkcs7.detached".</summary>
    [LibraryImport(Lib)]
    public static partial CULong FPDFSignatureObj_GetSubFilter(nint signature, byte* buffer, CULong length);

    /// <summary>UTF-16LE with terminator.</summary>
    [LibraryImport(Lib)]
    public static partial CULong FPDFSignatureObj_GetReason(nint signature, void* buffer, CULong length);

    /// <summary>ASCII with terminator, a PDF date ("D:2024…").</summary>
    [LibraryImport(Lib)]
    public static partial CULong FPDFSignatureObj_GetTime(nint signature, byte* buffer, CULong length);

    /// <summary>-1 if the document is not encrypted.</summary>
    [LibraryImport(Lib)]
    public static partial int FPDF_GetSecurityHandlerRevision(nint document);

    [LibraryImport(Lib)]
    public static partial int FPDFPage_CountObjects(nint page);

    [LibraryImport(Lib)]
    public static partial nint FPDFPage_GetObject(nint page, int index);

    [LibraryImport(Lib)]
    public static partial int FPDFPageObj_GetType(nint pageObject);

    [LibraryImport(Lib)]
    public static partial int FPDFFormObj_CountObjects(nint formObject);

    [LibraryImport(Lib)]
    public static partial nint FPDFFormObj_GetObject(nint formObject, CULong index);

    [LibraryImport(Lib)]
    public static partial nint FPDFTextObj_GetFont(nint textObject);

    /// <summary>UTF-8; returns the length including the terminator.</summary>
    [LibraryImport(Lib)]
    public static partial nuint FPDFFont_GetBaseFontName(nint font, byte* buffer, nuint length);

    /// <summary>1 embedded, 0 not embedded, -1 on error.</summary>
    [LibraryImport(Lib)]
    public static partial int FPDFFont_GetIsEmbedded(nint font);

    // --- Forms (fpdf_formfill.h, fpdf_annot.h) ---

    public const int AnnotWidget = 20;
    public const int FieldTypeCheckBox = 2;
    public const int FieldTypeRadioButton = 3;
    public const int FieldTypeComboBox = 4;
    public const int FieldTypeListBox = 5;
    public const int FieldTypeText = 6;
    public const int FieldReadOnly = 1 << 0;
    public const int FieldTextMultiline = 1 << 12;
    public const int FieldTextPassword = 1 << 13;

    [StructLayout(LayoutKind.Sequential)]
    public struct RectF
    {
        public float Left;
        public float Top;
        public float Right;
        public float Bottom;
    }

    [LibraryImport(Lib)]
    public static partial nint FPDFDOC_InitFormFillEnvironment(nint document, void* formInfo);

    [LibraryImport(Lib)]
    public static partial void FPDFDOC_ExitFormFillEnvironment(nint form);

    [LibraryImport(Lib)]
    public static partial void FORM_OnAfterLoadPage(nint page, nint form);

    [LibraryImport(Lib)]
    public static partial void FORM_OnBeforeClosePage(nint page, nint form);

    [LibraryImport(Lib)]
    public static partial void FPDF_FFLDraw(nint form, nint bitmap, nint page, int startX, int startY, int sizeX, int sizeY, int rotate, int flags);

    [LibraryImport(Lib)]
    public static partial void FPDF_SetFormFieldHighlightColor(nint form, int fieldType, CULong color);

    [LibraryImport(Lib)]
    public static partial void FPDF_SetFormFieldHighlightAlpha(nint form, byte alpha);

    [LibraryImport(Lib)]
    public static partial int FORM_OnMouseMove(nint form, nint page, int modifier, double pageX, double pageY);

    [LibraryImport(Lib)]
    public static partial int FORM_OnLButtonDown(nint form, nint page, int modifier, double pageX, double pageY);

    [LibraryImport(Lib)]
    public static partial int FORM_OnLButtonUp(nint form, nint page, int modifier, double pageX, double pageY);

    [LibraryImport(Lib)]
    public static partial int FORM_SetFocusedAnnot(nint form, nint annot);

    [LibraryImport(Lib)]
    public static partial int FORM_SelectAllText(nint form, nint page);

    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf16)]
    public static partial void FORM_ReplaceSelection(nint form, nint page, string text);

    [LibraryImport(Lib)]
    public static partial int FORM_SetIndexSelected(nint form, nint page, int index, int selected);

    [LibraryImport(Lib)]
    public static partial int FORM_ForceToKillFocus(nint form);

    [LibraryImport(Lib)]
    public static partial int FPDFPage_GetAnnotCount(nint page);

    [LibraryImport(Lib)]
    public static partial nint FPDFPage_GetAnnot(nint page, int index);

    [LibraryImport(Lib)]
    public static partial void FPDFPage_CloseAnnot(nint annot);

    [LibraryImport(Lib)]
    public static partial int FPDFAnnot_GetSubtype(nint annot);

    [LibraryImport(Lib)]
    public static partial int FPDFAnnot_GetRect(nint annot, RectF* rect);

    [LibraryImport(Lib)]
    public static partial int FPDFAnnot_GetFormFieldType(nint form, nint annot);

    [LibraryImport(Lib)]
    public static partial int FPDFAnnot_GetFormFieldFlags(nint form, nint annot);

    [LibraryImport(Lib)]
    public static partial CULong FPDFAnnot_GetFormFieldName(nint form, nint annot, void* buffer, CULong bufferLength);

    [LibraryImport(Lib)]
    public static partial CULong FPDFAnnot_GetFormFieldValue(nint form, nint annot, void* buffer, CULong bufferLength);

    [LibraryImport(Lib)]
    public static partial int FPDFAnnot_GetOptionCount(nint form, nint annot);

    [LibraryImport(Lib)]
    public static partial CULong FPDFAnnot_GetOptionLabel(nint form, nint annot, int index, void* buffer, CULong bufferLength);

    [LibraryImport(Lib)]
    public static partial int FPDFAnnot_IsOptionSelected(nint form, nint annot, int index);

    [LibraryImport(Lib)]
    public static partial int FPDFAnnot_IsChecked(nint form, nint annot);

    // --- Saving (fpdf_save.h) ---

    public const uint SaveNoIncremental = 2;
    public const uint SaveRemoveSecurity = 3;

    [StructLayout(LayoutKind.Sequential)]
    public struct FileWrite
    {
        public int Version;
        public delegate* unmanaged[Cdecl]<FileWrite*, void*, CULong, int> WriteBlock;
    }

    [LibraryImport(Lib)]
    public static partial int FPDF_SaveAsCopy(nint document, FileWrite* fileWrite, CULong flags);

    // --- Text ---

    [LibraryImport(Lib)]
    public static partial nint FPDFText_LoadPage(nint page);

    [LibraryImport(Lib)]
    public static partial void FPDFText_ClosePage(nint textPage);

    [LibraryImport(Lib)]
    public static partial int FPDFText_CountChars(nint textPage);

    [LibraryImport(Lib)]
    public static partial int FPDFText_GetCharIndexAtPos(nint textPage, double x, double y, double xTolerance, double yTolerance);

    [LibraryImport(Lib)]
    public static partial uint FPDFText_GetUnicode(nint textPage, int index);

    /// <summary>Writes up to <paramref name="count"/> UTF-16 units plus a terminator; returns the number written including it.</summary>
    [LibraryImport(Lib)]
    public static partial int FPDFText_GetText(nint textPage, int startIndex, int count, char* result);

    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf16)]
    public static partial nint FPDFText_FindStart(nint textPage, string findWhat, CULong flags, int startIndex);

    [LibraryImport(Lib)]
    public static partial int FPDFText_FindNext(nint search);

    [LibraryImport(Lib)]
    public static partial int FPDFText_GetSchResultIndex(nint search);

    [LibraryImport(Lib)]
    public static partial int FPDFText_GetSchCount(nint search);

    [LibraryImport(Lib)]
    public static partial void FPDFText_FindClose(nint search);

    [LibraryImport(Lib)]
    public static partial int FPDFText_CountRects(nint textPage, int startIndex, int count);

    [LibraryImport(Lib)]
    public static partial int FPDFText_GetRect(nint textPage, int rectIndex, double* left, double* top, double* right, double* bottom);

    // --- Outline, destinations, links ---

    [LibraryImport(Lib)]
    public static partial nint FPDFBookmark_GetFirstChild(nint document, nint bookmark);

    [LibraryImport(Lib)]
    public static partial nint FPDFBookmark_GetNextSibling(nint document, nint bookmark);

    [LibraryImport(Lib)]
    public static partial CULong FPDFBookmark_GetTitle(nint bookmark, void* buffer, CULong bufferLength);

    [LibraryImport(Lib)]
    public static partial nint FPDFBookmark_GetDest(nint document, nint bookmark);

    [LibraryImport(Lib)]
    public static partial nint FPDFBookmark_GetAction(nint bookmark);

    [LibraryImport(Lib)]
    public static partial CULong FPDFAction_GetType(nint action);

    [LibraryImport(Lib)]
    public static partial nint FPDFAction_GetDest(nint document, nint action);

    [LibraryImport(Lib)]
    public static partial CULong FPDFAction_GetURIPath(nint document, nint action, void* buffer, CULong bufferLength);

    [LibraryImport(Lib)]
    public static partial int FPDFDest_GetDestPageIndex(nint document, nint dest);

    [LibraryImport(Lib)]
    public static partial nint FPDFLink_GetLinkAtPoint(nint page, double x, double y);

    [LibraryImport(Lib)]
    public static partial nint FPDFLink_GetDest(nint document, nint link);

    [LibraryImport(Lib)]
    public static partial nint FPDFLink_GetAction(nint link);

    /// <summary>Position a destination scrolls to, in page coordinates; each part is optional.</summary>
    [LibraryImport(Lib)]
    public static partial int FPDFDest_GetLocationInPage(nint dest, int* hasX, int* hasY, int* hasZoom, float* x, float* y, float* zoom);

    [LibraryImport(Lib)]
    public static partial int FPDFLink_Enumerate(nint page, int* startPosition, nint* link);

    [LibraryImport(Lib)]
    public static partial int FPDFLink_GetAnnotRect(nint link, RectF* rect);

    // Web links: URLs that merely appear in the page text, without a link annotation.

    [LibraryImport(Lib)]
    public static partial nint FPDFLink_LoadWebLinks(nint textPage);

    [LibraryImport(Lib)]
    public static partial void FPDFLink_CloseWebLinks(nint webLinks);

    [LibraryImport(Lib)]
    public static partial int FPDFLink_CountWebLinks(nint webLinks);

    /// <summary>Returns the number of UTF-16 units including the terminator.</summary>
    [LibraryImport(Lib)]
    public static partial int FPDFLink_GetURL(nint webLinks, int linkIndex, char* buffer, int bufferLength);

    [LibraryImport(Lib)]
    public static partial int FPDFLink_CountRects(nint webLinks, int linkIndex);

    [LibraryImport(Lib)]
    public static partial int FPDFLink_GetRect(nint webLinks, int linkIndex, int rectIndex, double* left, double* top, double* right, double* bottom);
}

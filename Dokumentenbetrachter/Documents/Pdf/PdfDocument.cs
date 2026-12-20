using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace Dokumentenbetrachter.Documents.Pdf;

/// <summary>PDF backend on top of PDFium.</summary>
internal sealed unsafe class PdfDocument : IDocument
{
    // Normalized coordinates are converted through a virtual device with this
    // many units per point, because PDFium's device coordinates are integers.
    private const double VirtualUnitsPerPoint = 100;
    private const int MaxOutlineItems = 20000;
    private const int MaxOutlineDepth = 32;

    private readonly DocumentData _data;
    private readonly Size[] _pageSizes;
    // FPDF_FORMFILLINFO is a version number followed by callback pointers (more of
    // them in XFA builds); this is comfortably larger than any variant.
    private const int FormInfoSize = 1024;
    private const byte FieldHighlightAlpha = 100;

    private nint _document;
    private nint _form;
    private void* _formInfo;
    private IReadOnlyList<OutlineItem>? _outline;

    private PdfDocument(DocumentData data, nint document)
    {
        _data = data;
        HasSignatures = Pdfium.FPDF_GetSignatureCount(document) > 0;
        _document = document;

        _pageSizes = new Size[Math.Max(0, Pdfium.FPDF_GetPageCount(document))];
        for (var i = 0; i < _pageSizes.Length; i++)
        {
            Pdfium.SizeF size;
            _pageSizes[i] = Pdfium.FPDF_GetPageSizeByIndexF(document, i, &size) != 0 && size.Width > 0 && size.Height > 0
                ? new Size(size.Width, size.Height)
                : new Size(595, 842); // unreadable page: fall back to A4
        }

        var length = (int)Pdfium.FPDF_GetMetaText(document, "Title", null, new CULong(0)).Value;
        if (length > 2)
        {
            var buffer = new byte[length];
            fixed (byte* p = buffer)
                Pdfium.FPDF_GetMetaText(document, "Title", p, new CULong((uint)length));
            var title = Encoding.Unicode.GetString(buffer, 0, length - 2).Trim();
            Title = title.Length > 0 ? title : null;
        }

        // Form module. The callback table stays zeroed: it only serves interactive in-page
        // editing (caret timers, invalidation), while fields here are edited through the
        // app's own controls. It must stay allocated for as long as the form handle lives.
        _formInfo = NativeMemory.AllocZeroed(FormInfoSize);
        *(int*)_formInfo = 1; // FPDF_FORMFILLINFO.version
        _form = Pdfium.FPDFDOC_InitFormFillEnvironment(document, _formInfo);
        if (_form != 0)
        {
            Pdfium.FPDF_SetFormFieldHighlightColor(_form, 0, new CULong(0xFFE4DD));
            Pdfium.FPDF_SetFormFieldHighlightAlpha(_form, FieldHighlightAlpha);
        }
    }

    public static PdfDocument Open(DocumentData data, string? password)
    {
        lock (Pdfium.Lock)
        {
            Pdfium.EnsureInitialized();
            var document = Pdfium.FPDF_LoadMemDocument64(data.Pointer, data.Length, password);
            if (document == 0)
            {
                if ((int)Pdfium.FPDF_GetLastError().Value == Pdfium.ErrPassword)
                    throw new PasswordRequiredException();
                throw new DocumentLoadException("Das PDF-Dokument ist beschädigt oder ungültig und konnte nicht geladen werden.");
            }

            try
            {
                return new PdfDocument(data, document);
            }
            catch
            {
                Pdfium.FPDF_CloseDocument(document);
                throw;
            }
        }
    }

    public string? Title { get; }

    public string FileExtension => "pdf";

    public int PageCount => _pageSizes.Length;

    public Size GetPageSize(int pageIndex) => _pageSizes[pageIndex];

    public WriteableBitmap? RenderPage(int pageIndex, PixelSize fullSize, PixelRect region, int rotation, bool forPrint = false)
    {
        if (region.Width <= 0 || region.Height <= 0) return null;

        lock (Pdfium.Lock)
        {
            if (_document == 0) return null;
            var page = LoadPage(pageIndex);
            if (page == 0) return null;
            try
            {
                var bitmap = new WriteableBitmap(region.Size, new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
                using (var buffer = bitmap.Lock())
                {
                    var target = Pdfium.FPDFBitmap_CreateEx(region.Width, region.Height, Pdfium.BitmapBgra, buffer.Address, buffer.RowBytes);
                    if (target == 0)
                    {
                        bitmap.Dispose();
                        return null;
                    }
                    Pdfium.FPDFBitmap_FillRect(target, 0, 0, region.Width, region.Height, new CULong(0xFFFFFFFF));
                    var flags = Pdfium.RenderAnnotations | (forPrint ? Pdfium.RenderPrinting : 0);
                    Pdfium.FPDF_RenderPageBitmap(target, page, -region.X, -region.Y, fullSize.Width, fullSize.Height,
                        rotation & 3, flags);
                    // Form fields are not part of the page content; the form module draws them on top.
                    if (_form != 0)
                    {
                        // The coloured field highlight is an on-screen aid and must not end up on paper.
                        if (forPrint) Pdfium.FPDF_SetFormFieldHighlightAlpha(_form, 0);
                        Pdfium.FPDF_FFLDraw(_form, target, page, -region.X, -region.Y, fullSize.Width, fullSize.Height,
                            rotation & 3, flags);
                        if (forPrint) Pdfium.FPDF_SetFormFieldHighlightAlpha(_form, FieldHighlightAlpha);
                    }
                    Pdfium.FPDFBitmap_Destroy(target);
                }
                return bitmap;
            }
            finally
            {
                ClosePage(page);
            }
        }
    }

    public IReadOnlyList<SearchMatch> FindText(int pageIndex, string text, bool matchCase)
    {
        var matches = new List<SearchMatch>();
        if (string.IsNullOrEmpty(text)) return matches;

        lock (Pdfium.Lock)
        {
            if (_document == 0) return matches;
            var page = LoadPage(pageIndex);
            if (page == 0) return matches;
            nint textPage = 0, search = 0;
            try
            {
                textPage = Pdfium.FPDFText_LoadPage(page);
                if (textPage == 0) return matches;
                search = Pdfium.FPDFText_FindStart(textPage, text, new CULong(matchCase ? (uint)Pdfium.MatchCase : 0), 0);
                if (search == 0) return matches;

                while (Pdfium.FPDFText_FindNext(search) != 0)
                {
                    var rects = ReadTextRects(page, textPage, pageIndex,
                        Pdfium.FPDFText_GetSchResultIndex(search), Pdfium.FPDFText_GetSchCount(search));
                    if (rects.Count > 0) matches.Add(new SearchMatch(pageIndex, rects));
                }
            }
            finally
            {
                if (search != 0) Pdfium.FPDFText_FindClose(search);
                if (textPage != 0) Pdfium.FPDFText_ClosePage(textPage);
                ClosePage(page);
            }
        }
        return matches;
    }

    public DocumentLink? GetLinkAt(int pageIndex, Point normalizedPoint)
    {
        lock (Pdfium.Lock)
        {
            if (_document == 0) return null;
            var page = LoadPage(pageIndex);
            if (page == 0) return null;
            try
            {
                var (deviceWidth, deviceHeight) = VirtualDevice(pageIndex);
                double x, y;
                Pdfium.FPDF_DeviceToPage(page, 0, 0, deviceWidth, deviceHeight, 0,
                    (int)(normalizedPoint.X * deviceWidth), (int)(normalizedPoint.Y * deviceHeight), &x, &y);

                var link = Pdfium.FPDFLink_GetLinkAtPoint(page, x, y);
                if (link == 0) return WebLinkAt(pageIndex, x, y);

                var dest = Pdfium.FPDFLink_GetDest(_document, link);
                if (dest != 0) return PageLink(dest);

                var action = Pdfium.FPDFLink_GetAction(link);
                if (action == 0) return null;
                switch ((int)Pdfium.FPDFAction_GetType(action).Value)
                {
                    case Pdfium.ActionGoTo:
                        dest = Pdfium.FPDFAction_GetDest(_document, action);
                        return dest != 0 ? PageLink(dest) : null;
                    case Pdfium.ActionUri:
                        var length = (int)Pdfium.FPDFAction_GetURIPath(_document, action, null, new CULong(0)).Value;
                        if (length <= 1) return null;
                        var buffer = new byte[length];
                        fixed (byte* p = buffer)
                            Pdfium.FPDFAction_GetURIPath(_document, action, p, new CULong((uint)length));
                        return new DocumentLink(-1, Encoding.UTF8.GetString(buffer, 0, length - 1));
                    default:
                        return null;
                }
            }
            finally
            {
                ClosePage(page);
            }
        }
    }

    public IReadOnlyList<OutlineItem> GetOutline()
    {
        lock (Pdfium.Lock)
        {
            if (_outline is not null) return _outline;
            if (_document == 0) return [];
            var budget = MaxOutlineItems;
            return _outline = ReadOutline(0, 0, new HashSet<nint>(), ref budget);
        }
    }

    private List<OutlineItem> ReadOutline(nint parent, int depth, HashSet<nint> seen, ref int budget)
    {
        var items = new List<OutlineItem>();
        if (depth > MaxOutlineDepth) return items;

        // Broken files can contain cycles, hence the "seen" set and the item budget.
        for (var bookmark = Pdfium.FPDFBookmark_GetFirstChild(_document, parent);
             bookmark != 0 && budget > 0 && seen.Add(bookmark);
             bookmark = Pdfium.FPDFBookmark_GetNextSibling(_document, bookmark))
        {
            budget--;

            var title = "";
            var length = (int)Pdfium.FPDFBookmark_GetTitle(bookmark, null, new CULong(0)).Value;
            if (length > 2)
            {
                var buffer = new byte[length];
                fixed (byte* p = buffer)
                    Pdfium.FPDFBookmark_GetTitle(bookmark, p, new CULong((uint)length));
                title = Encoding.Unicode.GetString(buffer, 0, length - 2);
            }

            var dest = Pdfium.FPDFBookmark_GetDest(_document, bookmark);
            if (dest == 0)
            {
                var action = Pdfium.FPDFBookmark_GetAction(bookmark);
                if (action != 0 && (int)Pdfium.FPDFAction_GetType(action).Value == Pdfium.ActionGoTo)
                    dest = Pdfium.FPDFAction_GetDest(_document, action);
            }
            var pageIndex = dest != 0 ? Pdfium.FPDFDest_GetDestPageIndex(_document, dest) : -1;
            var top = pageIndex >= 0 && pageIndex < PageCount ? DestinationTop(dest, pageIndex) : null;

            items.Add(new OutlineItem(title, pageIndex, top, ReadOutline(bookmark, depth + 1, seen, ref budget)));
        }
        return items;
    }

    // --------------------------------------------------------------- properties

    public DocumentProperties GetProperties()
    {
        lock (Pdfium.Lock)
        {
            ObjectDisposedException.ThrowIf(_document == 0, this);
            var document = _document;
            string? Meta(string tag)
            {
                var value = ReadWide((buffer, length) => Pdfium.FPDF_GetMetaText(document, tag, buffer, length)).Trim();
                return value.Length > 0 ? value : null;
            }

            int version;
            var format = Pdfium.FPDF_GetFileVersion(document, &version) != 0 && version > 0
                ? $"PDF {version / 10}.{version % 10}"
                : "PDF";

            // Permission bits as numbered in the PDF specification: 3 = print, 4 = modify, 5 = copy.
            var encrypted = Pdfium.FPDF_GetSecurityHandlerRevision(document) >= 0;
            var permissions = (uint)Pdfium.FPDF_GetDocPermissions(document).Value;
            bool Allowed(int bit) => !encrypted || (permissions & (1u << (bit - 1))) != 0;

            return new DocumentProperties(
                Meta("Title"), Meta("Author"), Meta("Subject"), Meta("Keywords"), Meta("Creator"), Meta("Producer"),
                ParsePdfDate(Meta("CreationDate")), ParsePdfDate(Meta("ModDate")),
                format, (long)_data.Length, encrypted, Allowed(3), Allowed(5), Allowed(4));
        }
    }

    /// <summary>Parses a PDF date such as "D:20240131120000+01'00'"; anything after the year may be missing.</summary>
    internal static DateTimeOffset? ParsePdfDate(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var s = text.Trim();
        if (s.StartsWith("D:", StringComparison.Ordinal)) s = s[2..];

        var position = 0;
        int Number(int digits, int fallback)
        {
            if (position + digits > s.Length || !int.TryParse(s.AsSpan(position, digits), out var value)) return fallback;
            position += digits;
            return value;
        }

        var year = Number(4, -1);
        if (year < 1) return null;
        int month = Number(2, 1), day = Number(2, 1), hour = Number(2, 0), minute = Number(2, 0), second = Number(2, 0);

        var offset = TimeSpan.Zero;
        if (position < s.Length && s[position] is '+' or '-')
        {
            var sign = s[position++] == '-' ? -1 : 1;
            var offsetHours = Number(2, 0);
            if (position < s.Length && s[position] == '\'') position++;
            offset = new TimeSpan(offsetHours, Number(2, 0), 0) * sign;
        }

        try
        {
            return new DateTimeOffset(year, month, day, hour, minute, second, offset);
        }
        catch (ArgumentException)
        {
            return null; // out-of-range parts in a broken file
        }
    }

    public IReadOnlyList<FontInfo> GetFonts(System.Threading.CancellationToken cancellation)
    {
        // PDFium has no "list the fonts" call; the fonts are those of the text objects on the pages.
        var fonts = new Dictionary<(string Name, bool Embedded), FontInfo>();
        var buffer = new byte[512];

        void Collect(nint container, bool isForm, int depth)
        {
            var count = isForm ? Pdfium.FPDFFormObj_CountObjects(container) : Pdfium.FPDFPage_CountObjects(container);
            for (var i = 0; i < count; i++)
            {
                var item = isForm
                    ? Pdfium.FPDFFormObj_GetObject(container, new CULong((uint)i))
                    : Pdfium.FPDFPage_GetObject(container, i);
                if (item == 0) continue;

                switch (Pdfium.FPDFPageObj_GetType(item))
                {
                    case Pdfium.PageObjectForm when depth < 8: // content nested in a form XObject
                        Collect(item, true, depth + 1);
                        break;
                    case Pdfium.PageObjectText:
                        var font = Pdfium.FPDFTextObj_GetFont(item);
                        if (font == 0) break;
                        int length;
                        fixed (byte* p = buffer)
                            length = (int)Pdfium.FPDFFont_GetBaseFontName(font, p, (nuint)buffer.Length);
                        if (length <= 1 || length > buffer.Length) break;

                        var name = Encoding.UTF8.GetString(buffer, 0, length - 1);
                        var embedded = Pdfium.FPDFFont_GetIsEmbedded(font) == 1;
                        // A subset font is tagged with six capitals and a plus sign, e.g. "ABCDEF+Arial".
                        var subset = name.Length > 7 && name[6] == '+' && name.AsSpan(0, 6).IndexOfAnyExceptInRange('A', 'Z') < 0;
                        fonts.TryAdd((name, embedded), new FontInfo(subset ? name[7..] : name, embedded, subset));
                        break;
                }
            }
        }

        for (var pageIndex = 0; pageIndex < PageCount; pageIndex++)
        {
            cancellation.ThrowIfCancellationRequested();
            // One lock per page, so that rendering stays responsive while a long document is scanned.
            lock (Pdfium.Lock)
            {
                if (_document == 0) break;
                var page = Pdfium.FPDF_LoadPage(_document, pageIndex);
                if (page == 0) continue;
                try
                {
                    Collect(page, false, 0);
                }
                finally
                {
                    Pdfium.FPDF_ClosePage(page);
                }
            }
        }

        var result = new List<FontInfo>(fonts.Values);
        result.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase));
        return result;
    }

    public bool HasSignatures { get; }

    public IReadOnlyList<SignatureInfo> GetSignatures()
    {
        // The signatures are checked against the file as it was opened, not against
        // changes made to form fields since then.
        var raw = new List<RawSignature>();
        byte[] file;
        bool encrypted;
        lock (Pdfium.Lock)
        {
            ObjectDisposedException.ThrowIf(_document == 0, this);
            if (!HasSignatures) return [];

            var count = Pdfium.FPDF_GetSignatureCount(_document);
            for (var i = 0; i < count; i++)
            {
                var signature = Pdfium.FPDF_GetSignatureObject(_document, i);
                if (signature == 0) continue;

                var contents = new byte[(int)Pdfium.FPDFSignatureObj_GetContents(signature, null, new CULong(0)).Value];
                fixed (byte* p = contents)
                    Pdfium.FPDFSignatureObj_GetContents(signature, p, new CULong((uint)contents.Length));
                var range = new int[(int)Pdfium.FPDFSignatureObj_GetByteRange(signature, null, new CULong(0)).Value];
                fixed (int* p = range)
                    Pdfium.FPDFSignatureObj_GetByteRange(signature, p, new CULong((uint)range.Length));

                raw.Add(new RawSignature(contents, range,
                    ReadAscii((buffer, length) => Pdfium.FPDFSignatureObj_GetSubFilter(signature, (byte*)buffer, length)),
                    ReadWide((buffer, length) => Pdfium.FPDFSignatureObj_GetReason(signature, buffer, length)),
                    ReadAscii((buffer, length) => Pdfium.FPDFSignatureObj_GetTime(signature, (byte*)buffer, length))));
            }
            encrypted = Pdfium.FPDF_GetSecurityHandlerRevision(_document) >= 0;
            file = new ReadOnlySpan<byte>((void*)_data.Pointer, checked((int)_data.Length)).ToArray();
        }

        // The cryptography runs without the lock, so that the pages keep rendering meanwhile.
        var result = new List<SignatureInfo>(raw.Count);
        foreach (var signature in raw) result.Add(PdfSignatures.Validate(signature, file, encrypted));
        return result;
    }

    // ----------------------------------------------------------- text selection

    // Selecting text asks for the same page over and over (every mouse move), so the
    // most recently used text page stays loaded instead of being parsed for each call.
    private int _textPageIndex = -1;
    private nint _textPageOwner;
    private nint _textPage;

    /// <summary>Must be called with the lock held. Returns 0 if the page has no readable text layer.</summary>
    private nint GetTextPage(int pageIndex, out nint page)
    {
        if (_textPageIndex != pageIndex)
        {
            ReleaseTextPage();
            var owner = Pdfium.FPDF_LoadPage(_document, pageIndex);
            var textPage = owner != 0 ? Pdfium.FPDFText_LoadPage(owner) : 0;
            if (textPage == 0)
            {
                if (owner != 0) Pdfium.FPDF_ClosePage(owner);
                page = 0;
                return 0;
            }
            _textPageIndex = pageIndex;
            _textPageOwner = owner;
            _textPage = textPage;
        }
        page = _textPageOwner;
        return _textPage;
    }

    private void ReleaseTextPage()
    {
        if (_textPageIndex < 0) return;
        Pdfium.FPDFText_ClosePage(_textPage);
        Pdfium.FPDF_ClosePage(_textPageOwner);
        _textPageIndex = -1;
        _textPage = _textPageOwner = 0;
    }

    public int GetCharIndexAt(int pageIndex, Point normalizedPoint)
    {
        // How far (in points) a click may miss a glyph and still count; generous enough
        // to catch the gaps between words and lines.
        const double tolerance = 12;

        lock (Pdfium.Lock)
        {
            if (_document == 0) return -1;
            var textPage = GetTextPage(pageIndex, out var page);
            if (textPage == 0) return -1;

            var (deviceWidth, deviceHeight) = VirtualDevice(pageIndex);
            double x, y;
            Pdfium.FPDF_DeviceToPage(page, 0, 0, deviceWidth, deviceHeight, 0,
                (int)(normalizedPoint.X * deviceWidth), (int)(normalizedPoint.Y * deviceHeight), &x, &y);
            var index = Pdfium.FPDFText_GetCharIndexAtPos(textPage, x, y, tolerance, tolerance);
            return index >= 0 ? index : -1;
        }
    }

    public (int Start, int Length) GetWordAt(int pageIndex, int charIndex)
    {
        lock (Pdfium.Lock)
        {
            if (_document == 0) return (charIndex, 0);
            var textPage = GetTextPage(pageIndex, out _);
            if (textPage == 0) return (charIndex, 0);

            var count = Pdfium.FPDFText_CountChars(textPage);
            if (charIndex < 0 || charIndex >= count) return (charIndex, 0);

            bool IsWordChar(int index)
            {
                var unicode = Pdfium.FPDFText_GetUnicode(textPage, index);
                return unicode <= char.MaxValue ? char.IsLetterOrDigit((char)unicode) : unicode != 0;
            }

            if (!IsWordChar(charIndex)) return (charIndex, 1);
            int start = charIndex, end = charIndex;
            while (start > 0 && IsWordChar(start - 1)) start--;
            while (end < count - 1 && IsWordChar(end + 1)) end++;
            return (start, end - start + 1);
        }
    }

    public IReadOnlyList<Rect> GetTextRects(int pageIndex, int start, int count)
    {
        lock (Pdfium.Lock)
        {
            if (_document == 0) return [];
            var textPage = GetTextPage(pageIndex, out var page);
            return textPage == 0 ? [] : ReadTextRects(page, textPage, pageIndex, start, count);
        }
    }

    public string GetText(int pageIndex, int start, int count)
    {
        lock (Pdfium.Lock)
        {
            if (_document == 0) return "";
            var textPage = GetTextPage(pageIndex, out _);
            if (textPage == 0) return "";

            var available = Pdfium.FPDFText_CountChars(textPage) - start;
            if (count < 0 || count > available) count = available;
            if (start < 0 || count <= 0) return "";

            var buffer = new char[count + 1];
            int written;
            fixed (char* p = buffer)
                written = Pdfium.FPDFText_GetText(textPage, start, count, p);
            return new string(buffer, 0, Math.Max(0, written - 1));
        }
    }

    /// <summary>Bounding boxes of a run of characters (one per line fragment), normalized. A negative count means "to the end".</summary>
    private List<Rect> ReadTextRects(nint page, nint textPage, int pageIndex, int start, int count)
    {
        var (deviceWidth, deviceHeight) = VirtualDevice(pageIndex);
        var rectCount = Pdfium.FPDFText_CountRects(textPage, start, count);
        var rects = new List<Rect>(Math.Max(rectCount, 0));
        for (var i = 0; i < rectCount; i++)
        {
            double left, top, right, bottom;
            if (Pdfium.FPDFText_GetRect(textPage, i, &left, &top, &right, &bottom) == 0) continue;
            int x1, y1, x2, y2;
            Pdfium.FPDF_PageToDevice(page, 0, 0, deviceWidth, deviceHeight, 0, left, top, &x1, &y1);
            Pdfium.FPDF_PageToDevice(page, 0, 0, deviceWidth, deviceHeight, 0, right, bottom, &x2, &y2);
            rects.Add(new Rect(
                new Point((double)x1 / deviceWidth, (double)y1 / deviceHeight),
                new Point((double)x2 / deviceWidth, (double)y2 / deviceHeight)));
        }
        return rects;
    }

    // -------------------------------------------------------------------- forms

    public bool IsModified { get; private set; }

    public IReadOnlyList<FormField> GetFormFields(int pageIndex)
    {
        var fields = new List<FormField>();
        lock (Pdfium.Lock)
        {
            if (_document == 0 || _form == 0) return fields;
            var page = LoadPage(pageIndex);
            if (page == 0) return fields;
            try
            {
                var form = _form;
                var (deviceWidth, deviceHeight) = VirtualDevice(pageIndex);
                var count = Pdfium.FPDFPage_GetAnnotCount(page);
                for (var i = 0; i < count; i++)
                {
                    var annot = Pdfium.FPDFPage_GetAnnot(page, i);
                    if (annot == 0) continue;
                    try
                    {
                        if (Pdfium.FPDFAnnot_GetSubtype(annot) != Pdfium.AnnotWidget) continue;
                        var flags = Pdfium.FPDFAnnot_GetFormFieldFlags(form, annot);
                        if ((flags & Pdfium.FieldReadOnly) != 0) continue;

                        FormFieldKind kind;
                        switch (Pdfium.FPDFAnnot_GetFormFieldType(form, annot))
                        {
                            case Pdfium.FieldTypeText: kind = FormFieldKind.Text; break;
                            case Pdfium.FieldTypeCheckBox: kind = FormFieldKind.CheckBox; break;
                            case Pdfium.FieldTypeRadioButton: kind = FormFieldKind.RadioButton; break;
                            case Pdfium.FieldTypeComboBox:
                            case Pdfium.FieldTypeListBox: kind = FormFieldKind.Choice; break;
                            default: continue; // push buttons and signatures cannot be filled in
                        }

                        Pdfium.RectF rect;
                        if (Pdfium.FPDFAnnot_GetRect(annot, &rect) == 0) continue;
                        int x1, y1, x2, y2;
                        Pdfium.FPDF_PageToDevice(page, 0, 0, deviceWidth, deviceHeight, 0, rect.Left, rect.Top, &x1, &y1);
                        Pdfium.FPDF_PageToDevice(page, 0, 0, deviceWidth, deviceHeight, 0, rect.Right, rect.Bottom, &x2, &y2);
                        var bounds = new Rect(
                            new Point((double)x1 / deviceWidth, (double)y1 / deviceHeight),
                            new Point((double)x2 / deviceWidth, (double)y2 / deviceHeight));

                        var options = new List<string>();
                        var selected = -1;
                        if (kind == FormFieldKind.Choice)
                        {
                            var optionCount = Pdfium.FPDFAnnot_GetOptionCount(form, annot);
                            for (var o = 0; o < optionCount; o++)
                            {
                                var index = o;
                                options.Add(ReadWide((buffer, length) => Pdfium.FPDFAnnot_GetOptionLabel(form, annot, index, buffer, length)));
                                if (selected < 0 && Pdfium.FPDFAnnot_IsOptionSelected(form, annot, o) != 0) selected = o;
                            }
                        }

                        fields.Add(new FormField(
                            pageIndex, i, kind, bounds,
                            ReadWide((buffer, length) => Pdfium.FPDFAnnot_GetFormFieldName(form, annot, buffer, length)),
                            ReadWide((buffer, length) => Pdfium.FPDFAnnot_GetFormFieldValue(form, annot, buffer, length)),
                            kind is FormFieldKind.CheckBox or FormFieldKind.RadioButton && Pdfium.FPDFAnnot_IsChecked(form, annot) != 0,
                            (flags & Pdfium.FieldTextMultiline) != 0,
                            (flags & Pdfium.FieldTextPassword) != 0,
                            options, selected));
                    }
                    finally
                    {
                        Pdfium.FPDFPage_CloseAnnot(annot);
                    }
                }
            }
            finally
            {
                ClosePage(page);
            }
        }
        return fields;
    }

    public bool SetFormFieldText(FormField field, string text) => EditField(field, (page, _) =>
    {
        // Typing goes through the form module (not straight into the dictionary) so that
        // it validates, formats and rebuilds the field's appearance like a real edit.
        Pdfium.FORM_SelectAllText(_form, page);
        Pdfium.FORM_ReplaceSelection(_form, page, text.ReplaceLineEndings("\n"));
        return true;
    });

    public bool SelectFormFieldOption(FormField field, int optionIndex) => EditField(field, (page, _) =>
        Pdfium.FORM_SetIndexSelected(_form, page, optionIndex, 1) != 0);

    public bool ToggleFormField(FormField field)
    {
        lock (Pdfium.Lock)
        {
            if (_document == 0 || _form == 0) return false;
            var page = LoadPage(field.PageIndex);
            if (page == 0) return false;
            try
            {
                var annot = Pdfium.FPDFPage_GetAnnot(page, field.Index);
                if (annot == 0) return false;
                Pdfium.RectF rect;
                var hasRect = Pdfium.FPDFAnnot_GetRect(annot, &rect) != 0;
                Pdfium.FPDFPage_CloseAnnot(annot);
                if (!hasRect) return false;

                // A click in the middle of the widget, exactly what a mouse user would do.
                double x = (rect.Left + rect.Right) / 2, y = (rect.Top + rect.Bottom) / 2;
                Pdfium.FORM_OnMouseMove(_form, page, 0, x, y);
                Pdfium.FORM_OnLButtonDown(_form, page, 0, x, y);
                Pdfium.FORM_OnLButtonUp(_form, page, 0, x, y);
                Pdfium.FORM_ForceToKillFocus(_form);
                IsModified = true;
                return true;
            }
            finally
            {
                ClosePage(page);
            }
        }
    }

    private bool EditField(FormField field, Func<nint, nint, bool> edit)
    {
        lock (Pdfium.Lock)
        {
            if (_document == 0 || _form == 0) return false;
            var page = LoadPage(field.PageIndex);
            if (page == 0) return false;
            nint annot = 0;
            try
            {
                annot = Pdfium.FPDFPage_GetAnnot(page, field.Index);
                if (annot == 0 || Pdfium.FORM_SetFocusedAnnot(_form, annot) == 0) return false;
                var changed = edit(page, annot);
                Pdfium.FORM_ForceToKillFocus(_form); // commits the edit
                if (changed) IsModified = true;
                return changed;
            }
            finally
            {
                if (annot != 0) Pdfium.FPDFPage_CloseAnnot(annot);
                ClosePage(page);
            }
        }
    }

    private delegate CULong WideReader(void* buffer, CULong length);

    /// <summary>Reads a UTF-16 string through PDFium's "call twice" buffer protocol (lengths in bytes, incl. terminator).</summary>
    private static string ReadAscii(WideReader read)
    {
        var length = (int)read(null, new CULong(0)).Value;
        if (length <= 1) return "";
        var buffer = new byte[length];
        fixed (byte* p = buffer) read(p, new CULong((uint)length));
        return Encoding.ASCII.GetString(buffer, 0, length - 1);
    }

    private static string ReadWide(WideReader read)
    {
        var length = (int)read(null, new CULong(0)).Value;
        if (length <= 2) return "";
        var buffer = new byte[length];
        fixed (byte* p = buffer)
            read(p, new CULong((uint)length));
        return Encoding.Unicode.GetString(buffer, 0, length - 2);
    }

    // ------------------------------------------------------------------- saving

    private static Stream? s_saveTarget;
    private static Exception? s_saveError;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int WriteBlock(Pdfium.FileWrite* self, void* data, CULong size)
    {
        try
        {
            s_saveTarget!.Write(new ReadOnlySpan<byte>(data, checked((int)size.Value)));
            return 1;
        }
        catch (Exception ex)
        {
            s_saveError = ex; // must not unwind through native frames; rethrown by Save
            return 0;
        }
    }

    public void Save(Stream target, bool removeSecurity = false)
    {
        lock (Pdfium.Lock)
        {
            ObjectDisposedException.ThrowIf(_document == 0, this);

            if (!IsModified && !removeSecurity)
            {
                // Untouched: hand out the original bytes rather than a re-serialized file.
                target.Write(new ReadOnlySpan<byte>((void*)_data.Pointer, checked((int)_data.Length)));
                return;
            }

            if (_form != 0) Pdfium.FORM_ForceToKillFocus(_form);
            var writer = new Pdfium.FileWrite { Version = 1, WriteBlock = &WriteBlock };
            s_saveTarget = target;
            s_saveError = null;
            try
            {
                var ok = Pdfium.FPDF_SaveAsCopy(_document, &writer,
                    new CULong(removeSecurity ? Pdfium.SaveRemoveSecurity : Pdfium.SaveNoIncremental)) != 0;
                if (s_saveError is not null) throw new IOException(s_saveError.Message, s_saveError);
                if (!ok) throw new IOException("Das Dokument konnte nicht geschrieben werden.");
            }
            finally
            {
                s_saveTarget = null;
                s_saveError = null;
            }
        }
    }

    private nint LoadPage(int pageIndex)
    {
        var page = Pdfium.FPDF_LoadPage(_document, pageIndex);
        if (page != 0 && _form != 0) Pdfium.FORM_OnAfterLoadPage(page, _form);
        return page;
    }

    private void ClosePage(nint page)
    {
        if (_form != 0) Pdfium.FORM_OnBeforeClosePage(page, _form);
        Pdfium.FPDF_ClosePage(page);
    }

    private DocumentLink? PageLink(nint dest)
    {
        var pageIndex = Pdfium.FPDFDest_GetDestPageIndex(_document, dest);
        return pageIndex >= 0 && pageIndex < PageCount ? new DocumentLink(pageIndex, null, DestinationTop(dest, pageIndex)) : null;
    }

    /// <summary>
    /// The vertical position a destination points to, as a fraction of the page height from
    /// the top; null if it names no position. Computed from the page size alone (exact for the
    /// usual page whose box starts at the origin), so that a table of contents with thousands
    /// of entries does not have to load every page.
    /// </summary>
    private double? DestinationTop(nint dest, int pageIndex)
    {
        int hasX, hasY, hasZoom;
        float x, y, zoom;
        if (Pdfium.FPDFDest_GetLocationInPage(dest, &hasX, &hasY, &hasZoom, &x, &y, &zoom) == 0 || hasY == 0)
            return null;
        return Math.Clamp(1 - y / _pageSizes[pageIndex].Height, 0, 1);
    }

    /// <summary>A URL written out in the page text at this point (page coordinates), if any.</summary>
    private DocumentLink? WebLinkAt(int pageIndex, double x, double y)
    {
        var textPage = GetTextPage(pageIndex, out _);
        if (textPage == 0) return null;
        var webLinks = Pdfium.FPDFLink_LoadWebLinks(textPage);
        if (webLinks == 0) return null;
        try
        {
            var count = Pdfium.FPDFLink_CountWebLinks(webLinks);
            for (var i = 0; i < count; i++)
            {
                var rectCount = Pdfium.FPDFLink_CountRects(webLinks, i);
                for (var r = 0; r < rectCount; r++)
                {
                    double left, top, right, bottom;
                    if (Pdfium.FPDFLink_GetRect(webLinks, i, r, &left, &top, &right, &bottom) == 0) continue;
                    if (x < left || x > right || y < bottom || y > top) continue;

                    var length = Pdfium.FPDFLink_GetURL(webLinks, i, null, 0);
                    if (length <= 1) return null;
                    var buffer = new char[length];
                    fixed (char* p = buffer)
                        Pdfium.FPDFLink_GetURL(webLinks, i, p, length);
                    return new DocumentLink(-1, new string(buffer, 0, length - 1));
                }
            }
            return null;
        }
        finally
        {
            Pdfium.FPDFLink_CloseWebLinks(webLinks);
        }
    }

    public IReadOnlyList<Rect> GetLinkAreas(int pageIndex)
    {
        var areas = new List<Rect>();
        lock (Pdfium.Lock)
        {
            if (_document == 0) return areas;
            var page = LoadPage(pageIndex);
            if (page == 0) return areas;
            try
            {
                var (deviceWidth, deviceHeight) = VirtualDevice(pageIndex);
                void Add(double left, double top, double right, double bottom)
                {
                    int x1, y1, x2, y2;
                    Pdfium.FPDF_PageToDevice(page, 0, 0, deviceWidth, deviceHeight, 0, left, top, &x1, &y1);
                    Pdfium.FPDF_PageToDevice(page, 0, 0, deviceWidth, deviceHeight, 0, right, bottom, &x2, &y2);
                    areas.Add(new Rect(
                        new Point((double)x1 / deviceWidth, (double)y1 / deviceHeight),
                        new Point((double)x2 / deviceWidth, (double)y2 / deviceHeight)));
                }

                // Link annotations
                int position = 0;
                nint link;
                while (Pdfium.FPDFLink_Enumerate(page, &position, &link) != 0)
                {
                    Pdfium.RectF rect;
                    if (Pdfium.FPDFLink_GetAnnotRect(link, &rect) != 0) Add(rect.Left, rect.Top, rect.Right, rect.Bottom);
                }

                // URLs in the text
                var textPage = GetTextPage(pageIndex, out _);
                var webLinks = textPage != 0 ? Pdfium.FPDFLink_LoadWebLinks(textPage) : 0;
                if (webLinks != 0)
                {
                    var count = Pdfium.FPDFLink_CountWebLinks(webLinks);
                    for (var i = 0; i < count; i++)
                    {
                        var rectCount = Pdfium.FPDFLink_CountRects(webLinks, i);
                        for (var r = 0; r < rectCount; r++)
                        {
                            double left, top, right, bottom;
                            if (Pdfium.FPDFLink_GetRect(webLinks, i, r, &left, &top, &right, &bottom) != 0)
                                Add(left, top, right, bottom);
                        }
                    }
                    Pdfium.FPDFLink_CloseWebLinks(webLinks);
                }
            }
            finally
            {
                ClosePage(page);
            }
        }
        return areas;
    }

    private (int Width, int Height) VirtualDevice(int pageIndex)
    {
        var size = _pageSizes[pageIndex];
        return (Math.Max(1, (int)(size.Width * VirtualUnitsPerPoint)), Math.Max(1, (int)(size.Height * VirtualUnitsPerPoint)));
    }

    public void Dispose()
    {
        lock (Pdfium.Lock)
        {
            if (_document == 0) return;
            ReleaseTextPage();
            if (_form != 0)
            {
                Pdfium.FPDFDOC_ExitFormFillEnvironment(_form);
                _form = 0;
            }
            Pdfium.FPDF_CloseDocument(_document);
            _document = 0;
            NativeMemory.Free(_formInfo);
            _formInfo = null;
        }
        _data.Dispose();
    }
}

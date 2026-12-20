using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using SkiaSharp;

namespace Dokumentenbetrachter.Documents.Docx;

/// <summary>
/// Word documents (.docx). The file is read and laid out by <see cref="DocxLayout"/>; this
/// class draws the pages and answers questions about their text. The file itself is never
/// changed: saving hands out the original bytes.
/// </summary>
internal sealed class DocxDocument : IDocument
{
    // How far (in points) a click may miss a character and still count.
    private const float Tolerance = 12;

    private sealed class PageText
    {
        public required string Text;
        public required SKRect[] Rects;
        // The text with line ends smoothed out, for searching phrases that wrap; and where each of its characters is.
        public required string Search;
        public required int[] SearchMap;
    }

    private readonly object _lock = new();
    private readonly DocumentData _data;
    private readonly DocxContent _content;
    private readonly PageText?[] _texts;
    private bool _disposed;

    private DocxDocument(DocumentData data, DocxContent content)
    {
        _data = data;
        _content = content;
        _texts = new PageText?[content.Pages.Count];
    }

    /// <summary>A .docx file is a ZIP archive with the document as "word/document.xml".</summary>
    public static bool IsDocx(DocumentData data)
    {
        if (!data.Head(4).SequenceEqual("PK\x03\x04"u8)) return false;
        try
        {
            using var stream = data.OpenRead();
            using var zip = new System.IO.Compression.ZipArchive(stream, System.IO.Compression.ZipArchiveMode.Read);
            return zip.GetEntry("word/document.xml") is not null;
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }

    public static DocxDocument Open(DocumentData data)
    {
        try
        {
            using var stream = data.OpenRead();
            return new DocxDocument(data, DocxLayout.Read(stream));
        }
        catch (Exception ex) when (ex is InvalidDataException or System.Xml.XmlException)
        {
            throw new DocumentLoadException("Das Word-Dokument ist beschädigt und konnte nicht gelesen werden.");
        }
    }

    public string? Title => _content.Title;

    public string FileExtension => "docx";

    public int PageCount => _content.Pages.Count;

    public Size GetPageSize(int pageIndex) => new(_content.Pages[pageIndex].Width, _content.Pages[pageIndex].Height);

    // ------------------------------------------------------------------ drawing

    internal static SKFont CreateFont(SKTypeface typeface, float size, bool fakeBold, bool fakeItalic) => new(typeface, size)
    {
        // Glyph widths independent of the zoom, so that lines measured once fit at every size.
        Subpixel = true,
        LinearMetrics = true,
        Hinting = SKFontHinting.None,
        Edging = SKFontEdging.Antialias,
        Embolden = fakeBold,
        SkewX = fakeItalic ? -0.2f : 0,
    };

    /// <summary>Where each character of a text starts when drawn with a font, plus the end of the last.</summary>
    internal static float[] Offsets(SKFont font, string text)
    {
        var offsets = new float[text.Length + 1];
        var widths = font.GetGlyphWidths(text);
        if (widths.Length == text.Length)
            for (var i = 0; i < text.Length; i++) offsets[i + 1] = offsets[i] + widths[i];
        else
        {
            // Characters and glyphs do not pair up (surrogates, for instance): spread evenly.
            var total = font.MeasureText(text);
            for (var i = 1; i <= text.Length; i++) offsets[i] = total * i / text.Length;
        }
        return offsets;
    }

    public WriteableBitmap? RenderPage(int pageIndex, PixelSize fullSize, PixelRect region, int rotation, bool forPrint = false)
    {
        if (region.Width <= 0 || region.Height <= 0) return null;

        lock (_lock)
        {
            if (_disposed) return null;
            var page = _content.Pages[pageIndex];
            var bitmap = new WriteableBitmap(region.Size, new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
            using (var buffer = bitmap.Lock())
            {
                var info = new SKImageInfo(region.Width, region.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
                using var surface = SKSurface.Create(info, buffer.Address, buffer.RowBytes);
                if (surface is null)
                {
                    bitmap.Dispose();
                    return null;
                }
                var canvas = surface.Canvas;
                canvas.Clear(SKColors.White);
                canvas.Translate(-region.X, -region.Y);
                switch (rotation & 3)
                {
                    case 1: canvas.Translate(fullSize.Width, 0); break;
                    case 2: canvas.Translate(fullSize.Width, fullSize.Height); break;
                    case 3: canvas.Translate(0, fullSize.Height); break;
                }
                canvas.RotateDegrees(90 * (rotation & 3));
                var turned = (rotation & 1) != 0;
                canvas.Scale((turned ? fullSize.Height : fullSize.Width) / page.Width, (turned ? fullSize.Width : fullSize.Height) / page.Height);
                Draw(canvas, page);
            }
            return bitmap;
        }
    }

    private static void Draw(SKCanvas canvas, PageLayout page)
    {
        using var paint = new SKPaint { IsAntialias = true };
        var fonts = new Dictionary<(SKTypeface, float, bool, bool), SKFont>();
        try
        {
            foreach (var item in page.Items)
            {
                switch (item)
                {
                    case FillItem fill:
                        paint.Style = SKPaintStyle.Fill;
                        paint.Color = fill.Color;
                        canvas.DrawRect(fill.Rect, paint);
                        break;
                    case StrokeItem stroke:
                        paint.Style = SKPaintStyle.Stroke;
                        paint.Color = stroke.Color;
                        paint.StrokeWidth = stroke.Width;
                        canvas.DrawLine(stroke.X0, stroke.Y0, stroke.X1, stroke.Y1, paint);
                        break;
                    case ImageItem image:
                        canvas.DrawImage(image.Image, image.Rect, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
                        break;
                    case TextItem text:
                        paint.Style = SKPaintStyle.Fill;
                        if (text.Highlight is { } highlight)
                        {
                            paint.Color = highlight;
                            canvas.DrawRect(new SKRect(text.X, text.Baseline - text.Ascent, text.X + text.Width, text.Baseline + text.Descent), paint);
                        }
                        paint.Color = text.Color;
                        if (!string.IsNullOrWhiteSpace(text.Text))
                        {
                            var key = (text.Typeface, text.Size, text.FakeBold, text.FakeItalic);
                            if (!fonts.TryGetValue(key, out var font))
                                fonts[key] = font = CreateFont(text.Typeface, text.Size, text.FakeBold, text.FakeItalic);
                            canvas.DrawText(text.Text, text.X, text.Baseline, font, paint);
                        }
                        var thickness = Math.Max(text.Size / 18, 0.5f);
                        if (text.Underline)
                            canvas.DrawRect(new SKRect(text.X, text.Baseline + text.Size * 0.1f, text.X + text.Width, text.Baseline + text.Size * 0.1f + thickness), paint);
                        if (text.Strike)
                            canvas.DrawRect(new SKRect(text.X, text.Baseline - text.Size * 0.3f, text.X + text.Width, text.Baseline - text.Size * 0.3f + thickness), paint);
                        break;
                }
            }
        }
        finally
        {
            foreach (var font in fonts.Values) font.Dispose();
        }
    }

    // ------------------------------------------------------------------ text

    private PageText GetText(int pageIndex)
    {
        lock (_lock)
        {
            if (_texts[pageIndex] is { } cached) return cached;

            var text = new StringBuilder();
            var rects = new List<SKRect>();
            var line = -1;
            foreach (var item in _content.Pages[pageIndex].Items)
            {
                if (item is not TextItem { Decorative: false } run) continue;
                if (line != -1 && run.Line != line)
                {
                    // Lines are separated by a line break that has no place on the page.
                    var last = rects[^1];
                    text.Append('\n');
                    rects.Add(new SKRect(last.Right, last.Top, last.Right, last.Bottom));
                }
                line = run.Line;
                for (var i = 0; i < run.Text.Length; i++)
                {
                    text.Append(run.Text[i]);
                    rects.Add(new SKRect(run.X + run.Offsets[i], run.Baseline - run.Ascent, run.X + run.Offsets[i + 1], run.Baseline + run.Descent));
                }
            }

            var search = new StringBuilder(text.Length);
            var map = new List<int>(text.Length);
            for (var i = 0; i < text.Length; i++)
            {
                var c = text[i];
                if (c == '\n')
                {
                    if (search.Length > 0 && search[^1] == ' ') continue;
                    c = ' ';
                }
                search.Append(c);
                map.Add(i);
            }
            return _texts[pageIndex] = new PageText { Text = text.ToString(), Rects = [.. rects], Search = search.ToString(), SearchMap = [.. map] };
        }
    }

    private Rect Normalize(int pageIndex, SKRect rect)
    {
        var page = _content.Pages[pageIndex];
        return new Rect(rect.Left / page.Width, rect.Top / page.Height, rect.Width / page.Width, rect.Height / page.Height);
    }

    /// <summary>Boxes covering a run of characters, one per line.</summary>
    private List<Rect> Boxes(int pageIndex, PageText text, int start, int count)
    {
        var boxes = new List<Rect>();
        SKRect? current = null;
        for (var i = Math.Max(start, 0); i < Math.Min(start + count, text.Rects.Length); i++)
        {
            var rect = text.Rects[i];
            if (text.Text[i] == '\n') continue;
            if (current is { } box && Math.Abs(box.Top - rect.Top) < 1 && Math.Abs(box.Bottom - rect.Bottom) < 1 && rect.Left - box.Right < 2 && rect.Left >= box.Left)
                current = new SKRect(box.Left, box.Top, rect.Right, box.Bottom);
            else
            {
                if (current is { Width: > 0 } done) boxes.Add(Normalize(pageIndex, done));
                current = rect;
            }
        }
        if (current is { Width: > 0 } rest) boxes.Add(Normalize(pageIndex, rest));
        return boxes;
    }

    public IReadOnlyList<SearchMatch> FindText(int pageIndex, string text, bool matchCase)
    {
        var matches = new List<SearchMatch>();
        if (string.IsNullOrEmpty(text) || _disposed) return matches;

        var page = GetText(pageIndex);
        var comparison = matchCase ? StringComparison.Ordinal : StringComparison.CurrentCultureIgnoreCase;
        for (var at = page.Search.IndexOf(text, comparison); at >= 0 && at + text.Length <= page.Search.Length; at = page.Search.IndexOf(text, at + 1, comparison))
        {
            int first = page.SearchMap[at], last = page.SearchMap[at + text.Length - 1];
            var boxes = Boxes(pageIndex, page, first, last - first + 1);
            if (boxes.Count > 0) matches.Add(new SearchMatch(pageIndex, boxes));
        }
        return matches;
    }

    public int GetCharIndexAt(int pageIndex, Point normalizedPoint)
    {
        if (_disposed) return -1;
        var page = _content.Pages[pageIndex];
        var text = GetText(pageIndex);
        float x = (float)normalizedPoint.X * page.Width, y = (float)normalizedPoint.Y * page.Height;

        var best = -1;
        var bestDistance = Tolerance;
        for (var i = 0; i < text.Rects.Length; i++)
        {
            var rect = text.Rects[i];
            if (rect.Width <= 0) continue;
            float dx = Math.Max(Math.Max(rect.Left - x, x - rect.Right), 0), dy = Math.Max(Math.Max(rect.Top - y, y - rect.Bottom), 0);
            if (dx == 0 && dy == 0) return i;
            var distance = Math.Max(dx, dy);
            if (distance < bestDistance) (best, bestDistance) = (i, distance);
        }
        return best;
    }

    public (int Start, int Length) GetWordAt(int pageIndex, int charIndex)
    {
        if (_disposed) return (charIndex, 0);
        var text = GetText(pageIndex).Text;
        if (charIndex < 0 || charIndex >= text.Length) return (charIndex, 0);
        if (!char.IsLetterOrDigit(text[charIndex])) return (charIndex, 1);

        int start = charIndex, end = charIndex;
        while (start > 0 && char.IsLetterOrDigit(text[start - 1])) start--;
        while (end < text.Length - 1 && char.IsLetterOrDigit(text[end + 1])) end++;
        return (start, end - start + 1);
    }

    public IReadOnlyList<Rect> GetTextRects(int pageIndex, int start, int count)
    {
        if (_disposed) return [];
        var text = GetText(pageIndex);
        if (count < 0) count = text.Text.Length - start;
        return Boxes(pageIndex, text, start, count);
    }

    public string GetText(int pageIndex, int start, int count)
    {
        if (_disposed) return "";
        var text = GetText(pageIndex).Text;
        if (start < 0 || start >= text.Length) return "";
        if (count < 0 || count > text.Length - start) count = text.Length - start;
        return text.Substring(start, count).Replace("\n", Environment.NewLine);
    }

    // ------------------------------------------------------------------ outline and links

    public IReadOnlyList<OutlineItem> GetOutline() => _content.Outline;

    private DocumentLink? Resolve(int pageIndex, string link)
    {
        if (!link.StartsWith('#')) return new DocumentLink(pageIndex, link);
        return _content.Anchors.TryGetValue(link[1..], out var target) ? new DocumentLink(target.Page, null, target.Top) : null;
    }

    public DocumentLink? GetLinkAt(int pageIndex, Point normalizedPoint)
    {
        if (_disposed) return null;
        var page = _content.Pages[pageIndex];
        float x = (float)normalizedPoint.X * page.Width, y = (float)normalizedPoint.Y * page.Height;
        foreach (var item in page.Items)
            if (item is TextItem { Link: { } link } text && x >= text.X && x <= text.X + text.Width
                && y >= text.Baseline - text.Ascent && y <= text.Baseline + text.Descent)
                return Resolve(pageIndex, link);
        return null;
    }

    public IReadOnlyList<Rect> GetLinkAreas(int pageIndex)
    {
        var areas = new List<Rect>();
        if (_disposed) return areas;
        foreach (var item in _content.Pages[pageIndex].Items)
            if (item is TextItem { Link: { } link } text && Resolve(pageIndex, link) is not null)
                areas.Add(Normalize(pageIndex, new SKRect(text.X, text.Baseline - text.Ascent, text.X + text.Width, text.Baseline + text.Descent)));
        return areas;
    }

    // ------------------------------------------------------------------ properties

    public DocumentProperties GetProperties() => new(
        _content.Title, _content.Author, _content.Subject, _content.Keywords, _content.Application, null,
        _content.Created, _content.Modified, "Word-Dokument (DOCX)", (long)_data.Length,
        IsEncrypted: false, MayPrint: true, MayCopy: true, MayModify: true);

    /// <summary>The fonts the pages are drawn with; a Word file names fonts but does not usually carry them.</summary>
    public IReadOnlyList<FontInfo> GetFonts(System.Threading.CancellationToken cancellation) =>
        _content.Fonts.Select(name => new FontInfo(name, IsEmbedded: false, IsSubset: false)).ToList();

    public bool HasSignatures => false;

    public IReadOnlyList<SignatureInfo> GetSignatures() => [];

    // ------------------------------------------------------------------ forms and saving

    public IReadOnlyList<FormField> GetFormFields(int pageIndex) => [];

    public bool SetFormFieldText(FormField field, string text) => false;

    public bool ToggleFormField(FormField field) => false;

    public bool SelectFormFieldOption(FormField field, int optionIndex) => false;

    public bool IsModified => false;

    public void Save(Stream target, bool removeSecurity = false)
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            using var source = _data.OpenRead();
            source.CopyTo(target);
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var image in _content.Images) image.Dispose();
        }
        _data.Dispose();
    }
}

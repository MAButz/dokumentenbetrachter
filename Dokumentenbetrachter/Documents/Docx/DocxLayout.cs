using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Xml.Linq;
using SkiaSharp;
using static Dokumentenbetrachter.Documents.Docx.Ooxml;

namespace Dokumentenbetrachter.Documents.Docx;

/// <summary>
/// Reads a Word document (.docx) and lays it out on pages: paragraphs with their styles,
/// lists, tables, pictures and links. Word does not store where lines and pages break, so
/// this is a layout of its own and can differ from Word's in details.
/// </summary>
internal sealed class DocxLayout
{
    private const float DefaultTab = 35.4f;
    private const int MaxDepth = 12;

    // A piece of a block that is never split across pages: a line of text or a table row.
    private class Fragment
    {
        public float Height;
        public List<Item> Items = [];
        public bool BreakBefore, KeepNext;
        public string? Heading;
        public int HeadingLevel;
        public List<string>? Bookmarks;
    }

    private sealed class Cell
    {
        public float X, Width, PadLeft, PadRight, PadTop, PadBottom, ContentHeight;
        public List<Fragment> Content = [];
        public SKColor? Fill;
        public BorderSide Top, Bottom, Left, Right;
        public string? VAlign;
        public bool DrawTop = true, DrawBottom = true;
    }

    /// <summary>A table row; unlike other fragments it can be continued on the next page.</summary>
    private sealed class RowFragment : Fragment
    {
        public List<Cell> Cells = [];
    }

    private enum PieceKind { Text, Space, Tab, LineBreak, PageBreak, Image }

    private sealed class Piece
    {
        public PieceKind Kind;
        public string Text = "";
        public float Width, Height;
        public required Look Look;
        public bool BreakBefore;
        public SKImage? Image;
        public string? Link;
        public TabStop? Stop;
    }

    /// <summary>How a run of text looks, resolved to a real font.</summary>
    private sealed class Look
    {
        public required SKTypeface Typeface;
        public required SKFont Font;
        public float Size, Ascent, Descent, Leading, Rise;
        public bool FakeBold, FakeItalic, Underline, Strike, Caps;
        public SKColor Color = SKColors.Black;
        public SKColor? Highlight;
    }

    private readonly ZipArchive _zip;
    private readonly DocxContent _content = new();
    private readonly Dictionary<string, DocxStyle> _styles = [];
    private readonly Dictionary<string, (RunProps Run, ParaProps Para)> _chains = [];
    private readonly Dictionary<int, NumberLevel[]> _numbering = [];
    private readonly Dictionary<int, int[]> _counters = [];
    private readonly Dictionary<string, string> _relations = [];
    private readonly Dictionary<string, string?> _themeFonts = [];
    private readonly Dictionary<(string, bool, bool), SKTypeface> _typefaces = [];
    private readonly Dictionary<(SKTypeface, float, bool, bool), SKFont> _fonts = [];
    private RunProps _defaultRun = new() { Size = 10, Font = "Times New Roman" };
    private ParaProps _defaultPara = new();
    private string? _defaultParaStyle, _defaultTableStyle;
    private float _pageWidth = 595.3f, _pageHeight = 841.9f, _marginTop = 70.9f, _marginBottom = 70.9f, _marginLeft = 70.9f, _marginRight = 70.9f;
    private int _lineCounter;
    // For "no space between paragraphs of the same style" (lists, mostly).
    private string? _previousStyle;
    private Fragment? _previousLast;
    private float _previousAfter;

    private DocxLayout(ZipArchive zip) => _zip = zip;

    public static DocxContent Read(Stream file)
    {
        using var zip = new ZipArchive(file, ZipArchiveMode.Read, leaveOpen: true);
        var layout = new DocxLayout(zip);
        return layout.Run();
    }

    // ------------------------------------------------------------------ reading the parts

    private XElement? Part(string name)
    {
        var entry = _zip.GetEntry(name);
        if (entry is null || entry.Length > 200_000_000) return null;
        using var stream = entry.Open();
        return XDocument.Load(stream).Root;
    }

    private DocxContent Run()
    {
        var body = Part("word/document.xml")?.Element(W + "body")
            ?? throw new DocumentLoadException("Die Datei enthält kein Word-Dokument.");

        ReadTheme();
        ReadStyles();
        ReadNumbering();
        ReadRelations();
        ReadProperties();

        if ((body.Elements(W + "sectPr").LastOrDefault() ?? body.Descendants(W + "sectPr").LastOrDefault()) is { } section)
        {
            var size = section.Element(W + "pgSz");
            _pageWidth = Math.Clamp(Twips(size.Val("w")) ?? _pageWidth, 72, 5000);
            _pageHeight = Math.Clamp(Twips(size.Val("h")) ?? _pageHeight, 72, 5000);
            var margins = section.Element(W + "pgMar");
            _marginTop = Math.Abs(Twips(margins.Val("top")) ?? _marginTop);
            _marginBottom = Math.Abs(Twips(margins.Val("bottom")) ?? _marginBottom);
            _marginLeft = Twips(margins.Val("left")) ?? _marginLeft;
            _marginRight = Twips(margins.Val("right")) ?? _marginRight;
            if (_pageWidth - _marginLeft - _marginRight < 72) _marginLeft = _marginRight = 36;
            if (_pageHeight - _marginTop - _marginBottom < 72) _marginTop = _marginBottom = 36;
        }

        var fragments = LayoutBlocks(body.Elements(), _pageWidth - _marginLeft - _marginRight, null, 0);
        Paginate(fragments);
        return _content;
    }

    private void ReadTheme()
    {
        var scheme = Part("word/theme/theme1.xml")?.Descendants(A + "fontScheme").FirstOrDefault();
        _themeFonts["major"] = scheme?.Element(A + "majorFont")?.Element(A + "latin")?.Attribute("typeface")?.Value;
        _themeFonts["minor"] = scheme?.Element(A + "minorFont")?.Element(A + "latin")?.Attribute("typeface")?.Value;
    }

    private string? ThemeFont(string name) =>
        _themeFonts.GetValueOrDefault(name.StartsWith("major", StringComparison.Ordinal) ? "major" : "minor");

    private void ReadStyles()
    {
        if (Part("word/styles.xml") is not { } root) return;

        if (root.Element(W + "docDefaults") is { } defaults)
        {
            _defaultRun = _defaultRun.Over(Ooxml.Run(defaults.Element(W + "rPrDefault")?.Element(W + "rPr"), ThemeFont));
            _defaultPara = Para(defaults.Element(W + "pPrDefault")?.Element(W + "pPr"));
        }
        foreach (var element in root.Elements(W + "style"))
        {
            var style = new DocxStyle
            {
                Id = element.Val("styleId") ?? "",
                Type = element.Val("type") ?? "",
                Name = element.Element(W + "name").Val() ?? "",
                BasedOn = element.Element(W + "basedOn").Val(),
                Run = Ooxml.Run(element.Element(W + "rPr"), ThemeFont),
                Para = Para(element.Element(W + "pPr")),
                TableProps = element.Element(W + "tblPr"),
            };
            _styles[style.Id] = style;
            if (element.Val("default") is "1" or "true")
            {
                if (style.Type == "paragraph") _defaultParaStyle = style.Id;
                if (style.Type == "table") _defaultTableStyle = style.Id;
            }
        }
    }

    /// <summary>A style together with everything it inherits.</summary>
    private (RunProps Run, ParaProps Para) Chain(string? id)
    {
        if (id is null) return (new RunProps(), new ParaProps());
        if (_chains.TryGetValue(id, out var cached)) return cached;

        var run = new RunProps();
        var para = new ParaProps();
        var path = new List<DocxStyle>();
        for (var current = id; current is not null && path.Count < 20 && _styles.TryGetValue(current, out var style); current = style.BasedOn)
            path.Add(style);
        for (var i = path.Count - 1; i >= 0; i--)
        {
            run = run.Over(path[i].Run);
            para = para.Over(path[i].Para);
        }
        return _chains[id] = (run, para);
    }

    private IEnumerable<XElement> TableProps(string? styleId)
    {
        var path = new List<XElement>();
        for (var current = styleId; current is not null && path.Count < 20 && _styles.TryGetValue(current, out var style); current = style.BasedOn)
            if (style.TableProps is not null) path.Add(style.TableProps);
        path.Reverse();
        return path;
    }

    private void ReadNumbering()
    {
        if (Part("word/numbering.xml") is not { } root) return;

        var abstracts = new Dictionary<string, NumberLevel[]>();
        foreach (var element in root.Elements(W + "abstractNum"))
        {
            var levels = new NumberLevel[9];
            foreach (var level in element.Elements(W + "lvl"))
            {
                if ((int?)Number(level.Val("ilvl")) is not int index || index is < 0 or >= 9) continue;
                levels[index] = new NumberLevel
                {
                    Start = (int?)Number(level.Element(W + "start").Val()) ?? 1,
                    Format = level.Element(W + "numFmt").Val() ?? "decimal",
                    Text = level.Element(W + "lvlText").Val() ?? "",
                    Para = Para(level.Element(W + "pPr")),
                    Run = Ooxml.Run(level.Element(W + "rPr"), ThemeFont),
                };
            }
            abstracts[element.Val("abstractNumId") ?? ""] = levels;
        }
        foreach (var element in root.Elements(W + "num"))
        {
            if ((int?)Number(element.Val("numId")) is not { } id) continue;
            if (!abstracts.TryGetValue(element.Element(W + "abstractNumId").Val() ?? "", out var levels)) continue;
            levels = (NumberLevel[])levels.Clone();
            foreach (var over in element.Elements(W + "lvlOverride"))
                if ((int?)Number(over.Val("ilvl")) is int index && index is >= 0 and < 9 && levels[index] is { } level
                    && (int?)Number(over.Element(W + "startOverride").Val()) is { } start)
                    levels[index] = new NumberLevel { Start = start, Format = level.Format, Text = level.Text, Para = level.Para, Run = level.Run };
            _numbering[id] = levels;
        }
    }

    private void ReadRelations()
    {
        if (Part("word/_rels/document.xml.rels") is not { } root) return;
        foreach (var relation in root.Elements(Rel + "Relationship"))
            if (relation.Attribute("Id")?.Value is { } id && relation.Attribute("Target")?.Value is { } target)
                _relations[id] = target;
    }

    private void ReadProperties()
    {
        XNamespace dc = "http://purl.org/dc/elements/1.1/", terms = "http://purl.org/dc/terms/";
        XNamespace cp = "http://schemas.openxmlformats.org/package/2006/metadata/core-properties";
        XNamespace app = "http://schemas.openxmlformats.org/officeDocument/2006/extended-properties";
        static string? Text(XElement? element) => string.IsNullOrWhiteSpace(element?.Value) ? null : element.Value.Trim();
        static DateTimeOffset? Date(XElement? element) =>
            DateTimeOffset.TryParse(element?.Value, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal, out var date) ? date : null;
        try
        {
            if (Part("docProps/core.xml") is { } core)
            {
                _content.Title = Text(core.Element(dc + "title"));
                _content.Author = Text(core.Element(dc + "creator"));
                _content.Subject = Text(core.Element(dc + "subject"));
                _content.Keywords = Text(core.Element(cp + "keywords"));
                _content.Created = Date(core.Element(terms + "created"));
                _content.Modified = Date(core.Element(terms + "modified"));
            }
            _content.Application = Text(Part("docProps/app.xml")?.Element(app + "Application"));
        }
        catch (Exception)
        {
            // The properties are optional; a document with broken ones still opens.
        }
    }

    // ------------------------------------------------------------------ fonts

    private SKTypeface Typeface(string? family, bool bold, bool italic)
    {
        var key = (family ?? "", bold, italic);
        if (_typefaces.TryGetValue(key, out var typeface)) return typeface;

        var style = new SKFontStyle(bold ? SKFontStyleWeight.Bold : SKFontStyleWeight.Normal, SKFontStyleWidth.Normal,
            italic ? SKFontStyleSlant.Italic : SKFontStyleSlant.Upright);
        var manager = SKFontManager.Default;
        SKTypeface? found = null;
        foreach (var (candidate, generic) in Candidates(family))
        {
            var match = manager.MatchFamily(candidate, style);
            // Some systems answer an unknown name with their default font.
            if (match is null || (!generic && !string.Equals(match.FamilyName, candidate, StringComparison.OrdinalIgnoreCase))) continue;
            found = match;
            break;
        }
        found ??= manager.MatchCharacter(null, style, null, 'a') ?? SKTypeface.Default;
        _content.Fonts.Add(found.FamilyName);
        return _typefaces[key] = found;
    }

    private static IEnumerable<(string Name, bool Generic)> Candidates(string? family)
    {
        var name = (family ?? "").Trim();
        if (name.Length > 0) yield return (name, false);

        // Replacements with the same widths first, then anything of the same kind.
        var lower = name.ToLowerInvariant();
        switch (lower)
        {
            case "calibri": yield return ("Carlito", false); break;
            case "cambria": yield return ("Caladea", false); break;
            case "arial" or "helvetica": yield return ("Liberation Sans", false); yield return ("Arimo", false); break;
            case "times new roman" or "times": yield return ("Liberation Serif", false); yield return ("Tinos", false); break;
            case "courier new" or "courier": yield return ("Liberation Mono", false); yield return ("Cousine", false); break;
        }

        string[] mono = ["courier", "consolas", "mono", "lucida console"];
        string[] serif = ["times", "cambria", "georgia", "garamond", "palatino", "antiqua", "century", "constantia", "bodoni", "minion"];
        if (Array.Exists(mono, lower.Contains))
        {
            yield return ("Consolas", false); yield return ("Courier New", false); yield return ("monospace", true);
        }
        else if (Array.Exists(serif, lower.Contains) || (lower.Contains("serif") && !lower.Contains("sans")))
        {
            yield return ("Times New Roman", false); yield return ("Noto Serif", false); yield return ("serif", true);
        }
        else
        {
            yield return ("Arial", false); yield return ("Roboto", false); yield return ("sans-serif", true);
        }
    }

    private SKFont Font(SKTypeface typeface, float size, bool fakeBold, bool fakeItalic)
    {
        var key = (typeface, size, fakeBold, fakeItalic);
        if (!_fonts.TryGetValue(key, out var font))
            _fonts[key] = font = DocxDocument.CreateFont(typeface, size, fakeBold, fakeItalic);
        return font;
    }

    private Look MakeLook(RunProps props, string? sample = null)
    {
        bool bold = props.Bold == true, italic = props.Italic == true;
        var size = Math.Clamp(props.Size ?? 10, 1, 400);
        var raised = props.VertAlign is "superscript" or "subscript";
        var drawSize = raised ? size * 0.65f : size;

        var typeface = Typeface(props.Font, bold, italic);
        // Characters the font does not have (symbols, other scripts): let the system find a font for them.
        if (sample is not null && !Font(typeface, drawSize, false, false).ContainsGlyphs(sample))
        {
            var missing = sample.EnumerateRunes().FirstOrDefault(rune => !typeface.ContainsGlyph(rune.Value));
            var style = new SKFontStyle(bold ? SKFontStyleWeight.Bold : SKFontStyleWeight.Normal, SKFontStyleWidth.Normal,
                italic ? SKFontStyleSlant.Italic : SKFontStyleSlant.Upright);
            if (SKFontManager.Default.MatchCharacter(typeface.FamilyName, style, null, missing.Value) is { } other)
            {
                typeface = other;
                _content.Fonts.Add(other.FamilyName);
            }
        }

        bool fakeBold = bold && !typeface.IsBold, fakeItalic = italic && !typeface.IsItalic;
        var font = Font(typeface, drawSize, fakeBold, fakeItalic);
        var metrics = font.Metrics;
        // Line height follows the full size, also for superscripts.
        var scale = size / drawSize;
        return new Look
        {
            Typeface = typeface, Font = font, Size = drawSize,
            Ascent = -metrics.Ascent * scale, Descent = metrics.Descent * scale, Leading = metrics.Leading * scale,
            Rise = props.VertAlign == "superscript" ? size * 0.35f : props.VertAlign == "subscript" ? -size * 0.12f : 0,
            FakeBold = fakeBold, FakeItalic = fakeItalic,
            Underline = props.Underline == true, Strike = props.Strike == true, Caps = props.Caps == true,
            Color = Color(props.Color) ?? SKColors.Black,
            Highlight = NamedColor(props.Highlight),
        };
    }

    // ------------------------------------------------------------------ blocks

    private List<Fragment> LayoutBlocks(IEnumerable<XElement> elements, float width, string? tableStyle, int depth)
    {
        var fragments = new List<Fragment>();
        if (depth > MaxDepth) return fragments;
        foreach (var element in elements)
        {
            if (element.Name == W + "p") LayoutParagraph(element, width, tableStyle, depth, fragments);
            else if (element.Name == W + "tbl") LayoutTable(element, width, depth, fragments);
            else if (element.Name == W + "sdt" && element.Element(W + "sdtContent") is { } content)
                fragments.AddRange(LayoutBlocks(content.Elements(), width, tableStyle, depth + 1));
        }
        return fragments;
    }

    private void LayoutParagraph(XElement paragraph, float width, string? tableStyle, int depth, List<Fragment> output)
    {
        var pPr = paragraph.Element(W + "pPr");
        var styleId = pPr?.Element(W + "pStyle").Val() ?? _defaultParaStyle;
        var (styleRun, stylePara) = Chain(styleId);
        var (tableRun, tablePara) = Chain(tableStyle);
        var direct = Para(pPr);
        var inherited = _defaultPara.Over(tablePara).Over(stylePara);
        var props = inherited.Over(direct);
        var baseRun = _defaultRun.Over(tableRun).Over(styleRun);

        // Numbered or bulleted: the list level brings its own indents, below what the paragraph states itself.
        NumberLevel? level = null;
        string? label = null;
        if (props.NumId is > 0 and var numId && _numbering.TryGetValue(numId, out var levels))
        {
            var index = Math.Clamp(props.Level ?? 0, 0, 8);
            level = levels[index];
            if (level is not null)
            {
                props = inherited.Over(level.Para).Over(direct);
                label = NextLabel(numId, levels, index);
            }
        }

        var markLook = MakeLook(baseRun.Over(Ooxml.Run(pPr?.Element(W + "rPr"), ThemeFont)));
        var pieces = new List<Piece>();
        var boxes = new List<XElement>();
        var bookmarks = new List<string>();
        if (label is { Length: > 0 })
        {
            var labelLook = MakeLook(baseRun.Over(new RunProps { Font = level!.Format == "bullet" ? null : level.Run.Font, Bold = level.Run.Bold, Color = level.Run.Color, Size = level.Run.Size }), label);
            pieces.Add(new Piece { Kind = PieceKind.Text, Text = label, Look = labelLook, Width = labelLook.Font.MeasureText(label) });
            pieces.Add(new Piece { Kind = PieceKind.Tab, Look = labelLook, Text = "\t" });
        }
        var labelPieces = pieces.Count;
        CollectInline(paragraph, baseRun, null, width, pieces, boxes, bookmarks);

        for (var i = 0; i < pieces.Count; i++)
        {
            var previous = i > 0 ? pieces[i - 1] : null;
            pieces[i].BreakBefore = previous is null || previous.Kind != PieceKind.Text || pieces[i].Kind == PieceKind.Image
                || previous.Text.EndsWith('-');
        }

        float left = props.Left ?? 0, right = props.Right ?? 0, first = props.First ?? 0;
        var lines = BreakLines(pieces, labelPieces, props, markLook, width, left, right, first);

        // Spacing, shading and rules above and below.
        float before = props.Before ?? 0, after = props.After ?? 0;
        if (props.Contextual == true && styleId is not null && styleId == _previousStyle && _previousLast is not null)
        {
            before = 0;
            _previousLast.Height -= _previousAfter;
            _previousAfter = 0;
        }
        var shade = Color(props.Shade);
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (shade is { } fill) line.Items.Insert(0, new FillItem(new SKRect(left, 0, width - right, line.Height), fill));
            if (i == 0 && props.BorderTop.Visible)
                line.Items.Add(new StrokeItem(left, 0, width - right, 0, props.BorderTop.Color, props.BorderTop.Width));
            if (i == lines.Count - 1 && props.BorderBottom.Visible)
                line.Items.Add(new StrokeItem(left, line.Height + 1, width - right, line.Height + 1, props.BorderBottom.Color, props.BorderBottom.Width));
        }
        if (lines.Count > 0)
        {
            foreach (var item in lines[0].Items) item.Move(0, before);
            lines[0].Height += before;
            lines[^1].Height += after;
            if (props.PageBreakBefore == true) lines[0].BreakBefore = true;
            if (bookmarks.Count > 0) lines[0].Bookmarks = bookmarks;

            var headingLevel = props.OutlineLevel is >= 0 and < 9 and var outline ? outline + 1 : HeadingLevelOf(styleId);
            if (headingLevel > 0)
            {
                var title = string.Concat(paragraph.Descendants(W + "t").Select(t => t.Value)).Trim();
                if (title.Length > 0)
                {
                    lines[0].Heading = title;
                    lines[0].HeadingLevel = headingLevel;
                }
            }
            if (props.KeepNext == true || headingLevel > 0) lines[^1].KeepNext = true;
        }
        output.AddRange(lines);
        (_previousStyle, _previousLast, _previousAfter) = (styleId, lines.Count > 0 ? lines[^1] : null, after);

        // Text boxes anchored here follow as blocks of their own.
        foreach (var box in boxes)
            output.AddRange(LayoutBlocks(box.Elements(), width, tableStyle, depth + 1));

        // A section that ends here starts a new page, unless it is marked as continuous.
        if (pPr?.Element(W + "sectPr") is { } section && section.Element(W + "type").Val() is not ("continuous" or "nextColumn"))
            output.Add(new Fragment { BreakBefore = true });
    }

    private int HeadingLevelOf(string? styleId)
    {
        for (var depth = 0; styleId is not null && depth < 20 && _styles.TryGetValue(styleId, out var style); depth++, styleId = style.BasedOn)
        {
            var name = style.Name.ToLowerInvariant();
            if (name.StartsWith("heading ", StringComparison.Ordinal) && int.TryParse(name.AsSpan(8), out var level) && level is > 0 and <= 9)
                return level;
        }
        return 0;
    }

    private string NextLabel(int numId, NumberLevel?[] levels, int index)
    {
        if (!_counters.TryGetValue(numId, out var counters))
        {
            _counters[numId] = counters = new int[9];
            for (var i = 0; i < 9; i++) counters[i] = (levels[i]?.Start ?? 1) - 1;
        }
        counters[index]++;
        for (var i = index + 1; i < 9; i++) counters[i] = (levels[i]?.Start ?? 1) - 1;

        var level = levels[index]!;
        if (level.Format == "bullet")
            // Word's bullets are characters of symbol fonts; use plain ones that every font has.
            return level.Text.Length == 1 && level.Text[0] is >= ' ' and < '' && level.Text != "o" ? level.Text
                : (index % 3) switch { 0 => "•", 1 => "◦", _ => "▪" };

        var text = new StringBuilder(level.Text);
        for (var i = 0; i < 9; i++)
            text.Replace($"%{i + 1}", FormatNumber(Math.Max(counters[i], 1), levels[i]?.Format ?? "decimal"));
        return text.ToString();
    }

    // ------------------------------------------------------------------ inline content

    private void CollectInline(XElement container, RunProps baseRun, string? link, float width,
        List<Piece> pieces, List<XElement> boxes, List<string> bookmarks)
    {
        foreach (var element in container.Elements())
        {
            var name = element.Name;
            if (name == W + "r") CollectRun(element, baseRun, link, width, pieces, boxes);
            else if (name == W + "hyperlink")
            {
                var target = element.Attribute(R + "id")?.Value is { } id && _relations.TryGetValue(id, out var address) ? address
                    : element.Val("anchor") is { } anchor ? "#" + anchor : null;
                CollectInline(element, baseRun, target ?? link, width, pieces, boxes, bookmarks);
            }
            else if (name == W + "bookmarkStart")
            {
                if (element.Val("name") is { } bookmark) bookmarks.Add(bookmark);
            }
            else if (name == W + "ins" || name == W + "smartTag" || name == W + "fldSimple" || name == W + "customXml" || name == W + "sdtContent")
                CollectInline(element, baseRun, link, width, pieces, boxes, bookmarks);
            else if (name == W + "sdt" && element.Element(W + "sdtContent") is { } content)
                CollectInline(content, baseRun, link, width, pieces, boxes, bookmarks);
        }
    }

    private void CollectRun(XElement run, RunProps baseRun, string? link, float width, List<Piece> pieces, List<XElement> boxes)
    {
        var rPr = run.Element(W + "rPr");
        var props = baseRun.Over(Chain(rPr?.Element(W + "rStyle").Val()).Run).Over(Ooxml.Run(rPr, ThemeFont));
        if (props.Hidden == true) return;
        Look? plain = null;

        foreach (var element in run.Elements())
        {
            var name = element.Name;
            if (name == W + "t") AddText(element.Value);
            else if (name == W + "tab") pieces.Add(new Piece { Kind = PieceKind.Tab, Text = "\t", Look = plain ??= MakeLook(props), Link = link });
            else if (name == W + "br" || name == W + "cr")
                pieces.Add(new Piece { Kind = element.Val("type") == "page" ? PieceKind.PageBreak : PieceKind.LineBreak, Look = plain ??= MakeLook(props) });
            else if (name == W + "noBreakHyphen") AddText("‑");
            else if (name == W + "drawing") AddDrawing(element);
            else if (name == W + "pict") boxes.AddRange(element.Descendants(W + "txbxContent").Take(1));
            else if (name == Mc + "AlternateContent" && element.Element(Mc + "Choice") is { } choice)
            {
                // The modern variant of a drawing; the fallback next to it repeats the same content.
                if (choice.Descendants(W + "txbxContent").FirstOrDefault() is { } box) boxes.Add(box);
                else if (choice.Element(W + "drawing") is { } drawing) AddDrawing(drawing);
            }
        }

        void AddText(string text)
        {
            if (props.Caps == true) text = text.ToUpper(System.Globalization.CultureInfo.CurrentCulture);
            var start = 0;
            for (var i = 0; i <= text.Length; i++)
            {
                var c = i < text.Length ? text[i] : '\0';
                var boundary = i == text.Length || c is ' ' or '\t' or '\n';
                if (!boundary && !(i > start && text[i - 1] == '-')) continue;
                if (i > start)
                {
                    var word = text[start..i];
                    var look = MakeLook(props, word);
                    pieces.Add(new Piece { Kind = PieceKind.Text, Text = word, Look = look, Width = look.Font.MeasureText(word), Link = link });
                }
                start = i;
                if (!boundary || i == text.Length) continue;

                plain ??= MakeLook(props);
                pieces.Add(c switch
                {
                    ' ' => new Piece { Kind = PieceKind.Space, Text = " ", Look = plain, Width = plain.Font.MeasureText(" "), Link = link },
                    '\t' => new Piece { Kind = PieceKind.Tab, Text = "\t", Look = plain, Link = link },
                    _ => new Piece { Kind = PieceKind.LineBreak, Look = plain },
                });
                start = i + 1;
            }
        }

        void AddDrawing(XElement drawing)
        {
            if (drawing.Descendants(W + "txbxContent").FirstOrDefault() is { } box)
            {
                boxes.Add(box);
                return;
            }
            var id = drawing.Descendants(A + "blip").FirstOrDefault()?.Attribute(R + "embed")?.Value;
            var extent = drawing.Descendants(Wp + "extent").FirstOrDefault();
            if (id is null || !_relations.TryGetValue(id, out var target) || LoadImage(target) is not { } image) return;

            // Sizes are in EMU, 12700 to the point.
            var w = (Number(extent?.Attribute("cx")?.Value) ?? image.Width * 9525f) / 12700f;
            var h = (Number(extent?.Attribute("cy")?.Value) ?? image.Height * 9525f) / 12700f;
            if (w <= 0 || h <= 0) return;
            var scale = Math.Min(1, Math.Min(width / w, (_pageHeight - _marginTop - _marginBottom) / h));
            pieces.Add(new Piece { Kind = PieceKind.Image, Image = image, Width = w * scale, Height = h * scale, Look = plain ??= MakeLook(props), Link = link });
        }
    }

    private SKImage? LoadImage(string target)
    {
        try
        {
            var path = target.StartsWith('/') ? target[1..] : "word/" + target;
            while (path.Contains("/../", StringComparison.Ordinal))
            {
                var up = path.IndexOf("/../", StringComparison.Ordinal);
                var parent = path.LastIndexOf('/', Math.Max(0, up - 1));
                path = path[..(parent + 1)] + path[(up + 4)..];
            }
            var entry = _zip.GetEntry(path);
            if (entry is null || entry.Length > 100_000_000) return null;

            using var stream = entry.Open();
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            var image = SKImage.FromEncodedData(buffer.ToArray());
            if (image is not null) _content.Images.Add(image);
            return image; // null for formats Skia cannot read (EMF, WMF)
        }
        catch (Exception)
        {
            return null;
        }
    }

    // ------------------------------------------------------------------ lines

    private List<Fragment> BreakLines(List<Piece> pieces, int labelPieces, ParaProps props, Look markLook,
        float width, float left, float right, float first)
    {
        var lines = new List<Fragment>();
        var maxX = Math.Max(width - right, left + 20);
        var index = 0;
        var pageBreak = false;
        var isFirst = true;

        while (index < pieces.Count || isFirst)
        {
            var startX = isFirst ? left + first : left;
            var line = new List<Piece>();
            var x = startX;
            bool forced = false, hasTabs = false, nextPageBreak = false;

            while (index < pieces.Count)
            {
                var piece = pieces[index];
                if (piece.Kind is PieceKind.LineBreak or PieceKind.PageBreak)
                {
                    nextPageBreak = piece.Kind == PieceKind.PageBreak;
                    forced = true;
                    index++;
                    break;
                }
                if (piece.Kind == PieceKind.Tab)
                {
                    hasTabs = true;
                    piece.Stop = null;
                    if (index < labelPieces)
                        // After a list label: on to where the text of the paragraph starts.
                        piece.Width = Math.Max(left - x, 4);
                    else
                    {
                        var stop = props.Tabs?.FirstOrDefault(tab => tab.Position > x + 0.5f) is { Position: > 0 } custom
                            ? custom
                            : new TabStop((float)(Math.Floor((x + 0.5f) / DefaultTab) + 1) * DefaultTab, "left", false);
                        piece.Stop = stop;
                        // Tabs that align what follows them get their width once the line is complete.
                        piece.Width = stop.Alignment is "right" or "center" or "decimal" ? 0 : Math.Max(stop.Position - x, 0);
                    }
                }
                else if (piece.Kind != PieceKind.Space && piece.BreakBefore)
                {
                    // Everything up to the next place a line may break stays together.
                    var cluster = piece.Width;
                    for (var i = index + 1; i < pieces.Count && pieces[i].Kind is PieceKind.Text or PieceKind.Image && !pieces[i].BreakBefore; i++)
                        cluster += pieces[i].Width;
                    var hasContent = line.Exists(p => p.Kind is PieceKind.Text or PieceKind.Image);
                    if (x + cluster > maxX + 0.05f && hasContent) break;
                    if (!hasContent && piece.Kind == PieceKind.Text && piece.Width > maxX - x && piece.Text.Length > 1)
                        Split(pieces, index, maxX - x);
                    piece = pieces[index];
                }
                line.Add(piece);
                x += piece.Width;
                index++;
            }
            forced |= index >= pieces.Count;

            var fragment = FinishLine(line, props, markLook, startX, maxX, forced, hasTabs);
            // A line holding nothing but a page break takes no room (and so cannot spill onto a page of its own).
            if (line.Count == 0 && nextPageBreak) fragment.Height = 0;
            fragment.BreakBefore = pageBreak;
            pageBreak = nextPageBreak;
            lines.Add(fragment);
            isFirst = false;
        }
        // A page break at the very end: what follows the paragraph starts on the new page.
        if (pageBreak) lines.Add(new Fragment { BreakBefore = true });
        return lines;
    }

    /// <summary>A word longer than a line (an address, for instance) is cut where the line ends.</summary>
    private static void Split(List<Piece> pieces, int index, float available)
    {
        var piece = pieces[index];
        var count = piece.Text.Length - 1;
        while (count > 1 && piece.Look.Font.MeasureText(piece.Text[..count]) > available) count--;
        if (char.IsLowSurrogate(piece.Text[count]) && count > 1) count--;

        var head = piece.Text[..count];
        var tail = piece.Text[count..];
        pieces[index] = new Piece { Kind = PieceKind.Text, Text = head, Look = piece.Look, Width = piece.Look.Font.MeasureText(head), Link = piece.Link, BreakBefore = true };
        pieces.Insert(index + 1, new Piece { Kind = PieceKind.Text, Text = tail, Look = piece.Look, Width = piece.Look.Font.MeasureText(tail), Link = piece.Link, BreakBefore = true });
    }

    private Fragment FinishLine(List<Piece> line, ParaProps props, Look markLook, float startX, float maxX, bool forced, bool hasTabs)
    {
        // Spaces at the end of a line take no room.
        var end = line.Count;
        while (end > 0 && line[end - 1].Kind == PieceKind.Space) end--;

        // Tabs that align the text following them.
        var cursor = startX;
        for (var i = 0; i < end; i++)
        {
            var piece = line[i];
            if (piece is { Kind: PieceKind.Tab, Stop: { Alignment: "right" or "center" or "decimal" } stop })
            {
                var following = 0f;
                for (var k = i + 1; k < end && line[k].Kind != PieceKind.Tab; k++) following += line[k].Width;
                piece.Width = Math.Max(stop.Position - cursor - (stop.Alignment == "center" ? following / 2 : following), 0);
            }
            cursor += piece.Width;
        }
        var contentWidth = cursor - startX;

        float ascent = 0, descent = 0, leading = 0;
        var anyText = false;
        for (var i = 0; i < end; i++)
        {
            var piece = line[i];
            if (piece.Kind == PieceKind.Image)
            {
                ascent = Math.Max(ascent, piece.Height);
                continue;
            }
            if (piece.Kind != PieceKind.Text) continue;
            anyText = true;
            ascent = Math.Max(ascent, piece.Look.Ascent);
            descent = Math.Max(descent, piece.Look.Descent);
            leading = Math.Max(leading, piece.Look.Leading);
        }
        if (!anyText)
        {
            ascent = Math.Max(ascent, markLook.Ascent);
            descent = Math.Max(descent, markLook.Descent);
            leading = Math.Max(leading, markLook.Leading);
        }

        var natural = ascent + descent + leading;
        var height = props.Line is not > 0 ? natural : props.LineRule switch
        {
            "exact" => props.Line.Value / 20f,
            "atLeast" => Math.Max(natural, props.Line.Value / 20f),
            _ => natural * props.Line.Value / 240f,
        };
        var baseline = height - descent - leading / 2;
        if (baseline < ascent && props.LineRule != "exact") baseline = ascent;

        float shift = 0, stretch = 0;
        var free = maxX - startX - contentWidth;
        switch (props.Align)
        {
            case "center": shift = free / 2; break;
            case "right" or "end": shift = free; break;
            case "both" or "distribute" when !forced && !hasTabs && free > 0:
                var spaces = 0;
                for (var i = 0; i < end; i++) if (line[i].Kind == PieceKind.Space) spaces++;
                if (spaces > 0) stretch = free / spaces;
                break;
        }

        var fragment = new Fragment { Height = height };
        var lineId = ++_lineCounter;
        var x = startX + shift;
        for (var i = 0; i < line.Count; i++)
        {
            var piece = line[i];
            var look = piece.Look;
            var pieceWidth = piece.Width + (piece.Kind == PieceKind.Space && i < end ? stretch : 0);
            switch (piece.Kind)
            {
                case PieceKind.Image:
                    fragment.Items.Add(new ImageItem(piece.Image!, new SKRect(x, baseline - piece.Height, x + piece.Width, baseline)));
                    break;
                case PieceKind.Tab when piece.Stop is { Dots: true } && pieceWidth > 8:
                    var dot = look.Font.MeasureText(".");
                    var count = (int)((pieceWidth - 4) / dot);
                    if (count > 0)
                        fragment.Items.Add(Text(new string('.', count), x + pieceWidth - 2 - count * dot, look, piece, decorative: true));
                    var gap = Text(" ", x, look, piece, decorative: false);
                    gap.Offsets = [0, pieceWidth];
                    gap.Underline = false;
                    fragment.Items.Add(gap);
                    break;
                case PieceKind.Text:
                    fragment.Items.Add(Text(piece.Text, x, look, piece, decorative: false));
                    break;
                case PieceKind.Space or PieceKind.Tab:
                    // Kept as text so that copied text has its blanks, and underlines run through.
                    var blank = Text(" ", x, look, piece, decorative: false);
                    blank.Offsets = [0, pieceWidth];
                    fragment.Items.Add(blank);
                    break;
            }
            x += pieceWidth;
        }
        return fragment;

        TextItem Text(string text, float at, Look look, Piece piece, bool decorative) => new()
        {
            Text = text, Typeface = look.Typeface, X = at, Baseline = baseline - look.Rise, Size = look.Size,
            Ascent = look.Ascent, Descent = look.Descent, Offsets = DocxDocument.Offsets(look.Font, text),
            FakeBold = look.FakeBold, FakeItalic = look.FakeItalic,
            Underline = look.Underline && !decorative, Strike = look.Strike && !decorative,
            Color = look.Color, Highlight = decorative ? null : look.Highlight, Link = piece.Link, Line = lineId, Decorative = decorative,
        };
    }

    // ------------------------------------------------------------------ tables

    private void LayoutTable(XElement table, float available, int depth, List<Fragment> output)
    {
        var tblPr = table.Element(W + "tblPr");
        var styleId = tblPr?.Element(W + "tblStyle").Val() ?? _defaultTableStyle;
        var allProps = TableProps(styleId).ToList();
        if (tblPr is not null) allProps.Add(tblPr);

        // Later statements win: style chain first, the table itself last.
        BorderSide top = default, bottom = default, leftSide = default, rightSide = default, insideH = default, insideV = default;
        float padLeft = 5.4f, padRight = 5.4f, padTop = 0, padBottom = 0;
        foreach (var props in allProps)
        {
            if (props.Element(W + "tblBorders") is { } borders)
            {
                top = top.Over(Border(borders.Element(W + "top")));
                bottom = bottom.Over(Border(borders.Element(W + "bottom")));
                leftSide = leftSide.Over(Border(borders.Element(W + "left") ?? borders.Element(W + "start")));
                rightSide = rightSide.Over(Border(borders.Element(W + "right") ?? borders.Element(W + "end")));
                insideH = insideH.Over(Border(borders.Element(W + "insideH")));
                insideV = insideV.Over(Border(borders.Element(W + "insideV")));
            }
            if (props.Element(W + "tblCellMar") is { } margins)
            {
                padLeft = Twips((margins.Element(W + "left") ?? margins.Element(W + "start")).Val("w")) ?? padLeft;
                padRight = Twips((margins.Element(W + "right") ?? margins.Element(W + "end")).Val("w")) ?? padRight;
                padTop = Twips(margins.Element(W + "top").Val("w")) ?? padTop;
                padBottom = Twips(margins.Element(W + "bottom").Val("w")) ?? padBottom;
            }
        }

        var rows = table.Elements(W + "tr").ToList();
        if (rows.Count == 0) return;
        _previousStyle = null;
        static int Span(XElement cell) => Math.Clamp((int?)Number(cell.Element(W + "tcPr")?.Element(W + "gridSpan").Val()) ?? 1, 1, 63);
        var columnCount = Math.Clamp(rows.Max(row => row.Elements(W + "tc").Sum(Span)), 1, 63);

        var columns = table.Element(W + "tblGrid")?.Elements(W + "gridCol").Select(c => Twips(c.Val("w")) ?? 0).ToList() ?? [];
        if (columns.Count < columnCount || columns.Sum() <= 0)
            columns = Enumerable.Repeat(available / columnCount, columnCount).ToList();
        var total = columns.Sum();
        if (total > available)
        {
            for (var i = 0; i < columns.Count; i++) columns[i] *= available / total;
            total = available;
        }
        var offset = tblPr?.Element(W + "jc").Val() switch
        {
            "center" => (available - total) / 2,
            "right" or "end" => available - total,
            _ => Math.Clamp(Twips(tblPr?.Element(W + "tblInd").Val("w")) ?? 0, 0, available - total),
        };
        var starts = new float[columns.Count + 1];
        for (var i = 0; i < columns.Count; i++) starts[i + 1] = starts[i] + columns[i];

        var fragments = new List<RowFragment>();
        // Per column: the cell above that spans down into the current row, if any.
        var merged = new (Cell Cell, RowFragment First)?[columns.Count];
        for (var r = 0; r < rows.Count; r++)
        {
            var row = new RowFragment();
            var minHeight = Twips(rows[r].Element(W + "trPr")?.Element(W + "trHeight").Val()) ?? 0;
            var column = 0;
            foreach (var element in rows[r].Elements(W + "tc"))
            {
                if (column >= columns.Count) break;
                var tcPr = element.Element(W + "tcPr");
                var span = Math.Min(Span(element), columns.Count - column);
                var endColumn = column + span;
                var vMerge = tcPr?.Element(W + "vMerge");
                var tcBorders = tcPr?.Element(W + "tcBorders");
                var cell = new Cell
                {
                    X = offset + starts[column], Width = starts[endColumn] - starts[column],
                    PadLeft = padLeft, PadRight = padRight, PadTop = padTop, PadBottom = padBottom,
                    Fill = Color(tcPr?.Element(W + "shd").Val("fill")),
                    VAlign = tcPr?.Element(W + "vAlign").Val(),
                    Top = (r == 0 ? top : insideH).Over(Border(tcBorders?.Element(W + "top"))),
                    Bottom = (r == rows.Count - 1 ? bottom : insideH).Over(Border(tcBorders?.Element(W + "bottom"))),
                    Left = (column == 0 ? leftSide : insideV).Over(Border(tcBorders?.Element(W + "left") ?? tcBorders?.Element(W + "start"))),
                    Right = (endColumn == columns.Count ? rightSide : insideV).Over(Border(tcBorders?.Element(W + "right") ?? tcBorders?.Element(W + "end"))),
                };

                var continues = vMerge is not null && vMerge.Val() != "restart" && merged[column] is not null;
                if (continues)
                {
                    // Part of the cell above: no content of its own and no line between the two.
                    cell.DrawTop = false;
                    cell.Fill ??= merged[column]!.Value.Cell.Fill;
                }
                else
                {
                    var inner = Math.Max(cell.Width - cell.PadLeft - cell.PadRight, 10);
                    cell.Content = LayoutBlocks(element.Elements(), inner, styleId, depth + 1);
                    cell.ContentHeight = cell.Content.Sum(f => f.Height);
                }
                for (var c = column; c < endColumn; c++)
                    merged[c] = vMerge is null ? null : continues ? merged[c] : (cell, row);
                row.Cells.Add(cell);
                column = endColumn;
            }
            row.Height = Math.Max(minHeight, row.Cells.Count == 0 ? 0 : row.Cells.Max(c => c.ContentHeight + c.PadTop + c.PadBottom));
            fragments.Add(row);
        }

        // Cells that continue below do not close with a line.
        for (var r = 0; r + 1 < fragments.Count; r++)
            foreach (var cell in fragments[r].Cells)
                if (fragments[r + 1].Cells.Exists(below => !below.DrawTop && Math.Abs(below.X - cell.X) < 0.5f))
                    cell.DrawBottom = false;

        output.AddRange(fragments);
        // Word keeps a little distance below a table through the paragraph that must follow it; nothing to add here.
    }

    /// <summary>Turns (part of) a row into things to draw. Returns what did not fit, or null.</summary>
    private static (Fragment Head, RowFragment? Tail) Materialize(RowFragment row, float limit)
    {
        var head = new Fragment { KeepNext = row.KeepNext };
        RowFragment? tail = null;
        var splitting = row.Height > limit;
        var height = splitting ? 0 : row.Height;
        var parts = new List<(Cell Cell, List<Fragment> Taken)>();

        foreach (var cell in row.Cells)
        {
            var taken = cell.Content;
            if (splitting)
            {
                taken = [];
                var used = cell.PadTop + cell.PadBottom;
                foreach (var fragment in cell.Content)
                {
                    if (used + fragment.Height > limit && taken.Count > 0) break;
                    if (used + fragment.Height > limit && used > cell.PadTop + cell.PadBottom) break;
                    taken.Add(fragment);
                    used += fragment.Height;
                }
                height = Math.Max(height, Math.Min(used, limit));
            }
            parts.Add((cell, taken));
        }
        if (splitting)
        {
            tail = new RowFragment();
            foreach (var (cell, taken) in parts)
            {
                var rest = cell.Content.Skip(taken.Count).ToList();
                tail.Cells.Add(new Cell
                {
                    X = cell.X, Width = cell.Width, PadLeft = cell.PadLeft, PadRight = cell.PadRight, PadTop = cell.PadTop, PadBottom = cell.PadBottom,
                    Content = rest, ContentHeight = rest.Sum(f => f.Height), Fill = cell.Fill, VAlign = null,
                    Top = cell.Top, Bottom = cell.Bottom, Left = cell.Left, Right = cell.Right, DrawTop = false, DrawBottom = cell.DrawBottom,
                });
            }
            tail.Height = tail.Cells.Max(c => c.ContentHeight + c.PadTop + c.PadBottom);
            if (tail.Cells.TrueForAll(c => c.Content.Count == 0)) tail = null;
        }
        head.Height = height;

        foreach (var (cell, taken) in parts)
            if (cell.Fill is { } fill)
                head.Items.Add(new FillItem(new SKRect(cell.X, 0, cell.X + cell.Width, height), fill));
        foreach (var (cell, taken) in parts)
        {
            var contentHeight = taken.Sum(f => f.Height);
            var y = cell.PadTop + (splitting ? 0 : cell.VAlign switch
            {
                "center" => Math.Max(0, (height - cell.PadTop - cell.PadBottom - contentHeight) / 2),
                "bottom" => Math.Max(0, height - cell.PadTop - cell.PadBottom - contentHeight),
                _ => 0,
            });
            foreach (var fragment in taken)
            {
                foreach (var item in Flatten(fragment))
                {
                    item.Move(cell.X + cell.PadLeft, y);
                    head.Items.Add(item);
                }
                y += fragment.Height;
            }
        }
        foreach (var (cell, _) in parts)
        {
            float x0 = cell.X, x1 = cell.X + cell.Width;
            if (cell.DrawTop && cell.Top.Visible) head.Items.Add(new StrokeItem(x0, 0, x1, 0, cell.Top.Color, cell.Top.Width));
            if (cell.DrawBottom && tail is null && cell.Bottom.Visible) head.Items.Add(new StrokeItem(x0, height, x1, height, cell.Bottom.Color, cell.Bottom.Width));
            if (cell.Left.Visible) head.Items.Add(new StrokeItem(x0, 0, x0, height, cell.Left.Color, cell.Left.Width));
            if (cell.Right.Visible) head.Items.Add(new StrokeItem(x1, 0, x1, height, cell.Right.Color, cell.Right.Width));
        }
        return (head, tail);
    }

    private static List<Item> Flatten(Fragment fragment) =>
        fragment is RowFragment row ? Materialize(row, float.MaxValue).Head.Items : fragment.Items;

    // ------------------------------------------------------------------ pages

    private void Paginate(List<Fragment> fragments)
    {
        var contentHeight = _pageHeight - _marginTop - _marginBottom;
        var page = new PageLayout(_pageWidth, _pageHeight, []);
        _content.Pages.Add(page);
        var y = 0f;
        var outlineStack = new List<(int Level, List<OutlineItem> Children)> { (0, _content.Outline) };

        void NewPage()
        {
            page = new PageLayout(_pageWidth, _pageHeight, []);
            _content.Pages.Add(page);
            y = 0;
        }

        var queue = new LinkedList<Fragment>(fragments);
        while (queue.First is { } node)
        {
            var fragment = node.Value;
            queue.RemoveFirst();
            if (fragment.BreakBefore && (y > 0 || page.Items.Count > 0)) NewPage();
            if (_content.Pages.Count > 5000) break;

            var remaining = contentHeight - y;
            if (fragment is RowFragment row)
            {
                if (row.Height > remaining && row.Height <= contentHeight && y > 0)
                {
                    NewPage();
                    remaining = contentHeight;
                }
                else if (row.Height > remaining && remaining < 48 && y > 0)
                {
                    NewPage();
                    remaining = contentHeight;
                }
                var (head, tail) = Materialize(row, remaining);
                if (tail is not null) queue.AddFirst(tail);
                fragment = head;
            }
            else if (fragment.Height > remaining && y > 0)
                NewPage();
            else if (fragment.KeepNext && y > 0 && queue.First?.Value is { BreakBefore: false } next
                     && fragment.Height + Math.Min(next.Height, contentHeight / 4) > remaining)
                // A heading does not stay behind alone at the foot of a page.
                NewPage();

            var pageIndex = _content.Pages.Count - 1;
            var top = Math.Clamp((_marginTop + y) / _pageHeight, 0, 1);
            if (fragment.Heading is { } title)
            {
                while (outlineStack.Count > 1 && outlineStack[^1].Level >= fragment.HeadingLevel) outlineStack.RemoveAt(outlineStack.Count - 1);
                var children = new List<OutlineItem>();
                outlineStack[^1].Children.Add(new OutlineItem(title, pageIndex, top, children));
                outlineStack.Add((fragment.HeadingLevel, children));
            }
            if (fragment.Bookmarks is { } bookmarks)
                foreach (var bookmark in bookmarks) _content.Anchors.TryAdd(bookmark, (pageIndex, top));

            foreach (var item in fragment.Items)
            {
                item.Move(_marginLeft, _marginTop + y);
                page.Items.Add(item);
            }
            y += fragment.Height;
        }
    }
}

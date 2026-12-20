using System;
using System.Collections.Generic;
using System.Globalization;
using System.Xml.Linq;
using SkiaSharp;

namespace Dokumentenbetrachter.Documents.Docx;

// What the layout puts on a page. Coordinates are points from the top left of the page.

internal abstract class Item
{
    public abstract void Move(float dx, float dy);
}

internal sealed class TextItem : Item
{
    public required string Text;
    public required SKTypeface Typeface;
    public float X, Baseline, Size, Ascent, Descent;
    /// <summary>Where each character starts, relative to <see cref="X"/>; one more entry than characters.</summary>
    public required float[] Offsets;
    public bool FakeBold, FakeItalic, Underline, Strike;
    /// <summary>Drawn but not part of the text: tab leaders.</summary>
    public bool Decorative;
    public SKColor Color = SKColors.Black;
    public SKColor? Highlight;
    /// <summary>An address, or "#name" for a place in the document.</summary>
    public string? Link;
    /// <summary>Items of one line share this number.</summary>
    public int Line;

    public float Width => Offsets[^1];

    public override void Move(float dx, float dy)
    {
        X += dx;
        Baseline += dy;
    }
}

internal sealed class FillItem(SKRect rect, SKColor color) : Item
{
    public SKRect Rect = rect;
    public readonly SKColor Color = color;

    public override void Move(float dx, float dy) => Rect.Offset(dx, dy);
}

internal sealed class StrokeItem(float x0, float y0, float x1, float y1, SKColor color, float width) : Item
{
    public float X0 = x0, Y0 = y0, X1 = x1, Y1 = y1;
    public readonly SKColor Color = color;
    public readonly float Width = width;

    public override void Move(float dx, float dy)
    {
        X0 += dx; X1 += dx;
        Y0 += dy; Y1 += dy;
    }
}

internal sealed class ImageItem(SKImage image, SKRect rect) : Item
{
    public readonly SKImage Image = image;
    public SKRect Rect = rect;

    public override void Move(float dx, float dy) => Rect.Offset(dx, dy);
}

internal sealed record PageLayout(float Width, float Height, List<Item> Items);

internal sealed class DocxContent
{
    public List<PageLayout> Pages = [];
    public List<OutlineItem> Outline = [];
    /// <summary>Bookmarks: where links inside the document lead.</summary>
    public Dictionary<string, (int Page, double Top)> Anchors = [];
    public SortedSet<string> Fonts = new(StringComparer.CurrentCultureIgnoreCase);
    public List<SKImage> Images = [];
    public string? Title, Author, Subject, Keywords, Application;
    public DateTimeOffset? Created, Modified;
}

// ------------------------------------------------------------------ formatting

/// <summary>Character formatting; null means "not stated here", so that styles can be stacked.</summary>
internal sealed class RunProps
{
    public bool? Bold, Italic, Underline, Strike, Caps, Hidden;
    public float? Size;
    public string? Font, Color, Highlight, VertAlign;

    public RunProps Over(RunProps? top) => top is null ? this : new RunProps
    {
        Bold = top.Bold ?? Bold, Italic = top.Italic ?? Italic, Underline = top.Underline ?? Underline,
        Strike = top.Strike ?? Strike, Caps = top.Caps ?? Caps, Hidden = top.Hidden ?? Hidden,
        Size = top.Size ?? Size, Font = top.Font ?? Font, Color = top.Color ?? Color,
        Highlight = top.Highlight ?? Highlight, VertAlign = top.VertAlign ?? VertAlign,
    };
}

internal readonly record struct TabStop(float Position, string Alignment, bool Dots);

internal readonly record struct BorderSide(bool Stated, bool Visible, SKColor Color, float Width)
{
    public BorderSide Over(BorderSide top) => top.Stated ? top : this;
}

/// <summary>Paragraph formatting, lengths in points.</summary>
internal sealed class ParaProps
{
    public string? Align, LineRule, Shade;
    public float? Before, After, Line, Left, Right, First;
    public int? NumId, Level, OutlineLevel;
    public bool? PageBreakBefore, KeepNext, Contextual;
    public List<TabStop>? Tabs;
    public BorderSide BorderTop, BorderBottom;

    public ParaProps Over(ParaProps? top) => top is null ? this : new ParaProps
    {
        Align = top.Align ?? Align, LineRule = top.Line is null ? LineRule : top.LineRule, Shade = top.Shade ?? Shade,
        Before = top.Before ?? Before, After = top.After ?? After, Line = top.Line ?? Line,
        Left = top.Left ?? Left, Right = top.Right ?? Right, First = top.First ?? First,
        NumId = top.NumId ?? NumId, Level = top.Level ?? Level, OutlineLevel = top.OutlineLevel ?? OutlineLevel,
        PageBreakBefore = top.PageBreakBefore ?? PageBreakBefore, KeepNext = top.KeepNext ?? KeepNext,
        Contextual = top.Contextual ?? Contextual,
        Tabs = top.Tabs ?? Tabs,
        BorderTop = BorderTop.Over(top.BorderTop), BorderBottom = BorderBottom.Over(top.BorderBottom),
    };
}

internal sealed class DocxStyle
{
    public string Id = "", Type = "", Name = "";
    public string? BasedOn;
    public RunProps Run = new();
    public ParaProps Para = new();
    public XElement? TableProps;
}

internal sealed class NumberLevel
{
    public int Start = 1;
    public string Format = "decimal", Text = "";
    public ParaProps Para = new();
    public RunProps Run = new();
}

/// <summary>Reads WordprocessingML values.</summary>
internal static class Ooxml
{
    public static readonly XNamespace W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    public static readonly XNamespace R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    public static readonly XNamespace A = "http://schemas.openxmlformats.org/drawingml/2006/main";
    public static readonly XNamespace Wp = "http://schemas.openxmlformats.org/drawingml/2006/wordprocessingDrawing";
    public static readonly XNamespace Mc = "http://schemas.openxmlformats.org/markup-compatibility/2006";
    public static readonly XNamespace Rel = "http://schemas.openxmlformats.org/package/2006/relationships";

    public static string? Val(this XElement? element, string name = "val") => element?.Attribute(W + name)?.Value;

    public static float? Number(string? text) =>
        float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && float.IsFinite(value) ? value : null;

    /// <summary>Twentieths of a point.</summary>
    public static float? Twips(string? text) => Number(text) / 20f;

    /// <summary>On/off properties: present without a value means on.</summary>
    public static bool? Toggle(XElement? parent, string name)
    {
        if (parent?.Element(W + name) is not { } element) return null;
        return element.Val() is not ("0" or "false" or "off" or "none");
    }

    public static SKColor? Color(string? hex)
    {
        if (hex is null || hex.Length != 6 || !uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var rgb)) return null;
        return new SKColor(0xFF000000 | rgb);
    }

    public static SKColor? NamedColor(string? name) => name switch
    {
        "yellow" => new SKColor(0xFFFFFF00), "green" => new SKColor(0xFF00FF00), "cyan" => new SKColor(0xFF00FFFF),
        "magenta" => new SKColor(0xFFFF00FF), "blue" => new SKColor(0xFF0000FF), "red" => new SKColor(0xFFFF0000),
        "darkBlue" => new SKColor(0xFF000080), "darkCyan" => new SKColor(0xFF008080), "darkGreen" => new SKColor(0xFF008000),
        "darkMagenta" => new SKColor(0xFF800080), "darkRed" => new SKColor(0xFF800000), "darkYellow" => new SKColor(0xFF808000),
        "darkGray" => new SKColor(0xFF808080), "lightGray" => new SKColor(0xFFC0C0C0), "black" => SKColors.Black,
        _ => null,
    };

    public static BorderSide Border(XElement? element)
    {
        if (element is null) return default;
        var kind = element.Val();
        if (kind is null or "nil" or "none") return new BorderSide(true, false, SKColors.Black, 0);
        var width = Math.Clamp((Number(element.Val("sz")) ?? 4) / 8f, 0.25f, 6f);
        return new BorderSide(true, true, Color(element.Val("color")) ?? SKColors.Black, width);
    }

    public static RunProps Run(XElement? rPr, Func<string, string?> themeFont)
    {
        var props = new RunProps();
        if (rPr is null) return props;
        props.Bold = Toggle(rPr, "b");
        props.Italic = Toggle(rPr, "i");
        props.Underline = Toggle(rPr, "u");
        props.Strike = Toggle(rPr, "strike");
        props.Caps = Toggle(rPr, "caps");
        props.Hidden = Toggle(rPr, "vanish");
        props.Size = Number(rPr.Element(W + "sz").Val()) / 2f;
        props.Color = rPr.Element(W + "color").Val() is { } color && color != "auto" ? color : null;
        props.Highlight = rPr.Element(W + "highlight").Val();
        props.VertAlign = rPr.Element(W + "vertAlign").Val();
        if (rPr.Element(W + "rFonts") is { } fonts)
            props.Font = fonts.Val("ascii") ?? fonts.Val("hAnsi")
                ?? ((fonts.Val("asciiTheme") ?? fonts.Val("hAnsiTheme")) is { } theme ? themeFont(theme) : null);
        return props;
    }

    public static ParaProps Para(XElement? pPr)
    {
        var props = new ParaProps();
        if (pPr is null) return props;
        props.Align = pPr.Element(W + "jc").Val();
        props.Shade = pPr.Element(W + "shd").Val("fill") is { } fill && fill != "auto" ? fill : null;
        props.PageBreakBefore = Toggle(pPr, "pageBreakBefore");
        props.KeepNext = Toggle(pPr, "keepNext");
        props.Contextual = Toggle(pPr, "contextualSpacing");
        props.OutlineLevel = (int?)Number(pPr.Element(W + "outlineLvl").Val());

        if (pPr.Element(W + "spacing") is { } spacing)
        {
            props.Before = Twips(spacing.Val("before"));
            props.After = Twips(spacing.Val("after"));
            props.Line = Number(spacing.Val("line"));
            props.LineRule = spacing.Val("lineRule") ?? "auto";
        }
        if (pPr.Element(W + "ind") is { } indent)
        {
            props.Left = Twips(indent.Val("left") ?? indent.Val("start"));
            props.Right = Twips(indent.Val("right") ?? indent.Val("end"));
            props.First = Twips(indent.Val("firstLine")) ?? -Twips(indent.Val("hanging"));
        }
        if (pPr.Element(W + "numPr") is { } numbering)
        {
            props.NumId = (int?)Number(numbering.Element(W + "numId").Val());
            props.Level = (int?)Number(numbering.Element(W + "ilvl").Val());
        }
        if (pPr.Element(W + "tabs") is { } tabs)
        {
            props.Tabs = [];
            foreach (var tab in tabs.Elements(W + "tab"))
                if (Twips(tab.Val("pos")) is { } position && tab.Val() != "clear")
                    props.Tabs.Add(new TabStop(position, tab.Val() ?? "left", tab.Val("leader") is "dot" or "middleDot"));
            props.Tabs.Sort((a, b) => a.Position.CompareTo(b.Position));
        }
        if (pPr.Element(W + "pBdr") is { } borders)
        {
            props.BorderTop = Border(borders.Element(W + "top"));
            props.BorderBottom = Border(borders.Element(W + "bottom"));
        }
        return props;
    }

    public static string FormatNumber(int value, string format) => format switch
    {
        "lowerLetter" => Letters(value).ToLowerInvariant(),
        "upperLetter" => Letters(value),
        "lowerRoman" => Roman(value).ToLowerInvariant(),
        "upperRoman" => Roman(value),
        "decimalZero" => value.ToString("00", CultureInfo.InvariantCulture),
        "none" => "",
        _ => value.ToString(CultureInfo.InvariantCulture),
    };

    private static string Letters(int value)
    {
        if (value <= 0) return "";
        // a … z, aa … zz, aaa …
        return new string((char)('A' + (value - 1) % 26), (value - 1) / 26 + 1);
    }

    private static string Roman(int value)
    {
        if (value is <= 0 or >= 4000) return value.ToString(CultureInfo.InvariantCulture);
        (int, string)[] parts = [(1000, "M"), (900, "CM"), (500, "D"), (400, "CD"), (100, "C"), (90, "XC"),
            (50, "L"), (40, "XL"), (10, "X"), (9, "IX"), (5, "V"), (4, "IV"), (1, "I")];
        var text = new System.Text.StringBuilder();
        foreach (var (amount, symbol) in parts)
            for (; value >= amount; value -= amount) text.Append(symbol);
        return text.ToString();
    }
}

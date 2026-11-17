using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Input.GestureRecognizers;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Dokumentenbetrachter.Documents;

namespace Dokumentenbetrachter.Controls;

public sealed class FormFieldEventArgs(FormField field) : EventArgs
{
    public FormField Field { get; } = field;
}

public enum SizingMode
{
    Free,
    FitWidth,
    FitPage,
}

/// <summary>
/// Continuous, scrollable page view (the counterpart of Evince's EvView).
///
/// The control does its own scrolling via <see cref="ILogicalScrollable"/> so that
/// zooming can change extent and offset in one step, and so that only the pages
/// in the viewport are ever rendered. Place it directly inside a ScrollViewer.
/// </summary>
public sealed partial class DocumentView : Control, ILogicalScrollable
{
    public const double MinZoom = 0.1;
    public const double MaxZoom = 8.0;

    private const double DipPerPoint = 96.0 / 72.0;
    private const double PageGap = 10;
    private const double PageMargin = 10;

    // Pages up to this many pixels are rendered whole; beyond that (high zoom)
    // only the visible part plus a PageMargin is rendered, to bound memory use.
    private const long MaxWholePagePixels = 12_000_000;

    public static readonly StyledProperty<IBrush?> BackgroundProperty =
        AvaloniaProperty.Register<DocumentView, IBrush?>(nameof(Background));

    public static readonly StyledProperty<IDocument?> DocumentProperty =
        AvaloniaProperty.Register<DocumentView, IDocument?>(nameof(Document));

    public static readonly StyledProperty<double> ZoomProperty =
        AvaloniaProperty.Register<DocumentView, double>(nameof(Zoom), 1.0, defaultBindingMode: BindingMode.TwoWay,
            coerce: (_, value) => double.IsFinite(value) ? Math.Clamp(value, MinZoom, MaxZoom) : 1.0);

    public static readonly StyledProperty<SizingMode> SizingModeProperty =
        AvaloniaProperty.Register<DocumentView, SizingMode>(nameof(SizingMode), defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<int> RotationProperty =
        AvaloniaProperty.Register<DocumentView, int>(nameof(Rotation));

    public static readonly StyledProperty<int> CurrentPageProperty =
        AvaloniaProperty.Register<DocumentView, int>(nameof(CurrentPage), defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<IReadOnlyList<SearchMatch>?> SearchMatchesProperty =
        AvaloniaProperty.Register<DocumentView, IReadOnlyList<SearchMatch>?>(nameof(SearchMatches));

    public static readonly StyledProperty<int> ActiveMatchProperty =
        AvaloniaProperty.Register<DocumentView, int>(nameof(ActiveMatch), -1);

    private static readonly IBrush s_background = new SolidColorBrush(Color.FromRgb(0x80, 0x80, 0x80));
    private static readonly IBrush s_pageShadow = new SolidColorBrush(Color.FromArgb(0x0B, 0, 0, 0));
    private static readonly IBrush s_matchBrush = new SolidColorBrush(Color.FromArgb(0x60, 0xFF, 0xE0, 0x00));
    private static readonly IBrush s_activeMatchBrush = new SolidColorBrush(Color.FromArgb(0x80, 0xFF, 0x80, 0x00));

    private sealed record Tile(WriteableBitmap? Bitmap, PixelSize FullSize, PixelRect Region, int Rotation, int ContentVersion);

    private readonly record struct RenderJob(int Page, PixelSize FullSize, PixelRect Region, int Rotation);

    private readonly Dictionary<int, Tile> _tiles = new();
    private readonly Dictionary<int, List<int>> _matchesByPage = new();

    private IDocument? _document;
    private PixelSize[] _pagePixels = [];
    private double[] _pageTops = [];
    private Size _maxPagePoints;
    private Size _extent;
    private Size _viewport;
    private Vector _offset;
    private double _scaling = 1;
    private bool _rendering;
    private bool _reportingCurrentPage;
    private Point? _zoomAnchor;
    private double _pinchStartZoom;
    private EventHandler? _scrollInvalidated;
    private readonly Dictionary<int, IReadOnlyList<FormField>> _formFields = new();
    private int _contentVersion;

    /// <summary>A fillable form field was clicked or tapped.</summary>
    public event EventHandler<FormFieldEventArgs>? FormFieldActivated;

    /// <summary>Scroll position, zoom or layout changed; anything positioned over a page is now misplaced.</summary>
    public event EventHandler? ViewChanged;

    public DocumentView()
    {
        Focusable = true;
        ClipToBounds = true;
        GestureRecognizers.Add(new PinchGestureRecognizer());
        AddHandler(PinchEvent, OnPinch);
        AddHandler(PinchEndedEvent, (_, _) => _pinchStartZoom = 0);
        AddHandler(TappedEvent, OnTapped);
        AddHandler(DoubleTappedEvent, OnDoubleTapped);
        AddHandler(HoldingEvent, OnHolding);
    }

    /// <summary>What shows around and between the pages.</summary>
    public IBrush? Background
    {
        get => GetValue(BackgroundProperty);
        set => SetValue(BackgroundProperty, value);
    }

    public IDocument? Document
    {
        get => GetValue(DocumentProperty);
        set => SetValue(DocumentProperty, value);
    }

    /// <summary>Zoom factor; 1.0 shows a point (1/72 inch) as 1/72 of 96 device-independent pixels.</summary>
    public double Zoom
    {
        get => GetValue(ZoomProperty);
        set => SetValue(ZoomProperty, value);
    }

    public SizingMode SizingMode
    {
        get => GetValue(SizingModeProperty);
        set => SetValue(SizingModeProperty, value);
    }

    /// <summary>View rotation in quarter turns clockwise (0..3).</summary>
    public int Rotation
    {
        get => GetValue(RotationProperty);
        set => SetValue(RotationProperty, value);
    }

    /// <summary>Zero-based index of the page that takes up most of the viewport. Setting it scrolls there.</summary>
    public int CurrentPage
    {
        get => GetValue(CurrentPageProperty);
        set => SetValue(CurrentPageProperty, value);
    }

    public IReadOnlyList<SearchMatch>? SearchMatches
    {
        get => GetValue(SearchMatchesProperty);
        set => SetValue(SearchMatchesProperty, value);
    }

    public int ActiveMatch
    {
        get => GetValue(ActiveMatchProperty);
        set => SetValue(ActiveMatchProperty, value);
    }

    private int PageCount => _pageTops.Length;

    private int ViewRotation => Rotation & 3;

    // ---------------------------------------------------------------- scrolling

    Size IScrollable.Extent => _extent;

    Size IScrollable.Viewport => _viewport;

    Vector IScrollable.Offset
    {
        get => _offset;
        set
        {
            var coerced = CoerceOffset(value);
            if (coerced != _offset)
            {
                _offset = coerced;
                OnViewChanged(notifyScrollViewer: coerced != value);
            }
        }
    }

    public bool CanHorizontallyScroll { get; set; } = true;

    public bool CanVerticallyScroll { get; set; } = true;

    bool ILogicalScrollable.IsLogicalScrollEnabled => true;

    Size ILogicalScrollable.ScrollSize => new(48, 48);

    Size ILogicalScrollable.PageScrollSize => new(_viewport.Width * 0.9, _viewport.Height * 0.9);

    event EventHandler? ILogicalScrollable.ScrollInvalidated
    {
        add => _scrollInvalidated += value;
        remove => _scrollInvalidated -= value;
    }

    bool ILogicalScrollable.BringIntoView(Control target, Rect targetRect) => false;

    Control? ILogicalScrollable.GetControlInDirection(NavigationDirection direction, Control? from) => null;

    void ILogicalScrollable.RaiseScrollInvalidated(EventArgs e) => _scrollInvalidated?.Invoke(this, e);

    private Vector CoerceOffset(Vector offset) => new(
        Math.Clamp(offset.X, 0, Math.Max(0, _extent.Width - _viewport.Width)),
        Math.Clamp(offset.Y, 0, Math.Max(0, _extent.Height - _viewport.Height)));

    private void ScrollTo(Vector offset)
    {
        _offset = CoerceOffset(offset);
        OnViewChanged(notifyScrollViewer: true);
    }

    /// <summary>Called whenever offset, extent or viewport changed.</summary>
    private void OnViewChanged(bool notifyScrollViewer)
    {
        ReportCurrentPage();
        InvalidateVisual();
        if (notifyScrollViewer) _scrollInvalidated?.Invoke(this, EventArgs.Empty);
        ViewChanged?.Invoke(this, EventArgs.Empty);
        RefreshSelectionRects();
        RenderMissingTiles();
    }

    /// <summary>
    /// Call after the document's content changed (a form field was filled in):
    /// pages are rendered again, the old image staying up until the new one is ready.
    /// </summary>
    public void InvalidateContent()
    {
        _contentVersion++;
        _formFields.Clear();
        RenderMissingTiles();
    }

    /// <summary>Where a form field currently is, in this control's coordinates.</summary>
    public Rect GetFieldBounds(FormField field) =>
        field.PageIndex < PageCount ? MatchRect(field.PageIndex, field.Bounds).Translate(-_offset) : default;

    /// <summary>
    /// Scrolls a page to the top of the view; with <paramref name="top"/> (0 = top edge of the
    /// page, 1 = bottom edge) that place on the page instead, as link targets specify it.
    /// </summary>
    public void ScrollToPage(int pageIndex, double? top = null)
    {
        if (PageCount == 0) return;
        pageIndex = Math.Clamp(pageIndex, 0, PageCount - 1);

        // The position is given for the upright page; in a rotated view it means something else, so go to the page start.
        var within = top is { } fraction && ViewRotation == 0
            ? Math.Clamp(fraction, 0, 1) * _pagePixels[pageIndex].Height / _scaling
            : 0;
        ScrollTo(new Vector(_offset.X, _pageTops[pageIndex] + within - PageMargin / 2));
    }

    // ------------------------------------------------------------------- layout

    protected override Size MeasureOverride(Size availableSize) => default;

    protected override Size ArrangeOverride(Size finalSize)
    {
        // The pixel density can still be unknown when the control is attached (Android reports
        // it only once the surface exists), so it is checked again on every layout pass.
        var scalingChanged = UpdateScaling();
        if (scalingChanged) Relayout();

        if (finalSize != _viewport || scalingChanged)
        {
            _viewport = finalSize;
            if (!ApplyFit())
            {
                _offset = CoerceOffset(_offset);
                OnViewChanged(notifyScrollViewer: true);
            }
        }
        return finalSize;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _topLevel = TopLevel.GetTopLevel(this);
        if (_topLevel is not null) _topLevel.ScalingChanged += OnScalingChanged;
        UpdateScaling();
        Relayout();
        OnViewChanged(notifyScrollViewer: true);
    }

    private TopLevel? _topLevel;

    /// <summary>Reads the device pixels per layout unit. Returns true if the value changed.</summary>
    private bool UpdateScaling()
    {
        var scaling = _topLevel?.RenderScaling ?? 1;
        if (scaling <= 0 || Math.Abs(scaling - _scaling) < 1e-6) return false;
        _scaling = scaling;
        return true;
    }

    // E.g. the window was moved to a monitor with a different scale factor.
    private void OnScalingChanged(object? sender, EventArgs e)
    {
        if (!UpdateScaling()) return;
        Relayout();
        if (!ApplyFit()) OnViewChanged(notifyScrollViewer: true);
    }

    private double Snap(double value) => Math.Round(value * _scaling) / _scaling;

    /// <summary>Recomputes page sizes and positions for the current zoom and rotation.</summary>
    private void Relayout()
    {
        var document = _document;
        var count = document?.PageCount ?? 0;
        if (_pageTops.Length != count)
        {
            _pagePixels = new PixelSize[count];
            _pageTops = new double[count];
        }

        var sideways = (ViewRotation & 1) != 0;
        var pixelsPerPoint = DipPerPoint * Zoom * _scaling;
        var gap = Snap(PageGap);
        double y = Snap(PageMargin), maxWidth = 0, maxWidthPoints = 0, maxHeightPoints = 0;

        for (var i = 0; i < count; i++)
        {
            var size = document!.GetPageSize(i);
            if (sideways) size = new Size(size.Height, size.Width);
            maxWidthPoints = Math.Max(maxWidthPoints, size.Width);
            maxHeightPoints = Math.Max(maxHeightPoints, size.Height);

            // Page sizes are whole device pixels so that rendered bitmaps map 1:1.
            var pixels = new PixelSize(
                Math.Max(1, (int)Math.Round(size.Width * pixelsPerPoint)),
                Math.Max(1, (int)Math.Round(size.Height * pixelsPerPoint)));
            _pagePixels[i] = pixels;
            _pageTops[i] = y;
            y += pixels.Height / _scaling + gap;
            maxWidth = Math.Max(maxWidth, pixels.Width / _scaling);
        }

        _maxPagePoints = new Size(maxWidthPoints, maxHeightPoints);
        _extent = count == 0 ? default : new Size(maxWidth + 2 * Snap(PageMargin), y - gap + Snap(PageMargin));
        _offset = CoerceOffset(_offset);
    }

    /// <summary>Bounds of a page in document coordinates (before subtracting the scroll offset).</summary>
    private Rect PageRect(int pageIndex)
    {
        var pixels = _pagePixels[pageIndex];
        var width = pixels.Width / _scaling;
        var contentWidth = Math.Max(_extent.Width, _viewport.Width);
        return new Rect(Snap((contentWidth - width) / 2), _pageTops[pageIndex], width, pixels.Height / _scaling);
    }

    /// <summary>Index of the last page starting at or above <paramref name="y"/>.</summary>
    private int PageAtY(double y)
    {
        var index = Array.BinarySearch(_pageTops, y);
        if (index < 0) index = ~index - 1;
        return Math.Clamp(index, 0, PageCount - 1);
    }

    private (int First, int Last) VisibleRange() =>
        (PageAtY(_offset.Y), PageAtY(_offset.Y + _viewport.Height));

    /// <summary>Applies the fit mode. Returns true if that changed the zoom (and thereby the layout).</summary>
    private bool ApplyFit()
    {
        var mode = SizingMode;
        if (mode == SizingMode.Free || PageCount == 0 || _viewport.Width <= 0 || _viewport.Height <= 0)
            return false;

        var zoom = (_viewport.Width - 2 * PageMargin) / (_maxPagePoints.Width * DipPerPoint);
        if (mode == SizingMode.FitPage)
            zoom = Math.Min(zoom, (_viewport.Height - 2 * PageMargin) / (_maxPagePoints.Height * DipPerPoint));
        zoom = Math.Clamp(zoom, MinZoom, MaxZoom);

        if (Math.Abs(zoom - Zoom) < 1e-6) return false;
        SetCurrentValue(ZoomProperty, zoom);
        return true;
    }

    private void SetZoomFromInput(double zoom, Point anchor)
    {
        SetCurrentValue(SizingModeProperty, SizingMode.Free);
        _zoomAnchor = anchor;
        SetCurrentValue(ZoomProperty, zoom);
        _zoomAnchor = null;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == DocumentProperty)
        {
            ClearTiles();
            _formFields.Clear();
            _linkAreas.Clear();
            Cursor = Cursor.Default;
            _document = Document;
            ClearSelection();
            _offset = default;
            Relayout();
            if (!ApplyFit()) OnViewChanged(notifyScrollViewer: true);
        }
        else if (change.Property == ZoomProperty)
        {
            // Keep the document point under the anchor (pointer, pinch centre,
            // or by default the top of the viewport) where it is.
            var anchor = _zoomAnchor ?? new Point(_viewport.Width / 2, 0);
            var page = -1;
            double fractionX = 0, fractionY = 0;
            if (PageCount > 0)
            {
                page = PageAtY(_offset.Y + anchor.Y);
                var rect = PageRect(page);
                fractionX = (_offset.X + anchor.X - rect.X) / rect.Width;
                fractionY = (_offset.Y + anchor.Y - rect.Y) / rect.Height;
            }

            Relayout();

            if (page >= 0)
            {
                var rect = PageRect(page);
                _offset = CoerceOffset(new Vector(
                    rect.X + fractionX * rect.Width - anchor.X,
                    rect.Y + fractionY * rect.Height - anchor.Y));
            }
            OnViewChanged(notifyScrollViewer: true);
        }
        else if (change.Property == RotationProperty)
        {
            var page = CurrentPage;
            Relayout();
            if (PageCount > 0)
                _offset = CoerceOffset(new Vector(0, _pageTops[Math.Clamp(page, 0, PageCount - 1)] - PageMargin / 2));
            if (!ApplyFit()) OnViewChanged(notifyScrollViewer: true);
        }
        else if (change.Property == SizingModeProperty)
        {
            ApplyFit();
        }
        else if (change.Property == CurrentPageProperty)
        {
            if (!_reportingCurrentPage) ScrollToPage(CurrentPage);
        }
        else if (change.Property == SearchMatchesProperty)
        {
            _matchesByPage.Clear();
            var matches = SearchMatches;
            for (var i = 0; i < (matches?.Count ?? 0); i++)
            {
                if (!_matchesByPage.TryGetValue(matches![i].PageIndex, out var list))
                    _matchesByPage[matches[i].PageIndex] = list = [];
                list.Add(i);
            }
            InvalidateVisual();
        }
        else if (change.Property == BackgroundProperty)
        {
            InvalidateVisual();
        }
        else if (change.Property == ActiveMatchProperty)
        {
            ScrollToActiveMatch();
            InvalidateVisual();
        }
    }

    private void ReportCurrentPage()
    {
        if (PageCount == 0 || _viewport.Height <= 0) return;

        // The current page is the one with the largest visible part.
        var (first, last) = VisibleRange();
        var best = first;
        double bestHeight = -1;
        for (var i = first; i <= last; i++)
        {
            var rect = PageRect(i);
            var visible = Math.Min(rect.Bottom, _offset.Y + _viewport.Height) - Math.Max(rect.Y, _offset.Y);
            if (visible > bestHeight + 0.5)
            {
                bestHeight = visible;
                best = i;
            }
        }

        if (best == CurrentPage) return;
        _reportingCurrentPage = true;
        try
        {
            SetCurrentValue(CurrentPageProperty, best);
        }
        finally
        {
            _reportingCurrentPage = false;
        }
    }

    private void ScrollToActiveMatch()
    {
        var matches = SearchMatches;
        var index = ActiveMatch;
        if (matches is null || index < 0 || index >= matches.Count) return;
        var match = matches[index];
        if (match.PageIndex >= PageCount || match.Rects.Count == 0) return;

        var rect = MatchRect(match.PageIndex, match.Rects[0]);
        var view = new Rect(_offset.X, _offset.Y, _viewport.Width, _viewport.Height);
        if (view.Contains(rect)) return;
        ScrollTo(new Vector(
            rect.X >= view.X && rect.Right <= view.Right ? _offset.X : rect.Center.X - _viewport.Width / 2,
            rect.Center.Y - _viewport.Height / 2));
    }

    // --------------------------------------------------------------- coordinates

    private static Point RotatePoint(Point p, int rotation) => rotation switch
    {
        1 => new Point(1 - p.Y, p.X),
        2 => new Point(1 - p.X, 1 - p.Y),
        3 => new Point(p.Y, 1 - p.X),
        _ => p,
    };

    /// <summary>Maps a normalized (unrotated page) rectangle to document coordinates.</summary>
    private Rect MatchRect(int pageIndex, Rect normalized)
    {
        var page = PageRect(pageIndex);
        var a = RotatePoint(normalized.TopLeft, ViewRotation);
        var b = RotatePoint(normalized.BottomRight, ViewRotation);
        return new Rect(
            new Point(page.X + a.X * page.Width, page.Y + a.Y * page.Height),
            new Point(page.X + b.X * page.Width, page.Y + b.Y * page.Height));
    }

    // ------------------------------------------------------------------- drawing

    public override void Render(DrawingContext context)
    {
        context.FillRectangle(Background ?? s_background, new Rect(Bounds.Size));
        if (PageCount == 0) return;

        var (first, last) = VisibleRange();
        var matches = SearchMatches;
        var activeMatch = ActiveMatch;
        var rotation = ViewRotation;

        using var _ = context.PushTransform(Matrix.CreateTranslation(-Snap(_offset.X), -Snap(_offset.Y)));
        for (var i = first; i <= last; i++)
        {
            var page = PageRect(i);

            // Soft drop shadow: a few translucent layers growing outwards.
            for (var layer = 3; layer >= 1; layer--)
                context.DrawRectangle(s_pageShadow, null, new RoundedRect(page.Inflate(layer * 0.8).Translate(new Vector(0, 1)), layer + 1));
            context.FillRectangle(Brushes.White, page);

            // A tile from an older zoom level is stretched into place until its replacement is ready.
            if (_tiles.TryGetValue(i, out var tile) && tile.Bitmap is not null && tile.Rotation == rotation)
            {
                var scaleX = page.Width / tile.FullSize.Width;
                var scaleY = page.Height / tile.FullSize.Height;
                context.DrawImage(tile.Bitmap, new Rect(
                    page.X + tile.Region.X * scaleX,
                    page.Y + tile.Region.Y * scaleY,
                    tile.Region.Width * scaleX,
                    tile.Region.Height * scaleY));
            }

            if (matches is not null && _matchesByPage.TryGetValue(i, out var onPage))
            {
                foreach (var index in onPage)
                {
                    if (index >= matches.Count) continue;
                    var brush = index == activeMatch ? s_activeMatchBrush : s_matchBrush;
                    foreach (var rect in matches[index].Rects)
                        context.FillRectangle(brush, MatchRect(i, rect));
                }
            }

            if (_selectionRects.TryGetValue(i, out var selected))
            {
                foreach (var rect in selected)
                    context.FillRectangle(s_selectionBrush, MatchRect(i, rect));
            }

        }

        DrawSelectionHandles(context);
    }

    // ----------------------------------------------------------------- rendering

    private void ClearTiles()
    {
        foreach (var tile in _tiles.Values) tile.Bitmap?.Dispose();
        _tiles.Clear();
    }

    /// <summary>Finds the most urgent page whose cached tile does not cover what is on screen.</summary>
    private RenderJob? NextRenderJob()
    {
        if (_document is null || PageCount == 0 || _viewport.Width <= 0 || _viewport.Height <= 0)
            return null;

        var (first, last) = VisibleRange();
        foreach (var key in _tiles.Keys.Where(k => k < first - 2 || k > last + 2).ToList())
        {
            _tiles[key].Bitmap?.Dispose();
            _tiles.Remove(key);
        }

        var rotation = ViewRotation;
        var view = new Rect(_offset.X, _offset.Y, _viewport.Width, _viewport.Height);

        // Visible pages first, then one page ahead and one behind.
        for (var n = first; n <= last + 2; n++)
        {
            var i = n <= last + 1 ? n : first - 1;
            if (i < 0 || i >= PageCount) continue;
            var visible = i >= first && i <= last;

            var full = _pagePixels[i];
            PixelRect needed, region;
            if ((long)full.Width * full.Height <= MaxWholePagePixels)
            {
                needed = region = new PixelRect(0, 0, full.Width, full.Height);
            }
            else
            {
                if (!visible) continue;
                var page = PageRect(i);
                var part = view.Intersect(page);
                if (part.Width <= 0 || part.Height <= 0) continue;

                var bounds = new PixelRect(0, 0, full.Width, full.Height);
                needed = PixelRect.FromRect(part.Translate(-page.TopLeft), _scaling).Intersect(bounds);
                var marginX = (int)(_viewport.Width * _scaling / 2);
                var marginY = (int)(_viewport.Height * _scaling / 2);
                region = new PixelRect(needed.X - marginX, needed.Y - marginY,
                    needed.Width + 2 * marginX, needed.Height + 2 * marginY).Intersect(bounds);
            }

            if (_tiles.TryGetValue(i, out var tile) && tile.FullSize == full && tile.Rotation == rotation &&
                tile.ContentVersion == _contentVersion &&
                tile.Region.X <= needed.X && tile.Region.Y <= needed.Y &&
                tile.Region.Right >= needed.Right && tile.Region.Bottom >= needed.Bottom)
                continue;

            return new RenderJob(i, full, region, rotation);
        }
        return null;
    }

    /// <summary>
    /// Renders outstanding tiles one at a time on a worker thread. The next job is
    /// chosen only when the previous one finished, so fast scrolling or zooming
    /// never queues up work for pages that are no longer on screen.
    /// </summary>
    private async void RenderMissingTiles()
    {
        if (_rendering) return;
        _rendering = true;
        try
        {
            while (NextRenderJob() is { } job)
            {
                var document = _document!;
                var version = _contentVersion;
                WriteableBitmap? bitmap = null;
                try
                {
                    bitmap = await Task.Run(() => document.RenderPage(job.Page, job.FullSize, job.Region, job.Rotation));
                }
                catch (Exception)
                {
                    // A page that fails to render stays blank; the empty tile below prevents retrying forever.
                }

                if (!ReferenceEquals(document, _document))
                {
                    bitmap?.Dispose();
                    continue;
                }

                if (_tiles.Remove(job.Page, out var old)) old.Bitmap?.Dispose();
                _tiles[job.Page] = new Tile(bitmap, job.FullSize, job.Region, job.Rotation, version);
                InvalidateVisual();
            }
        }
        finally
        {
            _rendering = false;
        }
    }

    // --------------------------------------------------------------------- input

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        Focus();
        BeginSelectionDrag(e);
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            SetZoomFromInput(Zoom * Math.Pow(1.1, e.Delta.Y), e.GetPosition(this));
            e.Handled = true;
            return;
        }
        base.OnPointerWheelChanged(e);
    }

    private void OnPinch(object? sender, PinchEventArgs e)
    {
        if (_pinchStartZoom <= 0) _pinchStartZoom = Zoom;
        SetZoomFromInput(_pinchStartZoom * e.Scale, e.ScaleOrigin);
        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || e.KeyModifiers != KeyModifiers.None || PageCount == 0) return;

        const double line = 48;
        var page = _viewport.Height * 0.9;
        Vector? target = e.Key switch
        {
            Key.Down => _offset + new Vector(0, line),
            Key.Up => _offset - new Vector(0, line),
            Key.Right => _offset + new Vector(line, 0),
            Key.Left => _offset - new Vector(line, 0),
            Key.PageDown or Key.Space => _offset + new Vector(0, page),
            Key.PageUp or Key.Back => _offset - new Vector(0, page),
            Key.Home => new Vector(_offset.X, 0),
            Key.End => new Vector(_offset.X, double.MaxValue),
            _ => null,
        };
        if (target is null) return;
        ScrollTo(target.Value);
        e.Handled = true;
    }

    // Where the links are, per page, for the hand cursor. Loaded the first time the mouse is over a page.
    private readonly Dictionary<int, IReadOnlyList<Rect>> _linkAreas = new();
    private readonly HashSet<int> _linkAreasLoading = new();
    private static readonly Cursor s_linkCursor = new(StandardCursorType.Hand);

    /// <summary>Shows the hand cursor while the mouse is over a link.</summary>
    private async void UpdateHoverCursor(PointerEventArgs e)
    {
        if (e.Pointer.Type == PointerType.Touch || _document is not { } document || PageCount == 0) return;

        var point = e.GetPosition(this) + _offset;
        var pageIndex = PageAtY(point.Y);
        var page = PageRect(pageIndex);
        var overLink = false;
        if (page.Contains(point))
        {
            if (_linkAreas.TryGetValue(pageIndex, out var areas))
            {
                var normalized = RotatePoint(
                    new Point((point.X - page.X) / page.Width, (point.Y - page.Y) / page.Height),
                    (4 - ViewRotation) & 3);
                foreach (var area in areas)
                    overLink |= area.Contains(normalized);
            }
            else if (_linkAreasLoading.Add(pageIndex))
            {
                try
                {
                    var loaded = await Task.Run(() => document.GetLinkAreas(pageIndex));
                    if (ReferenceEquals(document, _document)) _linkAreas[pageIndex] = loaded;
                }
                catch (Exception)
                {
                    // Without the areas there is no hand cursor; the links themselves still work.
                }
                finally
                {
                    _linkAreasLoading.Remove(pageIndex);
                }
                return; // the next mouse move picks the result up
            }
        }
        Cursor = overLink ? s_linkCursor : Cursor.Default;
    }

    private async void OnTapped(object? sender, TappedEventArgs e)
    {
        var document = _document;
        if (document is null || PageCount == 0) return;

        // A mouse click already cleared the selection when the button went down; a tap does it here
        // (unless the "tap" was a selection handle being touched without moving it).
        if (_suppressNextTap)
        {
            _suppressNextTap = false;
            return;
        }
        if (e.Pointer.Type == PointerType.Touch) ClearSelection();

        var point = e.GetPosition(this) + _offset;
        var pageIndex = PageAtY(point.Y);
        var page = PageRect(pageIndex);
        if (!page.Contains(point)) return;

        var normalized = RotatePoint(
            new Point((point.X - page.X) / page.Width, (point.Y - page.Y) / page.Height),
            (4 - ViewRotation) & 3);

        DocumentLink? link;
        try
        {
            // Form fields take precedence over links underneath them.
            if (!_formFields.TryGetValue(pageIndex, out var fields))
            {
                var version = _contentVersion;
                fields = await Task.Run(() => document.GetFormFields(pageIndex));
                if (!ReferenceEquals(document, _document)) return;
                if (version == _contentVersion) _formFields[pageIndex] = fields;
            }
            if (fields.FirstOrDefault(f => f.Bounds.Contains(normalized)) is { } field)
            {
                FormFieldActivated?.Invoke(this, new FormFieldEventArgs(field));
                return;
            }

            link = await Task.Run(() => document.GetLinkAt(pageIndex, normalized));
        }
        catch (Exception)
        {
            return;
        }
        if (link is null || !ReferenceEquals(document, _document)) return;

        if (link.Uri is null)
        {
            ScrollToPage(link.PageIndex, link.Top);
        }
        else if (Uri.TryCreate(link.Uri, UriKind.Absolute, out var uri) &&
                 (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeMailto) &&
                 TopLevel.GetTopLevel(this) is { } topLevel)
        {
            // Only web and mail links: a document must not be able to launch local files or other handlers.
            await topLevel.Launcher.LaunchUriAsync(uri);
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (_topLevel is not null) _topLevel.ScalingChanged -= OnScalingChanged;
        _topLevel = null;
        ClearTiles();
    }
}

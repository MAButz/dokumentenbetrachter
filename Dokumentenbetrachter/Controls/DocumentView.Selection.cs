using System;
using System.Collections.Generic;
using System.Text;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Dokumentenbetrachter.Documents;

namespace Dokumentenbetrachter.Controls;

// Text selection.
//   Mouse: drag to select, double-click for a word, Shift+click to extend.
//   Touch: long press selects a word and shows a handle at each end of the selection;
//          dragging a handle moves that end. A tap clears. (Dragging a finger elsewhere
//          scrolls, so it cannot select.)
public sealed partial class DocumentView
{
    /// <summary>A character on a page. <see cref="int.MaxValue"/> as index stands for "end of the page".</summary>
    private readonly record struct TextPosition(int Page, int Index) : IComparable<TextPosition>
    {
        public int CompareTo(TextPosition other) =>
            Page != other.Page ? Page.CompareTo(other.Page) : Index.CompareTo(other.Index);
    }

    private static readonly IBrush s_selectionBrush = new SolidColorBrush(Color.FromArgb(0x60, 0x33, 0x99, 0xFF));

    // The selection runs from the anchor (where it was started) to the focus (where the pointer is), inclusive.
    private TextPosition? _selectionAnchor;
    private TextPosition? _selectionFocus;

    // Highlight boxes of the selection, only for the pages currently on screen.
    private Dictionary<int, IReadOnlyList<Rect>> _selectionRects = new();
    private bool _selectionRectsRunning;
    private bool _selectionRectsDirty;

    // Dragging produces points faster than they can be resolved to characters; only the latest one matters.
    private Point? _pendingSelectionPoint;
    private bool _selectionHitTestRunning;
    private bool _selectionDragging;
    private int _selectionGesture;

    // Touch selections get drag handles. While one is dragged, the finger rests on the handle
    // below the line, so the point that picks the character is offset from the finger by this much.
    private const double HandleRadius = 10;
    private const double HandleTouchRadius = 28;
    private static readonly IBrush s_handleBrush = new SolidColorBrush(Color.FromRgb(0x1A, 0x73, 0xE8));
    private bool _touchSelection;
    private bool _handleDragging;
    private bool _suppressNextTap;
    private Vector _handleDragOffset;

    /// <summary>Raised when a selection appears, changes or goes away.</summary>
    public event EventHandler? SelectionChanged;

    public bool HasSelection => _selectionAnchor is not null && _selectionFocus is not null;

    /// <summary>True while there is a selection that was made by touch (the UI then offers a copy button).</summary>
    public bool HasTouchSelection => _touchSelection && HasSelection;

    public void ClearSelection()
    {
        _selectionGesture++;
        _pendingSelectionPoint = null;
        var hadSelection = HasSelection;
        _selectionAnchor = _selectionFocus = null;
        if (_selectionRects.Count > 0)
        {
            _selectionRects = new();
            InvalidateVisual();
        }
        if (hadSelection) SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SelectAll()
    {
        if (PageCount == 0) return;
        _selectionGesture++;
        _selectionAnchor = new TextPosition(0, 0);
        _selectionFocus = new TextPosition(PageCount - 1, int.MaxValue);
        SelectionChanged?.Invoke(this, EventArgs.Empty);
        RefreshSelectionRects();
    }

    /// <summary>Puts the selected text on the clipboard. Returns false if nothing is selected.</summary>
    public async Task<bool> CopySelectionAsync()
    {
        if (_document is not { } document || OrderedSelection() is not var (start, end)) return false;
        if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return false;

        var text = await Task.Run(() =>
        {
            var builder = new StringBuilder();
            for (var page = start.Page; page <= end.Page; page++)
            {
                var (from, count) = PageRange(page, start, end);
                var part = document.GetText(page, from, count);
                if (builder.Length > 0 && part.Length > 0) builder.AppendLine();
                builder.Append(part);
            }
            return builder.ToString();
        });
        if (text.Length == 0) return false;

        await clipboard.SetTextAsync(text);
        return true;
    }

    private (TextPosition Start, TextPosition End)? OrderedSelection()
    {
        if (_selectionAnchor is not { } anchor || _selectionFocus is not { } focus) return null;
        return anchor.CompareTo(focus) <= 0 ? (anchor, focus) : (focus, anchor);
    }

    /// <summary>The part of a selection that lies on one page, as (first character, count); count -1 = to the end.</summary>
    private static (int Start, int Count) PageRange(int page, TextPosition start, TextPosition end)
    {
        var from = page == start.Page ? start.Index : 0;
        var count = page == end.Page && end.Index != int.MaxValue ? end.Index - from + 1 : -1;
        return (from, count);
    }

    /// <summary>Brings the highlight boxes of the visible pages up to date with the selection.</summary>
    private async void RefreshSelectionRects()
    {
        if (_selectionRectsRunning)
        {
            _selectionRectsDirty = true;
            return;
        }

        _selectionRectsRunning = true;
        try
        {
            do
            {
                _selectionRectsDirty = false;
                var document = _document;
                if (document is null || PageCount == 0 || OrderedSelection() is not var (start, end))
                {
                    if (_selectionRects.Count > 0)
                    {
                        _selectionRects = new();
                        InvalidateVisual();
                    }
                    continue;
                }

                var (firstVisible, lastVisible) = VisibleRange();
                int first = Math.Max(firstVisible, start.Page), last = Math.Min(lastVisible, end.Page);
                var rects = await Task.Run(() =>
                {
                    var result = new Dictionary<int, IReadOnlyList<Rect>>();
                    for (var page = first; page <= last; page++)
                    {
                        var (from, count) = PageRange(page, start, end);
                        result[page] = document.GetTextRects(page, from, count);
                    }
                    return result;
                });

                if (!ReferenceEquals(document, _document)) continue;
                _selectionRects = rects;
                InvalidateVisual();
            } while (_selectionRectsDirty);
        }
        catch (Exception)
        {
            // Without boxes the selection is merely not drawn; copying still works.
        }
        finally
        {
            _selectionRectsRunning = false;
        }
    }

    /// <summary>Maps a point of this control to the page under (or nearest to) it and a normalized position on that page.</summary>
    private (int Page, Point Normalized) PagePointAt(Point viewPoint)
    {
        var point = viewPoint + _offset;
        var pageIndex = PageAtY(point.Y);
        var page = PageRect(pageIndex);
        var normalized = new Point(
            Math.Clamp((point.X - page.X) / page.Width, 0, 1),
            Math.Clamp((point.Y - page.Y) / page.Height, 0, 1));
        return (pageIndex, RotatePoint(normalized, (4 - ViewRotation) & 3));
    }

    // -------------------------------------------------------------------- mouse

    private void BeginSelectionDrag(PointerPressedEventArgs e)
    {
        var point = e.GetCurrentPoint(this);
        if (PageCount == 0) return;
        if (e.Pointer.Type == PointerType.Touch)
        {
            BeginHandleDrag(e, point.Position);
            return;
        }
        if (!point.Properties.IsLeftButtonPressed) return;

        // Shift+click extends the existing selection; a plain press starts a new one.
        if (!e.KeyModifiers.HasFlag(KeyModifiers.Shift) || _selectionAnchor is null) ClearSelection();
        _touchSelection = false;
        _selectionDragging = true;
        e.Pointer.Capture(this);
        ExtendSelectionTo(point.Position);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (!_selectionDragging)
        {
            UpdateHoverCursor(e);
            return;
        }

        var position = e.GetPosition(this);
        if (_handleDragging)
        {
            // A finger cannot leave the screen, so scrolling starts in a band along the top and bottom edge.
            const double band = 56;
            var push = position.Y < band ? position.Y - band : Math.Max(0, position.Y - (_viewport.Height - band));
            if (push != 0) ScrollTo(_offset + new Vector(0, push * 0.3));
            ExtendSelectionTo(position + _handleDragOffset);
            e.Handled = true;
            return;
        }

        // Dragging past the top or bottom edge scrolls, so a selection can span more than one screen.
        var overshoot = position.Y < 0 ? position.Y : Math.Max(0, position.Y - _viewport.Height);
        if (overshoot != 0) ScrollTo(_offset + new Vector(0, overshoot));

        ExtendSelectionTo(position);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (!_selectionDragging) return;
        _selectionDragging = false;
        if (_handleDragging) e.Handled = true;
        _handleDragging = false;
        e.Pointer.Capture(null);
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        _selectionDragging = false;
        _handleDragging = false;
    }

    // ------------------------------------------------------------ touch handles

    /// <summary>
    /// The two handle positions in document coordinates: the bottom corner of the first and of
    /// the last selected character, with the height of that line. Null where that end is off screen.
    /// </summary>
    private ((Point Point, double LineHeight)? Start, (Point Point, double LineHeight)? End) HandleAnchors()
    {
        if (!_touchSelection || OrderedSelection() is not var (start, end)) return (null, null);

        (Point, double)? first = null, last = null;
        if (_selectionRects.TryGetValue(start.Page, out var startRects) && startRects.Count > 0)
        {
            var rect = MatchRect(start.Page, startRects[0]);
            first = (rect.BottomLeft, rect.Height);
        }
        if (_selectionRects.TryGetValue(end.Page, out var endRects) && endRects.Count > 0)
        {
            var rect = MatchRect(end.Page, endRects[^1]);
            last = (rect.BottomRight, rect.Height);
        }
        return (first, last);
    }

    private void DrawSelectionHandles(DrawingContext context)
    {
        var (start, end) = HandleAnchors();
        foreach (var handle in new[] { start, end })
        {
            if (handle is not var (point, _)) continue;
            context.DrawLine(new Pen(s_handleBrush, 2), point, point + new Vector(0, HandleRadius));
            context.DrawEllipse(s_handleBrush, null, point + new Vector(0, HandleRadius * 1.8), HandleRadius, HandleRadius);
        }
    }

    private void BeginHandleDrag(PointerPressedEventArgs e, Point position)
    {
        if (OrderedSelection() is not var (start, end)) return;

        var (startHandle, endHandle) = HandleAnchors();
        var finger = position + _offset;
        double Distance((Point Point, double LineHeight)? handle) => handle is var (point, _)
            ? ((Vector)(point + new Vector(0, HandleRadius * 1.8) - finger)).Length
            : double.MaxValue;

        double toStart = Distance(startHandle), toEnd = Distance(endHandle);
        if (Math.Min(toStart, toEnd) > HandleTouchRadius) return;
        var movesStart = toStart < toEnd;
        var (anchorPoint, lineHeight) = (movesStart ? startHandle : endHandle)!.Value;

        // The dragged end becomes the focus, the other end stays put as the anchor.
        _selectionGesture++;
        _pendingSelectionPoint = null;
        _selectionAnchor = movesStart ? end : start;
        _selectionFocus = movesStart ? start : end;

        // Aim at the middle of the text line the handle hangs from, just inside the selection.
        var target = anchorPoint + new Vector(movesStart ? 1 : -1, -lineHeight / 2);
        _handleDragOffset = target - finger;
        _handleDragging = true;
        _selectionDragging = true;
        _suppressNextTap = true;

        // Keep the surrounding ScrollViewer from treating this drag as a scroll gesture.
        e.PreventGestureRecognition();
        e.Handled = true;
        e.Pointer.Capture(this);
    }

    /// <summary>Moves the selection's end to the character at a point; the first hit of a gesture becomes its start.</summary>
    private async void ExtendSelectionTo(Point viewPoint)
    {
        _pendingSelectionPoint = viewPoint;
        if (_selectionHitTestRunning) return;

        _selectionHitTestRunning = true;
        try
        {
            while (_pendingSelectionPoint is { } point && _document is { } document && PageCount > 0)
            {
                _pendingSelectionPoint = null;
                var gesture = _selectionGesture;
                var (page, normalized) = PagePointAt(point);
                var index = await Task.Run(() => document.GetCharIndexAt(page, normalized));

                // Dropped if the document changed or another gesture (double-click, clear, ...) took over meanwhile.
                if (index < 0 || gesture != _selectionGesture || !ReferenceEquals(document, _document)) continue;

                var position = new TextPosition(page, index);
                if (_selectionAnchor is null)
                {
                    _selectionAnchor = position;
                }
                else if (_selectionFocus != position && (_selectionFocus is not null || position != _selectionAnchor))
                {
                    _selectionFocus = position;
                    SelectionChanged?.Invoke(this, EventArgs.Empty);
                    RefreshSelectionRects();
                }
            }
        }
        catch (Exception)
        {
            // A page whose text cannot be read simply cannot be selected.
        }
        finally
        {
            _selectionHitTestRunning = false;
        }
    }

    // ------------------------------------------------- double-click and long press

    private void OnDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (e.Pointer.Type != PointerType.Touch) SelectWordAt(e.GetPosition(this), touch: false);
    }

    private void OnHolding(object? sender, HoldingRoutedEventArgs e)
    {
        if (e.HoldingState == HoldingState.Started && e.PointerType == PointerType.Touch && !_handleDragging)
            SelectWordAt(e.Position, touch: true);
    }

    private async void SelectWordAt(Point viewPoint, bool touch)
    {
        if (_document is not { } document || PageCount == 0) return;

        var gesture = ++_selectionGesture;
        _pendingSelectionPoint = null;
        _selectionDragging = false;
        var (page, normalized) = PagePointAt(viewPoint);
        try
        {
            var (start, length) = await Task.Run(() =>
            {
                var index = document.GetCharIndexAt(page, normalized);
                return index < 0 ? (-1, 0) : document.GetWordAt(page, index);
            });
            if (length <= 0 || gesture != _selectionGesture || !ReferenceEquals(document, _document)) return;

            var wordStart = new TextPosition(page, start);
            var wordEnd = new TextPosition(page, start + length - 1);
            _touchSelection = touch;
            _selectionAnchor = wordStart;
            _selectionFocus = wordEnd;
            SelectionChanged?.Invoke(this, EventArgs.Empty);
            RefreshSelectionRects();
        }
        catch (Exception)
        {
            // See ExtendSelectionTo.
        }
    }
}

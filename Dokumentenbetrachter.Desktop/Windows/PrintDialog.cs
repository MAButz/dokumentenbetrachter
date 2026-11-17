using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Dokumentenbetrachter.Documents;

namespace Dokumentenbetrachter.Desktop.Windows;

/// <summary>What the user chose in the print dialog. The caller disposes the printer.</summary>
internal sealed record PrintRequest(Printer Printer, IReadOnlyList<int> Pages, int Copies);

/// <summary>
/// Print dialog with a page preview. The app brings its own because the Windows 11
/// system dialog cannot show a preview for classic desktop apps.
/// </summary>
internal sealed class PrintDialog : Window
{
    // The preview shows the sheet at this many pixels per inch of paper.
    private const double PreviewDpi = 110;

    private readonly IDocument _document;
    private readonly ComboBox _printers = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly RadioButton _allPages = new() { Content = "Alle Seiten", IsChecked = true, GroupName = "range" };
    private readonly RadioButton _somePages = new() { Content = "Seiten:", GroupName = "range" };
    private readonly TextBox _range = new() { PlaceholderText = "z. B. 1-3, 5" };
    private readonly NumericUpDown _copies = new() { Minimum = 1, Maximum = 999, Value = 1, Increment = 1, FormatString = "0" };
    private readonly TextBlock _message = new() { Foreground = Brushes.IndianRed, TextWrapping = TextWrapping.Wrap };
    private readonly Button _print = new() { Content = "Drucken", IsDefault = true, Classes = { "accent" } };
    private readonly TextBlock _previewLabel = new() { VerticalAlignment = VerticalAlignment.Center, MinWidth = 110, TextAlignment = TextAlignment.Center };
    private readonly Canvas _sheet = new() { Background = Brushes.White };
    private readonly Image _pageImage = new() { Stretch = Stretch.Fill };

    private Printer? _printer;
    private IReadOnlyList<int> _pages = [];
    private int _previewIndex;
    private int _previewGeneration;

    public PrintDialog(IDocument document, string documentName)
    {
        _document = document;
        Title = $"Drucken – {documentName}";
        Width = 860;
        Height = 620;
        MinWidth = 640;
        MinHeight = 420;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;

        var properties = new Button { Content = "Druckereinstellungen …", HorizontalAlignment = HorizontalAlignment.Stretch };
        var cancel = new Button { Content = "Abbrechen", IsCancel = true };
        var previous = new Button { Content = "◀" };
        var next = new Button { Content = "▶" };

        var settings = new StackPanel
        {
            Spacing = 8,
            Margin = new Thickness(16),
            Width = 250,
            Children =
            {
                new TextBlock { Text = "Drucker", FontWeight = FontWeight.SemiBold },
                _printers,
                properties,
                new TextBlock { Text = "Seiten", FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 12, 0, 0) },
                _allPages,
                _somePages,
                _range,
                new TextBlock { Text = "Kopien", FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 12, 0, 0) },
                _copies,
                _message,
            },
        };

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Margin = new Thickness(16),
            HorizontalAlignment = HorizontalAlignment.Right,
            Children = { cancel, _print },
        };

        _sheet.Children.Add(_pageImage);
        var preview = new Viewbox
        {
            Margin = new Thickness(24, 24, 24, 8),
            Child = new Border
            {
                BoxShadow = BoxShadows.Parse("0 2 10 0 #60000000"),
                Child = _sheet,
            },
        };
        var navigation = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 12),
            Spacing = 8,
            Children = { previous, _previewLabel, next },
        };
        var previewPanel = new Grid { RowDefinitions = new RowDefinitions("*,Auto"), Background = new SolidColorBrush(Color.FromRgb(0x80, 0x80, 0x80)) };
        previewPanel.Children.Add(preview);
        Grid.SetRow(navigation, 1);
        previewPanel.Children.Add(navigation);

        var left = new Grid { RowDefinitions = new RowDefinitions("*,Auto") };
        left.Children.Add(new ScrollViewer { Content = settings });
        Grid.SetRow(buttons, 1);
        left.Children.Add(buttons);

        var root = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        root.Children.Add(left);
        Grid.SetColumn(previewPanel, 1);
        root.Children.Add(previewPanel);
        Content = root;

        _printers.ItemsSource = Printer.GetNames();
        _printers.SelectionChanged += (_, _) => SelectPrinter(_printers.SelectedItem as string);
        properties.Click += (_, _) => ShowPrinterProperties();
        _allPages.IsCheckedChanged += (_, _) => UpdatePages();
        _range.TextChanged += (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(_range.Text)) _somePages.IsChecked = true;
            UpdatePages();
        };
        previous.Click += (_, _) => ShowPreview(_previewIndex - 1);
        next.Click += (_, _) => ShowPreview(_previewIndex + 1);
        cancel.Click += (_, _) => Close(null);
        _print.Click += (_, _) => Confirm();

        var names = (IReadOnlyList<string>)_printers.ItemsSource;
        var preferred = Printer.GetDefaultName();
        _printers.SelectedItem = preferred is not null && names.Contains(preferred) ? preferred : names.FirstOrDefault();
        if (names.Count == 0) _message.Text = "Es ist kein Drucker eingerichtet.";
        UpdatePages();
    }

    private void SelectPrinter(string? name)
    {
        _printer?.Dispose();
        _printer = null;
        _message.Text = "";
        if (name is not null)
        {
            try
            {
                _printer = Printer.Open(name);
            }
            catch (Exception ex)
            {
                _message.Text = ex.Message;
            }
        }
        UpdatePages();
    }

    private void ShowPrinterProperties()
    {
        if (_printer is null) return;
        try
        {
            // Paper size or orientation may have changed, so lay out the preview again.
            if (_printer.ShowProperties(TryGetPlatformHandle()?.Handle ?? 0)) ShowPreview(_previewIndex);
        }
        catch (Exception ex)
        {
            _message.Text = ex.Message;
        }
    }

    private void UpdatePages()
    {
        var pages = _allPages.IsChecked == true
            ? Enumerable.Range(0, _document.PageCount).ToList()
            : ParseRange(_range.Text, _document.PageCount);

        _pages = pages ?? [];
        if (_printer is not null)
            _message.Text = pages is null ? $"Ungültiger Seitenbereich (1 bis {_document.PageCount})." : "";
        _print.IsEnabled = _printer is not null && _pages.Count > 0;
        ShowPreview(_previewIndex);
    }

    /// <summary>Parses "1-3, 5" into zero-based page indices; null if the text is not a valid range.</summary>
    private static List<int>? ParseRange(string? text, int pageCount)
    {
        var pages = new List<int>();
        foreach (var part in (text ?? "").Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var bounds = part.Split('-', StringSplitOptions.TrimEntries);
            if (bounds.Length is < 1 or > 2 ||
                !int.TryParse(bounds[0], out var first) ||
                !int.TryParse(bounds[^1], out var last) ||
                first < 1 || last < first || last > pageCount)
                return null;
            pages.AddRange(Enumerable.Range(first - 1, last - first + 1));
        }
        return pages.Count > 0 ? pages : null;
    }

    private async void ShowPreview(int index)
    {
        var generation = ++_previewGeneration;
        if (_printer is null || _pages.Count == 0)
        {
            _pageImage.Source = null;
            _previewLabel.Text = "";
            return;
        }

        _previewIndex = Math.Clamp(index, 0, _pages.Count - 1);
        _previewLabel.Text = $"Blatt {_previewIndex + 1} von {_pages.Count}";
        var pageIndex = _pages[_previewIndex];

        try
        {
            // The same placement the print job uses, scaled from printer pixels to preview pixels.
            var paper = _printer.GetPaper();
            var (rotation, target) = Printer.Place(_document.GetPageSize(pageIndex), paper);
            double scaleX = PreviewDpi / paper.DpiX, scaleY = PreviewDpi / paper.DpiY;

            _sheet.Width = paper.Width * scaleX;
            _sheet.Height = paper.Height * scaleY;
            Canvas.SetLeft(_pageImage, target.X * scaleX);
            Canvas.SetTop(_pageImage, target.Y * scaleY);
            _pageImage.Width = target.Width * scaleX;
            _pageImage.Height = target.Height * scaleY;

            var pixels = new PixelSize(Math.Max(1, (int)(_pageImage.Width * 1.5)), Math.Max(1, (int)(_pageImage.Height * 1.5)));
            var document = _document;
            var bitmap = await Task.Run(() => document.RenderPage(pageIndex, pixels, new PixelRect(pixels), rotation, forPrint: true));
            if (generation != _previewGeneration)
            {
                bitmap?.Dispose();
                return;
            }
            (_pageImage.Source as Bitmap)?.Dispose();
            _pageImage.Source = bitmap;
        }
        catch (Exception ex)
        {
            if (generation == _previewGeneration) _message.Text = ex.Message;
        }
    }

    private void Confirm()
    {
        if (_printer is null || _pages.Count == 0) return;
        var request = new PrintRequest(_printer, _pages, (int)(_copies.Value ?? 1));
        _printer = null; // ownership moves to the caller
        Close(request);
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        _previewGeneration++;
        _printer?.Dispose();
        _printer = null;
    }
}

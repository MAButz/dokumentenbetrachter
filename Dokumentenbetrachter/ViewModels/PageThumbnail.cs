using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using Dokumentenbetrachter.Documents;

namespace Dokumentenbetrachter.ViewModels;

/// <summary>Sidebar thumbnail of one page; rendered the first time it is shown.</summary>
public sealed class PageThumbnail : ObservableObject
{
    public const double MaxWidth = 128;
    public const double MaxHeight = 180;
    private const double PixelsPerDip = 2.5; // enough for phone screens; thumbnails are small

    private readonly IDocument _document;
    private Bitmap? _image;
    private bool _requested;

    public PageThumbnail(IDocument document, int index)
    {
        _document = document;
        Index = index;

        var size = document.GetPageSize(index);
        var scale = Math.Min(MaxWidth / size.Width, MaxHeight / size.Height);
        Width = Math.Max(1, Math.Round(size.Width * scale));
        Height = Math.Max(1, Math.Round(size.Height * scale));
    }

    public int Index { get; }

    public string Label => (Index + 1).ToString();

    public double Width { get; }

    public double Height { get; }

    public Bitmap? Image
    {
        get
        {
            if (!_requested)
            {
                _requested = true;
                _ = LoadAsync();
            }
            return _image;
        }
    }

    private async Task LoadAsync()
    {
        var pixels = new PixelSize((int)(Width * PixelsPerDip), (int)(Height * PixelsPerDip));
        try
        {
            _image = await Task.Run(() => _document.RenderPage(Index, pixels, new PixelRect(pixels), 0));
        }
        catch (Exception)
        {
            return; // the thumbnail stays empty
        }
        OnPropertyChanged(nameof(Image));
    }
}

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Avalonia;
using Dokumentenbetrachter.Documents;

namespace Dokumentenbetrachter.Desktop.Windows;

/// <summary>The sheet of a printer in device pixels: full paper, and the area the printer can reach.</summary>
internal readonly record struct Paper(
    int DpiX, int DpiY,
    int Width, int Height,
    int PrintableLeft, int PrintableTop, int PrintableWidth, int PrintableHeight);

/// <summary>Where a page goes on the sheet (device pixels from the paper's top left) and how it is turned.</summary>
internal readonly record struct PagePlacement(int Rotation, PixelRect Target);

/// <summary>A printer together with its settings (paper, tray, duplex, ... in the driver's DEVMODE).</summary>
internal sealed unsafe partial class Printer : IDisposable
{
    private void* _devMode;

    private Printer(string name, void* devMode)
    {
        Name = name;
        _devMode = devMode;
    }

    public string Name { get; }

    public static IReadOnlyList<string> GetNames()
    {
        const uint local = 2, connections = 4;
        EnumPrintersW(local | connections, null, 4, null, 0, out var needed, out _);
        if (needed == 0) return [];

        var buffer = NativeMemory.Alloc(needed);
        try
        {
            if (!EnumPrintersW(local | connections, null, 4, buffer, needed, out _, out var count)) return [];
            var names = new List<string>((int)count);
            var info = (PRINTER_INFO_4W*)buffer;
            for (var i = 0; i < count; i++)
                names.Add(new string(info[i].pPrinterName));
            names.Sort(StringComparer.CurrentCultureIgnoreCase);
            return names;
        }
        finally
        {
            NativeMemory.Free(buffer);
        }
    }

    public static string? GetDefaultName()
    {
        uint length = 0;
        GetDefaultPrinterW(null, ref length);
        if (length == 0) return null;
        var buffer = new char[length];
        fixed (char* p = buffer)
            return GetDefaultPrinterW(p, ref length) ? new string(p) : null;
    }

    /// <summary>Opens a printer with its default settings.</summary>
    public static Printer Open(string name)
    {
        if (!OpenPrinterW(name, out var handle, 0)) throw new Win32Exception(Marshal.GetLastPInvokeError());
        try
        {
            var size = DocumentPropertiesW(0, handle, name, null, null, 0);
            if (size <= 0) throw new InvalidOperationException($"Die Einstellungen von „{name}“ konnten nicht gelesen werden.");
            var devMode = NativeMemory.AllocZeroed((nuint)size);
            if (DocumentPropertiesW(0, handle, name, devMode, null, DM_OUT_BUFFER) != IDOK)
            {
                NativeMemory.Free(devMode);
                throw new InvalidOperationException($"Die Einstellungen von „{name}“ konnten nicht gelesen werden.");
            }
            return new Printer(name, devMode);
        }
        finally
        {
            ClosePrinter(handle);
        }
    }

    /// <summary>Shows the driver's own settings dialog. Returns true if the user confirmed changes.</summary>
    public bool ShowProperties(nint ownerWindow)
    {
        if (!OpenPrinterW(Name, out var handle, 0)) throw new Win32Exception(Marshal.GetLastPInvokeError());
        try
        {
            return DocumentPropertiesW(ownerWindow, handle, Name, _devMode, _devMode,
                DM_IN_BUFFER | DM_IN_PROMPT | DM_OUT_BUFFER) == IDOK;
        }
        finally
        {
            ClosePrinter(handle);
        }
    }

    public Paper GetPaper()
    {
        var dc = CreateICW(null, Name, null, _devMode);
        if (dc == 0) throw new InvalidOperationException($"Der Drucker „{Name}“ ist nicht erreichbar.");
        try
        {
            return ReadPaper(dc);
        }
        finally
        {
            DeleteDC(dc);
        }
    }

    private static Paper ReadPaper(nint dc) => new(
        GetDeviceCaps(dc, LOGPIXELSX), GetDeviceCaps(dc, LOGPIXELSY),
        GetDeviceCaps(dc, PHYSICALWIDTH), GetDeviceCaps(dc, PHYSICALHEIGHT),
        GetDeviceCaps(dc, PHYSICALOFFSETX), GetDeviceCaps(dc, PHYSICALOFFSETY),
        GetDeviceCaps(dc, HORZRES), GetDeviceCaps(dc, VERTRES));

    /// <summary>
    /// Places a page on the sheet: turned if that matches the paper's orientation better,
    /// at its actual size, shrunk only as far as needed to fit the printable area, centred.
    /// The print preview and the print job both use this, so they agree by construction.
    /// </summary>
    public static PagePlacement Place(Size pagePoints, Paper paper)
    {
        var rotation = (pagePoints.Width > pagePoints.Height) != (paper.Width > paper.Height) ? 1 : 0;
        if (rotation != 0) pagePoints = new Size(pagePoints.Height, pagePoints.Width);

        double width = pagePoints.Width / 72 * paper.DpiX, height = pagePoints.Height / 72 * paper.DpiY;
        var fit = Math.Min(1, Math.Min(paper.PrintableWidth / width, paper.PrintableHeight / height));
        var targetWidth = Math.Max(1, (int)(width * fit));
        var targetHeight = Math.Max(1, (int)(height * fit));

        var x = Math.Clamp((paper.Width - targetWidth) / 2, paper.PrintableLeft,
            Math.Max(paper.PrintableLeft, paper.PrintableLeft + paper.PrintableWidth - targetWidth));
        var y = Math.Clamp((paper.Height - targetHeight) / 2, paper.PrintableTop,
            Math.Max(paper.PrintableTop, paper.PrintableTop + paper.PrintableHeight - targetHeight));
        return new PagePlacement(rotation, new PixelRect(x, y, targetWidth, targetHeight));
    }

    // Pages are sent to the printer as images. More than this resolution only
    // makes print jobs huge without a visible gain on office printers.
    private const int MaxPrintDpi = 300;

    /// <summary>Prints the given pages (zero-based), the whole set <paramref name="copies"/> times. Blocking.</summary>
    public void Print(IDocument document, string jobName, IReadOnlyList<int> pages, int copies)
    {        var dc = CreateDCW(null, Name, null, _devMode);
        if (dc == 0) throw new InvalidOperationException($"Der Drucker „{Name}“ ist nicht erreichbar.");
        try
        {
            fixed (char* name = jobName)
            {
                var info = new DOCINFOW { cbSize = sizeof(DOCINFOW), lpszDocName = name };
                if (StartDocW(dc, ref info) <= 0) throw new Win32Exception(Marshal.GetLastPInvokeError());
            }

            var finished = false;
            try
            {
                var paper = ReadPaper(dc);
                var scale = Math.Min(1.0, (double)MaxPrintDpi / Math.Max(paper.DpiX, paper.DpiY));

                for (var copy = 0; copy < copies; copy++)
                {
                    foreach (var index in pages)
                    {
                        if (StartPage(dc) <= 0) throw new Win32Exception(Marshal.GetLastPInvokeError());

                        var (rotation, target) = Place(document.GetPageSize(index), paper);
                        var pixels = new PixelSize(Math.Max(1, (int)(target.Width * scale)), Math.Max(1, (int)(target.Height * scale)));
                        using (var bitmap = document.RenderPage(index, pixels, new PixelRect(pixels), rotation, forPrint: true))
                        {
                            if (bitmap is not null)
                            {
                                using var buffer = bitmap.Lock();
                                if (buffer.RowBytes != pixels.Width * 4)
                                    throw new InvalidOperationException("Unerwartetes Bildformat beim Drucken.");
                                var header = new BITMAPINFOHEADER
                                {
                                    biSize = (uint)sizeof(BITMAPINFOHEADER),
                                    biWidth = pixels.Width,
                                    biHeight = -pixels.Height, // top-down rows
                                    biPlanes = 1,
                                    biBitCount = 32,
                                };
                                // Device coordinates start at the printable area, not at the paper edge.
                                if (StretchDIBits(dc, target.X - paper.PrintableLeft, target.Y - paper.PrintableTop,
                                        target.Width, target.Height, 0, 0, pixels.Width, pixels.Height,
                                        buffer.Address, ref header, 0 /* DIB_RGB_COLORS */, SRCCOPY) == 0)
                                    throw new InvalidOperationException($"Seite {index + 1} konnte nicht an den Drucker gesendet werden.");
                            }
                        }

                        if (EndPage(dc) <= 0) throw new Win32Exception(Marshal.GetLastPInvokeError());
                    }
                }

                if (EndDoc(dc) <= 0) throw new Win32Exception(Marshal.GetLastPInvokeError());
                finished = true;
            }
            finally
            {
                if (!finished) AbortDoc(dc); // do not leave half a job in the spooler
            }
        }
        finally
        {
            DeleteDC(dc);
        }
    }

    public void Dispose()
    {
        NativeMemory.Free(_devMode);
        _devMode = null;
    }

    private const uint DM_OUT_BUFFER = 2, DM_IN_PROMPT = 4, DM_IN_BUFFER = 8;
    private const int IDOK = 1;
    private const int HORZRES = 8, VERTRES = 10, LOGPIXELSX = 88, LOGPIXELSY = 90;
    private const int PHYSICALWIDTH = 110, PHYSICALHEIGHT = 111, PHYSICALOFFSETX = 112, PHYSICALOFFSETY = 113;
    private const uint SRCCOPY = 0x00CC0020;

    [StructLayout(LayoutKind.Sequential)]
    private struct PRINTER_INFO_4W
    {
        public char* pPrinterName;
        public char* pServerName;
        public uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DOCINFOW
    {
        public int cbSize;
        public char* lpszDocName;
        public char* lpszOutput;
        public char* lpszDatatype;
        public uint fwType;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [LibraryImport("winspool.drv", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool EnumPrintersW(uint flags, string? name, uint level, void* buffer, uint size, out uint needed, out uint returned);

    [LibraryImport("winspool.drv")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetDefaultPrinterW(char* buffer, ref uint length);

    [LibraryImport("winspool.drv", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenPrinterW(string name, out nint handle, nint defaults);

    [LibraryImport("winspool.drv")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ClosePrinter(nint handle);

    [LibraryImport("winspool.drv", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int DocumentPropertiesW(nint window, nint printer, string deviceName, void* output, void* input, uint mode);

    [LibraryImport("gdi32", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateDCW(string? driver, string device, string? port, void* devMode);

    [LibraryImport("gdi32", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateICW(string? driver, string device, string? port, void* devMode);

    [LibraryImport("gdi32", SetLastError = true)]
    private static partial int StartDocW(nint dc, ref DOCINFOW info);

    [LibraryImport("gdi32", SetLastError = true)]
    private static partial int StartPage(nint dc);

    [LibraryImport("gdi32", SetLastError = true)]
    private static partial int EndPage(nint dc);

    [LibraryImport("gdi32", SetLastError = true)]
    private static partial int EndDoc(nint dc);

    [LibraryImport("gdi32")]
    private static partial int AbortDoc(nint dc);

    [LibraryImport("gdi32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeleteDC(nint dc);

    [LibraryImport("gdi32")]
    private static partial int GetDeviceCaps(nint dc, int index);

    [LibraryImport("gdi32")]
    private static partial int StretchDIBits(nint dc, int xDest, int yDest, int destWidth, int destHeight,
        int xSrc, int ySrc, int srcWidth, int srcHeight, nint bits, ref BITMAPINFOHEADER info, uint usage, uint rop);
}

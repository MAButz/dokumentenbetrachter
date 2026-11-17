using System;
using Dokumentenbetrachter.Documents.Pdf;

namespace Dokumentenbetrachter.Documents;

/// <summary>
/// Picks the backend for a file by sniffing its content. New formats
/// (DjVu, TIFF, comic archives, ...) get registered here.
/// </summary>
public static class DocumentFactory
{
    /// <summary>
    /// Opens a document. On success the returned document owns <paramref name="data"/>;
    /// on failure the caller still owns it.
    /// </summary>
    public static IDocument Open(DocumentData data, string? password)
    {
        // The PDF header may be preceded by junk, readers accept it within the first 1024 bytes.
        if (data.Head(1024).IndexOf("%PDF-"u8) >= 0)
            return PdfDocument.Open(data, password);

        throw new DocumentLoadException("Dieses Dateiformat wird nicht unterstützt.");
    }
}

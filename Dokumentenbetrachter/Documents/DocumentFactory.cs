using System;
using Dokumentenbetrachter.Documents.Docx;
using Dokumentenbetrachter.Documents.Pdf;

namespace Dokumentenbetrachter.Documents;

/// <summary>
/// Picks the backend for a file by sniffing its content. New formats
/// get registered here.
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

        if (DocxDocument.IsDocx(data))
            return DocxDocument.Open(data);

        // The old binary Word format (.doc) and password-protected Office files are OLE containers.
        if (data.Head(8).SequenceEqual((ReadOnlySpan<byte>)[0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1]))
            throw new DocumentLoadException("Das alte Word-Format (.doc) und kennwortgeschützte Office-Dateien werden nicht unterstützt. Bitte als .docx oder PDF speichern.");

        throw new DocumentLoadException("Dieses Dateiformat wird nicht unterstützt.");
    }
}

using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace Dokumentenbetrachter.Documents;

/// <summary>
/// The raw bytes of a document, held in native memory so a backend can keep
/// reading from them for the lifetime of the document without pinning.
/// </summary>
public sealed class DocumentData : IDisposable
{
    private nint _pointer;

    private unsafe DocumentData(nuint length)
    {
        _pointer = (nint)NativeMemory.Alloc(length == 0 ? 1 : length);
        Length = length;
    }

    public nint Pointer => _pointer;
    public nuint Length { get; }

    public unsafe ReadOnlySpan<byte> Head(int maxBytes) =>
        new((void*)_pointer, (int)Math.Min((nuint)maxBytes, Length));

    public static async Task<DocumentData> ReadAsync(Stream stream, CancellationToken ct = default)
    {
        if (stream.CanSeek)
        {
            var length = stream.Length - stream.Position;
            var data = new DocumentData((nuint)length);
            try
            {
                await using var target = data.OpenWrite();
                await stream.CopyToAsync(target, ct).ConfigureAwait(false);
                if (target.Position != length)
                    throw new IOException("Die Datei wurde nicht vollständig gelesen.");
                return data;
            }
            catch
            {
                data.Dispose();
                throw;
            }
        }

        // Non-seekable source (e.g. some Android content providers): buffer first.
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, ct).ConfigureAwait(false);
        var copy = new DocumentData((nuint)buffer.Length);
        copy.Fill(buffer.GetBuffer().AsSpan(0, (int)buffer.Length));
        return copy;
    }

    /// <summary>The bytes as a stream; valid only as long as this object is.</summary>
    public unsafe UnmanagedMemoryStream OpenRead() =>
        new((byte*)_pointer, (long)Length, (long)Length, FileAccess.Read);

    private unsafe UnmanagedMemoryStream OpenWrite() =>
        new((byte*)_pointer, 0, (long)Length, FileAccess.Write);

    private unsafe void Fill(ReadOnlySpan<byte> source) =>
        source.CopyTo(new Span<byte>((void*)_pointer, source.Length));

    public void Dispose()
    {
        FreeMemory();
        GC.SuppressFinalize(this);
    }

    private unsafe void FreeMemory()
    {
        var pointer = Interlocked.Exchange(ref _pointer, 0);
        if (pointer != 0) NativeMemory.Free((void*)pointer);
    }

    ~DocumentData() => FreeMemory();
}

using System.Runtime.CompilerServices;

namespace NetIndex.Ingestion.Pdf.Internal;

/// <summary>The file as PdfPig reads it: every read checks the work done so far, the stack and the cancellation token.</summary>
/// <remarks>
/// PdfPig reads an object again each time something refers to it, and searches the whole file for an object that isn't where
/// the file says. So a small file with many such references can take hours, and objects that refer to each other can use up
/// the stack, which ends the process. Both show up here.
/// </remarks>
internal sealed class GuardedFileStream(ReadOnlyMemory<byte> file, PdfReadBudget budget, PdfObjectGraph graph) : Stream
{
    /// <summary>Reading single bytes is the slow part, so a byte that is copied with others counts for a part of one.</summary>
    private const int BytesCopiedPerUnit = 16;

    private readonly long _maxWork = MaxWork(file.Length);
    private long _work;
    private long _position;

    public override bool CanRead => true;

    public override bool CanSeek => true;

    public override bool CanWrite => false;

    public override long Length => file.Length;

    public override long Position
    {
        get => _position;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _position = value;
        }
    }

    /// <summary>Gets the work done so far, in bytes read one by one.</summary>
    public long Work => _work;

    public static long MaxWork(long fileLength) => (128L * 1024 * 1024) + (4 * fileLength);

    public override int ReadByte()
    {
        if ((++_work & 0x3F) == 0)
        {
            Check();
        }

        if (_position >= file.Length)
        {
            return -1;
        }

        var value = file.Span[(int)_position];
        if (value == 'j')
        {
            // The library reads an object byte by byte, and this is where the word in front of it ends.
            graph.OnRead((int)_position);
        }

        _position++;
        return value;
    }

    public override int Read(Span<byte> buffer)
    {
        _work += 1 + (buffer.Length / BytesCopiedPerUnit);
        Check();
        var count = (int)Math.Min(buffer.Length, Math.Max(0, file.Length - _position));
        if (count > 0)
        {
            file.Span.Slice((int)_position, count).CopyTo(buffer);
            _position += count;
        }

        return count;
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override long Seek(long offset, SeekOrigin origin) => Position = origin switch
    {
        SeekOrigin.Begin => offset,
        SeekOrigin.Current => _position + offset,
        _ => file.Length + offset,
    };

    public override void Flush()
    {
    }

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    private void Check()
    {
        budget.ThrowIfRefused();
        if (!RuntimeHelpers.TryEnsureSufficientExecutionStack())
        {
            throw budget.Endless("an object");
        }

        if (_work > _maxWork)
        {
            throw budget.TooMuchWork();
        }
    }
}

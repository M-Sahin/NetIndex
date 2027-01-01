using UglyToad.PdfPig.Core;

namespace NetIndex.Ingestion.Pdf.Internal;

/// <summary>Input for the library's parser that estimates the memory the parsed objects take, while they are read.</summary>
/// <remarks>Two bytes can become an object of hundreds of bytes, so the size of the input says little.</remarks>
internal sealed class CountingInput(IInputBytes inner, long maxCost, Func<Exception> tooLarge) : IInputBytes
{
    private const int ListCost = 200;
    private const int TokenCost = 40;

    private bool _isInToken;

    /// <summary>Gets the estimate so far, in bytes.</summary>
    public long Cost { get; private set; }

    /// <summary>Gets how many bytes were read.</summary>
    public long Work { get; private set; }

    public long CurrentOffset => inner.CurrentOffset;

    public byte CurrentByte => inner.CurrentByte;

    public long Length => inner.Length;

    public bool MoveNext()
    {
        if (!inner.MoveNext())
        {
            return false;
        }

        // Every byte counts for itself, so that reading the same long text over and over ends as well.
        Cost++;
        Work++;
        switch (inner.CurrentByte)
        {
            case (byte)'<':
                // A dictionary starts with two of these.
                Cost += ListCost / 2;
                _isInToken = false;
                break;
            case (byte)'[':
                Cost += ListCost;
                _isInToken = false;
                break;
            case (byte)'(' or (byte)'/':
                Cost += TokenCost;
                _isInToken = true;
                break;
            case (byte)'>' or (byte)']' or (byte)')' or <= (byte)' ':
                _isInToken = false;
                break;
            default:
                Cost += _isInToken ? 0 : TokenCost;
                _isInToken = true;
                break;
        }

        return Cost <= maxCost ? true : throw tooLarge();
    }

    public byte? Peek() => inner.Peek();

    public bool IsAtEnd() => inner.IsAtEnd();

    public void Seek(long position) => inner.Seek(position);

    public int Read(Span<byte> buffer) => inner.Read(buffer);

    public void Dispose() => inner.Dispose();
}

namespace NetIndex.Ingestion.Mail.Internal;

/// <summary>Reads no more than a number of characters, remembers whether there were more, and stops when cancelled.</summary>
internal sealed class CappedReader(TextReader inner, long limit, CancellationToken cancellationToken) : TextReader
{
    private long _left = limit;

    /// <summary>Gets whether the input goes on after the last character that was handed out.</summary>
    public bool CutShort { get; private set; }

    public override int Peek() => _left > 0 ? inner.Peek() : -1;

    public override int Read()
    {
        Span<char> one = stackalloc char[1];
        return Read(one) == 1 ? one[0] : -1;
    }

    public override int Read(char[] buffer, int index, int count) => Read(buffer.AsSpan(index, count));

    public override int Read(Span<char> buffer)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (buffer.IsEmpty)
        {
            return 0;
        }

        if (_left == 0)
        {
            CutShort = CutShort || inner.Read() >= 0;
            return 0;
        }

        var read = inner.Read(buffer[..(int)Math.Min(buffer.Length, _left)]);
        _left -= read;
        return read;
    }
}

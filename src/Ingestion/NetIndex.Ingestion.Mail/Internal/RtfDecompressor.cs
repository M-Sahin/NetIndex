using System.Buffers.Binary;

namespace NetIndex.Ingestion.Mail.Internal;

/// <summary>Unpacks the compressed RTF of an Outlook message (MS-OXRTFCP), up to a limit.</summary>
internal static class RtfDecompressor
{
    private const uint Compressed = 0x75465A4C;
    private const uint Uncompressed = 0x414C454D;
    private const int HeaderSize = 16;
    private const int DictionarySize = 4096;

    private static readonly byte[] InitialDictionary =
        "{\\rtf1\\ansi\\mac\\deff0\\deftab720{\\fonttbl;}{\\f0\\fnil \\froman \\fswiss \\fmodern \\fscript \\fdecor MS Sans SerifSymbolArialTimes New RomanCourier{\\colortbl\\red0\\green0\\blue0\r\n\\par \\pard\\plain\\f0\\fs20\\b\\i\\u\\tab\\tx"u8.ToArray();

    /// <summary>Returns the RTF, at most <paramref name="limit"/> bytes of it.</summary>
    /// <param name="data">The property's bytes, header included.</param>
    /// <param name="limit">The most bytes to return. The header's own size is not trusted.</param>
    /// <param name="cut">Whether there was more.</param>
    public static byte[] Decompress(ReadOnlySpan<byte> data, int limit, out bool cut)
    {
        cut = false;
        if (data.Length < HeaderSize)
        {
            throw MailFailure.Malformed("The message's RTF body has no header.");
        }

        var rawSize = BinaryPrimitives.ReadUInt32LittleEndian(data[4..]);
        var kind = BinaryPrimitives.ReadUInt32LittleEndian(data[8..]);
        var content = data[HeaderSize..];
        if (kind == Uncompressed)
        {
            var size = (int)Math.Min(Math.Min((uint)content.Length, rawSize), (uint)limit);
            cut = Math.Min((uint)content.Length, rawSize) > size;
            return content[..size].ToArray();
        }

        if (kind != Compressed)
        {
            throw MailFailure.Malformed("The message's RTF body is compressed in an unknown way.");
        }

        return Unpack(content, limit, out cut);
    }

    private static byte[] Unpack(ReadOnlySpan<byte> input, int limit, out bool cut)
    {
        Span<byte> dictionary = stackalloc byte[DictionarySize];
        dictionary.Clear();
        InitialDictionary.CopyTo(dictionary);
        var write = InitialDictionary.Length;
        var output = new MemoryStream();
        var at = 0;
        cut = false;
        while (at < input.Length)
        {
            var control = input[at++];
            for (var bit = 0; bit < 8; bit++)
            {
                if ((control & (1 << bit)) == 0)
                {
                    if (at >= input.Length)
                    {
                        return output.ToArray();
                    }

                    if (!Put(input[at++], dictionary, ref write, output, limit))
                    {
                        cut = true;
                        return output.ToArray();
                    }

                    continue;
                }

                if (at + 1 >= input.Length)
                {
                    return output.ToArray();
                }

                var reference = BinaryPrimitives.ReadUInt16BigEndian(input[at..]);
                at += 2;
                var offset = reference >> 4;
                if (offset == write)
                {
                    return output.ToArray();
                }

                for (var length = (reference & 0xF) + 2; length > 0; length--)
                {
                    if (!Put(dictionary[offset], dictionary, ref write, output, limit))
                    {
                        cut = true;
                        return output.ToArray();
                    }

                    offset = (offset + 1) % DictionarySize;
                }
            }
        }

        return output.ToArray();
    }

    private static bool Put(byte value, Span<byte> dictionary, ref int write, MemoryStream output, int limit)
    {
        if (output.Length >= limit)
        {
            return false;
        }

        output.WriteByte(value);
        dictionary[write] = value;
        write = (write + 1) % DictionarySize;
        return true;
    }
}

namespace NetIndex.Ingestion.Pdf.Internal;

/// <summary>Counts what the glyphs of a Compact Font Format (CFF) font take once their subroutines are filled in.</summary>
/// <remarks>
/// The library replaces every call of a subroutine by its content before it uses a glyph. A subroutine that calls itself, or
/// that calls others many times, makes that endless or very long.
/// </remarks>
internal static class CompactFontCheck
{
    private const int ItemCost = 32;
    private const int GlyphCost = 200;
    private const long StepsPerByte = 20;
    private const int TwoBytes = 12 << 8;
    private const int GlyphPrograms = 17;
    private const int Private = 18;
    private const int LocalSubroutines = 19;
    private const int ProgramKind = TwoBytes | 6;
    private const int IsForCid = TwoBytes | 30;
    private const int FontList = TwoBytes | 36;
    private const int FontChoice = TwoBytes | 37;

    public static bool HasSignature(ReadOnlySpan<byte> data) =>
        data.Length >= 4 && data[0] == 1 && data[1] == 0 && data[2] >= 4 && data[3] is >= 1 and <= 4;

    public static void Run(ReadOnlyMemory<byte> data, FontCost cost)
    {
        var reader = new Reader(data) { Position = 4 };
        var names = ReadList(reader, cost);
        var fonts = ReadList(reader, cost);
        ReadList(reader, cost);
        var shared = ReadList(reader, cost);
        for (var i = 0; i < names.Count; i++)
        {
            CheckFont(reader, ReadValues(fonts[i], cost), shared, cost);
        }
    }

    private static void CheckFont(
        Reader reader, Dictionary<int, int[]> font, List<ReadOnlyMemory<byte>> shared, FontCost cost)
    {
        if (First(font, ProgramKind, 2) != 2)
        {
            return;
        }

        var own = ReadSubroutines(reader, font, cost) ?? [];
        reader.Position = First(font, GlyphPrograms, -1);
        var glyphs = ReadList(reader, cost);
        Func<int, List<ReadOnlyMemory<byte>>> ownOf = _ => own;
        if (font.ContainsKey(IsForCid))
        {
            reader.Position = First(font, FontList, 0);
            var parts = ReadList(reader, cost).ConvertAll(part => ReadSubroutines(reader, ReadValues(part, cost), cost));
            reader.Position = First(font, FontChoice, 0);
            var choice = ReadChoice(reader, glyphs.Count);
            ownOf = glyph => choice(glyph) is var part && part >= 0 && part < parts.Count ? parts[part] ?? own : own;
        }

        var program = new GlyphProgram(shared, cost);
        for (var i = 0; i < glyphs.Count; i++)
        {
            cost.Take(GlyphCost);
            program.Run(glyphs[i], ownOf(i));
        }
    }

    private static List<ReadOnlyMemory<byte>>? ReadSubroutines(Reader reader, Dictionary<int, int[]> font, FontCost cost)
    {
        if (!font.TryGetValue(Private, out var place) || place.Length < 2 || place[0] <= 0)
        {
            return null;
        }

        var values = ReadValues(reader.Data.Slice(place[1], place[0]), cost);
        if (!values.ContainsKey(LocalSubroutines))
        {
            return null;
        }

        reader.Position = place[1] + First(values, LocalSubroutines, -1);
        return ReadList(reader, cost);
    }

    private static int First(Dictionary<int, int[]> values, int key, int other) =>
        values.TryGetValue(key, out var all) && all.Length > 0 ? all[0] : other;

    private static List<ReadOnlyMemory<byte>> ReadList(Reader reader, FontCost cost)
    {
        var count = reader.Number(2);
        if (count == 0)
        {
            return [];
        }

        var size = reader.Next();
        var ends = new int[count + 1];
        for (var i = 0; i <= count; i++)
        {
            ends[i] = reader.Number(size);
        }

        var items = new List<ReadOnlyMemory<byte>>(count);
        for (var i = 0; i < count; i++)
        {
            var item = reader.Data.Slice(reader.Position, ends[i + 1] - ends[i]);
            reader.Position += item.Length;
            cost.Take(ItemCost + item.Length);
            items.Add(item);
        }

        return items;
    }

    /// <summary>Reads the values of a dictionary by operator, where an operator of two bytes has the first in its high byte.</summary>
    private static Dictionary<int, int[]> ReadValues(ReadOnlyMemory<byte> data, FontCost cost)
    {
        cost.TakeWork(StepsPerByte * data.Length);
        var reader = new Reader(data);
        var values = new Dictionary<int, int[]>();
        var operands = new List<int>();
        while (reader.Position < data.Length)
        {
            var value = reader.Next();
            switch (value)
            {
                case 12:
                    values[TwoBytes | reader.Next()] = [.. operands];
                    operands.Clear();
                    break;
                case <= 21:
                    values[value] = [.. operands];
                    operands.Clear();
                    break;
                case 28:
                    operands.Add(reader.Number(2));
                    break;
                case 29:
                    operands.Add(reader.Number(4));
                    break;
                case 30:
                    // A number with decimals ends with a half byte of fifteen; none of the operators used here has one.
                    for (var digits = 0; (digits & 0xF) != 0xF && digits >> 4 != 0xF;)
                    {
                        digits = reader.Next();
                    }

                    operands.Add(0);
                    break;
                case >= 32 and <= 254:
                    operands.Add(reader.ShortNumber(value));
                    break;
                default:
                    throw new InvalidDataException();
            }
        }

        return values;
    }

    /// <summary>Reads which part of the font, with its own subroutines, each glyph belongs to.</summary>
    private static Func<int, int> ReadChoice(Reader reader, int glyphs)
    {
        var format = reader.Next();
        if (format == 0)
        {
            var parts = reader.Data.Slice(reader.Position, glyphs);
            return glyph => parts.Span[glyph];
        }

        if (format != 3)
        {
            throw new InvalidDataException();
        }

        var ranges = new (int First, int Part)[reader.Number(2)];
        for (var i = 0; i < ranges.Length; i++)
        {
            ranges[i] = (reader.Number(2), reader.Next());
        }

        var end = reader.Number(2);

        // The glyphs are asked for in order, so the search can go on where it was.
        var at = 0;
        return glyph =>
        {
            while (at + 1 < ranges.Length && ranges[at + 1].First <= glyph)
            {
                at++;
            }

            return at + 1 < ranges.Length || glyph < end ? ranges[at].Part : -1;
        };
    }

    /// <summary>Reads numbers, and fails like the library does where the data ends.</summary>
    private sealed class Reader(ReadOnlyMemory<byte> data)
    {
        public ReadOnlyMemory<byte> Data => data;

        public int Position { get; set; }

        public int Next() => data.Span[Position++];

        public int Number(int bytes)
        {
            var number = 0;
            for (var i = 0; i < bytes; i++)
            {
                number = (number << 8) | Next();
            }

            return number;
        }

        public int ShortNumber(int first) => first switch
        {
            <= 246 => first - 139,
            <= 250 => ((first - 247) * 256) + Next() + 108,
            _ => (-(first - 251) * 256) - Next() - 108,
        };
    }

    /// <summary>Goes through the program of a glyph as the library does, without keeping what it consists of.</summary>
    private sealed class GlyphProgram(List<ReadOnlyMemory<byte>> shared, FontCost cost)
    {
        private const int ByteCost = 8;
        private const int CallCost = 64;
        private const int OtherCommand = 255;

        private readonly Stack<(ReadOnlyMemory<byte> Code, int Position)> _callers = [];
        private readonly List<float> _numbers = [];
        private readonly List<(int Numbers, int Id, bool HasTwoBytes)> _commands = [];
        private ReadOnlyMemory<byte> _code;
        private int _position;

        public void Run(ReadOnlyMemory<byte> code, List<ReadOnlyMemory<byte>> own)
        {
            _callers.Clear();
            _numbers.Clear();
            _commands.Clear();
            (_code, _position) = (code, 0);
            cost.Take((long)code.Length * ByteCost);
            while (HasMore())
            {
                var value = Next();
                if (value > 31 || value == 28)
                {
                    _numbers.Add(ReadNumber(value));
                    continue;
                }

                switch (value)
                {
                    case 10:
                        Call(own);
                        break;
                    case 29:
                        Call(shared);
                        break;
                    case 11:
                        break;
                    case 12:
                        var second = Next();
                        var isKnown = second is 3 or 4 or 5 or 9 or 10 or 11 or 12 or 14 or 15 or 18 or 20 or 21 or 22 or 23
                            or 24 or 26 or 27 or 28 or 29 or 30 or 34 or 35 or 36 or 37;
                        _commands.Add((_numbers.Count, isKnown ? second : OtherCommand, isKnown));
                        break;
                    default:
                        if (value is 19 or 20)
                        {
                            SkipMask();
                        }

                        _commands.Add((_numbers.Count, value, HasTwoBytes: false));
                        break;
                }
            }
        }

        private bool HasMore()
        {
            while (_position >= _code.Length)
            {
                if (!_callers.TryPop(out var caller))
                {
                    return false;
                }

                (_code, _position) = caller;
            }

            return true;
        }

        private int Next() => HasMore() ? _code.Span[_position++] : throw new InvalidDataException();

        private float ReadNumber(int first)
        {
            switch (first)
            {
                case 28:
                    return (short)((Next() << 8) | Next());
                case <= 246:
                    return first - 139;
                case <= 250:
                    return ((first - 247) * 256) + Next() + 108;
                case <= 254:
                    return (-(first - 251) * 256) - Next() - 108;
                default:
                    var whole = (short)(Next() << 8) + Next();
                    return whole + (((Next() << 8) + Next()) / 65535f);
            }
        }

        private void Call(List<ReadOnlyMemory<byte>> subroutines)
        {
            var bias = subroutines.Count < 1240 ? 107 : subroutines.Count < 33900 ? 1131 : 32768;
            var code = subroutines[(int)_numbers[^1] + bias];
            _numbers.RemoveAt(_numbers.Count - 1);

            // The library moves the rest of the program to make room.
            cost.Take((long)code.Length * ByteCost);
            cost.TakeWork((_code.Length - _position) / 16);
            if (_position < _code.Length)
            {
                cost.Take(CallCost);
                _callers.Push((_code, _position));
            }

            (_code, _position) = (code, 0);
        }

        private void SkipMask()
        {
            for (var left = CountMaskBytes(); left > 0 && HasMore();)
            {
                var skipped = Math.Min(left, _code.Length - _position);
                _position += skipped;
                left -= skipped;
            }
        }

        /// <summary>Counts the bytes of a mask: one bit for each stem before the first mask, counted as the library does.</summary>
        private int CountMaskBytes()
        {
            var stems = 0;
            var pending = 0;
            for (var i = -1; i < _numbers.Count; i++)
            {
                if (i >= 0)
                {
                    pending++;
                }

                cost.TakeWork(_commands.Count);
                foreach (var (numbers, id, hasTwoBytes) in _commands)
                {
                    if (numbers != i + 1)
                    {
                        continue;
                    }

                    if (!hasTwoBytes && id is 19 or 20)
                    {
                        return BytesFor(stems + (pending / 2));
                    }

                    if (hasTwoBytes ? id <= 35 : id is 1 or 3 or 18 or 23)
                    {
                        stems += pending / 2;
                    }

                    pending = 0;
                }
            }

            return BytesFor(stems + (pending / 2));
        }

        private static int BytesFor(int stems) => (stems + 7) / 8;
    }
}

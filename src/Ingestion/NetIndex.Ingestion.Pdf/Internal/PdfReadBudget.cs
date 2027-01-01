using System.Globalization;
using NetIndex.Core.Abstractions;
using NetIndex.Ingestion.Pdf.Options;

namespace NetIndex.Ingestion.Pdf.Internal;

/// <summary>Counts what one file costs against the limits of the options, and refuses it as soon as one is passed.</summary>
/// <remarks>
/// PdfPig catches some exceptions and goes on with less text. So the first refusal is kept, and <see cref="ThrowIfRefused"/>
/// makes sure that such a file is never returned as if it were whole.
/// </remarks>
internal sealed class PdfReadBudget(PdfDocumentLoaderOptions options, CancellationToken cancellationToken)
{
    private const int MinStreamBytes = 1024;
    private const long MaxSteps = 500_000_000;

    private NetIndexDocumentLoadException? _refusal;
    private long _totalStreamBytes;
    private long _contentBytes;
    private long _totalContentBytes;
    private long _totalCheckedBytes;
    private long _steps;

    public PdfDocumentLoaderOptions Options => options;

    public long MaxDeclaredCount => options.MaxDeclaredCount;

    public void ThrowIfCancelled() => cancellationToken.ThrowIfCancellationRequested();

    public void ThrowIfRefused()
    {
        if (_refusal is not null)
        {
            throw _refusal;
        }

        cancellationToken.ThrowIfCancellationRequested();
    }

    /// <summary>Checks the size of the file itself, before it is kept.</summary>
    public void CheckInput(long bytes)
    {
        if (bytes > options.MaxInputSizeBytes)
        {
            throw TooLarge("has more bytes", options.MaxInputSizeBytes, nameof(options.MaxInputSizeBytes));
        }
    }

    /// <summary>Starts to count a stream that is about to be unpacked.</summary>
    /// <param name="use">What the stream is for, which decides the limits it is held to.</param>
    public StreamMeter StartStream(StreamUse use)
    {
        ThrowIfRefused();
        TakeTotal(MinStreamBytes, use);
        return new StreamMeter(this, use);
    }

    /// <summary>Counts content of a page or form that is ready to be parsed, or will be together with the next piece.</summary>
    public void TakeContent(long bytes)
    {
        CheckContent(bytes);
        _contentBytes += bytes;
        _totalContentBytes += Math.Max(bytes, MinStreamBytes);
        if (_totalContentBytes > options.MaxTotalStreamBytes)
        {
            throw TotalTooLarge();
        }
    }

    /// <summary>Notes that the content counted so far is being parsed, so that the next piece starts a new page or form.</summary>
    public void EndContent() => _contentBytes = 0;

    /// <summary>Checks a length of the text that is about to be reached.</summary>
    public void CheckText(long characters)
    {
        if (characters > options.MaxTextCharacters)
        {
            throw TooLarge("holds more characters of text", options.MaxTextCharacters, nameof(options.MaxTextCharacters));
        }
    }

    public void CheckSavedStates(int count)
    {
        if (count > options.MaxSavedGraphicsStates)
        {
            throw TooLarge("saves more graphics states", options.MaxSavedGraphicsStates, nameof(options.MaxSavedGraphicsStates));
        }
    }

    /// <summary>Checks a number that the file only declares, before anything of that size is made.</summary>
    public void CheckDeclared(double count)
    {
        if (!(count <= options.MaxDeclaredCount))
        {
            throw TooLarge("declares a size or range of more", options.MaxDeclaredCount, nameof(options.MaxDeclaredCount));
        }
    }

    public NetIndexDocumentLoadException TooDeep(int limit) =>
        Fixed("nests or refers to its objects in more levels", limit);

    /// <summary>Refuses the file for a limit that has no option.</summary>
    public NetIndexDocumentLoadException Fixed(string what, long limit) =>
        Refuse(string.Create(CultureInfo.InvariantCulture, $"The PDF file {what} than the loader's fixed limit of {limit:N0}."));

    /// <summary>Refuses the file for an object that refers to itself, which would never end.</summary>
    public NetIndexDocumentLoadException Endless(string what) =>
        Refuse($"The PDF file has {what} that contains itself, so reading it would never end.");

    public NetIndexDocumentLoadException TooMuchWork() =>
        Refuse("The PDF file refers to its objects so often that reading it takes too long.");

    /// <summary>Gets how much more memory the objects in object streams may take, which counts as unpacked bytes.</summary>
    public long ObjectMemoryLeft => options.MaxTotalStreamBytes - _totalStreamBytes;

    public void TakeObjectMemory(long bytes)
    {
        _totalStreamBytes += bytes;
        if (_totalStreamBytes > options.MaxTotalStreamBytes)
        {
            throw TooManyObjects();
        }
    }

    public NetIndexDocumentLoadException TooManyObjects() =>
        TooLarge("has objects and fonts that take more bytes of memory", options.MaxTotalStreamBytes, nameof(options.MaxTotalStreamBytes));

    /// <summary>Counts small steps that a page makes the library take again and again.</summary>
    public void TakeSteps(long steps)
    {
        ThrowIfCancelled();
        _steps += steps;
        if (_steps > MaxSteps)
        {
            throw TooMuchWork();
        }
    }

    /// <summary>Refuses the file for another reason that makes its cost unknown.</summary>
    public NetIndexDocumentLoadException Refuse(string message) =>
        _refusal ??= new NetIndexDocumentLoadException(message, DocumentLoadFailureReason.TooLarge);

    private NetIndexDocumentLoadException TotalTooLarge() =>
        TooLarge("unpacks its streams to more bytes", options.MaxTotalStreamBytes, nameof(options.MaxTotalStreamBytes));

    private void CheckContent(long more)
    {
        if (_contentBytes + more > options.MaxPageContentBytes)
        {
            throw TooLarge("has a page or form with more bytes of content", options.MaxPageContentBytes, nameof(options.MaxPageContentBytes));
        }
    }

    private void TakeTotal(long bytes, StreamUse use)
    {
        // A stream that is looked at first is unpacked twice, and each time counts for itself.
        ref var total = ref use == StreamUse.Check ? ref _totalCheckedBytes : ref _totalStreamBytes;
        total += bytes;
        if (total > options.MaxTotalStreamBytes)
        {
            throw TotalTooLarge();
        }
    }

    private NetIndexDocumentLoadException TooLarge(string what, long limit, string option) =>
        Refuse(string.Create(
            CultureInfo.InvariantCulture,
            $"The PDF file {what} than the limit of {limit:N0} ({nameof(PdfDocumentLoaderOptions)}.{option})."));

    /// <summary>Counts one stream while it is unpacked.</summary>
    public sealed class StreamMeter(PdfReadBudget budget, StreamUse use)
    {
        private long _bytes;

        /// <summary>Counts unpacked bytes, before they are kept.</summary>
        public void Take(long bytes)
        {
            budget.ThrowIfCancelled();
            var before = Math.Max(_bytes, MinStreamBytes);
            _bytes += bytes;
            if (use == StreamUse.Content)
            {
                budget.CheckContent(_bytes);
            }

            if (_bytes > budget.Options.MaxStreamBytes)
            {
                throw budget.TooLarge("unpacks a stream to more bytes", budget.Options.MaxStreamBytes, nameof(budget.Options.MaxStreamBytes));
            }

            budget.TakeTotal(Math.Max(0, _bytes - before), use);
        }
    }
}

/// <summary>What a stream is unpacked for.</summary>
internal enum StreamUse
{
    /// <summary>Anything that the library unpacks.</summary>
    Other,

    /// <summary>The last step of unpacking the content of a page or form.</summary>
    Content,

    /// <summary>A look at a stream before the library unpacks it, and counts it, itself.</summary>
    Check,
}

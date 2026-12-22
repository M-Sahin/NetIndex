using System;

namespace NetIndex.Core.Abstractions;

/// <summary>
/// Thrown when a document loader cannot read a file.
/// </summary>
/// <remarks>
/// One type for every failure that is caused by the file itself, so a host can treat it as permanent
/// and not retry. <see cref="Reason"/> says what kind of failure it is. Whatever a parsing library threw is the
/// <see cref="Exception.InnerException"/>. Cancellation and I/O errors of the source stream are not wrapped.
/// </remarks>
public class NetIndexDocumentLoadException : NetIndexException
{
    /// <summary>
    /// Gets why the file could not be read.
    /// </summary>
    public DocumentLoadFailureReason Reason { get; }

    /// <summary>
    /// Initializes a new instance of the <see cref="NetIndexDocumentLoadException"/> class.
    /// </summary>
    /// <param name="message">The error message. It must not quote the document's content.</param>
    /// <param name="reason">Why the file could not be read.</param>
    public NetIndexDocumentLoadException(string? message, DocumentLoadFailureReason reason)
        : base(message)
    {
        Reason = reason;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="NetIndexDocumentLoadException"/> class.
    /// </summary>
    /// <param name="message">The error message. It must not quote the document's content.</param>
    /// <param name="reason">Why the file could not be read.</param>
    /// <param name="innerException">The exception that is the cause of this exception.</param>
    public NetIndexDocumentLoadException(string? message, DocumentLoadFailureReason reason, Exception? innerException)
        : base(message, innerException)
    {
        Reason = reason;
    }
}

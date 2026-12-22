namespace NetIndex.Ingestion.Mail;

/// <summary>
/// A sender or recipient of a message, as the message states it.
/// </summary>
/// <param name="Name">The display name, when there is one.</param>
/// <param name="Address">The mail address, when there is one. Outlook files can hold a name alone.</param>
public sealed record MailParticipant(string? Name, string? Address)
{
    /// <summary>
    /// Returns <c>Name &lt;address&gt;</c>, or whichever of the two there is. A name that holds a separator or looks like an
    /// address is put in quotes, so that one participant never reads as two.
    /// </summary>
    public override string ToString()
        => Name is null ? Plain(Address ?? string.Empty)
            : Address is null ? Quoted(Name)
            : $"{Quoted(Name)} <{Plain(Address)}>";

    private static string Quoted(string name)
        => name.AsSpan().IndexOfAny(";,<>@\"") < 0 ? name
            : $"\"{name.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal)}\"";

    private static string Plain(string address) => string.Concat(address.Where(c => c is not ('<' or '>' or ';' or ',')));
}

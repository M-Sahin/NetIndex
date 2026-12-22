namespace NetIndex.Ingestion.Mail;

/// <summary>
/// A sender or recipient of a message, as the message states it.
/// </summary>
/// <param name="Name">The display name, when there is one.</param>
/// <param name="Address">The mail address, when there is one. Outlook files can hold a name alone.</param>
public sealed record MailParticipant(string? Name, string? Address)
{
    /// <summary>Returns <c>Name &lt;address&gt;</c>, or whichever of the two there is.</summary>
    public override string ToString()
        => Name is null ? Address ?? string.Empty
            : Address is null ? Name
            : $"{Name} <{Address}>";
}

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NetIndex.Core.Abstractions;
using NetIndex.Ingestion.Mail.Loaders;
using NetIndex.Ingestion.Mail.Options;

namespace NetIndex.Ingestion.Mail;

/// <summary>
/// Extension methods for registering mail ingestion services on <see cref="INetIndexBuilder"/>.
/// </summary>
public static class NetIndexBuilderExtensions
{
    /// <summary>
    /// Registers <see cref="EmlDocumentLoader"/>, <see cref="MsgDocumentLoader"/> and <see cref="MailAttachmentLoader"/>.
    /// The last uses whichever PDF, DOCX and Markdown loaders are registered, in any order.
    /// </summary>
    /// <param name="builder">The <see cref="INetIndexBuilder"/> to configure.</param>
    /// <param name="configure">Optional delegate to configure <see cref="MailLoaderOptions"/>.</param>
    /// <returns>The same <see cref="INetIndexBuilder"/> for fluent chaining.</returns>
    public static INetIndexBuilder UseMailDocumentLoaders(
        this INetIndexBuilder builder,
        Action<MailLoaderOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.AddOptions<MailLoaderOptions>();
        if (configure is not null)
        {
            builder.Services.Configure(configure);
        }

        builder.Services.TryAddSingleton<IDocumentLoader<EmlFormat>, EmlDocumentLoader>();
        builder.Services.TryAddSingleton<IDocumentLoader<MsgFormat>, MsgDocumentLoader>();
        builder.Services.TryAddTransient<MailAttachmentLoader>();
        return builder;
    }
}

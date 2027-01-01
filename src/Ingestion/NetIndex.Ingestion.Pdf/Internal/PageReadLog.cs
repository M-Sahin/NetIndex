using UglyToad.PdfPig.Logging;

namespace NetIndex.Ingestion.Pdf.Internal;

/// <summary>A log that keeps nothing, and brings along what <see cref="PageTextFactory"/> needs for one file.</summary>
internal sealed class PageReadLog(PdfReadBudget budget) : ILog
{
    public PdfReadBudget Budget => budget;

    public PageText Text { get; } = new(budget);

    public void Debug(string message)
    {
    }

    public void Debug(string message, Exception ex)
    {
    }

    public void Warn(string message)
    {
    }

    public void Error(string message)
    {
    }

    public void Error(string message, Exception ex)
    {
    }
}

using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Graphics.Operations;
using UglyToad.PdfPig.Logging;
using UglyToad.PdfPig.Parser;

namespace NetIndex.Ingestion.Pdf.Internal;

/// <summary>The library's parser for drawing instructions, without the instructions that set a colour.</summary>
internal sealed class TextContentParser(IPageContentParser inner, PdfReadBudget budget) : IPageContentParser
{
    public IReadOnlyList<IGraphicsStateOperation> Parse(int pageNumber, IInputBytes inputBytes, ILog log)
    {
        budget.EndContent();
        var operations = inner.Parse(pageNumber, inputBytes, new RecoveryLog(inputBytes, budget));
        return operations.Any(IsColour) ? operations.Where(operation => !IsColour(operation)).ToList() : operations;
    }

    private static bool IsColour(IGraphicsStateOperation operation) => operation
        is SetStrokeColor or SetStrokeColorAdvanced or SetStrokeColorSpace
        or SetStrokeColorDeviceCmyk or SetStrokeColorDeviceGray or SetStrokeColorDeviceRgb
        or SetNonStrokeColor or SetNonStrokeColorAdvanced or SetNonStrokeColorSpace
        or SetNonStrokeColorDeviceCmyk or SetNonStrokeColorDeviceGray or SetNonStrokeColorDeviceRgb
        or PaintShading;

    /// <summary>
    /// Counts how often the parser starts again after the end of a picture in the page, because it copies the picture each
    /// time. Its log is the only place where that shows.
    /// </summary>
    private sealed class RecoveryLog(IInputBytes input, PdfReadBudget budget) : ILog
    {
        private const long MaxCopiedBytes = 4L * 1024 * 1024 * 1024;

        private long _copiedBytes;

        public void Debug(string message)
        {
        }

        public void Debug(string message, Exception ex)
        {
        }

        public void Warn(string message)
        {
            if (message.Contains("attempting recovery", StringComparison.Ordinal))
            {
                budget.ThrowIfCancelled();
                _copiedBytes += input.CurrentOffset;
                if (_copiedBytes > MaxCopiedBytes)
                {
                    throw budget.TooMuchWork();
                }
            }
        }

        public void Error(string message)
        {
        }

        public void Error(string message, Exception ex)
        {
        }
    }
}

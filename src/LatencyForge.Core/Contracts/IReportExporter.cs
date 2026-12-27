using LatencyForge.Core.Models;

namespace LatencyForge.Core.Contracts;

public interface IReportExporter
{
    Task<string> ExportBundleAsync(FlightRecorderBundle bundle, string outputDirectory, CancellationToken ct = default);
    Task<string> ExportMarkdownSummaryAsync(FlightRecorderBundle bundle, string outputFilePath, CancellationToken ct = default);
    Task<string> ExportDiffMarkdownAsync(SessionDiffReport diffReport, string outputFilePath, CancellationToken ct = default);
}

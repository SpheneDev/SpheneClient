using Sphene.API.Dto.Support;

namespace Sphene.Services;

/// <summary>Submits the explicitly user-confirmed support diagnostics package.</summary>
public interface ISupportReportSubmitter
{
    Task<SupportReportSubmitResultDto> SubmitAsync(string? userNote, CrashArtifactInfo? crashArtifact = null, CancellationToken cancellationToken = default);
}

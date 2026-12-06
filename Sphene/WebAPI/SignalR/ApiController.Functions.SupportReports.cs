using Sphene.API.Dto.Support;
using Microsoft.AspNetCore.SignalR.Client;

namespace Sphene.WebAPI;

public partial class ApiController
{
    public async Task<SupportReportSubmitResultDto> UserSubmitSupportReport(SupportReportSubmitDto dto)
    {
        CheckConnection();
        return await _spheneHub!.InvokeAsync<SupportReportSubmitResultDto>(nameof(UserSubmitSupportReport), dto).ConfigureAwait(false);
    }

    public async Task<List<SupportReportSummaryDto>> AdminGetSupportReports(int skip = 0, int take = 25, bool includeReviewed = true)
    {
        CheckConnection();
        return await _spheneHub!.InvokeAsync<List<SupportReportSummaryDto>>(nameof(AdminGetSupportReports), skip, take, includeReviewed).ConfigureAwait(false);
    }

    public async Task<SupportReportDetailDto?> AdminGetSupportReport(long id)
    {
        CheckConnection();
        return await _spheneHub!.InvokeAsync<SupportReportDetailDto?>(nameof(AdminGetSupportReport), id).ConfigureAwait(false);
    }

    public async Task<bool> AdminSetSupportReportStatus(long id, SupportReportStatus status)
    {
        CheckConnection();
        return await _spheneHub!.InvokeAsync<bool>(nameof(AdminSetSupportReportStatus), id, status).ConfigureAwait(false);
    }

    public async Task<bool> AdminDeleteSupportReport(long id)
    {
        CheckConnection();
        return await _spheneHub!.InvokeAsync<bool>(nameof(AdminDeleteSupportReport), id).ConfigureAwait(false);
    }
}

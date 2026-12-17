using AllenKerberAutoSupply.Models;

namespace AllenKerberAutoSupply.Services;

public interface IOpportunityExportJobOrchestrator
{
    Task<OpportunityExportAccepted> StartExportAsync(CancellationToken cancellationToken = default);
    Task<OpportunityExportStatus> GetStatusAsync(string operationName, CancellationToken cancellationToken = default);
}

using AllenKerberAutoSupply.Models;

namespace AllenKerberAutoSupply.Services;

public interface IRetentionTrainingJobOrchestrator
{
    Task<RetentionTrainingAccepted> StartTrainingAsync(CancellationToken cancellationToken = default);

    Task<RetentionTrainingStatus> GetTrainingStatusAsync(
        string jobName,
        CancellationToken cancellationToken = default);
}

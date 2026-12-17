namespace AllenKerberAutoSupply.Services;

public interface IRetentionTrainingFeedbackStore
{
    Task RecordNotRiskyAsync(
        int customerNumber,
        DateTimeOffset scoringSnapshotTime,
        CancellationToken cancellationToken = default);
}

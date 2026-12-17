using AllenKerberAutoSupply.Models;
using AllenKerberAutoSupply.Options;
using Google.Api.Gax.Grpc;
using Google.Cloud.Run.V2;
using Microsoft.Extensions.Options;

namespace AllenKerberAutoSupply.Services;

public sealed class CloudRunOpportunityExportJobOrchestrator(
    JobsClient jobsClient,
    IOptions<GoogleCloudOptions> options) : IOpportunityExportJobOrchestrator
{
    public async Task<OpportunityExportAccepted> StartExportAsync(CancellationToken cancellationToken = default)
    {
        var settings = options.Value;
        if (string.IsNullOrWhiteSpace(settings.ProjectId)
            || string.IsNullOrWhiteSpace(settings.Region)
            || string.IsNullOrWhiteSpace(settings.OpportunityExportJobName))
        {
            throw new InvalidOperationException("Google Cloud project, region, and opportunity export job settings are required.");
        }

        var operation = await jobsClient.RunJobAsync(
            new RunJobRequest
            {
                Name = $"projects/{settings.ProjectId}/locations/{settings.Region}/jobs/{settings.OpportunityExportJobName}"
            },
            cancellationToken);

        if (string.IsNullOrWhiteSpace(operation.Name))
            throw new InvalidOperationException("Cloud Run accepted the job request without returning an operation name.");

        return new OpportunityExportAccepted(operation.Name);
    }

    public async Task<OpportunityExportStatus> GetStatusAsync(
        string operationName,
        CancellationToken cancellationToken = default)
    {
        var settings = options.Value;
        var expectedPrefix = $"projects/{settings.ProjectId}/locations/{settings.Region}/operations/";
        if (string.IsNullOrWhiteSpace(operationName)
            || !operationName.StartsWith(expectedPrefix, StringComparison.Ordinal))
        {
            throw new ArgumentException("The operation name is invalid for this project and region.", nameof(operationName));
        }

        var operation = await jobsClient.PollOnceRunJobAsync(
            operationName,
            CallSettings.FromCancellationToken(cancellationToken));
        var state = operation.IsCompleted
            ? operation.IsFaulted ? "failed" : "succeeded"
            : "running";

        return new OpportunityExportStatus(
            operationName,
            operation.IsCompleted,
            state,
            operation.Exception?.Message);
    }
}

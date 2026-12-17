using System.Net;
using System.Text.Json;
using AllenKerberAutoSupply.Models;
using AllenKerberAutoSupply.Options;
using Google;
using Google.Cloud.AIPlatform.V1;
using Google.Cloud.Storage.V1;
using Microsoft.Extensions.Options;

namespace AllenKerberAutoSupply.Services;

public sealed class VertexRetentionTrainingJobOrchestrator(
    JobServiceClient jobServiceClient,
    StorageClient storageClient,
    IOptions<GoogleCloudOptions> options,
    ILogger<VertexRetentionTrainingJobOrchestrator> logger) : IRetentionTrainingJobOrchestrator
{
    private static readonly JsonSerializerOptions MetricsJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public async Task<RetentionTrainingAccepted> StartTrainingAsync(
        CancellationToken cancellationToken = default)
    {
        var settings = options.Value;
        if (string.IsNullOrWhiteSpace(settings.ProjectId)
            || string.IsNullOrWhiteSpace(settings.Region)
            || string.IsNullOrWhiteSpace(settings.BigQueryDataset)
            || string.IsNullOrWhiteSpace(settings.RetentionTrainingBucket)
            || string.IsNullOrWhiteSpace(settings.RetentionTrainingImage)
            || string.IsNullOrWhiteSpace(settings.RetentionTrainingServiceAccount))
        {
            throw new InvalidOperationException("Vertex AI retention training configuration is incomplete.");
        }

        var runId = Guid.NewGuid().ToString("N");
        var outputUri = $"gs://{settings.RetentionTrainingBucket}/retention-training-runs/{runId}";
        var job = new CustomJob
        {
            DisplayName = $"retention-training-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}-{runId[..8]}",
            JobSpec = new CustomJobSpec
            {
                ServiceAccount = $"{settings.RetentionTrainingServiceAccount}@{settings.ProjectId}.iam.gserviceaccount.com",
                BaseOutputDirectory = new GcsDestination { OutputUriPrefix = outputUri },
                WorkerPoolSpecs =
                {
                    new WorkerPoolSpec
                    {
                        MachineSpec = new MachineSpec { MachineType = settings.RetentionTrainingMachineType },
                        ReplicaCount = 1,
                        ContainerSpec = new ContainerSpec
                        {
                            ImageUri = settings.RetentionTrainingImage,
                            Env =
                            {
                                new EnvVar { Name = "GOOGLE_CLOUD_PROJECT", Value = settings.ProjectId },
                                new EnvVar { Name = "GOOGLE_CLOUD_LOCATION", Value = settings.OpportunityExplanationLocation },
                                new EnvVar { Name = "OPPORTUNITY_EXPLANATION_MODEL", Value = settings.OpportunityExplanationModel },
                                new EnvVar { Name = "BIGQUERY_DATASET", Value = settings.BigQueryDataset },
                                new EnvVar { Name = "TRAINING_TABLE", Value = "retention_training_examples" },
                                new EnvVar { Name = "SCORING_TABLE", Value = "retention_scoring_features" },
                                new EnvVar { Name = "FEEDBACK_TABLE", Value = "retention_training_feedback" },
                                new EnvVar { Name = "PREDICTIONS_TABLE", Value = "retention_model_predictions" }
                            }
                        }
                    }
                }
            }
        };
        job.Labels.Add("application", "allenkerber-auto-supply");
        job.Labels.Add("purpose", "retention-training");

        var createdJob = await jobServiceClient.CreateCustomJobAsync(
            new CreateCustomJobRequest
            {
                Parent = $"projects/{settings.ProjectId}/locations/{settings.Region}",
                CustomJob = job
            },
            cancellationToken);

        if (string.IsNullOrWhiteSpace(createdJob.Name))
            throw new InvalidOperationException("Vertex AI accepted the training request without returning a job name.");

        var jobId = createdJob.Name.TrimEnd('/').Split('/').LastOrDefault();
        if (string.IsNullOrWhiteSpace(jobId))
            throw new InvalidOperationException("Vertex AI returned a training job name without a job ID.");

        var jobName = $"projects/{settings.ProjectId}/locations/{settings.Region}/customJobs/{jobId}";
        return new RetentionTrainingAccepted(jobName, outputUri);
    }

    public async Task<RetentionTrainingStatus> GetTrainingStatusAsync(
        string jobName,
        CancellationToken cancellationToken = default)
    {
        var settings = options.Value;
        var expectedPrefix = $"projects/{settings.ProjectId}/locations/{settings.Region}/customJobs/";
        if (string.IsNullOrWhiteSpace(jobName)
            || !jobName.StartsWith(expectedPrefix, StringComparison.Ordinal)
            || jobName.Length == expectedPrefix.Length
            || jobName[expectedPrefix.Length..].Contains('/', StringComparison.Ordinal))
        {
            throw new ArgumentException("The Vertex AI training job name is invalid for this project and region.", nameof(jobName));
        }

        var job = await jobServiceClient.GetCustomJobAsync(jobName, cancellationToken);
        var state = NormalizeState(job.State.ToString());
        var isDone = state is "succeeded" or "failed" or "cancelled" or "expired" or "partially_succeeded";
        var metrics = default(RetentionTrainingMetrics);
        var error = job.Error?.Message;

        if (state == "succeeded")
        {
            try
            {
                metrics = await ReadMetricsAsync(job.JobSpec.BaseOutputDirectory.OutputUriPrefix, cancellationToken);
            }
            catch (GoogleApiException exception) when (exception.HttpStatusCode == HttpStatusCode.NotFound)
            {
                error = "Vertex AI completed the job, but its evaluation metrics artifact was not found.";
                logger.LogError(exception, "Metrics artifact was missing for Vertex AI job {JobName}", jobName);
            }
        }

        return new RetentionTrainingStatus(
            job.Name,
            isDone,
            state,
            error,
            metrics,
            job.CreateTime?.ToDateTimeOffset(),
            job.EndTime?.ToDateTimeOffset());
    }

    private async Task<RetentionTrainingMetrics> ReadMetricsAsync(
        string outputUriPrefix,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(outputUriPrefix)
            || !Uri.TryCreate(outputUriPrefix, UriKind.Absolute, out var outputUri)
            || !string.Equals(outputUri.Scheme, "gs", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Vertex AI returned an invalid training artifact location.");
        }

        var bucketName = outputUri.Host;
        var objectPrefix = Uri.UnescapeDataString(outputUri.AbsolutePath.Trim('/'));
        var metricsObjectName = $"{objectPrefix}/model/metrics.json";
        await using var stream = new MemoryStream();
        await storageClient.DownloadObjectAsync(
            bucketName,
            metricsObjectName,
            stream,
            cancellationToken: cancellationToken);
        stream.Position = 0;
        return await JsonSerializer.DeserializeAsync<RetentionTrainingMetrics>(
                   stream,
                   MetricsJsonOptions,
                   cancellationToken)
               ?? throw new InvalidOperationException("The Vertex AI training metrics artifact was empty.");
    }

    private static string NormalizeState(string state)
    {
        var normalized = state
            .Replace("JOB_STATE_", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace("JobState", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace(" ", "_", StringComparison.Ordinal)
            .ToLowerInvariant();

        return normalized switch
        {
            "partiallysucceeded" => "partially_succeeded",
            "partially_succeeded" => "partially_succeeded",
            "canceled" => "cancelled",
            _ => normalized
        };
    }
}

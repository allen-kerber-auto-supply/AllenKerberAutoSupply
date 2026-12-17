using System.Globalization;
using System.Text.RegularExpressions;
using AllenKerberAutoSupply.Options;
using Google.Cloud.BigQuery.V2;
using Microsoft.Extensions.Options;

namespace AllenKerberAutoSupply.Services;

public sealed class BigQueryRetentionTrainingFeedbackStore(
    BigQueryClient bigQuery,
    IOptions<GoogleCloudOptions> options) : IRetentionTrainingFeedbackStore
{
    private const string ScoringTableId = "retention_scoring_features";
    private const string FeedbackTableId = "retention_training_feedback";

    private static readonly string[] FeatureColumns =
    [
        "comparison_window_days",
        "invoice_count_last_90_days",
        "invoice_count_same_period_last_year",
        "invoice_amount_last_90_days",
        "invoice_amount_same_period_last_year",
        "days_since_last_invoice",
        "completed_call_count_last_90_days",
        "completed_call_count_same_period_last_year",
        "other_closed_call_count_last_90_days",
        "other_closed_call_count_same_period_last_year",
        "average_call_duration_minutes_last_90_days"
    ];

    public async Task RecordNotRiskyAsync(
        int customerNumber,
        DateTimeOffset scoringSnapshotTime,
        CancellationToken cancellationToken = default)
    {
        if (customerNumber <= 0)
            throw new ArgumentOutOfRangeException(nameof(customerNumber));
        if (scoringSnapshotTime == default)
            throw new ArgumentOutOfRangeException(nameof(scoringSnapshotTime));

        var settings = options.Value;
        if (!Regex.IsMatch(settings.ProjectId, "^[A-Za-z0-9-]+$", RegexOptions.CultureInvariant)
            || !Regex.IsMatch(settings.BigQueryDataset, "^[A-Za-z0-9_-]+$", RegexOptions.CultureInvariant))
        {
            throw new InvalidOperationException("The opportunity BigQuery project or dataset is invalid.");
        }

        var projectDataset = $"`{settings.ProjectId}.{settings.BigQueryDataset}";
        var featureList = string.Join(", ", FeatureColumns);
        var query = $"""
            SELECT run_id, {featureList}
            FROM {projectDataset}.{ScoringTableId}`
            WHERE customer_number = @customerNumber
              AND snapshot_time = @snapshotTime
            ORDER BY run_id DESC
            LIMIT 1
            """;
        var rows = await bigQuery.ExecuteQueryAsync(
            query,
            [
                new BigQueryParameter("customerNumber", BigQueryDbType.Int64, customerNumber),
                new BigQueryParameter("snapshotTime", BigQueryDbType.Timestamp, scoringSnapshotTime.UtcDateTime)
            ],
            cancellationToken: cancellationToken);
        var scoredCustomer = rows.FirstOrDefault()
            ?? throw new KeyNotFoundException(
                "This account's scored snapshot is no longer available. Generate a fresh ranking before submitting feedback.");

        var runId = Convert.ToString(scoredCustomer["run_id"], CultureInfo.InvariantCulture)
            ?? throw new InvalidOperationException("The scored customer snapshot has no run identifier.");
        var feedbackId = $"{runId}-{customerNumber}";
        var feedback = new BigQueryInsertRow(feedbackId)
        {
            ["feedback_id"] = feedbackId,
            ["run_id"] = runId,
            ["cutoff_date"] = scoringSnapshotTime.UtcDateTime,
            ["customer_number"] = customerNumber,
            ["at_risk_90d"] = false,
            ["submitted_at"] = DateTime.UtcNow
        };
        foreach (var column in FeatureColumns)
            feedback[column] = scoredCustomer[column];

        var result = await bigQuery.InsertRowAsync(
            settings.ProjectId,
            settings.BigQueryDataset,
            FeedbackTableId,
            feedback,
            cancellationToken: cancellationToken);
        result.ThrowOnNotAllInserted();
    }
}

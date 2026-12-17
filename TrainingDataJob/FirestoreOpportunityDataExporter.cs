using System.Globalization;
using System.Text;
using AllenKerberAutoSupply.TrainingData;
using Google.Apis.Bigquery.v2.Data;
using Google.Cloud.BigQuery.V2;
using Google.Cloud.Storage.V1;

internal sealed class FirestoreOpportunityDataExporter(
    OpportunitySourceMirror sourceMirror,
    StorageClient storage,
    BigQueryClient bigQuery,
    string projectId,
    string bucketName,
    string datasetId)
{
    private const string TableId = "opportunity_feature_snapshots";
    private const string RetentionTrainingTableId = "retention_training_examples";
    private const string RetentionScoringTableId = "retention_scoring_features";
    private const string RetentionPredictionsTableId = "retention_model_predictions";
    private const string NullMarker = "\\N";

    public async Task<OpportunityDataExportResult> ExportAsync(CancellationToken cancellationToken)
    {
        var snapshotTime = DateTimeOffset.UtcNow;
        var runId = Guid.NewGuid().ToString("N");
        var sourceRecords = await sourceMirror.SyncAndReadAsync(snapshotTime, runId, cancellationToken);
        var customers = new Dictionary<int, OpportunityFeatureRow>();
        var customerNumbersByName = new Dictionary<string, HashSet<int>>(StringComparer.Ordinal);
        var customerNamesByNumber = new Dictionary<int, string>();
        var retentionInvoices = new List<RetentionInvoiceEvent>();
        var predictionOutcomeInvoices = new List<RetentionInvoiceEvent>();
        var retentionCalls = new List<RetentionCallEvent>();
        long invalidSalesCustomerRecordCount = 0;

        foreach (var record in sourceRecords.Where(record => record.SourceCollection == "sales_customers"))
        {
            var customerNumber = record.CustomerNumber;
            var customerName = record.CustomerName ?? string.Empty;
            if (!customerNumber.HasValue || customerNumber.Value <= 0 || string.IsNullOrWhiteSpace(customerName))
            {
                invalidSalesCustomerRecordCount++;
                continue;
            }

            GetOrCreateRow(customers, customerNumber.Value).HasSalesCustomerRecord = true;
            customerNamesByNumber.TryAdd(customerNumber.Value, customerName);

            var normalizedName = NormalizeAccountName(customerName);
            if (normalizedName.Length == 0)
                continue;

            if (!customerNumbersByName.TryGetValue(normalizedName, out var customerNumbers))
            {
                customerNumbers = [];
                customerNumbersByName.Add(normalizedName, customerNumbers);
            }
            customerNumbers.Add(customerNumber.Value);
        }

        long invoiceDocumentCount = 0;
        long invalidInvoiceCustomerNumberCount = 0;
        long invalidInvoiceAmountCount = 0;
        long missingInvoiceDateCount = 0;
        long futureDatedInvoiceCount = 0;
        foreach (var record in sourceRecords.Where(record => record.SourceCollection == "invoices"))
        {
            invoiceDocumentCount++;
            if (!record.CustomerNumber.HasValue || record.CustomerNumber.Value <= 0)
            {
                invalidInvoiceCustomerNumberCount++;
                continue;
            }
            var customerNumber = record.CustomerNumber.Value;
            var invoiceCustomerName = record.CustomerName ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(invoiceCustomerName))
                customerNamesByNumber.TryAdd(customerNumber, invoiceCustomerName);

            var invoiceDate = record.InvoiceDate;
            if (!invoiceDate.HasValue)
            {
                missingInvoiceDateCount++;
                continue;
            }
            if (invoiceDate.Value > snapshotTime)
            {
                futureDatedInvoiceCount++;
                continue;
            }

            predictionOutcomeInvoices.Add(
                new RetentionInvoiceEvent(customerNumber, invoiceDate.Value, 0));
            if (!record.InvoiceAmount.HasValue)
            {
                invalidInvoiceAmountCount++;
                continue;
            }

            var invoiceAmount = record.InvoiceAmount.Value;
            retentionInvoices.Add(new RetentionInvoiceEvent(customerNumber, invoiceDate.Value, invoiceAmount));
            var row = GetOrCreateRow(customers, customerNumber);
            row.InvoiceCount++;
            row.InvoiceTotalAmount += invoiceAmount;
            row.LastInvoiceDate = Max(row.LastInvoiceDate, invoiceDate);
        }

        long salesCallDocumentCount = 0;
        long matchedSalesCallCount = 0;
        long unmatchedSalesCallCount = 0;
        long ambiguousSalesCallCount = 0;
        long missingAccountNameCallCount = 0;
        long invalidCallStatusCount = 0;
        long missingCallDateCount = 0;
        long invalidCallDurationCount = 0;

        foreach (var record in sourceRecords.Where(record => record.SourceCollection == "sales_calls"))
        {
            salesCallDocumentCount++;
            var accountName = record.AccountName ?? string.Empty;
            if (string.IsNullOrWhiteSpace(accountName))
            {
                missingAccountNameCallCount++;
                continue;
            }

            var normalizedName = NormalizeAccountName(accountName);
            if (!customerNumbersByName.TryGetValue(normalizedName, out var customerNumbers))
            {
                unmatchedSalesCallCount++;
                continue;
            }
            if (customerNumbers.Count != 1)
            {
                ambiguousSalesCallCount++;
                continue;
            }

            matchedSalesCallCount++;
            var callDate = record.CallDate;
            if (!record.CallStatus.HasValue || record.CallStatus.Value is < 0 or > 3)
            {
                invalidCallStatusCount++;
                continue;
            }
            var status = record.CallStatus.Value;
            if (status is 0 or 2)
                continue;
            if (!callDate.HasValue)
            {
                missingCallDateCount++;
                continue;
            }
            if (callDate.Value > snapshotTime)
                continue;

            var customerNumber = customerNumbers.Single();
            var row = GetOrCreateRow(customers, customerNumber);
            if (status == 1)
                row.CompletedCallCount++;
            else
                row.OtherClosedCallCount++;

            row.LastCallDate = Max(row.LastCallDate, callDate);
            int? durationObservation = null;
            if (!record.CallDuration.HasValue ||
                record.CallDuration.Value < 0 ||
                record.CallDuration.Value > 480)
            {
                invalidCallDurationCount++;
            }
            else if (record.CallDuration.Value > 0)
            {
                durationObservation = record.CallDuration.Value;
                row.TotalCallDurationMinutes += durationObservation.Value;
                row.DurationObservationCount++;
            }

            retentionCalls.Add(new RetentionCallEvent(
                customerNumber,
                callDate.Value,
                status,
                durationObservation));
        }

        var datasetBuilder = new RetentionTrainingDatasetBuilder();
        var trainingExamples = datasetBuilder.Build(
            retentionInvoices,
            retentionCalls,
            snapshotTime,
            runId);
        var scoringFeatures = datasetBuilder.BuildCurrentFeatures(
            retentionInvoices,
            retentionCalls,
            customerNamesByNumber,
            snapshotTime,
            runId);
        var pendingPredictions = await LoadPendingRetentionPredictionsAsync(
            snapshotTime,
            cancellationToken);
        var predictionOutcomeResolutionDeferred =
            invalidInvoiceCustomerNumberCount > 0 || missingInvoiceDateCount > 0;
        var predictionOutcomes = datasetBuilder.ResolveMaturedPredictionOutcomes(
            pendingPredictions,
            predictionOutcomeInvoices,
            snapshotTime,
            !predictionOutcomeResolutionDeferred,
            runId);
        var atRiskExampleCount = trainingExamples.LongCount(example => example.AtRisk90d);
        var retentionObjectName = $"retention-training/{snapshotTime:yyyy/MM/dd}/{runId}.csv";
        var scoringObjectName = $"retention-scoring-features/{snapshotTime:yyyy/MM/dd}/{runId}.csv";
        var outcomesObjectName = $"retention-outcomes/{snapshotTime:yyyy/MM/dd}/{runId}.csv";
        var featureObjectName = $"opportunity-features/{snapshotTime:yyyy/MM/dd}/{runId}.csv";
        var retentionTemporaryFile = Path.GetTempFileName();
        var scoringTemporaryFile = Path.GetTempFileName();
        var outcomesTemporaryFile = Path.GetTempFileName();
        var featureTemporaryFile = Path.GetTempFileName();
        try
        {
            if (predictionOutcomes.Count > 0)
            {
                await WriteRetentionPredictionOutcomesCsvAsync(
                    outcomesTemporaryFile,
                    predictionOutcomes,
                    cancellationToken);
                await UploadAndLoadCsvAsync(
                    outcomesTemporaryFile,
                    outcomesObjectName,
                    RetentionPredictionsTableId,
                    CreateRetentionPredictionsSchema(),
                    WriteDisposition.WriteAppend,
                    cancellationToken);
            }

            await WriteRetentionCsvAsync(
                retentionTemporaryFile,
                trainingExamples,
                cancellationToken);
            var retentionStorageUri = await UploadAndLoadCsvAsync(
                retentionTemporaryFile,
                retentionObjectName,
                RetentionTrainingTableId,
                CreateRetentionTrainingSchema(),
                WriteDisposition.WriteTruncate,
                cancellationToken);

            await WriteRetentionScoringCsvAsync(
                scoringTemporaryFile,
                scoringFeatures,
                cancellationToken);
            var scoringStorageUri = await UploadAndLoadCsvAsync(
                scoringTemporaryFile,
                scoringObjectName,
                RetentionScoringTableId,
                CreateRetentionScoringSchema(),
                WriteDisposition.WriteTruncate,
                cancellationToken);

            await WriteCsvAsync(
                featureTemporaryFile,
                runId,
                snapshotTime,
                customers.Values,
                cancellationToken);
            var storageUri = await UploadAndLoadCsvAsync(
                featureTemporaryFile,
                featureObjectName,
                TableId,
                CreateSchema(),
                WriteDisposition.WriteAppend,
                cancellationToken);

            return new OpportunityDataExportResult(
                runId,
                snapshotTime,
                customers.Count,
                invoiceDocumentCount,
                salesCallDocumentCount,
                matchedSalesCallCount,
                unmatchedSalesCallCount,
                ambiguousSalesCallCount,
                missingAccountNameCallCount,
                invalidSalesCustomerRecordCount,
                invalidInvoiceCustomerNumberCount,
                invalidInvoiceAmountCount,
                missingInvoiceDateCount,
                futureDatedInvoiceCount,
                invalidCallStatusCount,
                missingCallDateCount,
                invalidCallDurationCount,
                storageUri,
                $"{projectId}.{datasetId}.{TableId}",
                scoringFeatures.Count,
                scoringStorageUri,
                $"{projectId}.{datasetId}.{RetentionScoringTableId}",
                trainingExamples.Count,
                atRiskExampleCount,
                trainingExamples.Count == 0 ? null : trainingExamples[0].CutoffDate,
                trainingExamples.Count == 0 ? null : trainingExamples[^1].CutoffDate,
                retentionStorageUri,
                $"{projectId}.{datasetId}.{RetentionTrainingTableId}")
            {
                PredictionOutcomeCount = predictionOutcomes.Count,
                PredictionOutcomeResolutionDeferredForDataQuality = predictionOutcomeResolutionDeferred
            };
        }
        finally
        {
            File.Delete(retentionTemporaryFile);
            File.Delete(scoringTemporaryFile);
            File.Delete(outcomesTemporaryFile);
            File.Delete(featureTemporaryFile);
        }
    }

    private async Task<IReadOnlyList<RetentionModelPrediction>> LoadPendingRetentionPredictionsAsync(
        DateTimeOffset snapshotTime,
        CancellationToken cancellationToken)
    {
        var query = $"""
            WITH latest_predictions AS (
              SELECT
                prediction_id,
                model_run_id,
                snapshot_time,
                customer_number,
                comparison_window_days,
                invoice_count_last_90_days,
                invoice_count_same_period_last_year,
                invoice_amount_last_90_days,
                invoice_amount_same_period_last_year,
                days_since_last_invoice,
                completed_call_count_last_90_days,
                completed_call_count_same_period_last_year,
                other_closed_call_count_last_90_days,
                other_closed_call_count_same_period_last_year,
                average_call_duration_minutes_last_90_days,
                estimated_risk,
                outcome_at_risk_90d,
                resolved_by_run_id,
                ROW_NUMBER() OVER (
                  PARTITION BY prediction_id
                  ORDER BY recorded_at DESC
                ) AS row_number
              FROM `{projectId}.{datasetId}.{RetentionPredictionsTableId}`
            )
            SELECT
              prediction_id,
              model_run_id,
              snapshot_time,
              customer_number,
              comparison_window_days,
              invoice_count_last_90_days,
              invoice_count_same_period_last_year,
              invoice_amount_last_90_days,
              invoice_amount_same_period_last_year,
              days_since_last_invoice,
              completed_call_count_last_90_days,
              completed_call_count_same_period_last_year,
              other_closed_call_count_last_90_days,
              other_closed_call_count_same_period_last_year,
              average_call_duration_minutes_last_90_days,
              estimated_risk
            FROM latest_predictions
            WHERE row_number = 1
              AND outcome_at_risk_90d IS NULL
              AND resolved_by_run_id IS NULL
              AND snapshot_time < @snapshotTime
            """;
        var rows = await bigQuery.ExecuteQueryAsync(
            query,
            [new BigQueryParameter("snapshotTime", BigQueryDbType.Timestamp, snapshotTime.UtcDateTime)],
            cancellationToken: cancellationToken);

        return rows
            .Select(row => new RetentionModelPrediction(
                Convert.ToString(row["prediction_id"], CultureInfo.InvariantCulture)
                    ?? throw new InvalidOperationException("A prediction row has no prediction ID."),
                Convert.ToString(row["model_run_id"], CultureInfo.InvariantCulture)
                    ?? throw new InvalidOperationException("A prediction row has no model run ID."),
                ReadBigQueryTimestamp(row["snapshot_time"]),
                Convert.ToInt32(row["customer_number"], CultureInfo.InvariantCulture),
                Convert.ToInt32(row["comparison_window_days"], CultureInfo.InvariantCulture),
                Convert.ToInt64(row["invoice_count_last_90_days"], CultureInfo.InvariantCulture),
                Convert.ToInt64(row["invoice_count_same_period_last_year"], CultureInfo.InvariantCulture),
                Convert.ToDouble(row["invoice_amount_last_90_days"], CultureInfo.InvariantCulture),
                Convert.ToDouble(row["invoice_amount_same_period_last_year"], CultureInfo.InvariantCulture),
                Convert.ToInt32(row["days_since_last_invoice"], CultureInfo.InvariantCulture),
                Convert.ToInt64(row["completed_call_count_last_90_days"], CultureInfo.InvariantCulture),
                Convert.ToInt64(row["completed_call_count_same_period_last_year"], CultureInfo.InvariantCulture),
                Convert.ToInt64(row["other_closed_call_count_last_90_days"], CultureInfo.InvariantCulture),
                Convert.ToInt64(row["other_closed_call_count_same_period_last_year"], CultureInfo.InvariantCulture),
                row["average_call_duration_minutes_last_90_days"] is { } averageDuration
                    ? Convert.ToDouble(averageDuration, CultureInfo.InvariantCulture)
                    : null,
                Convert.ToDouble(row["estimated_risk"], CultureInfo.InvariantCulture)))
            .ToArray();
    }

    private async Task<string> UploadAndLoadCsvAsync(
        string localPath,
        string objectName,
        string tableId,
        TableSchema schema,
        WriteDisposition writeDisposition,
        CancellationToken cancellationToken)
    {
        await using (var stream = File.OpenRead(localPath))
        {
            await storage.UploadObjectAsync(
                bucketName,
                objectName,
                "text/csv",
                stream,
                options: null,
                cancellationToken);
        }

        var storageUri = $"gs://{bucketName}/{objectName}";
        var tableReference = bigQuery.GetTableReference(projectId, datasetId, tableId);
        var loadJob = await bigQuery.CreateLoadJobAsync(
            storageUri,
            tableReference,
            schema,
            new CreateLoadJobOptions
            {
                SourceFormat = FileFormat.Csv,
                SkipLeadingRows = 1,
                NullMarker = NullMarker,
                CreateDisposition = CreateDisposition.CreateIfNeeded,
                WriteDisposition = writeDisposition
            },
            cancellationToken);
        var completedJob = await loadJob.PollUntilCompletedAsync(cancellationToken: cancellationToken);
        if (completedJob.Status?.ErrorResult is { } error)
            throw new InvalidOperationException($"BigQuery load failed: {error.Message}");

        return storageUri;
    }

    private static async Task WriteCsvAsync(
        string path,
        string runId,
        DateTimeOffset snapshotTime,
        IEnumerable<OpportunityFeatureRow> rows,
        CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        await using var writer = new StreamWriter(stream, new UTF8Encoding(false));
        await writer.WriteLineAsync(
            "run_id,snapshot_time,customer_number,has_sales_customer_record,invoice_count,invoice_total_amount,last_invoice_date,completed_call_count,other_closed_call_count,last_call_date,average_call_duration_minutes");

        foreach (var row in rows.OrderBy(item => item.CustomerNumber))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var averageDuration = row.DurationObservationCount == 0
                ? NullMarker
                : (row.TotalCallDurationMinutes / (double)row.DurationObservationCount)
                    .ToString("0.###", CultureInfo.InvariantCulture);

            var values = new[]
            {
                runId,
                FormatTimestamp(snapshotTime),
                row.CustomerNumber.ToString(CultureInfo.InvariantCulture),
                row.HasSalesCustomerRecord ? "true" : "false",
                row.InvoiceCount.ToString(CultureInfo.InvariantCulture),
                row.InvoiceTotalAmount.ToString("0.00", CultureInfo.InvariantCulture),
                FormatTimestamp(row.LastInvoiceDate),
                row.CompletedCallCount.ToString(CultureInfo.InvariantCulture),
                row.OtherClosedCallCount.ToString(CultureInfo.InvariantCulture),
                FormatTimestamp(row.LastCallDate),
                averageDuration
            };
            await writer.WriteLineAsync(string.Join(',', values));
        }
    }

    private static async Task WriteRetentionCsvAsync(
        string path,
        IEnumerable<RetentionTrainingExample> examples,
        CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        await using var writer = new StreamWriter(stream, new UTF8Encoding(false));
        await writer.WriteLineAsync(
            "run_id,cutoff_date,label_window_end,customer_number,comparison_window_days,invoice_count_last_90_days,invoice_count_same_period_last_year,invoice_amount_last_90_days,invoice_amount_same_period_last_year,days_since_last_invoice,completed_call_count_last_90_days,completed_call_count_same_period_last_year,other_closed_call_count_last_90_days,other_closed_call_count_same_period_last_year,average_call_duration_minutes_last_90_days,at_risk_90d");

        foreach (var example in examples)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var values = new[]
            {
                example.RunId,
                FormatTimestamp(example.CutoffDate),
                FormatTimestamp(example.LabelWindowEnd),
                example.CustomerNumber.ToString(CultureInfo.InvariantCulture),
                example.ComparisonWindowDays.ToString(CultureInfo.InvariantCulture),
                example.InvoiceCountLast90Days.ToString(CultureInfo.InvariantCulture),
                example.InvoiceCountSamePeriodLastYear.ToString(CultureInfo.InvariantCulture),
                example.InvoiceAmountLast90Days.ToString("0.00", CultureInfo.InvariantCulture),
                example.InvoiceAmountSamePeriodLastYear.ToString("0.00", CultureInfo.InvariantCulture),
                example.DaysSinceLastInvoice.ToString(CultureInfo.InvariantCulture),
                example.CompletedCallCountLast90Days.ToString(CultureInfo.InvariantCulture),
                example.CompletedCallCountSamePeriodLastYear.ToString(CultureInfo.InvariantCulture),
                example.OtherClosedCallCountLast90Days.ToString(CultureInfo.InvariantCulture),
                example.OtherClosedCallCountSamePeriodLastYear.ToString(CultureInfo.InvariantCulture),
                example.AverageCallDurationMinutesLast90Days?.ToString("0.###", CultureInfo.InvariantCulture) ?? NullMarker,
                example.AtRisk90d ? "true" : "false"
            };
            await writer.WriteLineAsync(string.Join(',', values));
        }
    }

    private static async Task WriteRetentionScoringCsvAsync(
        string path,
        IEnumerable<RetentionScoringFeature> features,
        CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        await using var writer = new StreamWriter(stream, new UTF8Encoding(false));
        await writer.WriteLineAsync(
            "run_id,snapshot_time,current_period_start,prior_year_period_start,prior_year_period_end,comparison_window_days,customer_number,customer_name,invoice_count_last_90_days,invoice_count_same_period_last_year,invoice_amount_last_90_days,invoice_amount_same_period_last_year,days_since_last_invoice,completed_call_count_last_90_days,completed_call_count_same_period_last_year,other_closed_call_count_last_90_days,other_closed_call_count_same_period_last_year,average_call_duration_minutes_last_90_days");

        foreach (var feature in features)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var values = new[]
            {
                feature.RunId,
                FormatTimestamp(feature.SnapshotTime),
                FormatTimestamp(feature.CurrentPeriodStart),
                FormatTimestamp(feature.PriorYearPeriodStart),
                FormatTimestamp(feature.PriorYearPeriodEnd),
                feature.ComparisonWindowDays.ToString(CultureInfo.InvariantCulture),
                feature.CustomerNumber.ToString(CultureInfo.InvariantCulture),
                EscapeCsv(feature.CustomerName),
                feature.InvoiceCountLast90Days.ToString(CultureInfo.InvariantCulture),
                feature.InvoiceCountSamePeriodLastYear.ToString(CultureInfo.InvariantCulture),
                feature.InvoiceAmountLast90Days.ToString("0.00", CultureInfo.InvariantCulture),
                feature.InvoiceAmountSamePeriodLastYear.ToString("0.00", CultureInfo.InvariantCulture),
                feature.DaysSinceLastInvoice.ToString(CultureInfo.InvariantCulture),
                feature.CompletedCallCountLast90Days.ToString(CultureInfo.InvariantCulture),
                feature.CompletedCallCountSamePeriodLastYear.ToString(CultureInfo.InvariantCulture),
                feature.OtherClosedCallCountLast90Days.ToString(CultureInfo.InvariantCulture),
                feature.OtherClosedCallCountSamePeriodLastYear.ToString(CultureInfo.InvariantCulture),
                feature.AverageCallDurationMinutesLast90Days?.ToString("0.###", CultureInfo.InvariantCulture) ?? NullMarker
            };
            await writer.WriteLineAsync(string.Join(',', values));
        }
    }

    private static async Task WriteRetentionPredictionOutcomesCsvAsync(
        string path,
        IEnumerable<RetentionModelPredictionOutcome> outcomes,
        CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        await using var writer = new StreamWriter(stream, new UTF8Encoding(false));
        await writer.WriteLineAsync(
            "prediction_id,model_run_id,snapshot_time,customer_number,comparison_window_days,invoice_count_last_90_days,invoice_count_same_period_last_year,invoice_amount_last_90_days,invoice_amount_same_period_last_year,days_since_last_invoice,completed_call_count_last_90_days,completed_call_count_same_period_last_year,other_closed_call_count_last_90_days,other_closed_call_count_same_period_last_year,average_call_duration_minutes_last_90_days,estimated_risk,outcome_at_risk_90d,recorded_at,resolved_by_run_id");

        foreach (var outcome in outcomes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var prediction = outcome.Prediction;
            var values = new[]
            {
                prediction.PredictionId,
                prediction.ModelRunId,
                FormatTimestamp(prediction.SnapshotTime),
                prediction.CustomerNumber.ToString(CultureInfo.InvariantCulture),
                prediction.ComparisonWindowDays.ToString(CultureInfo.InvariantCulture),
                prediction.InvoiceCountLast90Days.ToString(CultureInfo.InvariantCulture),
                prediction.InvoiceCountSamePeriodLastYear.ToString(CultureInfo.InvariantCulture),
                prediction.InvoiceAmountLast90Days.ToString("0.00", CultureInfo.InvariantCulture),
                prediction.InvoiceAmountSamePeriodLastYear.ToString("0.00", CultureInfo.InvariantCulture),
                prediction.DaysSinceLastInvoice.ToString(CultureInfo.InvariantCulture),
                prediction.CompletedCallCountLast90Days.ToString(CultureInfo.InvariantCulture),
                prediction.CompletedCallCountSamePeriodLastYear.ToString(CultureInfo.InvariantCulture),
                prediction.OtherClosedCallCountLast90Days.ToString(CultureInfo.InvariantCulture),
                prediction.OtherClosedCallCountSamePeriodLastYear.ToString(CultureInfo.InvariantCulture),
                prediction.AverageCallDurationMinutesLast90Days?.ToString("0.###", CultureInfo.InvariantCulture) ?? NullMarker,
                prediction.EstimatedRisk.ToString("0.################", CultureInfo.InvariantCulture),
                outcome.AtRisk90d switch
                {
                    true => "true",
                    false => "false",
                    null => NullMarker
                },
                FormatTimestamp(outcome.RecordedAt),
                outcome.ResolvedByRunId
            };
            await writer.WriteLineAsync(string.Join(',', values));
        }
    }

    private static TableSchema CreateSchema() => new TableSchemaBuilder
    {
        { "run_id", BigQueryDbType.String },
        { "snapshot_time", BigQueryDbType.Timestamp },
        { "customer_number", BigQueryDbType.Int64 },
        { "has_sales_customer_record", BigQueryDbType.Bool },
        { "invoice_count", BigQueryDbType.Int64 },
        { "invoice_total_amount", BigQueryDbType.Float64 },
        { "last_invoice_date", BigQueryDbType.Timestamp },
        { "completed_call_count", BigQueryDbType.Int64 },
        { "other_closed_call_count", BigQueryDbType.Int64 },
        { "last_call_date", BigQueryDbType.Timestamp },
        { "average_call_duration_minutes", BigQueryDbType.Float64 }
    }.Build();

    private static TableSchema CreateRetentionTrainingSchema() => new TableSchemaBuilder
    {
        { "run_id", BigQueryDbType.String },
        { "cutoff_date", BigQueryDbType.Timestamp },
        { "label_window_end", BigQueryDbType.Timestamp },
        { "customer_number", BigQueryDbType.Int64 },
        { "comparison_window_days", BigQueryDbType.Int64 },
        { "invoice_count_last_90_days", BigQueryDbType.Int64 },
        { "invoice_count_same_period_last_year", BigQueryDbType.Int64 },
        { "invoice_amount_last_90_days", BigQueryDbType.Float64 },
        { "invoice_amount_same_period_last_year", BigQueryDbType.Float64 },
        { "days_since_last_invoice", BigQueryDbType.Int64 },
        { "completed_call_count_last_90_days", BigQueryDbType.Int64 },
        { "completed_call_count_same_period_last_year", BigQueryDbType.Int64 },
        { "other_closed_call_count_last_90_days", BigQueryDbType.Int64 },
        { "other_closed_call_count_same_period_last_year", BigQueryDbType.Int64 },
        { "average_call_duration_minutes_last_90_days", BigQueryDbType.Float64 },
        { "at_risk_90d", BigQueryDbType.Bool }
    }.Build();

    private static TableSchema CreateRetentionScoringSchema() => new TableSchemaBuilder
    {
        { "run_id", BigQueryDbType.String },
        { "snapshot_time", BigQueryDbType.Timestamp },
        { "current_period_start", BigQueryDbType.Timestamp },
        { "prior_year_period_start", BigQueryDbType.Timestamp },
        { "prior_year_period_end", BigQueryDbType.Timestamp },
        { "comparison_window_days", BigQueryDbType.Int64 },
        { "customer_number", BigQueryDbType.Int64 },
        { "customer_name", BigQueryDbType.String },
        { "invoice_count_last_90_days", BigQueryDbType.Int64 },
        { "invoice_count_same_period_last_year", BigQueryDbType.Int64 },
        { "invoice_amount_last_90_days", BigQueryDbType.Float64 },
        { "invoice_amount_same_period_last_year", BigQueryDbType.Float64 },
        { "days_since_last_invoice", BigQueryDbType.Int64 },
        { "completed_call_count_last_90_days", BigQueryDbType.Int64 },
        { "completed_call_count_same_period_last_year", BigQueryDbType.Int64 },
        { "other_closed_call_count_last_90_days", BigQueryDbType.Int64 },
        { "other_closed_call_count_same_period_last_year", BigQueryDbType.Int64 },
        { "average_call_duration_minutes_last_90_days", BigQueryDbType.Float64 }
    }.Build();

    private static TableSchema CreateRetentionPredictionsSchema() => new TableSchemaBuilder
    {
        { "prediction_id", BigQueryDbType.String },
        { "model_run_id", BigQueryDbType.String },
        { "snapshot_time", BigQueryDbType.Timestamp },
        { "customer_number", BigQueryDbType.Int64 },
        { "comparison_window_days", BigQueryDbType.Int64 },
        { "invoice_count_last_90_days", BigQueryDbType.Int64 },
        { "invoice_count_same_period_last_year", BigQueryDbType.Int64 },
        { "invoice_amount_last_90_days", BigQueryDbType.Float64 },
        { "invoice_amount_same_period_last_year", BigQueryDbType.Float64 },
        { "days_since_last_invoice", BigQueryDbType.Int64 },
        { "completed_call_count_last_90_days", BigQueryDbType.Int64 },
        { "completed_call_count_same_period_last_year", BigQueryDbType.Int64 },
        { "other_closed_call_count_last_90_days", BigQueryDbType.Int64 },
        { "other_closed_call_count_same_period_last_year", BigQueryDbType.Int64 },
        { "average_call_duration_minutes_last_90_days", BigQueryDbType.Float64 },
        { "estimated_risk", BigQueryDbType.Float64 },
        { "outcome_at_risk_90d", BigQueryDbType.Bool },
        { "recorded_at", BigQueryDbType.Timestamp },
        { "resolved_by_run_id", BigQueryDbType.String }
    }.Build();

    private static string EscapeCsv(string value) =>
        $"\"{value.Replace("\r", " ", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal).Replace("\"", "\"\"", StringComparison.Ordinal)}\"";

    private static OpportunityFeatureRow GetOrCreateRow(
        IDictionary<int, OpportunityFeatureRow> rows,
        int customerNumber)
    {
        if (rows.TryGetValue(customerNumber, out var row))
            return row;

        row = new OpportunityFeatureRow(customerNumber);
        rows.Add(customerNumber, row);
        return row;
    }

    private static string NormalizeAccountName(string name) =>
        string.Join(
            ' ',
            name.Split(
                (char[]?)null,
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .ToUpperInvariant();

    private static DateTimeOffset? Max(DateTimeOffset? current, DateTimeOffset? candidate) =>
        candidate.HasValue && (!current.HasValue || candidate.Value > current.Value)
            ? candidate
            : current;

    private static string FormatTimestamp(DateTimeOffset? value) =>
        value?.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss.ffffff'Z'", CultureInfo.InvariantCulture) ?? NullMarker;

    private static DateTimeOffset ReadBigQueryTimestamp(object value) =>
        value switch
        {
            DateTimeOffset dateTimeOffset => dateTimeOffset.ToUniversalTime(),
            DateTime dateTime => new DateTimeOffset(DateTime.SpecifyKind(dateTime, DateTimeKind.Utc)),
            _ => throw new InvalidOperationException("A prediction row has an invalid snapshot timestamp.")
        };

    private sealed class OpportunityFeatureRow(int customerNumber)
    {
        public int CustomerNumber { get; } = customerNumber;
        public bool HasSalesCustomerRecord { get; set; }
        public long InvoiceCount { get; set; }
        public double InvoiceTotalAmount { get; set; }
        public DateTimeOffset? LastInvoiceDate { get; set; }
        public long CompletedCallCount { get; set; }
        public long OtherClosedCallCount { get; set; }
        public DateTimeOffset? LastCallDate { get; set; }
        public long TotalCallDurationMinutes { get; set; }
        public long DurationObservationCount { get; set; }
    }
}

internal sealed record OpportunityDataExportResult(
    string RunId,
    DateTimeOffset SnapshotTime,
    int CustomerCount,
    long InvoiceDocumentCount,
    long SalesCallDocumentCount,
    long MatchedSalesCallCount,
    long UnmatchedSalesCallCount,
    long AmbiguousSalesCallCount,
    long MissingAccountNameCallCount,
    long InvalidSalesCustomerRecordCount,
    long InvalidInvoiceCustomerNumberCount,
    long InvalidInvoiceAmountCount,
    long MissingInvoiceDateCount,
    long FutureDatedInvoiceCount,
    long InvalidCallStatusCount,
    long MissingCallDateCount,
    long InvalidCallDurationCount,
    string StorageUri,
    string BigQueryTable,
    int RetentionScoringFeatureCount,
    string RetentionScoringStorageUri,
    string RetentionScoringTable,
    int RetentionTrainingExampleCount,
    long AtRiskExampleCount,
    DateTimeOffset? EarliestTrainingCutoff,
    DateTimeOffset? LatestTrainingCutoff,
    string RetentionTrainingStorageUri,
    string RetentionTrainingTable)
{
    public int PredictionOutcomeCount { get; init; }
    public bool PredictionOutcomeResolutionDeferredForDataQuality { get; init; }
}

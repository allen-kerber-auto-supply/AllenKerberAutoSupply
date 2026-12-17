using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using AllenKerberAutoSupply.TrainingData;
using Google.Apis.Bigquery.v2.Data;
using Google.Cloud.BigQuery.V2;
using Google.Cloud.Firestore;
using Google.Cloud.Storage.V1;

internal sealed class FirestoreOpportunityDataExporter(
    FirestoreDb firestore,
    StorageClient storage,
    BigQueryClient bigQuery,
    string projectId,
    string bucketName,
    string datasetId)
{
    private const int PageSize = 500;
    private const string TableId = "opportunity_feature_snapshots";
    private const string RetentionTrainingTableId = "retention_training_examples";
    private const string RetentionScoringTableId = "retention_scoring_features";
    private const string NullMarker = "\\N";

    public async Task<OpportunityDataExportResult> ExportAsync(CancellationToken cancellationToken)
    {
        var snapshotTime = DateTimeOffset.UtcNow;
        var runId = Guid.NewGuid().ToString("N");
        var customers = new Dictionary<int, OpportunityFeatureRow>();
        var customerNumbersByName = new Dictionary<string, HashSet<int>>(StringComparer.Ordinal);
        var customerNamesByNumber = new Dictionary<int, string>();
        var retentionInvoices = new List<RetentionInvoiceEvent>();
        var retentionCalls = new List<RetentionCallEvent>();
        long invalidSalesCustomerRecordCount = 0;

        await foreach (var document in ReadDocumentsAsync(
                           firestore.Collection("sales_customers"),
                           cancellationToken))
        {
            var hasCustomerNumber = TryReadInt(
                document,
                out var customerNumber,
                "CustomerNumber",
                "customer_no",
                "customer_number",
                "Customer_No",
                "id",
                "Id");
            if (!hasCustomerNumber
                && int.TryParse(document.Id, NumberStyles.Integer, CultureInfo.InvariantCulture, out var documentId))
            {
                customerNumber = documentId;
                hasCustomerNumber = true;
            }

            var customerName = ReadString(document, "CustomerName", "customer_name", "Customer_Name", "AccountName", "account_name", "Name", "name");
            if (!hasCustomerNumber || customerNumber <= 0 || string.IsNullOrWhiteSpace(customerName))
            {
                invalidSalesCustomerRecordCount++;
                continue;
            }

            GetOrCreateRow(customers, customerNumber).HasSalesCustomerRecord = true;
            customerNamesByNumber.TryAdd(customerNumber, customerName);

            var normalizedName = NormalizeAccountName(customerName);
            if (normalizedName.Length == 0)
                continue;

            if (!customerNumbersByName.TryGetValue(normalizedName, out var customerNumbers))
            {
                customerNumbers = [];
                customerNumbersByName.Add(normalizedName, customerNumbers);
            }
            customerNumbers.Add(customerNumber);
        }

        long invoiceDocumentCount = 0;
        long invalidInvoiceCustomerNumberCount = 0;
        long invalidInvoiceAmountCount = 0;
        long missingInvoiceDateCount = 0;
        long futureDatedInvoiceCount = 0;
        await foreach (var document in ReadDocumentsAsync(
                           firestore.Collection("invoices"),
                           cancellationToken))
        {
            invoiceDocumentCount++;
            if (!TryReadInt(document, out var customerNumber, "CustomerNumber") || customerNumber <= 0)
            {
                invalidInvoiceCustomerNumberCount++;
                continue;
            }
            var invoiceCustomerName = ReadString(
                document,
                "CustomerName",
                "customer_name",
                "Customer_Name");
            if (!string.IsNullOrWhiteSpace(invoiceCustomerName))
                customerNamesByNumber.TryAdd(customerNumber, invoiceCustomerName);

            if (!TryReadDouble(document, out var invoiceAmount, "InvoiceAmount"))
            {
                invalidInvoiceAmountCount++;
                continue;
            }
            var invoiceDate = ReadTimestamp(document, "InvoiceDate");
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

        await foreach (var document in ReadDocumentsAsync(
                           firestore.Collection("sales_calls"),
                           cancellationToken))
        {
            salesCallDocumentCount++;
            var accountName = ReadString(document, "AccountName", "account_name", "Account_Name", "CustomerName", "customer_name");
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
            var callDate = ReadTimestamp(document, "CallDate", "call_date", "Call_DTM");
            if (!TryReadInt(document, out var status, "Status", "status") || status is < 0 or > 3)
            {
                invalidCallStatusCount++;
                continue;
            }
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
            if (!TryReadInt(document, out var durationMinutes, "CallDuration", "call_duration", "Call_Duration")
                || durationMinutes < 0
                || durationMinutes > 480)
            {
                invalidCallDurationCount++;
            }
            else if (durationMinutes > 0)
            {
                durationObservation = durationMinutes;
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
        var atRiskExampleCount = trainingExamples.LongCount(example => example.AtRisk90d);
        var retentionObjectName = $"retention-training/{snapshotTime:yyyy/MM/dd}/{runId}.csv";
        var scoringObjectName = $"retention-scoring-features/{snapshotTime:yyyy/MM/dd}/{runId}.csv";
        var featureObjectName = $"opportunity-features/{snapshotTime:yyyy/MM/dd}/{runId}.csv";
        var retentionTemporaryFile = Path.GetTempFileName();
        var scoringTemporaryFile = Path.GetTempFileName();
        var featureTemporaryFile = Path.GetTempFileName();
        try
        {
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
                $"{projectId}.{datasetId}.{RetentionTrainingTableId}");
        }
        finally
        {
            File.Delete(retentionTemporaryFile);
            File.Delete(scoringTemporaryFile);
            File.Delete(featureTemporaryFile);
        }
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

    private static async IAsyncEnumerable<DocumentSnapshot> ReadDocumentsAsync(
        CollectionReference collection,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var query = collection.OrderBy(FieldPath.DocumentId).Limit(PageSize);
        while (true)
        {
            var page = await query.GetSnapshotAsync(cancellationToken);
            if (page.Documents.Count == 0)
                yield break;

            foreach (var document in page.Documents)
                yield return document;

            if (page.Documents.Count < PageSize)
                yield break;

            query = query.StartAfter(page.Documents[^1]);
        }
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

    private static string ReadString(DocumentSnapshot document, params string[] fieldNames)
    {
        var data = document.ToDictionary();
        foreach (var fieldName in fieldNames)
        {
            if (data.TryGetValue(fieldName, out var value) && value is not null)
                return value.ToString()?.Trim() ?? string.Empty;
        }

        return string.Empty;
    }

    private static bool TryReadInt(DocumentSnapshot document, out int result, params string[] fieldNames)
    {
        var data = document.ToDictionary();
        foreach (var fieldName in fieldNames)
        {
            if (data.TryGetValue(fieldName, out var value)
                && int.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), NumberStyles.Integer, CultureInfo.InvariantCulture, out result))
                return true;
        }

        result = 0;
        return false;
    }

    private static bool TryReadDouble(DocumentSnapshot document, out double result, params string[] fieldNames)
    {
        var data = document.ToDictionary();
        foreach (var fieldName in fieldNames)
        {
            if (data.TryGetValue(fieldName, out var value)
                && double.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out result)
                && double.IsFinite(result))
                return true;
        }

        result = 0;
        return false;
    }

    private static DateTimeOffset? ReadTimestamp(DocumentSnapshot document, params string[] fieldNames)
    {
        var data = document.ToDictionary();
        foreach (var fieldName in fieldNames)
        {
            if (!data.TryGetValue(fieldName, out var value) || value is null)
                continue;

            if (value is Timestamp timestamp)
                return timestamp.ToDateTimeOffset();
            if (value is DateTime dateTime)
            {
                var utc = DateTime.SpecifyKind(dateTime, DateTimeKind.Utc);
                return new DateTimeOffset(utc);
            }
            if (DateTimeOffset.TryParse(
                    Convert.ToString(value, CultureInfo.InvariantCulture),
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                    out var parsed))
                return parsed;
        }

        return null;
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
    string RetentionTrainingTable);

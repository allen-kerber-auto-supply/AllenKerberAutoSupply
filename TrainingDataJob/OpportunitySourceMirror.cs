using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Google.Apis.Bigquery.v2.Data;
using Google.Cloud.BigQuery.V2;
using Google.Cloud.Firestore;
using Google.Cloud.Storage.V1;

internal sealed class OpportunitySourceMirror(
    FirestoreDb firestore,
    StorageClient storage,
    BigQueryClient bigQuery,
    string projectId,
    string bucketName,
    string datasetId)
{
    private const int PageSize = 500;
    private const string MirrorTableId = "opportunity_source_mirror";
    private const string CheckpointTableId = "opportunity_export_checkpoints";
    private const string StagingTablePrefix = "opportunity_source_stage_";
    private const string NullMarker = "\\N";
    private static readonly TimeSpan CheckpointOverlap = TimeSpan.FromMinutes(10);
    private static readonly string[] SourceCollections = ["sales_customers", "invoices", "sales_calls"];

    public async Task<IReadOnlyList<OpportunitySourceRecord>> SyncAndReadAsync(
        DateTimeOffset snapshotTime,
        string runId,
        CancellationToken cancellationToken)
    {
        var checkpoints = await ReadCheckpointsAsync(cancellationToken);
        var changes = new List<OpportunitySourceRecord>();

        foreach (var collectionName in SourceCollections)
        {
            Query query = firestore.Collection(collectionName);
            if (checkpoints.TryGetValue(collectionName, out var checkpoint))
            {
                query = query
                    .WhereGreaterThan(
                        nameof(OpportunitySourceRecord.UpdatedAt),
                        GetQueryStart(checkpoint))
                    .WhereLessThanOrEqualTo(
                        nameof(OpportunitySourceRecord.UpdatedAt),
                        Timestamp.FromDateTimeOffset(snapshotTime))
                    .OrderBy(nameof(OpportunitySourceRecord.UpdatedAt))
                    .OrderBy(FieldPath.DocumentId);
            }
            else
            {
                query = query.OrderBy(FieldPath.DocumentId);
            }

            await foreach (var document in ReadDocumentsAsync(query, cancellationToken))
            {
                changes.Add(CreateSourceRecord(collectionName, document));
            }
        }

        var stagingTableId = $"{StagingTablePrefix}{runId}";
        var stagingObjectName = $"opportunity-source-deltas/{snapshotTime:yyyy/MM/dd}/{runId}.csv";
        var temporaryFile = Path.GetTempFileName();
        try
        {
            await WriteChangesCsvAsync(temporaryFile, changes, cancellationToken);
            await CreateStagingTableAsync(stagingTableId, cancellationToken);
            await UploadAndLoadChangesAsync(
                temporaryFile,
                stagingObjectName,
                stagingTableId,
                cancellationToken);
            await MergeChangesAsync(stagingTableId, cancellationToken);
            bigQuery.DeleteTable(projectId, datasetId, stagingTableId);

            foreach (var collectionName in SourceCollections)
            {
                await AdvanceCheckpointAsync(collectionName, snapshotTime, cancellationToken);
            }
        }
        finally
        {
            File.Delete(temporaryFile);
        }

        return await ReadMirrorAsync(cancellationToken);
    }

    internal static Timestamp GetQueryStart(DateTimeOffset checkpoint) =>
        Timestamp.FromDateTimeOffset(checkpoint.Subtract(CheckpointOverlap));

    internal static string CreateDocumentKeyHash(string collectionName, string documentId)
    {
        var key = Encoding.UTF8.GetBytes($"{collectionName}\0{documentId}");
        return Convert.ToHexString(SHA256.HashData(key)).ToLowerInvariant();
    }

    private async Task<Dictionary<string, DateTimeOffset>> ReadCheckpointsAsync(
        CancellationToken cancellationToken)
    {
        var query = $"""
            SELECT source_collection, MAX(checkpoint_time) AS checkpoint_time
            FROM `{projectId}.{datasetId}.{CheckpointTableId}`
            GROUP BY source_collection
            """;
        var rows = await bigQuery.ExecuteQueryAsync(query, [], cancellationToken: cancellationToken);
        return rows.ToDictionary(
            row => Convert.ToString(row["source_collection"], CultureInfo.InvariantCulture)
                ?? throw new InvalidOperationException("An export checkpoint has no source collection."),
            row => ReadBigQueryTimestamp(row["checkpoint_time"]));
    }

    private async Task AdvanceCheckpointAsync(
        string collectionName,
        DateTimeOffset snapshotTime,
        CancellationToken cancellationToken)
    {
        var query = $"""
            MERGE `{projectId}.{datasetId}.{CheckpointTableId}` AS target
            USING (
              SELECT @sourceCollection AS source_collection, @checkpointTime AS checkpoint_time
            ) AS source
            ON target.source_collection = source.source_collection
            WHEN MATCHED AND source.checkpoint_time > target.checkpoint_time THEN
              UPDATE SET checkpoint_time = source.checkpoint_time
            WHEN NOT MATCHED THEN
              INSERT (source_collection, checkpoint_time)
              VALUES (source.source_collection, source.checkpoint_time)
            """;
        await bigQuery.ExecuteQueryAsync(
            query,
            [
                new BigQueryParameter("sourceCollection", BigQueryDbType.String, collectionName),
                new BigQueryParameter("checkpointTime", BigQueryDbType.Timestamp, snapshotTime.UtcDateTime)
            ],
            cancellationToken: cancellationToken);
    }

    private async Task MergeChangesAsync(string stagingTableId, CancellationToken cancellationToken)
    {
        var query = $"""
            MERGE `{projectId}.{datasetId}.{MirrorTableId}` AS target
            USING (
              SELECT *
              FROM `{projectId}.{datasetId}.{stagingTableId}`
              QUALIFY ROW_NUMBER() OVER (
                PARTITION BY source_collection, document_key_hash
                ORDER BY updated_at DESC
              ) = 1
            ) AS source
            ON target.source_collection = source.source_collection
              AND target.document_key_hash = source.document_key_hash
            WHEN MATCHED AND source.updated_at >= target.updated_at AND source.is_deleted THEN
              DELETE
            WHEN MATCHED AND source.updated_at >= target.updated_at THEN
              UPDATE SET
                updated_at = source.updated_at,
                is_deleted = source.is_deleted,
                customer_number = source.customer_number,
                customer_name = source.customer_name,
                invoice_date = source.invoice_date,
                invoice_amount = source.invoice_amount,
                account_name = source.account_name,
                call_date = source.call_date,
                call_status = source.call_status,
                call_duration = source.call_duration
            WHEN NOT MATCHED AND NOT source.is_deleted THEN
              INSERT (
                source_collection, document_key_hash, updated_at, is_deleted,
                customer_number, customer_name, invoice_date, invoice_amount,
                account_name, call_date, call_status, call_duration
              )
              VALUES (
                source.source_collection, source.document_key_hash, source.updated_at, source.is_deleted,
                source.customer_number, source.customer_name, source.invoice_date, source.invoice_amount,
                source.account_name, source.call_date, source.call_status, source.call_duration
              )
            """;
        await bigQuery.ExecuteQueryAsync(query, [], cancellationToken: cancellationToken);
    }

    private async Task<IReadOnlyList<OpportunitySourceRecord>> ReadMirrorAsync(
        CancellationToken cancellationToken)
    {
        var query = $"""
            SELECT
              source_collection, document_key_hash, updated_at, is_deleted,
              customer_number, customer_name, invoice_date, invoice_amount,
              account_name, call_date, call_status, call_duration
            FROM `{projectId}.{datasetId}.{MirrorTableId}`
            QUALIFY ROW_NUMBER() OVER (
              PARTITION BY source_collection, document_key_hash
              ORDER BY updated_at DESC
            ) = 1 AND NOT is_deleted
            ORDER BY source_collection, document_key_hash
            """;
        var rows = await bigQuery.ExecuteQueryAsync(query, [], cancellationToken: cancellationToken);
        return rows.Select(ReadMirrorRecord).ToArray();
    }

    private async Task UploadAndLoadChangesAsync(
        string localPath,
        string objectName,
        string tableId,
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

        var loadJob = await bigQuery.CreateLoadJobAsync(
            $"gs://{bucketName}/{objectName}",
            bigQuery.GetTableReference(projectId, datasetId, tableId),
            CreateSourceSchema(),
            new CreateLoadJobOptions
            {
                SourceFormat = FileFormat.Csv,
                SkipLeadingRows = 1,
                NullMarker = NullMarker,
                CreateDisposition = CreateDisposition.CreateIfNeeded,
                WriteDisposition = WriteDisposition.WriteTruncate
            },
            cancellationToken);
        var completedJob = await loadJob.PollUntilCompletedAsync(cancellationToken: cancellationToken);
        if (completedJob.Status?.ErrorResult is { } error)
            throw new InvalidOperationException($"BigQuery source mirror load failed: {error.Message}");
    }

    private async Task CreateStagingTableAsync(
        string tableId,
        CancellationToken cancellationToken)
    {
        var query = $"""
            CREATE TABLE `{projectId}.{datasetId}.{tableId}`
            (
              source_collection STRING,
              document_key_hash STRING,
              updated_at TIMESTAMP,
              is_deleted BOOL,
              customer_number INT64,
              customer_name STRING,
              invoice_date TIMESTAMP,
              invoice_amount FLOAT64,
              account_name STRING,
              call_date TIMESTAMP,
              call_status INT64,
              call_duration INT64
            )
            OPTIONS (
              expiration_timestamp = TIMESTAMP_ADD(CURRENT_TIMESTAMP(), INTERVAL 1 DAY)
            )
            """;
        await bigQuery.ExecuteQueryAsync(query, [], cancellationToken: cancellationToken);
    }

    private static async Task WriteChangesCsvAsync(
        string path,
        IEnumerable<OpportunitySourceRecord> changes,
        CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        await using var writer = new StreamWriter(stream, new UTF8Encoding(false));
        await writer.WriteLineAsync(
            "source_collection,document_key_hash,updated_at,is_deleted,customer_number,customer_name,invoice_date,invoice_amount,account_name,call_date,call_status,call_duration");

        foreach (var row in changes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var values = new[]
            {
                EscapeCsv(row.SourceCollection),
                EscapeCsv(row.DocumentKeyHash),
                FormatTimestamp(row.UpdatedAt),
                row.IsDeleted ? "true" : "false",
                FormatNumber(row.CustomerNumber),
                FormatCsvString(row.CustomerName),
                FormatTimestamp(row.InvoiceDate),
                row.InvoiceAmount?.ToString("R", CultureInfo.InvariantCulture) ?? NullMarker,
                FormatCsvString(row.AccountName),
                FormatTimestamp(row.CallDate),
                FormatNumber(row.CallStatus),
                FormatNumber(row.CallDuration)
            };
            await writer.WriteLineAsync(string.Join(',', values));
        }
    }

    private static TableSchema CreateSourceSchema() => new TableSchemaBuilder
    {
        { "source_collection", BigQueryDbType.String },
        { "document_key_hash", BigQueryDbType.String },
        { "updated_at", BigQueryDbType.Timestamp },
        { "is_deleted", BigQueryDbType.Bool },
        { "customer_number", BigQueryDbType.Int64 },
        { "customer_name", BigQueryDbType.String },
        { "invoice_date", BigQueryDbType.Timestamp },
        { "invoice_amount", BigQueryDbType.Float64 },
        { "account_name", BigQueryDbType.String },
        { "call_date", BigQueryDbType.Timestamp },
        { "call_status", BigQueryDbType.Int64 },
        { "call_duration", BigQueryDbType.Int64 }
    }.Build();

    private static OpportunitySourceRecord CreateSourceRecord(
        string collectionName,
        DocumentSnapshot document)
    {
        var updatedAt = ReadTimestamp(document, nameof(OpportunitySourceRecord.UpdatedAt))
            ?? document.UpdateTime?.ToDateTimeOffset()
            ?? throw new InvalidOperationException($"Firestore document in '{collectionName}' has no update time.");
        var isDeleted = TryReadBoolean(document, "IsDeleted", out var deleted) && deleted;

        return collectionName switch
        {
            "sales_customers" => new OpportunitySourceRecord(
                collectionName,
                CreateDocumentKeyHash(collectionName, document.Id),
                updatedAt,
                isDeleted,
                TryReadInt(document, out var customerNumber, "CustomerNumber", "customer_no", "customer_number", "Customer_No", "id", "Id")
                    ? customerNumber
                    : int.TryParse(document.Id, NumberStyles.Integer, CultureInfo.InvariantCulture, out var documentId)
                        ? documentId
                        : null,
                ReadString(document, "CustomerName", "customer_name", "Customer_Name", "AccountName", "account_name", "Name", "name"),
                null,
                null,
                null,
                null,
                null,
                null),
            "invoices" => new OpportunitySourceRecord(
                collectionName,
                CreateDocumentKeyHash(collectionName, document.Id),
                updatedAt,
                isDeleted,
                TryReadInt(document, out var invoiceCustomerNumber, "CustomerNumber")
                    ? invoiceCustomerNumber
                    : null,
                ReadString(document, "CustomerName", "customer_name", "Customer_Name"),
                ReadTimestamp(document, "InvoiceDate"),
                TryReadDouble(document, out var invoiceAmount, "InvoiceAmount")
                    ? invoiceAmount
                    : null,
                null,
                null,
                null,
                null),
            "sales_calls" => new OpportunitySourceRecord(
                collectionName,
                CreateDocumentKeyHash(collectionName, document.Id),
                updatedAt,
                isDeleted,
                null,
                null,
                null,
                null,
                ReadString(document, "AccountName", "account_name", "Account_Name", "CustomerName", "customer_name"),
                ReadTimestamp(document, "CallDate", "call_date", "Call_DTM"),
                TryReadInt(document, out var callStatus, "Status", "status")
                    ? callStatus
                    : null,
                TryReadInt(document, out var callDuration, "CallDuration", "call_duration", "Call_Duration")
                    ? callDuration
                    : null),
            _ => throw new InvalidOperationException($"Unsupported Firestore source collection '{collectionName}'.")
        };
    }

    private static OpportunitySourceRecord ReadMirrorRecord(BigQueryRow row) =>
        new(
            Convert.ToString(row["source_collection"], CultureInfo.InvariantCulture)
                ?? throw new InvalidOperationException("A mirror row has no source collection."),
            Convert.ToString(row["document_key_hash"], CultureInfo.InvariantCulture)
                ?? throw new InvalidOperationException("A mirror row has no document key."),
            ReadBigQueryTimestamp(row["updated_at"]),
            Convert.ToBoolean(row["is_deleted"], CultureInfo.InvariantCulture),
            ReadNullableInt(row["customer_number"]),
            ReadNullableString(row["customer_name"]),
            ReadNullableTimestamp(row["invoice_date"]),
            ReadNullableDouble(row["invoice_amount"]),
            ReadNullableString(row["account_name"]),
            ReadNullableTimestamp(row["call_date"]),
            ReadNullableInt(row["call_status"]),
            ReadNullableInt(row["call_duration"]));

    private async IAsyncEnumerable<DocumentSnapshot> ReadDocumentsAsync(
        Query sourceQuery,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var query = sourceQuery.Limit(PageSize);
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

    private static bool TryReadBoolean(DocumentSnapshot document, string fieldName, out bool result)
    {
        var data = document.ToDictionary();
        if (data.TryGetValue(fieldName, out var value) &&
            bool.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), out result))
        {
            return true;
        }

        result = false;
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
                return new DateTimeOffset(DateTime.SpecifyKind(dateTime, DateTimeKind.Utc));
            if (DateTimeOffset.TryParse(
                    Convert.ToString(value, CultureInfo.InvariantCulture),
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                    out var parsed))
                return parsed;
        }

        return null;
    }

    private static string? ReadNullableString(object? value) =>
        value is null || value is DBNull
            ? null
            : Convert.ToString(value, CultureInfo.InvariantCulture);

    private static int? ReadNullableInt(object? value) =>
        value is null || value is DBNull
            ? null
            : Convert.ToInt32(value, CultureInfo.InvariantCulture);

    private static double? ReadNullableDouble(object? value) =>
        value is null || value is DBNull
            ? null
            : Convert.ToDouble(value, CultureInfo.InvariantCulture);

    private static DateTimeOffset? ReadNullableTimestamp(object? value) =>
        value is null || value is DBNull
            ? null
            : ReadBigQueryTimestamp(value);

    private static string FormatCsvString(string? value) =>
        value is null ? NullMarker : EscapeCsv(value);

    private static string EscapeCsv(string value) =>
        $"\"{value.Replace("\r", " ", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal).Replace("\"", "\"\"", StringComparison.Ordinal)}\"";

    private static string FormatNumber(int? value) =>
        value?.ToString(CultureInfo.InvariantCulture) ?? NullMarker;

    private static string FormatTimestamp(DateTimeOffset? value) =>
        value?.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss.ffffff'Z'", CultureInfo.InvariantCulture) ?? NullMarker;

    private static DateTimeOffset ReadBigQueryTimestamp(object value) =>
        value switch
        {
            DateTimeOffset dateTimeOffset => dateTimeOffset.ToUniversalTime(),
            DateTime dateTime => new DateTimeOffset(DateTime.SpecifyKind(dateTime, DateTimeKind.Utc)),
            _ => throw new InvalidOperationException("A BigQuery source row has an invalid timestamp.")
        };
}

internal sealed record OpportunitySourceRecord(
    string SourceCollection,
    string DocumentKeyHash,
    DateTimeOffset UpdatedAt,
    bool IsDeleted,
    int? CustomerNumber,
    string? CustomerName,
    DateTimeOffset? InvoiceDate,
    double? InvoiceAmount,
    string? AccountName,
    DateTimeOffset? CallDate,
    int? CallStatus,
    int? CallDuration);

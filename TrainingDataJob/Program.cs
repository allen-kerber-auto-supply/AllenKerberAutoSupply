using System.Text.Json;
using Google.Cloud.BigQuery.V2;
using Google.Cloud.Firestore;
using Google.Cloud.Storage.V1;

var projectId = RequiredEnvironmentVariable("GOOGLE_CLOUD_PROJECT");
var databaseId = RequiredEnvironmentVariable("GOOGLE_CLOUD_FIRESTORE_DATABASE");
var bucketName = RequiredEnvironmentVariable("GOOGLE_CLOUD_STORAGE_BUCKET");
var datasetId = RequiredEnvironmentVariable("BIGQUERY_DATASET");

var firestore = new FirestoreDbBuilder
{
    ProjectId = projectId,
    DatabaseId = databaseId
}.Build();
var storage = StorageClient.Create();
var bigQuery = BigQueryClient.Create(projectId);
var sourceMirror = new OpportunitySourceMirror(
    firestore,
    storage,
    bigQuery,
    projectId,
    bucketName,
    datasetId);
var exporter = new FirestoreOpportunityDataExporter(
    sourceMirror,
    storage,
    bigQuery,
    projectId,
    bucketName,
    datasetId);

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    cancellation.Cancel();
};

var result = await exporter.ExportAsync(cancellation.Token);
Console.WriteLine(JsonSerializer.Serialize(result));
return 0;

static string RequiredEnvironmentVariable(string name) =>
    Environment.GetEnvironmentVariable(name) is { Length: > 0 } value
        ? value
        : throw new InvalidOperationException($"Required environment variable '{name}' is not set.");

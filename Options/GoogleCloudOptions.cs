namespace AllenKerberAutoSupply.Options;

public sealed class GoogleCloudOptions
{
    public const string SectionName = "GoogleCloud";
    public string ProjectId { get; set; } = string.Empty;
    public string FirestoreDatabase { get; set; } = string.Empty;
    public string ImageBucket { get; set; } = string.Empty;
    public string Region { get; set; } = "us-south1";
    public string OpportunityExportJobName { get; set; } = "opportunity-data-export";
    public string BigQueryDataset { get; set; } = "opportunity_insights";
    public string RetentionTrainingBucket { get; set; } = string.Empty;
    public string RetentionTrainingImage { get; set; } = string.Empty;
    public string RetentionTrainingServiceAccount { get; set; } = "opportunity-trainer";
    public string RetentionTrainingMachineType { get; set; } = "e2-standard-4";
    public string OpportunityExplanationLocation { get; set; } = "us";
    public string OpportunityExplanationModel { get; set; } = "gemini-3.8-flash";
    public string EventarcBusName { get; set; } = "allenkerber-bus";
}

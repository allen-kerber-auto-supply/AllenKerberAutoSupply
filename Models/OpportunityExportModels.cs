using System.ComponentModel.DataAnnotations;

namespace AllenKerberAutoSupply.Models;

public sealed record OpportunityExportAccepted(string OperationName);

public sealed record OpportunityExportStatus(
    string OperationName,
    bool IsDone,
    string State,
    string? Error);

public sealed record RetentionTrainingAccepted(string JobName, string ArtifactUri);

public sealed record NotRiskyFeedbackRequest(
    [param: Range(1, int.MaxValue)] int CustomerNumber,
    DateTimeOffset ScoringSnapshotTime);

public sealed record RetentionTrainingStatus(
    string JobName,
    bool IsDone,
    string State,
    string? Error,
    RetentionTrainingMetrics? Metrics,
    DateTimeOffset? SubmittedTime,
    DateTimeOffset? EndTime);

public sealed record RetentionTrainingMetrics(
    int TrainingExamples,
    int AtRiskExamples,
    double AtRiskRate,
    string? ModelArtifactUri,
    IReadOnlyList<RetentionTrainingFoldMetrics> Folds)
{
    public bool ModelTrained { get; init; } = true;
    public string ScoringMethod { get; init; } = "trained_model";
    public string? ScoringMethodDescription { get; init; }
    public string? EvaluationMethod { get; init; }
    public int ManualFeedbackExamples { get; init; }
    public int PredictionOutcomeExamples { get; init; }
    public int PredictionsPersisted { get; init; }
    public int? CustomersScored { get; init; }
    public int? DecliningCustomerCount { get; init; }
    public int? HighPriorityCustomerCount { get; init; }
    public int? MonitorCustomerCount { get; init; }
    public DateTimeOffset? ScoringSnapshotTime { get; init; }
    public int? ComparisonWindowDays { get; init; }
    public DateTimeOffset? CurrentPeriodStart { get; init; }
    public DateTimeOffset? PriorYearPeriodStart { get; init; }
    public DateTimeOffset? PriorYearPeriodEnd { get; init; }
    public IReadOnlyList<RetentionRiskCustomer> TopRankedCustomers { get; init; } = [];
    public IReadOnlyList<RetentionRiskCustomer> RiskCustomers { get; init; } = [];
}

public sealed record RetentionRiskCustomer(
    int Rank,
    int CustomerNumber,
    string CustomerName,
    double EstimatedRisk,
    string Priority,
    int DaysSinceLastInvoice,
    IReadOnlyList<string> Signals)
{
    public double? YearOverYearDeclineScore { get; init; }
    public bool ReviewedNotRisky { get; init; }
    public bool HasPriorYearBaseline { get; init; }
    public IReadOnlyList<RetentionRiskFactor> ExplanationFactors { get; init; } = [];
    public RetentionRiskCalculationBreakdown? CalculationBreakdown { get; init; }
    public string? AiExplanation { get; init; }
}

public sealed record RetentionRiskFactor(string Feature, string Value, string Effect);

public sealed record RetentionRiskCalculationBreakdown(
    double BaseScore,
    double LinearScore,
    double EstimatedRisk,
    IReadOnlyList<RetentionRiskCalculationFactor> Factors);

public sealed record RetentionRiskCalculationFactor(
    string Feature,
    string ActualValue,
    double StandardizedValue,
    double Weight,
    double Contribution);

public sealed record RetentionTrainingFoldMetrics(
    string TestCutoffDate,
    int TrainingExamples,
    int TestExamples,
    int AtRiskExamples,
    int TopDecileCustomerCount,
    int TopDecileAtRiskCount,
    double? RocAuc,
    double? AveragePrecision,
    double PrecisionAtTop10Percent,
    double? RecallAtTop10Percent,
    double? LiftAtTop10Percent,
    double BaselinePrecisionAtTop10Percent,
    double? BaselineLiftAtTop10Percent);

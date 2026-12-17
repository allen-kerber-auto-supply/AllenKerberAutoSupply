using AllenKerberAutoSupply.TrainingData;
using Xunit;

namespace TrainingDataJob.Tests;

public sealed class RetentionTrainingDatasetBuilderTests
{
    private static readonly DateTimeOffset Cutoff =
        new(2024, 10, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Build_UsesOnlyPreCutoffFeaturesAndIncludesLabelBoundary()
    {
        var invoices = new[]
        {
            Invoice(41, Cutoff.AddYears(-1).AddDays(-30), 500),
            Invoice(41, Cutoff.AddDays(-200), 50),
            Invoice(41, Cutoff.AddDays(-100), 75),
            Invoice(41, Cutoff.AddDays(-30), 100),
            Invoice(41, Cutoff.AddDays(90), 25)
        };
        var calls = new[]
        {
            Call(41, Cutoff.AddDays(-10), status: 1, durationMinutes: 30),
            Call(41, Cutoff.AddYears(-1).AddDays(-10), status: 3, durationMinutes: null),
            Call(41, Cutoff.AddDays(5), status: 1, durationMinutes: 60)
        };

        var example = Build(invoices, calls)
            .Single(row => row.CutoffDate == Cutoff && row.CustomerNumber == 41);

        Assert.False(example.AtRisk90d);
        Assert.Equal(1, example.InvoiceCountLast90Days);
        Assert.Equal(100, example.InvoiceAmountLast90Days);
        Assert.Equal(1, example.InvoiceCountSamePeriodLastYear);
        Assert.Equal(500, example.InvoiceAmountSamePeriodLastYear);
        Assert.Equal(30, example.DaysSinceLastInvoice);
        Assert.Equal(1, example.CompletedCallCountLast90Days);
        Assert.Equal(1, example.OtherClosedCallCountSamePeriodLastYear);
        Assert.Equal(30d, example.AverageCallDurationMinutesLast90Days);
    }

    [Fact]
    public void Build_MarksNoFutureInvoiceAsAtRiskAndRequiresRegularInvoiceActivity()
    {
        var invoices = new[]
        {
            Invoice(41, Cutoff.AddDays(-200), 500),
            Invoice(41, Cutoff.AddDays(-100), 75),
            Invoice(41, Cutoff.AddDays(-30), 100),
            Invoice(42, Cutoff.AddDays(-181), 50),
            Invoice(43, Cutoff.AddDays(-366), 25)
        };

        var examples = Build(invoices, []);
        var example = examples.Single(row => row.CutoffDate == Cutoff && row.CustomerNumber == 41);

        Assert.True(example.AtRisk90d);
        Assert.DoesNotContain(
            examples,
            row => row.CutoffDate == Cutoff && row.CustomerNumber == 42);
        Assert.DoesNotContain(
            examples,
            row => row.CutoffDate == Cutoff && row.CustomerNumber == 43);
    }

    [Fact]
    public void Build_IncludesRegularCustomerWhoMissedTheMostRecentPeriod()
    {
        var invoices = new[]
        {
            Invoice(41, Cutoff.AddYears(-1).AddDays(-30), 50),
            Invoice(41, Cutoff.AddDays(-120), 100),
            Invoice(41, Cutoff.AddDays(-210), 100),
            Invoice(41, Cutoff.AddDays(-300), 100)
        };

        var example = Build(invoices, [])
            .Single(row => row.CutoffDate == Cutoff && row.CustomerNumber == 41);

        Assert.Equal(0, example.InvoiceCountLast90Days);
        Assert.Equal(1, example.InvoiceCountSamePeriodLastYear);
        Assert.Equal(120, example.DaysSinceLastInvoice);
        Assert.True(example.AtRisk90d);
    }

    [Fact]
    public void Build_DoesNotTreatInvoiceAfterLabelWindowAsRetention()
    {
        var invoices = new[]
        {
            Invoice(41, Cutoff.AddDays(-200), 500),
            Invoice(41, Cutoff.AddDays(-100), 75),
            Invoice(41, Cutoff.AddDays(-30), 100),
            Invoice(41, Cutoff.AddDays(91), 25)
        };

        var example = Build(invoices, [])
            .Single(row => row.CutoffDate == Cutoff && row.CustomerNumber == 41);

        Assert.True(example.AtRisk90d);
    }

    [Fact]
    public void BuildCurrentFeatures_UsesCurrentWindowsAndExcludesIrregularAndFutureActivity()
    {
        var snapshotTime = new DateTimeOffset(2025, 2, 1, 0, 0, 0, TimeSpan.Zero);
        var invoices = new[]
        {
            Invoice(41, snapshotTime.AddDays(-200), 500),
            Invoice(41, snapshotTime.AddDays(-100), 75),
            Invoice(41, snapshotTime.AddDays(-30), 100),
            Invoice(41, snapshotTime.AddYears(-1).AddDays(-30), 250),
            Invoice(41, snapshotTime.AddDays(10), 900),
            Invoice(44, snapshotTime.AddYears(-1).AddDays(-60), 400),
            Invoice(44, snapshotTime.AddDays(-120), 100),
            Invoice(44, snapshotTime.AddDays(-210), 100),
            Invoice(44, snapshotTime.AddDays(-300), 100),
            Invoice(45, snapshotTime.AddDays(-330), 100),
            Invoice(42, snapshotTime.AddDays(-181), 50),
            Invoice(43, snapshotTime.AddDays(-366), 25)
        };
        var calls = new[]
        {
            Call(41, snapshotTime.AddDays(-20), status: 1, durationMinutes: 30),
            Call(41, snapshotTime.AddDays(-100), status: 3, durationMinutes: null),
            Call(41, snapshotTime.AddYears(-1).AddDays(-20), status: 3, durationMinutes: null),
            Call(41, snapshotTime.AddDays(5), status: 1, durationMinutes: 90)
        };
        var names = new Dictionary<int, string> { [41] = "Northwind Auto" };

        var features = new RetentionTrainingDatasetBuilder().BuildCurrentFeatures(
            invoices,
            calls,
            names,
            snapshotTime,
            "current-run");
        var feature = Assert.Single(features, row => row.CustomerNumber == 41);

        Assert.Equal(41, feature.CustomerNumber);
        Assert.Equal("Northwind Auto", feature.CustomerName);
        Assert.Equal(1, feature.InvoiceCountLast90Days);
        Assert.Equal(1, feature.InvoiceCountSamePeriodLastYear);
        Assert.Equal(250, feature.InvoiceAmountSamePeriodLastYear);
        Assert.Equal(100, feature.InvoiceAmountLast90Days);
        Assert.Equal(30, feature.DaysSinceLastInvoice);
        Assert.Equal(1, feature.CompletedCallCountLast90Days);
        Assert.Equal(1, feature.OtherClosedCallCountSamePeriodLastYear);
        Assert.Equal(30d, feature.AverageCallDurationMinutesLast90Days);
        var earlyWarningFeature = Assert.Single(features, row => row.CustomerNumber == 44);
        Assert.Equal(0, earlyWarningFeature.InvoiceCountLast90Days);
        Assert.Equal(1, earlyWarningFeature.InvoiceCountSamePeriodLastYear);
        Assert.Equal(120, earlyWarningFeature.DaysSinceLastInvoice);
        Assert.DoesNotContain(features, row => row.CustomerNumber == 42);
        Assert.DoesNotContain(features, row => row.CustomerNumber == 43);
        Assert.DoesNotContain(features, row => row.CustomerNumber == 45);
    }

    [Fact]
    public void BuildCurrentFeatures_UsesSharedAvailableHistoryForBothYearlyPeriods()
    {
        var snapshotTime = new DateTimeOffset(2026, 9, 10, 0, 0, 0, TimeSpan.Zero);
        var earliestInvoiceDate = new DateTimeOffset(2025, 7, 31, 0, 0, 0, TimeSpan.Zero);
        var invoices = new[]
        {
            Invoice(41, earliestInvoiceDate, 10),
            Invoice(41, new DateTimeOffset(2025, 9, 1, 0, 0, 0, TimeSpan.Zero), 20),
            Invoice(41, new DateTimeOffset(2025, 10, 2, 0, 0, 0, TimeSpan.Zero), 25),
            Invoice(41, new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), 25),
            Invoice(41, new DateTimeOffset(2026, 4, 1, 0, 0, 0, TimeSpan.Zero), 25),
            Invoice(41, new DateTimeOffset(2026, 8, 1, 0, 0, 0, TimeSpan.Zero), 30)
        };

        var feature = Assert.Single(new RetentionTrainingDatasetBuilder().BuildCurrentFeatures(
            invoices,
            [],
            new Dictionary<int, string>(),
            snapshotTime,
            "partial-history-run"));

        Assert.Equal(41, feature.ComparisonWindowDays);
        Assert.Equal(earliestInvoiceDate.AddTicks(-1), feature.PriorYearPeriodStart);
        Assert.Equal(feature.PriorYearPeriodStart.AddYears(1), feature.CurrentPeriodStart);
        Assert.Equal(1, feature.InvoiceCountLast90Days);
        Assert.Equal(2, feature.InvoiceCountSamePeriodLastYear);
        Assert.Equal(30, feature.InvoiceAmountLast90Days);
        Assert.Equal(30, feature.InvoiceAmountSamePeriodLastYear);
    }

    [Fact]
    public void Build_UsesPartialPriorYearCoverageWhenEarlierHistoryIsUnavailable()
    {
        var snapshotTime = new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var invoices = new[]
        {
            Invoice(41, new DateTimeOffset(2025, 7, 31, 0, 0, 0, TimeSpan.Zero), 10),
            Invoice(41, new DateTimeOffset(2025, 9, 1, 0, 0, 0, TimeSpan.Zero), 20),
            Invoice(41, new DateTimeOffset(2025, 10, 2, 0, 0, 0, TimeSpan.Zero), 25),
            Invoice(41, new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), 25),
            Invoice(41, new DateTimeOffset(2026, 4, 1, 0, 0, 0, TimeSpan.Zero), 25),
            Invoice(41, new DateTimeOffset(2026, 8, 1, 0, 0, 0, TimeSpan.Zero), 30)
        };

        var example = new RetentionTrainingDatasetBuilder()
            .Build(invoices, [], snapshotTime, "partial-history-run")
            .Single(row => row.CutoffDate == new DateTimeOffset(2026, 10, 1, 0, 0, 0, TimeSpan.Zero));

        Assert.Equal(62, example.ComparisonWindowDays);
        Assert.Equal(1, example.InvoiceCountLast90Days);
        Assert.Equal(2, example.InvoiceCountSamePeriodLastYear);
    }

    [Fact]
    public void ResolveMaturedPredictionOutcomes_UsesOnlyCompleteInvoiceWindows()
    {
        var predictions = new[]
        {
            Prediction(41, Cutoff),
            Prediction(42, Cutoff),
            Prediction(43, Cutoff.AddDays(1))
        };
        var invoices = RegularInvoices(41, Cutoff)
            .Concat(RegularInvoices(42, Cutoff))
            .Concat(RegularInvoices(43, Cutoff.AddDays(1)))
            .Append(Invoice(41, Cutoff.AddDays(90), 25))
            .ToArray();

        var outcomes = new RetentionTrainingDatasetBuilder()
            .ResolveMaturedPredictionOutcomes(
                predictions,
                invoices,
                Cutoff.AddDays(90),
                true,
                "resolution-run");

        Assert.Equal(2, outcomes.Count);
        Assert.Equal(false, outcomes.Single(outcome => outcome.Prediction.CustomerNumber == 41).AtRisk90d);
        Assert.Equal(true, outcomes.Single(outcome => outcome.Prediction.CustomerNumber == 42).AtRisk90d);
        Assert.All(outcomes, outcome => Assert.Equal("resolution-run", outcome.ResolvedByRunId));
    }

    [Fact]
    public void ResolveMaturedPredictionOutcomes_RecognizesInvoiceBeforeWindowCompletes()
    {
        var predictions = new[]
        {
            Prediction(41, Cutoff),
            Prediction(42, Cutoff)
        };
        var invoices = RegularInvoices(41, Cutoff)
            .Concat(RegularInvoices(42, Cutoff))
            .Append(Invoice(41, Cutoff.AddDays(5), 25))
            .ToArray();

        var outcomes = new RetentionTrainingDatasetBuilder()
            .ResolveMaturedPredictionOutcomes(
                predictions,
                invoices,
                Cutoff.AddDays(10),
                false,
                "resolution-run");

        var outcome = Assert.Single(outcomes);
        Assert.Equal(41, outcome.Prediction.CustomerNumber);
        Assert.Equal(false, outcome.AtRisk90d);
    }

    [Fact]
    public void ResolveMaturedPredictionOutcomes_MarksIrregularCustomersResolvedWithoutTrainingLabels()
    {
        var invoices = new[]
        {
            Invoice(41, Cutoff.AddDays(-30), 25)
        };

        var outcomes = new RetentionTrainingDatasetBuilder()
            .ResolveMaturedPredictionOutcomes(
                [Prediction(41, Cutoff)],
                invoices,
                Cutoff.AddDays(90),
                true,
                "resolution-run");

        var outcome = Assert.Single(outcomes);
        Assert.Null(outcome.AtRisk90d);
        Assert.Equal("resolution-run", outcome.ResolvedByRunId);
    }

    private static IReadOnlyList<RetentionTrainingExample> Build(
        IReadOnlyCollection<RetentionInvoiceEvent> invoices,
        IReadOnlyCollection<RetentionCallEvent> calls) =>
        new RetentionTrainingDatasetBuilder().Build(
            invoices.Append(Invoice(99, Cutoff.AddYears(-1).AddDays(-100), 1)).ToArray(),
            calls,
            new DateTimeOffset(2025, 2, 1, 0, 0, 0, TimeSpan.Zero),
            "test-run");

    private static RetentionInvoiceEvent Invoice(int customerNumber, DateTimeOffset date, double amount) =>
        new(customerNumber, date, amount);

    private static RetentionCallEvent Call(
        int customerNumber,
        DateTimeOffset date,
        int status,
        int? durationMinutes) =>
        new(customerNumber, date, status, durationMinutes);

    private static RetentionInvoiceEvent[] RegularInvoices(
        int customerNumber,
        DateTimeOffset cutoff) =>
    [
        Invoice(customerNumber, cutoff.AddDays(-30), 100),
        Invoice(customerNumber, cutoff.AddDays(-120), 100),
        Invoice(customerNumber, cutoff.AddDays(-210), 100)
    ];

    private static RetentionModelPrediction Prediction(
        int customerNumber,
        DateTimeOffset snapshotTime) =>
        new(
            $"{customerNumber}:{snapshotTime:yyyy-MM}",
            "model-run",
            snapshotTime,
            customerNumber,
            90,
            1,
            1,
            100,
            100,
            30,
            1,
            1,
            0,
            0,
            15,
            0.9);
}

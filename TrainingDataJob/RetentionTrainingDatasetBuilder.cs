namespace AllenKerberAutoSupply.TrainingData;

internal sealed class RetentionTrainingDatasetBuilder
{
    private const int FeatureWindowDays = 90;
    private const int LabelWindowDays = 90;
    private const int ActivityPeriodMonths = 3;
    private const int ActivityPeriodsInYear = 4;
    private const int RequiredActivePeriods = 3;

    public IReadOnlyList<RetentionTrainingExample> Build(
        IReadOnlyCollection<RetentionInvoiceEvent> invoices,
        IReadOnlyCollection<RetentionCallEvent> calls,
        DateTimeOffset snapshotTime,
        string runId)
    {
        if (invoices.Count == 0)
            return [];

        var invoicesByCustomer = invoices
            .GroupBy(invoice => invoice.CustomerNumber)
            .ToDictionary(
                group => group.Key,
                group => new InvoiceHistory(group));
        var callsByCustomer = calls
            .GroupBy(call => call.CustomerNumber)
            .ToDictionary(
                group => group.Key,
                group => new CallHistory(group));

        var earliestInvoiceDate = invoices.Min(invoice => invoice.InvoiceDate);
        var earliestEligibleCutoff = earliestInvoiceDate
            .AddDays(FeatureWindowDays)
            .AddTicks(-1);
        var firstCutoff = StartOfMonth(earliestEligibleCutoff);
        if (firstCutoff < earliestEligibleCutoff)
            firstCutoff = firstCutoff.AddMonths(1);

        var latestCutoff = StartOfMonth(snapshotTime.AddDays(-LabelWindowDays));
        var examples = new List<RetentionTrainingExample>();
        for (var cutoff = firstCutoff; cutoff <= latestCutoff; cutoff = cutoff.AddMonths(1))
        {
            foreach (var (customerNumber, history) in invoicesByCustomer)
            {
                var recentInvoiceWindow = history.GetWindow(cutoff.AddDays(-FeatureWindowDays), cutoff);
                var samePeriodLastYearEnd = cutoff.AddYears(-1);
                var samePeriodLastYearStart = samePeriodLastYearEnd.AddDays(-FeatureWindowDays);
                if (earliestInvoiceDate > samePeriodLastYearStart)
                    samePeriodLastYearStart = earliestInvoiceDate.AddTicks(-1);
                if (samePeriodLastYearStart > samePeriodLastYearEnd)
                    samePeriodLastYearStart = samePeriodLastYearEnd;
                var comparisonWindowDays = (int)Math.Floor(
                    (samePeriodLastYearEnd - samePeriodLastYearStart).TotalDays);
                var samePeriodLastYearInvoiceWindow = history.GetWindow(
                    samePeriodLastYearStart,
                    samePeriodLastYearEnd);
                if (!IsRegularCustomer(history, cutoff))
                    continue;

                var lastInvoiceDate = history.GetLastInvoiceDate(cutoff);
                if (!lastInvoiceDate.HasValue)
                    continue;

                var recentCallWindow = callsByCustomer.TryGetValue(customerNumber, out var callHistory)
                    ? callHistory.GetWindow(cutoff.AddDays(-FeatureWindowDays), cutoff)
                    : default;
                var samePeriodLastYearCallWindow = callsByCustomer.TryGetValue(customerNumber, out callHistory)
                    ? callHistory.GetWindow(samePeriodLastYearStart, samePeriodLastYearEnd)
                    : default;

                var labelWindowEnd = cutoff.AddDays(LabelWindowDays);
                examples.Add(new RetentionTrainingExample(
                    runId,
                    cutoff,
                    labelWindowEnd,
                    customerNumber,
                    comparisonWindowDays,
                    recentInvoiceWindow.Count,
                    samePeriodLastYearInvoiceWindow.Count,
                    recentInvoiceWindow.Amount,
                    samePeriodLastYearInvoiceWindow.Amount,
                    (int)Math.Floor((cutoff - lastInvoiceDate.Value).TotalDays),
                    recentCallWindow.CompletedCallCount,
                    samePeriodLastYearCallWindow.CompletedCallCount,
                    recentCallWindow.OtherClosedCallCount,
                    samePeriodLastYearCallWindow.OtherClosedCallCount,
                    recentCallWindow.AverageDurationMinutes,
                    !history.HasInvoiceAfter(cutoff, labelWindowEnd)));
            }
        }

        return examples
            .OrderBy(example => example.CutoffDate)
            .ThenBy(example => example.CustomerNumber)
            .ToArray();
    }

    public IReadOnlyList<RetentionScoringFeature> BuildCurrentFeatures(
        IReadOnlyCollection<RetentionInvoiceEvent> invoices,
        IReadOnlyCollection<RetentionCallEvent> calls,
        IReadOnlyDictionary<int, string> customerNames,
        DateTimeOffset snapshotTime,
        string runId)
    {
        if (invoices.Count == 0)
            return [];

        var invoicesByCustomer = invoices
            .GroupBy(invoice => invoice.CustomerNumber)
            .ToDictionary(
                group => group.Key,
                group => new InvoiceHistory(group));
        var callsByCustomer = calls
            .GroupBy(call => call.CustomerNumber)
            .ToDictionary(
                group => group.Key,
                group => new CallHistory(group));
        var earliestInvoiceDate = invoices.Min(invoice => invoice.InvoiceDate);
        var priorYearPeriodEnd = snapshotTime.AddYears(-1);
        var priorYearPeriodStart = priorYearPeriodEnd.AddDays(-FeatureWindowDays);
        if (earliestInvoiceDate > priorYearPeriodStart)
            priorYearPeriodStart = earliestInvoiceDate.AddTicks(-1);
        if (priorYearPeriodStart > priorYearPeriodEnd)
            priorYearPeriodStart = priorYearPeriodEnd;
        var comparisonWindow = priorYearPeriodEnd - priorYearPeriodStart;
        var currentPeriodStart = snapshotTime - comparisonWindow;
        var comparisonWindowDays = (int)Math.Floor(comparisonWindow.TotalDays);
        var features = new List<RetentionScoringFeature>();

        foreach (var (customerNumber, history) in invoicesByCustomer)
        {
            var recentInvoiceWindow = history.GetWindow(currentPeriodStart, snapshotTime);
            var samePeriodLastYearInvoiceWindow = history.GetWindow(
                priorYearPeriodStart,
                priorYearPeriodEnd);
            if (!IsRegularCustomer(history, snapshotTime))
                continue;

            var lastInvoiceDate = history.GetLastInvoiceDate(snapshotTime);
            if (!lastInvoiceDate.HasValue)
                continue;

            var recentCallWindow = callsByCustomer.TryGetValue(customerNumber, out var callHistory)
                ? callHistory.GetWindow(currentPeriodStart, snapshotTime)
                : default;
            var samePeriodLastYearCallWindow = callsByCustomer.TryGetValue(customerNumber, out callHistory)
                ? callHistory.GetWindow(priorYearPeriodStart, priorYearPeriodEnd)
                : default;
            var customerName = customerNames.TryGetValue(customerNumber, out var name)
                ? name
                : $"Customer {customerNumber}";

            features.Add(new RetentionScoringFeature(
                runId,
                snapshotTime,
                currentPeriodStart,
                priorYearPeriodStart,
                priorYearPeriodEnd,
                comparisonWindowDays,
                customerNumber,
                customerName,
                recentInvoiceWindow.Count,
                samePeriodLastYearInvoiceWindow.Count,
                recentInvoiceWindow.Amount,
                samePeriodLastYearInvoiceWindow.Amount,
                (int)Math.Floor((snapshotTime - lastInvoiceDate.Value).TotalDays),
                recentCallWindow.CompletedCallCount,
                samePeriodLastYearCallWindow.CompletedCallCount,
                recentCallWindow.OtherClosedCallCount,
                samePeriodLastYearCallWindow.OtherClosedCallCount,
                recentCallWindow.AverageDurationMinutes));
        }

        return features
            .OrderBy(feature => feature.CustomerNumber)
            .ToArray();
    }

    private static bool IsRegularCustomer(InvoiceHistory history, DateTimeOffset cutoff)
    {
        var activePeriods = 0;
        for (var period = 0; period < ActivityPeriodsInYear; period++)
        {
            var periodEnd = cutoff.AddMonths(-period * ActivityPeriodMonths);
            var periodStart = periodEnd.AddMonths(-ActivityPeriodMonths);
            if (history.GetWindow(periodStart, periodEnd).Count > 0)
                activePeriods++;
        }

        return activePeriods >= RequiredActivePeriods;
    }

    public IReadOnlyList<RetentionModelPredictionOutcome> ResolveMaturedPredictionOutcomes(
        IReadOnlyCollection<RetentionModelPrediction> predictions,
        IReadOnlyCollection<RetentionInvoiceEvent> invoices,
        DateTimeOffset observedThrough,
        bool invoiceHistoryIsComplete,
        string resolvedByRunId)
    {
        var invoicesByCustomer = invoices
            .GroupBy(invoice => invoice.CustomerNumber)
            .ToDictionary(
                group => group.Key,
                group => new InvoiceHistory(group));

        return predictions
            .Select(prediction =>
            {
                if (!invoicesByCustomer.TryGetValue(prediction.CustomerNumber, out var history) ||
                    !IsRegularCustomer(history, prediction.SnapshotTime))
                {
                    return new RetentionModelPredictionOutcome(
                        prediction,
                        null,
                        observedThrough,
                        resolvedByRunId);
                }

                var labelWindowEnd = prediction.SnapshotTime.AddDays(LabelWindowDays);
                var observedWindowEnd = observedThrough < labelWindowEnd
                    ? observedThrough
                    : labelWindowEnd;
                var hadInvoice = observedWindowEnd > prediction.SnapshotTime &&
                                 history.HasInvoiceAfter(prediction.SnapshotTime, observedWindowEnd);
                var noInvoiceWindowComplete =
                    labelWindowEnd <= observedThrough && invoiceHistoryIsComplete;
                return hadInvoice || noInvoiceWindowComplete
                    ? new RetentionModelPredictionOutcome(
                        prediction,
                        !hadInvoice,
                        observedThrough,
                        resolvedByRunId)
                    : null;
            })
            .OfType<RetentionModelPredictionOutcome>()
            .OrderBy(outcome => outcome.Prediction.SnapshotTime)
            .ThenBy(outcome => outcome.Prediction.CustomerNumber)
            .ToArray();
    }

    private static DateTimeOffset StartOfMonth(DateTimeOffset value) =>
        new(value.Year, value.Month, 1, 0, 0, 0, TimeSpan.Zero);

    private static int UpperBound(IReadOnlyList<DateTimeOffset> dates, DateTimeOffset value)
    {
        var low = 0;
        var high = dates.Count;
        while (low < high)
        {
            var middle = low + (high - low) / 2;
            if (dates[middle] <= value)
                low = middle + 1;
            else
                high = middle;
        }

        return low;
    }

    private readonly record struct InvoiceWindow(long Count, double Amount);

    private readonly record struct CallWindow(
        long CompletedCallCount,
        long OtherClosedCallCount,
        long DurationMinutes,
        long DurationObservationCount)
    {
        public double? AverageDurationMinutes =>
            DurationObservationCount == 0
                ? null
                : (double)DurationMinutes / DurationObservationCount;
    }

    private sealed class InvoiceHistory
    {
        private readonly DateTimeOffset[] dates;
        private readonly double[] amountPrefixSums;

        public InvoiceHistory(IEnumerable<RetentionInvoiceEvent> events)
        {
            var ordered = events.OrderBy(invoice => invoice.InvoiceDate).ToArray();
            dates = ordered.Select(invoice => invoice.InvoiceDate).ToArray();
            amountPrefixSums = new double[ordered.Length + 1];
            for (var index = 0; index < ordered.Length; index++)
                amountPrefixSums[index + 1] = amountPrefixSums[index] + ordered[index].Amount;
        }

        public InvoiceWindow GetWindow(DateTimeOffset startExclusive, DateTimeOffset endInclusive)
        {
            var startIndex = UpperBound(dates, startExclusive);
            var endIndex = UpperBound(dates, endInclusive);
            return new InvoiceWindow(
                endIndex - startIndex,
                amountPrefixSums[endIndex] - amountPrefixSums[startIndex]);
        }

        public DateTimeOffset? GetLastInvoiceDate(DateTimeOffset cutoff)
        {
            var index = UpperBound(dates, cutoff) - 1;
            return index < 0 ? null : dates[index];
        }

        public bool HasInvoiceAfter(DateTimeOffset cutoff, DateTimeOffset endInclusive) =>
            UpperBound(dates, endInclusive) > UpperBound(dates, cutoff);
    }

    private sealed class CallHistory
    {
        private readonly DateTimeOffset[] dates;
        private readonly long[] completedPrefixSums;
        private readonly long[] otherClosedPrefixSums;
        private readonly long[] durationPrefixSums;
        private readonly long[] durationObservationPrefixSums;

        public CallHistory(IEnumerable<RetentionCallEvent> events)
        {
            var ordered = events.OrderBy(call => call.CallDate).ToArray();
            dates = ordered.Select(call => call.CallDate).ToArray();
            completedPrefixSums = new long[ordered.Length + 1];
            otherClosedPrefixSums = new long[ordered.Length + 1];
            durationPrefixSums = new long[ordered.Length + 1];
            durationObservationPrefixSums = new long[ordered.Length + 1];

            for (var index = 0; index < ordered.Length; index++)
            {
                var call = ordered[index];
                completedPrefixSums[index + 1] =
                    completedPrefixSums[index] + (call.Status == 1 ? 1 : 0);
                otherClosedPrefixSums[index + 1] =
                    otherClosedPrefixSums[index] + (call.Status == 3 ? 1 : 0);
                durationPrefixSums[index + 1] =
                    durationPrefixSums[index] + (call.DurationMinutes ?? 0);
                durationObservationPrefixSums[index + 1] =
                    durationObservationPrefixSums[index] + (call.DurationMinutes.HasValue ? 1 : 0);
            }
        }

        public CallWindow GetWindow(DateTimeOffset startExclusive, DateTimeOffset endInclusive)
        {
            var startIndex = UpperBound(dates, startExclusive);
            var endIndex = UpperBound(dates, endInclusive);
            var durationCount =
                durationObservationPrefixSums[endIndex] - durationObservationPrefixSums[startIndex];
            return new CallWindow(
                completedPrefixSums[endIndex] - completedPrefixSums[startIndex],
                otherClosedPrefixSums[endIndex] - otherClosedPrefixSums[startIndex],
                durationPrefixSums[endIndex] - durationPrefixSums[startIndex],
                durationCount);
        }
    }
}

internal sealed record RetentionInvoiceEvent(
    int CustomerNumber,
    DateTimeOffset InvoiceDate,
    double Amount);

internal sealed record RetentionCallEvent(
    int CustomerNumber,
    DateTimeOffset CallDate,
    int Status,
    int? DurationMinutes);

internal sealed record RetentionTrainingExample(
    string RunId,
    DateTimeOffset CutoffDate,
    DateTimeOffset LabelWindowEnd,
    int CustomerNumber,
    int ComparisonWindowDays,
    long InvoiceCountLast90Days,
    long InvoiceCountSamePeriodLastYear,
    double InvoiceAmountLast90Days,
    double InvoiceAmountSamePeriodLastYear,
    int DaysSinceLastInvoice,
    long CompletedCallCountLast90Days,
    long CompletedCallCountSamePeriodLastYear,
    long OtherClosedCallCountLast90Days,
    long OtherClosedCallCountSamePeriodLastYear,
    double? AverageCallDurationMinutesLast90Days,
    bool AtRisk90d);

internal sealed record RetentionScoringFeature(
    string RunId,
    DateTimeOffset SnapshotTime,
    DateTimeOffset CurrentPeriodStart,
    DateTimeOffset PriorYearPeriodStart,
    DateTimeOffset PriorYearPeriodEnd,
    int ComparisonWindowDays,
    int CustomerNumber,
    string CustomerName,
    long InvoiceCountLast90Days,
    long InvoiceCountSamePeriodLastYear,
    double InvoiceAmountLast90Days,
    double InvoiceAmountSamePeriodLastYear,
    int DaysSinceLastInvoice,
    long CompletedCallCountLast90Days,
    long CompletedCallCountSamePeriodLastYear,
    long OtherClosedCallCountLast90Days,
    long OtherClosedCallCountSamePeriodLastYear,
    double? AverageCallDurationMinutesLast90Days);

internal sealed record RetentionModelPrediction(
    string PredictionId,
    string ModelRunId,
    DateTimeOffset SnapshotTime,
    int CustomerNumber,
    int ComparisonWindowDays,
    long InvoiceCountLast90Days,
    long InvoiceCountSamePeriodLastYear,
    double InvoiceAmountLast90Days,
    double InvoiceAmountSamePeriodLastYear,
    int DaysSinceLastInvoice,
    long CompletedCallCountLast90Days,
    long CompletedCallCountSamePeriodLastYear,
    long OtherClosedCallCountLast90Days,
    long OtherClosedCallCountSamePeriodLastYear,
    double? AverageCallDurationMinutesLast90Days,
    double EstimatedRisk);

internal sealed record RetentionModelPredictionOutcome(
    RetentionModelPrediction Prediction,
    bool? AtRisk90d,
    DateTimeOffset RecordedAt,
    string ResolvedByRunId);

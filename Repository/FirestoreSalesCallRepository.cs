using AllenKerberAutoSupply.Models;
using Google.Cloud.Firestore;
using Microsoft.Extensions.Caching.Memory;

namespace AllenKerberAutoSupply.Data;

public sealed class FirestoreSalesCallRepository(FirestoreDb firestore, IMemoryCache memoryCache) : ISalesCallDataRepository
{
    private long _accountSummaryCacheVersion;

    private async Task<List<SalesCall>> ApplyCustomerStatusAsync(IEnumerable<SalesCall> calls, CancellationToken cancellationToken)
    {
        var customerSnapshot = await firestore.Collection("sales_customers").GetSnapshotAsync(cancellationToken);
        var customerNames = customerSnapshot.Documents
            .Select(SalesFirestoreMapper.MapSalesCustomer)
            .Where(customer => !customer.IsDeleted)
            .Select(customer => customer.CustomerName.Trim())
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var result = calls.Where(call => !call.IsDeleted).ToList();
        foreach (var call in result)
        {
            call.IsProspect = !customerNames.Contains((call.AccountName ?? string.Empty).Trim());
        }

        return result;
    }

    // Sales Reps

    public async Task<SalesCall?> GetCallRecordAsync(int callId, CancellationToken cancellationToken = default)
    {
        var doc = await firestore.Collection("sales_calls").Document(callId.ToString()).GetSnapshotAsync(cancellationToken);
        if (!doc.Exists || doc.ConvertTo<SalesCall>().IsDeleted)
            return null;

        var calls = await ApplyCustomerStatusAsync([SalesFirestoreMapper.MapSalesCall(doc)], cancellationToken);
        return calls[0];
    }

    public async Task<IReadOnlyList<SalesCall>> GetCallRecordsAsync(string salesRepEmail, DateTime fromDate, DateTime toDate, CancellationToken cancellationToken = default)
    {
        string email = (salesRepEmail ?? string.Empty).Trim().ToLowerInvariant();
        var start = Timestamp.FromDateTime(DateTime.SpecifyKind(fromDate.Date, DateTimeKind.Utc));
        var requestedEnd = DateTime.SpecifyKind(toDate.Date.AddDays(1).AddTicks(-1), DateTimeKind.Utc);

        var query = firestore.Collection("sales_calls")
            .WhereIn(nameof(SalesCall.Status), new[] { 1, 3 })
            .WhereGreaterThanOrEqualTo(nameof(SalesCall.CallDate), start)
            .WhereLessThanOrEqualTo(nameof(SalesCall.CallDate), requestedEnd);
        if (!string.IsNullOrWhiteSpace(email))
        {
            query = query.WhereEqualTo(nameof(SalesCall.SalesRepEmail), email);
        }

        var snapshot = await query.GetSnapshotAsync(cancellationToken);

        var calls = snapshot.Documents
            .Select(SalesFirestoreMapper.MapSalesCall)
            .Where(call => !call.IsDeleted)
            .OrderByDescending(c => c.CallDate)
            .ToList();

        return await ApplyCustomerStatusAsync(calls, cancellationToken);
    }

    public async Task<IReadOnlyList<SalesCall>> GetCallRecordsForAccountAsync(string accountName, string salesRepEmail, CancellationToken cancellationToken = default)
    {
        string name = (accountName ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(name))
            return [];

        string email = (salesRepEmail ?? string.Empty).Trim();
        var snapshot = await firestore.Collection("sales_calls")
            .WhereEqualTo(nameof(SalesCall.AccountName), name)
            .GetSnapshotAsync(cancellationToken);

        var calls = snapshot.Documents
            .Select(SalesFirestoreMapper.MapSalesCall)
            .Where(c => !c.IsDeleted)
            .Where(c => string.Equals((c.AccountName ?? string.Empty).Trim(), name, StringComparison.OrdinalIgnoreCase))
            .Where(c => string.IsNullOrWhiteSpace(email) || string.Equals(c.SalesRepEmail, email, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(c => c.CallDate ?? c.CreatedDate)
            .ToList();

        return await ApplyCustomerStatusAsync(calls, cancellationToken);
    }

    public async Task<IReadOnlyList<SalesCall>> GetUpComingCallRecordsAsync(string salesRepEmail, CancellationToken cancellationToken = default)
    {
        string email = (salesRepEmail ?? string.Empty).Trim().ToLowerInvariant();
        var query = firestore.Collection("sales_calls")
            .WhereIn(nameof(SalesCall.Status), new[] { 0, 2 });
        if (!string.IsNullOrWhiteSpace(email))
        {
            query = query.WhereEqualTo(nameof(SalesCall.SalesRepEmail), email);
        }

        var snapshot = await query.GetSnapshotAsync(cancellationToken);
        var calls = snapshot.Documents
            .Select(SalesFirestoreMapper.MapSalesCall)
            .Where(call => !call.IsDeleted)
            .OrderBy(c => c.CallDate)
            .ToList();

        var reps = (await firestore.Collection("sales_reps").GetSnapshotAsync(cancellationToken))
            .Documents
            .Select(SalesFirestoreMapper.MapSalesRep)
            .ToList();
        foreach (var call in calls)
        {
            var rep = reps.FirstOrDefault(r =>
                (!string.IsNullOrWhiteSpace(call.SalesRepEmail) &&
                 string.Equals(r.RepEmail, call.SalesRepEmail, StringComparison.OrdinalIgnoreCase)) ||
                (call.SalesRepId != 0 && r.Id == call.SalesRepId));
            call.RepName = rep?.RepName ?? string.Empty;
        }

        return await ApplyCustomerStatusAsync(calls, cancellationToken);
    }

    public async Task<IReadOnlyList<AccountCallsSummary>> GetCallsByAccountAsync(string salesRepEmail, CancellationToken cancellationToken = default)
    {
        string email = (salesRepEmail ?? string.Empty).Trim().ToLowerInvariant();

        var query = firestore.Collection("sales_calls")
            .WhereEqualTo(nameof(SalesCall.Status), 1);
        if (!string.IsNullOrWhiteSpace(email))
        {
            query = query.WhereEqualTo(nameof(SalesCall.SalesRepEmail), email);
        }

        var snapshot = await query.GetSnapshotAsync(cancellationToken);

        var calls = snapshot.Documents
            .Select(SalesFirestoreMapper.MapSalesCall)
            .Where(call => !call.IsDeleted)
            .ToList();
        calls = await ApplyCustomerStatusAsync(calls, cancellationToken);

        return calls
            .GroupBy(c => new { c.AccountName, c.IsProspect })
            .Select(g => new AccountCallsSummary
            {
                AccountName = g.Key.AccountName,
                IsProspect = g.Key.IsProspect,
                CallCount = g.Count(),
                LatestCall = g.Max(c => c.CallDate?.ToDateTime())
            })
            .OrderBy(a => a.AccountName)
            .ToList();
    }

    public async Task<IReadOnlyList<AccountSummaryResponse>> GetAccountSummaryAsync(string salesRepEmail, CancellationToken cancellationToken = default)
    {
        string email = (salesRepEmail ?? string.Empty).Trim().ToLowerInvariant();
        long cacheVersion = Volatile.Read(ref _accountSummaryCacheVersion);
        string cacheKey = $"sales-call-account-summary:{cacheVersion}:{email}";

        return await memoryCache.GetOrCreateAsync(cacheKey, async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(1);
            return await LoadAccountSummaryAsync(email, cancellationToken);
        }) ?? throw new InvalidOperationException("Account summary cache returned no result.");
    }

    private async Task<IReadOnlyList<AccountSummaryResponse>> LoadAccountSummaryAsync(string email, CancellationToken cancellationToken)
    {

        Query query = firestore.Collection("sales_calls")
            .WhereIn(nameof(SalesCall.Status), new[] { 1, 3 });
        if (!string.IsNullOrWhiteSpace(email))
        {
            query = query.WhereEqualTo(nameof(SalesCall.SalesRepEmail), email);
        }

        var snapshot = await query
            .Select(
                nameof(SalesCall.AccountName),
                nameof(SalesCall.Status),
                nameof(SalesCall.IsDeleted),
                nameof(SalesCall.CallDate),
                nameof(SalesCall.CreatedDate))
            .GetSnapshotAsync(cancellationToken);

        var summariesByAccount = new Dictionary<string, AccountSummaryResponse>();
        foreach (var document in snapshot.Documents)
        {
            var call = SalesFirestoreMapper.MapSalesCall(document);
            if (call.IsDeleted)
                continue;

            if (!summariesByAccount.TryGetValue(call.AccountName, out var summary))
            {
                summary = new AccountSummaryResponse { AccountName = call.AccountName };
                summariesByAccount.Add(call.AccountName, summary);
            }

            summary.TotalCalls++;
            if (call.Status == 1) summary.CompletedCalls++;
            if (call.Status == 0) summary.ScheduledCalls++;

            var callDate = call.CallDate?.ToDateTime() ?? call.CreatedDate?.ToDateTime();
            if (callDate.HasValue && (!summary.LastCallDate.HasValue || callDate > summary.LastCallDate))
            {
                summary.LastCallDate = callDate;
            }
        }

        return summariesByAccount.Values.OrderBy(summary => summary.AccountName).ToList();
    }

    private void InvalidateAccountSummaryCache()
    {
        Interlocked.Increment(ref _accountSummaryCacheVersion);
    }

    public async Task<bool> InsertCallRecordAsync(SalesCall call, CancellationToken cancellationToken = default)
    {
        string accountName = (call.AccountName ?? string.Empty).Trim();
        var latestCallSnapshot = await firestore.Collection("sales_calls")
            .OrderByDescending(nameof(SalesCall.CallID))
            .Limit(1)
            .GetSnapshotAsync(cancellationToken);
        int nextCallId = latestCallSnapshot.Documents.Count > 0
            ? SalesFirestoreMapper.MapSalesCall(latestCallSnapshot.Documents[0]).CallID + 1
            : 1;

        // Check if account name exists in sales_customers to set IsProspect
        var customerSnapshot = await firestore.Collection("sales_customers")
            .WhereEqualTo(nameof(SalesCustomer.CustomerName), accountName)
            .GetSnapshotAsync(cancellationToken);
        bool customerExists = customerSnapshot.Documents
            .Select(SalesFirestoreMapper.MapSalesCustomer)
            .Any(customer => !customer.IsDeleted);

        call.CallID = nextCallId;
        call.CreatedDate ??= Timestamp.GetCurrentTimestamp();
        call.IsProspect = !customerExists;
        call.IsDeleted = false;

        var docRef = firestore.Collection("sales_calls").Document(nextCallId.ToString());
        await docRef.SetAsync(call, cancellationToken: cancellationToken);
        InvalidateAccountSummaryCache();
        return true;
    }

    public async Task<bool> UpdateCallRecordAsync(SalesCall call, CancellationToken cancellationToken = default)
    {
        var docRef = firestore.Collection("sales_calls").Document(call.CallID.ToString());
        var doc = await docRef.GetSnapshotAsync(cancellationToken);
        if (!doc.Exists || doc.ConvertTo<SalesCall>().IsDeleted)
            return false;

        string accountName = (call.AccountName ?? string.Empty).Trim();
        var allCust = await firestore.Collection("sales_customers").GetSnapshotAsync(cancellationToken);
        bool customerExists = allCust.Documents.Any(d =>
        {
            var c = SalesFirestoreMapper.MapSalesCustomer(d);
            return !c.IsDeleted &&
                string.Equals(c.CustomerName, accountName, StringComparison.OrdinalIgnoreCase);
        });
        call.IsProspect = !customerExists;
        call.IsDeleted = false;

        await docRef.SetAsync(call, SetOptions.MergeAll, cancellationToken: cancellationToken);
        InvalidateAccountSummaryCache();
        return true;
    }

    public async Task<bool> DeleteCallRecordAsync(int callId, CancellationToken cancellationToken = default)
    {
        var docRef = firestore.Collection("sales_calls").Document(callId.ToString());
        var doc = await docRef.GetSnapshotAsync(cancellationToken);
        if (!doc.Exists || doc.ConvertTo<SalesCall>().IsDeleted)
            return false;

        await docRef.UpdateAsync(new Dictionary<string, object>
        {
            [nameof(SalesCall.IsDeleted)] = true,
            [nameof(SalesCall.UpdatedAt)] = FieldValue.ServerTimestamp
        }, cancellationToken: cancellationToken);
        InvalidateAccountSummaryCache();
        return true;
    }
}

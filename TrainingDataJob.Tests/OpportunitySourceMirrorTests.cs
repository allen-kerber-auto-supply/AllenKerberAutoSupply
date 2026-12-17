using Google.Cloud.Firestore;
using Xunit;

namespace TrainingDataJob.Tests;

public sealed class OpportunitySourceMirrorTests
{
    [Fact]
    public void GetQueryStart_OverlapsCheckpointByTenMinutes()
    {
        var checkpoint = new DateTimeOffset(2026, 12, 16, 20, 0, 0, TimeSpan.Zero);

        var queryStart = OpportunitySourceMirror.GetQueryStart(checkpoint);

        Assert.Equal(Timestamp.FromDateTimeOffset(checkpoint.AddMinutes(-10)), queryStart);
    }

    [Fact]
    public void CreateDocumentKeyHash_IsStableAndDoesNotExposeDocumentId()
    {
        const string collection = "invoices";
        const string documentId = "302_123456";

        var hash = OpportunitySourceMirror.CreateDocumentKeyHash(collection, documentId);

        Assert.Equal(hash, OpportunitySourceMirror.CreateDocumentKeyHash(collection, documentId));
        Assert.NotEqual(documentId, hash);
        Assert.Equal(64, hash.Length);
        Assert.NotEqual(hash, OpportunitySourceMirror.CreateDocumentKeyHash("sales_calls", documentId));
    }
}

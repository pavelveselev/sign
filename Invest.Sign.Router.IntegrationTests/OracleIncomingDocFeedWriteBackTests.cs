using Invest.Sign.Router.Core.Abstractions;
using Invest.Sign.Router.Core.Discovery;
using Invest.Sign.Router.Core.Model;
using Invest.Sign.Router.IntegrationTests.Infrastructure;
using Invest.Sign.Router.OracleDb;

namespace Invest.Sign.Router.IntegrationTests;

/// <summary>
/// Запись статуса и подписи в Oracle процедурой вьюхи (<see cref="OracleIncomingDocFeed.ExecuteAsync"/>) на реальном
/// Oracle (процедуры заглушки — db/stub).
/// </summary>
[Collection(OracleCollection.Name)]
public sealed class OracleIncomingDocFeedWriteBackTests(OracleFixture db) : IAsyncLifetime
{
    private readonly FakeSignatures _signatures = new();

    public Task InitializeAsync() => DockerAvailability.SkipReason is null ? db.ResetAsync() : Task.CompletedTask;

    public Task DisposeAsync() => Task.CompletedTask;

    [OracleFact]
    public async Task Writes_status_and_signature_and_repeats_idempotently()
    {
        _signatures.Add(1, "wait", new StoredSignature("wait", @"\\share\signed\42.pdf.sig", [1, 2, 3], "abc123"));
        var feed = new Feed(db.Options, _signatures, "sign_contract_v", "sign_contract_set_signed");
        var stage = Stage("contract", "42");

        var first = Assert.IsType<StageOutcome.Done>(await feed.ExecuteAsync(stage, default));
        Assert.IsType<StageOutcome.Done>(await feed.ExecuteAsync(stage, default));   // повтор шага после сбоя

        var row = Assert.Single(await db.QueryExternalAsync<ResultRow>(
            "SELECT doc_type, doc_id, source, status, signature, signature_name, signature_sha256, request_id, calls FROM stub_signature_result"));
        Assert.Equal(("contract", "42", "contract", "SIGNED"), (row.DOC_TYPE, row.DOC_ID, row.SOURCE, row.STATUS));
        Assert.Equal([1, 2, 3], row.SIGNATURE);
        Assert.Equal(("42.pdf.sig", "abc123", "req-1"), (row.SIGNATURE_NAME, row.SIGNATURE_SHA256, row.REQUEST_ID));
        Assert.Equal(2, row.CALLS);
        Assert.Contains("\"procedure\":\"sign_contract_set_signed\"", first.Data);
    }

    [OracleFact]
    public async Task Missing_signature_fails_the_stage_without_calling_the_procedure()
    {
        var feed = new Feed(db.Options, _signatures, "sign_incoming_document_v", "sign_document_set_signed");

        var failed = Assert.IsType<StageOutcome.Failed>(await feed.ExecuteAsync(Stage("document", "doc-1"), default));

        Assert.Contains("Stage 'wait' stored no signature for document document/doc-1", failed.Reason);
        Assert.Empty(await db.QueryExternalAsync<ResultRow>("SELECT doc_id FROM stub_signature_result"));
    }

    [OracleFact]
    public async Task Unknown_procedure_is_a_technical_error()
    {
        _signatures.Add(1, "wait", new StoredSignature("wait", "doc.pdf.sig", [1], "abc"));
        var feed = new Feed(db.Options, _signatures, "sign_incoming_document_v", "no_such_procedure");

        await Assert.ThrowsAnyAsync<Exception>(() => feed.ExecuteAsync(Stage("document", "doc-1"), default));
    }

    [Theory]
    [InlineData("wait", "SIGNED", null)]
    [InlineData("", "SIGNED", "signature stage must not be empty")]
    [InlineData("wait", " ", "status must not be empty")]
    public void Validates_stage_settings(string signatureStage, string status, string? error)
    {
        var feed = new Feed(
            new OracleOptions { ConnectionString = "Data Source=unused", ExternalSchema = "SGN_EXT" },
            _signatures, "sign_document_v", "sign_document_set_signed");

        var errors = feed.ValidateSettings(new FeedWriteBackSettings(signatureStage, status));

        if (error is null)
        {
            Assert.Empty(errors);
        }
        else
        {
            Assert.Contains(error, errors);
        }

        Assert.Contains("expected FeedWriteBackSettings", Assert.Single(feed.ValidateSettings("other")));
    }

    private static StageContext Stage(string docType, string docId) =>
        new(1, 2, "write-back", "req-1",
            new DocumentContext(docId, docType, null, null, "doc.pdf"),
            new FeedWriteBackSettings("wait"),
            null);

    private sealed class Feed(OracleOptions options, IStoredSignatures signatures, string view, string procedure)
        : OracleIncomingDocFeed(options, signatures)
    {
        protected override string View => view;

        protected override string Procedure => procedure;
    }

    private sealed class FakeSignatures : IStoredSignatures
    {
        private readonly Dictionary<(long, string), StoredSignature> _items = [];

        public void Add(long routeId, string stageKey, StoredSignature signature) => _items[(routeId, stageKey)] = signature;

        public Task<StoredSignature?> FindAsync(long routeId, string stageKey, CancellationToken cancellationToken) =>
            Task.FromResult(_items.GetValueOrDefault((routeId, stageKey)));
    }

    // Имена свойств — как колонки Oracle (верхний регистр), чтобы Dapper сопоставил их без настроек.
    private sealed record ResultRow
    {
        public string? DOC_TYPE { get; init; }

        public string? DOC_ID { get; init; }

        public string? SOURCE { get; init; }

        public string? STATUS { get; init; }

        public byte[]? SIGNATURE { get; init; }

        public string? SIGNATURE_NAME { get; init; }

        public string? SIGNATURE_SHA256 { get; init; }

        public string? REQUEST_ID { get; init; }

        public int CALLS { get; init; }
    }
}

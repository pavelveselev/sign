using Invest.Sign.Router.Core.Abstractions;
using Invest.Sign.Router.Core.Model;
using Invest.Sign.Router.IntegrationTests.Infrastructure;
using Invest.Sign.Router.OracleDb;

namespace Invest.Sign.Router.IntegrationTests;

/// <summary>Запись статуса и подписи в Oracle процедурой вьюхи на реальном Oracle (процедуры заглушки — db/stub).</summary>
[Collection(OracleCollection.Name)]
public sealed class OracleWriteBackStageHandlerTests(OracleFixture db) : IAsyncLifetime
{
    private readonly FakeSignatures _signatures = new();

    public Task InitializeAsync() => DockerAvailability.SkipReason is null ? db.ResetAsync() : Task.CompletedTask;

    public Task DisposeAsync() => Task.CompletedTask;

    [OracleFact]
    public async Task Writes_status_and_signature_and_repeats_idempotently()
    {
        _signatures.Add(1, "wait", new StoredSignature("wait", @"\\share\signed\42.pdf.sig", [1, 2, 3], "abc123"));
        var handler = new OracleWriteBackStageHandler(db.Options, _signatures);
        var stage = Stage("sign_contract_set_signed", "contract", "42");

        var first = Assert.IsType<StageOutcome.Done>(await handler.ExecuteAsync(stage, default));
        Assert.IsType<StageOutcome.Done>(await handler.ExecuteAsync(stage, default));   // повтор шага после сбоя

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
        var handler = new OracleWriteBackStageHandler(db.Options, _signatures);

        var failed = Assert.IsType<StageOutcome.Failed>(
            await handler.ExecuteAsync(Stage("sign_document_set_signed", "document", "doc-1"), default));

        Assert.Contains("Stage 'wait' stored no signature for document document/doc-1", failed.Reason);
        Assert.Empty(await db.QueryExternalAsync<ResultRow>("SELECT doc_id FROM stub_signature_result"));
    }

    [OracleFact]
    public async Task Unknown_procedure_is_a_technical_error()
    {
        _signatures.Add(1, "wait", new StoredSignature("wait", "doc.pdf.sig", [1], "abc"));
        var handler = new OracleWriteBackStageHandler(db.Options, _signatures);

        await Assert.ThrowsAnyAsync<Exception>(
            () => handler.ExecuteAsync(Stage("no_such_procedure", "document", "doc-1"), default));
    }

    [Theory]
    [InlineData("sign_document_set_signed", null)]
    [InlineData("pkg.sign_document_set_signed", null)]
    [InlineData("a.b.c", "must be 'name' or 'package.name'")]
    [InlineData("proc; DROP TABLE x", "must be 'name' or 'package.name'")]
    [InlineData("", "must be 'name' or 'package.name'")]
    public void Validates_procedure_name(string procedure, string? error)
    {
        var handler = new OracleWriteBackStageHandler(
            new OracleOptions { ConnectionString = "Data Source=unused", ExternalSchema = "SGN_EXT" }, _signatures);

        var errors = handler.ValidateSettings(new OracleWriteBackStageSettings(procedure, "wait"));

        if (error is null)
        {
            Assert.Empty(errors);
        }
        else
        {
            Assert.Contains(errors, e => e.Contains(error));
        }
    }

    private static StageContext Stage(string procedure, string docType, string docId) =>
        new(1, 2, "write-back", "req-1",
            new DocumentContext(docId, docType, null, null, "doc.pdf"),
            new OracleWriteBackStageSettings(procedure, "wait"),
            null);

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

using System.Security.Cryptography;
using Invest.Sign.Router.Core.Abstractions;
using Invest.Sign.Router.Core.Discovery;
using Invest.Sign.Router.Core.Engine;
using Invest.Sign.Router.Core.Routing;
using Invest.Sign.Router.Infrastructure.Stages;
using Invest.Sign.Router.IntegrationTests.Infrastructure;
using Invest.Sign.Router.PosDb;

namespace Invest.Sign.Router.IntegrationTests;

/// <summary>
/// Реальный путь документа на Postgres: обнаружение, перемещение файла на подписание, ожидание файла и подписи,
/// перемещение в финальный каталог, подпись в <c>sign_signature</c>, история статусов.
/// </summary>
[Collection(PostgresCollection.Name)]
public sealed class PostgresFileSigningScenarioTests(PostgresFixture db) : IAsyncLifetime
{
    /// <summary>Лента вьюхи без Oracle: документы в этом тесте приходят из <see cref="ListIncomingDocumentSource"/>.</summary>
    private sealed class IncomingFeed : IIncomingDocFeed
    {
        public string SourceView => "sign_incoming_document_v";

        public Task<IReadOnlyList<IncomingDocument>> ReadAsync(int limit, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<StageOutcome> ExecuteAsync(StageContext stage, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class DocumentRoute : SigningRoute<IncomingFeed>
    {
        public override string Code => "document";

        public override IReadOnlyList<RouteVersion> Versions { get; } = [new(1, new SendStage(), new WaitStage())];

        private sealed class SendStage : SendToSigningStage
        {
            public override string Key => "send";
        }

        private sealed class WaitStage : WaitSignedStage
        {
            public override string Key => "wait";

            public override TimeSpan? Timeout => TimeSpan.FromDays(1);
        }
    }

    private readonly string _base = Directory.CreateTempSubdirectory("sgn-pg-").FullName;
    private readonly ListIncomingDocumentSource _incoming = new();
    private PostgresUnitOfWorkFactory _factory = null!;
    private FileSigningOptions _dirs = null!;
    private SigningEngine _engine = null!;

    public async Task InitializeAsync()
    {
        if (DockerAvailability.SkipReason is not null)
        {
            return;
        }

        await db.ResetAsync();
        _factory = new PostgresUnitOfWorkFactory(db.Options);
        _dirs = new FileSigningOptions
        {
            SourceDirectory = Path.Combine(_base, "source"),
            SigningDirectory = Path.Combine(_base, "signing"),
            SignedDirectory = Path.Combine(_base, "signed"),
            FinalDirectory = Path.Combine(_base, "final"),
        };
        _engine = new SigningEngine(
            _factory,
            _incoming,
            new NoFiles(),
            new StageHandlerRegistry(new SendToSigningStageHandler(_dirs), new WaitSignedStageHandler(_dirs), new IncomingFeed()),
            new RouteRegistry([new DocumentRoute()]),
            new EngineOptions(),
            "replica-a");
    }

    public async Task DisposeAsync()
    {
        if (DockerAvailability.SkipReason is null)
        {
            await _factory.DisposeAsync();
        }

        Directory.Delete(_base, recursive: true);
    }

    [PostgresFact]
    public async Task Document_goes_through_directories_and_its_signature_is_stored()
    {
        Directory.CreateDirectory(_dirs.SourceDirectory);
        await File.WriteAllTextAsync(Path.Combine(_dirs.SourceDirectory, "doc.pdf"), "original");
        _incoming.Documents.Add(new IncomingDocument(
            "sign_incoming_document_v", "doc-1", "document", "doc.pdf", null, null, DateTimeOffset.UtcNow));

        var discovery = await _engine.DiscoverAsync(default);
        Assert.Equal(1, discovery.Created);
        var routeId = await db.ScalarAsync<long>("SELECT id FROM doc_sign.sign_document WHERE external_doc_id = 'doc-1'");

        await StepAsync(routeId);   // вход в этап "send"
        await StepAsync(routeId);   // файл перемещён на подписание, этап выполнен
        Assert.True(File.Exists(Path.Combine(_dirs.SigningDirectory, "doc.pdf")));
        Assert.False(File.Exists(Path.Combine(_dirs.SourceDirectory, "doc.pdf")));

        Assert.Equal("DONE", await db.ScalarAsync<string>("SELECT stage_state FROM doc_sign.sign_document"));

        await StepAsync(routeId);   // вход в этап "wait"
        await StepAsync(routeId);   // подписи ещё нет
        Assert.Equal("wait", await db.ScalarAsync<string>("SELECT stage_key FROM doc_sign.sign_document"));
        Assert.Contains("doc.pdf", await db.ScalarAsync<string>("SELECT stage_results::json ->> 'send' FROM doc_sign.sign_document"));
        Assert.Equal("WAITING", await db.ScalarAsync<string>("SELECT stage_state FROM doc_sign.sign_document"));

        // ПО подписания забирает файл и кладёт подписанный файл и подпись.
        var signature = "detached signature"u8.ToArray();
        Directory.CreateDirectory(_dirs.SignedDirectory);
        File.Move(Path.Combine(_dirs.SigningDirectory, "doc.pdf"), Path.Combine(_dirs.SignedDirectory, "doc.pdf"));
        await File.WriteAllBytesAsync(Path.Combine(_dirs.SignedDirectory, "doc.pdf.sig"), signature);

        await StepAsync(routeId);   // файлы перемещены в финальный каталог, подпись сохранена
        await StepAsync(routeId);   // этапов больше нет: маршрут завершён

        Assert.True(File.Exists(Path.Combine(_dirs.FinalDirectory, "doc.pdf")));
        Assert.True(File.Exists(Path.Combine(_dirs.FinalDirectory, "doc.pdf.sig")));
        Assert.Equal(signature, await db.ScalarAsync<byte[]>("SELECT content FROM doc_sign.sign_signature"));
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(signature)),
            await db.ScalarAsync<string>("SELECT sha256 FROM doc_sign.sign_signature"));

        var history = await new DocumentStatusReader(_factory).GetAsync("document", "doc-1", default);
        Assert.NotNull(history);
        Assert.Equal(("COMPLETED", "wait", "DONE"), (history.Status, history.StageKey, history.StageState));
        Assert.Equal(
            new (string, string, string?, string?)[]
            {
                (AuditEventTypes.RouteCreated, "ACTIVE", null, null),
                (AuditEventTypes.StageEntered, "ACTIVE", "send", "PENDING"),
                (AuditEventTypes.StageDone, "ACTIVE", "send", "DONE"),
                (AuditEventTypes.StageEntered, "ACTIVE", "wait", "PENDING"),
                (AuditEventTypes.StageWaiting, "ACTIVE", "wait", "WAITING"),
                (AuditEventTypes.StageDone, "ACTIVE", "wait", "DONE"),
                (AuditEventTypes.RouteFinished, "COMPLETED", "wait", "DONE"),
            },
            history.History.Select(h => (h.EventType, h.Status, h.StageKey, h.StageState)));
    }

    [PostgresFact]
    public async Task Rediscovery_does_not_create_the_document_twice()
    {
        _incoming.Documents.Add(new IncomingDocument("sign_incoming_document_v", "doc-1", "document", null, null, null, DateTimeOffset.UtcNow));

        Assert.Equal(1, (await _engine.DiscoverAsync(default)).Created);
        var second = await _engine.DiscoverAsync(default);

        Assert.Equal((0, 1), (second.Created, second.AlreadyExisting));
    }

    private async Task StepAsync(long routeId)
    {
        var result = await _engine.ProcessAsync(routeId, default);
        Assert.True(result.Outcome == StepOutcome.Advanced, $"Expected Advanced, got {result.Outcome}: {result.Error}");
    }

    private sealed class ListIncomingDocumentSource : IIncomingDocumentSource
    {
        public List<IncomingDocument> Documents { get; } = [];

        public Task<IncomingDocumentBatch> GetNewAsync(int limit, CancellationToken cancellationToken) =>
            Task.FromResult(IncomingDocumentBatch.Of(Documents.Take(limit).ToList()));
    }

    private sealed class NoFiles : ISignedFileSource
    {
        public Task<byte[]> ReadAsync(string fileRef, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The file signing stage passes the signature itself.");
    }
}

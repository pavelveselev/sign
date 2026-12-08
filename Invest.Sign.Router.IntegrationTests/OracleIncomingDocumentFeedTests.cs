using System.Text.Json;
using Invest.Sign.Router.Core.Discovery;
using Invest.Sign.Router.Core.Model;
using Invest.Sign.Router.IntegrationTests.Infrastructure;
using Invest.Sign.Router.OracleDb;

namespace Invest.Sign.Router.IntegrationTests;

/// <summary>
/// Постраничное чтение вьюх входящих документов по <c>(created_at, doc_type, doc_id)</c> и сборка атрибутов из
/// дополнительных колонок на реальном Oracle.
/// </summary>
[Collection(OracleCollection.Name)]
public sealed class OracleIncomingDocumentFeedTests(OracleFixture db) : IAsyncLifetime
{
    public Task InitializeAsync() => DockerAvailability.SkipReason is null ? db.ResetAsync() : Task.CompletedTask;

    public Task DisposeAsync() => Task.CompletedTask;

    [OracleFact]
    public async Task Pages_by_created_at_doc_type_and_doc_id_with_sub_second_precision()
    {
        // Одинаковое время до микросекунд: позиция в ленте различает строки по типу и doc_id.
        foreach (var (id, type) in new[] { ("b", "document"), ("a", "document"), ("c", "document"), ("a", "addendum"), ("a", "other") })
        {
            await db.ExecuteExternalAsync(
                """
                INSERT INTO stub_incoming_document (doc_id, doc_type, file_name, created_at)
                VALUES (:id, :type, :id || '.pdf', TIMESTAMP '2026-11-01 10:00:00.123456 +00:00')
                """,
                new { id, type });
        }

        await db.ExecuteExternalAsync(
            """
            INSERT INTO stub_incoming_document (doc_id, doc_type, created_at)
            VALUES ('early', 'document', TIMESTAMP '2026-11-01 10:00:00.123455 +00:00')
            """);

        // Тип "other" не читается: у него нет маршрута на эту вьюху.
        var feed = new OracleIncomingDocumentFeed(db.Options, "SIGN_INCOMING_DOCUMENT_V", ["document", "addendum"]);
        Assert.Equal("sign_incoming_document_v", feed.SourceView);

        var first = await feed.ReadAsync(null, null, 3, default);
        Assert.Equal(["document/early", "addendum/a", "document/a"], first.Select(Key));
        Assert.Equal(123456, first[1].CreatedAt.Ticks % TimeSpan.TicksPerSecond / 10);
        Assert.Equal("a.pdf", first[1].FileName);
        Assert.Null(first[0].FileName);
        Assert.Null(first[1].Attributes);
        Assert.All(first, d => Assert.Equal("sign_incoming_document_v", d.SourceView));

        var last = first[^1];
        var second = await feed.ReadAsync(null, new FeedPosition(last.CreatedAt, last.DocType, last.DocId), 3, default);
        Assert.Equal(["document/b", "document/c"], second.Select(Key));

        var since = await feed.ReadAsync(first[1].CreatedAt, null, 10, default);
        Assert.Equal(["addendum/a", "document/a", "document/b", "document/c"], since.Select(Key));
    }

    [OracleFact]
    public async Task Additional_columns_become_attributes()
    {
        await db.ExecuteExternalAsync(
            """
            INSERT INTO stub_contract (
                doc_id, doc_type, file_name, content_hash, created_at,
                amount, counterparty, signed_until, registered_at, approved_at, rate, note)
            VALUES (
                42, 'contract', '\\share\contracts\42.pdf', 'abc', TIMESTAMP '2026-11-01 10:00:00 +00:00',
                1234.5, 'ООО "Ромашка"', DATE '2026-12-31', TIMESTAMP '2026-11-01 10:00:00.5',
                TIMESTAMP '2026-11-01 10:00:00 +03:00', 0.25, 'длинный текст')
            """);
        await db.ExecuteExternalAsync(
            """
            INSERT INTO stub_contract (doc_id, doc_type, created_at)
            VALUES (7, 'contract', TIMESTAMP '2026-11-02 10:00:00 +00:00')
            """);

        var feed = new OracleIncomingDocumentFeed(db.Options, "sign_contract_v", ["contract"]);
        var rows = await feed.ReadAsync(null, null, 10, default);

        Assert.Equal(["42", "7"], rows.Select(d => d.DocId));
        var full = rows[0];
        Assert.Equal((@"\\share\contracts\42.pdf", "abc"), (full.FileName, full.ContentHash));

        using var json = JsonDocument.Parse(full.Attributes!);
        var a = json.RootElement;
        Assert.Equal(
            ["amount", "counterparty", "signed_until", "registered_at", "approved_at", "rate", "note"],
            a.EnumerateObject().Select(p => p.Name));
        Assert.Equal(JsonValueKind.Number, a.GetProperty("amount").ValueKind);
        Assert.Equal(1234.5m, a.GetProperty("amount").GetDecimal());
        Assert.Equal("ООО \"Ромашка\"", a.GetProperty("counterparty").GetString());
        Assert.Equal("2026-12-31T00:00:00", a.GetProperty("signed_until").GetString());
        Assert.Equal("2026-11-01T10:00:00.5", a.GetProperty("registered_at").GetString());
        Assert.Equal("2026-11-01T07:00:00Z", a.GetProperty("approved_at").GetString());
        Assert.Equal(0.25, a.GetProperty("rate").GetDouble());
        Assert.Equal("длинный текст", a.GetProperty("note").GetString());

        // Атрибуты читаются условиями маршрута через DocumentContext.
        var context = new DocumentContext(full.DocId, full.DocType, full.Attributes, full.ContentHash, full.FileName);
        Assert.Equal(1234.5m, context.GetDecimal("amount"));

        // Пустые колонки — null в JSON: условие увидит «атрибута нет».
        var empty = new DocumentContext(rows[1].DocId, rows[1].DocType, rows[1].Attributes, null);
        Assert.False(empty.Has("amount"));
        Assert.Null(empty.GetDecimalOrNull("amount"));
    }

    [OracleFact]
    public async Task Missing_view_is_reported_clearly()
    {
        var feed = new OracleIncomingDocumentFeed(db.Options, "no_such_v", ["document"]);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => feed.ReadAsync(null, null, 10, default));

        Assert.Contains("no_such_v is not found or the service account has no SELECT privilege", ex.Message);
    }

    private static string Key(Core.Abstractions.IncomingDocument d) => $"{d.DocType}/{d.DocId}";
}

using System.Text.Json;
using Invest.Sign.Router.Core.Abstractions;
using Invest.Sign.Router.Core.Discovery;
using Invest.Sign.Router.Core.Model;
using Invest.Sign.Router.IntegrationTests.Infrastructure;
using Invest.Sign.Router.OracleDb;
using Oracle.ManagedDataAccess.Client;

namespace Invest.Sign.Router.IntegrationTests;

/// <summary>
/// Постраничное чтение вьюх входящих документов по <c>(created_at, doc_type, doc_id)</c> и сборка атрибутов из
/// колонок, объявленных классом ленты, на реальном Oracle.
/// </summary>
[Collection(OracleCollection.Name)]
public sealed class OracleIncomingDocFeedTests(OracleFixture db) : IAsyncLifetime
{
    public Task InitializeAsync() => DockerAvailability.SkipReason is null ? db.ResetAsync() : Task.CompletedTask;

    public Task DisposeAsync() => Task.CompletedTask;

    [OracleFact]
    public async Task Reads_the_oldest_rows_by_created_at_doc_type_and_doc_id_up_to_the_limit()
    {
        // Одинаковое время до микросекунд: порядок различает строки по типу и doc_id.
        foreach (var (id, type) in new[] { ("b", "document"), ("a", "document"), ("c", "document"), ("a", "addendum") })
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

        var feed = new IncomingFeed(db.Options);
        Assert.Equal("sign_incoming_document_v", feed.SourceView);

        var first = await feed.ReadAsync(3, default);
        Assert.Equal(["document/early", "addendum/a", "document/a"], first.Select(Key));
        Assert.Equal(123456, first[1].CreatedAt.Ticks % TimeSpan.TicksPerSecond / 10);
        Assert.Equal("a.pdf", first[1].FileName);
        Assert.Null(first[0].FileName);
        Assert.Null(first[1].Attributes);
        Assert.All(first, d => Assert.Equal("sign_incoming_document_v", d.SourceView));

        var all = await feed.ReadAsync(10, default);
        Assert.Equal(["document/early", "addendum/a", "document/a", "document/b", "document/c"], all.Select(Key));
    }

    [OracleFact]
    public async Task Declared_columns_become_attributes()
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

        var rows = await new ContractFeed(db.Options).ReadAsync(10, default);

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
    public async Task Undeclared_columns_are_not_read()
    {
        await db.ExecuteExternalAsync(
            """
            INSERT INTO stub_contract (doc_id, doc_type, created_at, amount, note)
            VALUES (1, 'contract', TIMESTAMP '2026-11-01 10:00:00 +00:00', 10, 'x')
            """);

        var row = Assert.Single(await new ContractAmountFeed(db.Options).ReadAsync(10, default));

        Assert.Equal("""{"amount":10}""", row.Attributes);
    }

    [OracleFact]
    public async Task Missing_view_is_an_oracle_error()
    {
        var feed = new MissingViewFeed(db.Options);

        var ex = await Assert.ThrowsAsync<OracleException>(() => feed.ReadAsync(10, default));

        Assert.Equal(942, ex.Number);   // ORA-00942: table or view does not exist
    }

    [Theory]
    [InlineData("view; DROP TABLE x", "sign_document_set_signed", "view 'view; DROP TABLE x' must be an unquoted Oracle identifier")]
    [InlineData("sign_contract_v", "a.b.c", "procedure 'a.b.c' must be 'name' or 'package.name'")]
    [InlineData("sign_contract_v", "proc; DROP TABLE x", "procedure 'proc; DROP TABLE x' must be 'name' or 'package.name'")]
    [InlineData("sign_contract_v", "", "procedure '' must be 'name' or 'package.name'")]
    public void Invalid_feed_class_fails_on_first_use(string view, string procedure, string error)
    {
        var feed = new ConfigurableFeed(Unused, view, procedure, []);

        var ex = Assert.Throws<InvalidOperationException>(() => feed.SourceView);

        Assert.Contains($"Feed ConfigurableFeed is invalid: {error}", ex.Message);
    }

    [Theory]
    [InlineData("doc_id", "is a base column")]
    [InlineData("amount; DROP", "must be an unquoted Oracle identifier")]
    public void Invalid_attribute_column_is_rejected(string column, string error)
    {
        var feed = new ConfigurableFeed(Unused, "sign_contract_v", "sign_contract_set_signed", [FeedAttribute.String(column)]);

        var ex = Assert.Throws<InvalidOperationException>(() => feed.SourceView);

        Assert.Contains(error, ex.Message);
    }

    [Fact]
    public void Duplicate_attribute_column_is_rejected()
    {
        var feed = new ConfigurableFeed(
            Unused, "sign_contract_v", "sign_contract_set_signed", [FeedAttribute.Number("amount"), FeedAttribute.String("AMOUNT")]);

        var ex = Assert.Throws<InvalidOperationException>(() => feed.SourceView);

        Assert.Contains("attribute column 'amount' is listed more than once", ex.Message);
    }

    [Fact]
    public void Feed_view_is_lower_case()
    {
        Assert.Equal("sign_contract_v", new ConfigurableFeed(Unused, "SIGN_CONTRACT_V", "p", []).SourceView);
    }

    private static readonly OracleOptions Unused = new() { ConnectionString = "Data Source=unused", ExternalSchema = "SGN_EXT" };

    private static string Key(IncomingDocument d) => $"{d.DocType}/{d.DocId}";

    private sealed class IncomingFeed(OracleOptions options) : OracleIncomingDocFeed(options, NoSignatures.Instance)
    {
        protected override string View => "SIGN_INCOMING_DOCUMENT_V";

        protected override string Procedure => "sign_document_set_signed";
    }

    private sealed class ContractFeed(OracleOptions options) : OracleIncomingDocFeed(options, NoSignatures.Instance)
    {
        protected override string View => "sign_contract_v";

        protected override string Procedure => "sign_contract_set_signed";

        protected override IReadOnlyList<FeedAttribute> Attributes { get; } =
        [
            FeedAttribute.Number("amount"),
            FeedAttribute.String("counterparty"),
            FeedAttribute.Date("signed_until"),
            FeedAttribute.Timestamp("registered_at"),
            FeedAttribute.TimestampWithTimeZone("approved_at"),
            FeedAttribute.BinaryNumber("rate"),
            FeedAttribute.String("note"),
        ];
    }

    private sealed class ContractAmountFeed(OracleOptions options) : OracleIncomingDocFeed(options, NoSignatures.Instance)
    {
        protected override string View => "sign_contract_v";

        protected override string Procedure => "sign_contract_set_signed";

        protected override IReadOnlyList<FeedAttribute> Attributes => [FeedAttribute.Number("amount")];
    }

    private sealed class MissingViewFeed(OracleOptions options) : OracleIncomingDocFeed(options, NoSignatures.Instance)
    {
        protected override string View => "no_such_v";

        protected override string Procedure => "sign_document_set_signed";
    }

    private sealed class ConfigurableFeed(
        OracleOptions options, string view, string procedure, IReadOnlyList<FeedAttribute> attributes)
        : OracleIncomingDocFeed(options, NoSignatures.Instance)
    {
        protected override string View => view;

        protected override string Procedure => procedure;

        protected override IReadOnlyList<FeedAttribute> Attributes => attributes;
    }

    private sealed class NoSignatures : IStoredSignatures
    {
        public static readonly NoSignatures Instance = new();

        public Task<StoredSignature?> FindAsync(long routeId, string stageKey, CancellationToken cancellationToken) =>
            Task.FromResult<StoredSignature?>(null);
    }
}

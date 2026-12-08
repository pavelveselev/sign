using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Invest.Sign.Router.Core.Abstractions;
using Invest.Sign.Router.Core.Discovery;
using Invest.Sign.Router.Core.Routing;
using Oracle.ManagedDataAccess.Client;

namespace Invest.Sign.Router.OracleDb;

/// <summary>
/// Лента одной вьюхи входящих документов в Oracle. Наследник — небольшой класс на вьюху: имя вьюхи
/// (<see cref="View"/>), её процедура простановки статуса (<see cref="Procedure"/>) и дополнительные колонки
/// (<see cref="Attributes"/>). Регистрируется в DI под своим типом; маршруты ссылаются на него через
/// <see cref="SigningRoute{TDocFeed}"/>.
/// </summary>
/// <example>
/// <code>
/// public sealed class ContractFeed(OracleOptions options, IStoredSignatures signatures)
///     : OracleIncomingDocFeed(options, signatures)
/// {
///     protected override string View => "sign_contract_v";
///
///     protected override string Procedure => "sign_contract_set_signed";
///
///     protected override IReadOnlyList&lt;FeedAttribute&gt; Attributes { get; } =
///         [FeedAttribute.Number("amount"), FeedAttribute.String("counterparty")];
/// }
/// </code>
/// </example>
/// <remarks>
/// <para>
/// <b>Чтение</b> (<see cref="ReadAsync"/>): первые строки вьюхи по <c>(created_at, doc_type, doc_id)</c>; сверка с
/// водяным знаком и известными документами — на стороне сервиса. Базовые колонки (db/contract) становятся полями
/// документа, колонки <see cref="Attributes"/> — JSON-объектом атрибутов. Строки упорядочиваются побайтно
/// (<c>NLSSORT … BINARY</c>), чтобы порядок не зависел от языковых настроек сессии.
/// </para>
/// <para>
/// <b>Запись результата</b> (<see cref="ExecuteAsync"/>, этап <see cref="SigningRoute{TDocFeed}.WriteBackStage"/>):
/// вызывает <see cref="Procedure"/> в отдельной транзакции Oracle и фиксирует её. Процедура обязана быть
/// идемпотентной: если сервис упадёт после фиксации в Oracle, но до фиксации перехода, шаг повторится с теми же
/// аргументами (включая <c>p_request_id</c>). Ошибка Oracle — техническая ошибка с повтором; отсутствие подписи —
/// бизнес-ошибка: повтор её не исправит.
/// </para>
/// </remarks>
public abstract class OracleIncomingDocFeed : IIncomingDocFeed
{
    private readonly OracleOptions _options;
    private readonly IStoredSignatures _signatures;
    private readonly Lazy<FeedLayout> _layout;

    protected OracleIncomingDocFeed(OracleOptions options, IStoredSignatures signatures)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(signatures);
        options.EnsureValid();
        _options = options;
        _signatures = signatures;

        // Свойства наследника читаются не в конструкторе, а при первом обращении (движок обращается к SourceView при
        // запуске): так ошибка в классе ленты останавливает запуск.
        _layout = new Lazy<FeedLayout>(() => FeedLayout.Create(GetType().Name, View, Procedure, Attributes ?? []));
    }

    /// <summary>Вьюха во внешней схеме (<c>Oracle:ExternalSchema</c>); идентификатор без кавычек.</summary>
    protected abstract string View { get; }

    /// <summary>
    /// Процедура простановки статуса этой вьюхи во внешней схеме: имя или <c>пакет.имя</c>, идентификаторы без кавычек.
    /// Контракт процедуры — db/contract.
    /// </summary>
    protected abstract string Procedure { get; }

    /// <summary>
    /// Дополнительные колонки вьюхи, которые становятся атрибутами документа (ключ — имя колонки в нижнем регистре).
    /// Колонки, которых здесь нет, не читаются.
    /// </summary>
    protected virtual IReadOnlyList<FeedAttribute> Attributes => [];

    /// <exception cref="InvalidOperationException">Вьюха, процедура или колонки класса ленты заданы некорректно.</exception>
    public string SourceView => _layout.Value.View;

    public async Task<IReadOnlyList<IncomingDocument>> ReadAsync(int limit, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        var layout = _layout.Value;

        await using var connection = new OracleConnection(_options.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.BindByName = true;
        command.CommandTimeout = _options.CommandTimeoutSeconds;
        command.CommandText = $"""
            SELECT {layout.SelectList}
              FROM {_options.ExternalSchema}.{layout.View} d
             ORDER BY {FeedLayout.CreatedAt}, {Binary(FeedLayout.DocType)}, {Binary(FeedLayout.DocId)}
             FETCH FIRST :limit ROWS ONLY
            """;
        command.Parameters.Add(P.Int("limit", limit));

        var result = new List<IncomingDocument>();
        await using var reader = (OracleDataReader)await command.ExecuteReaderAsync(cancellationToken);

        // NUMBER точнее decimal: такие значения округляются, а не обрывают чтение всей ленты.
        reader.SuppressGetDecimalInvalidCastException = true;
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(new IncomingDocument(
                layout.View,
                reader.GetString(0),
                reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                layout.ReadAttributes(reader),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                OracleTime.FromUtc(reader.GetDateTime(4))));
        }

        return result;
    }

    /// <summary>Ставит документу статус и записывает подпись процедурой <see cref="Procedure"/>.</summary>
    public async Task<StageOutcome> ExecuteAsync(StageContext stage, CancellationToken cancellationToken)
    {
        var settings = stage.GetSettings<FeedWriteBackSettings>();
        var procedure = _layout.Value.Procedure;
        var signature = await _signatures.FindAsync(stage.RouteId, settings.SignatureStage, cancellationToken);
        if (signature is null)
        {
            return new StageOutcome.Failed(
                $"Stage '{settings.SignatureStage}' stored no signature for document "
                + $"{stage.Document.DocType}/{stage.Document.ExternalDocId}.");
        }

        await using var connection = new OracleConnection(_options.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = (OracleTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.BindByName = true;
        command.CommandTimeout = _options.CommandTimeoutSeconds;

        // Именованная передача аргументов: порядок параметров процедуры не важен.
        command.CommandText = $"""
            BEGIN
              {_options.ExternalSchema}.{procedure}(
                p_doc_id           => :p_doc_id,
                p_doc_type         => :p_doc_type,
                p_status           => :p_status,
                p_signature        => :p_signature,
                p_signature_name   => :p_signature_name,
                p_signature_sha256 => :p_signature_sha256,
                p_request_id       => :p_request_id);
            END;
            """;
        command.Parameters.AddRange(new OracleParameter[]
        {
            P.Str("p_doc_id", stage.Document.ExternalDocId),
            P.Str("p_doc_type", stage.Document.DocType),
            P.Str("p_status", settings.Status),
            new("p_signature", OracleDbType.Blob) { Value = signature.Content },
            // Разделители обоих видов независимо от ОС: путь мог прийти с общего ресурса Windows (\\share\...).
            P.Str("p_signature_name", signature.SourceRef[(signature.SourceRef.LastIndexOfAny(['/', '\\']) + 1)..]),
            P.Str("p_signature_sha256", signature.Sha256),
            P.Str("p_request_id", stage.RequestId),
        });

        await command.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return new StageOutcome.Done(Data: JsonSerializer.Serialize(new
        {
            procedure,
            status = settings.Status,
            signatureSha256 = signature.Sha256,
        }));
    }

    public IReadOnlyList<string> ValidateSettings(object? settings)
    {
        if (settings is not FeedWriteBackSettings s)
        {
            return [$"expected {nameof(FeedWriteBackSettings)}, got {settings?.GetType().Name ?? "null"}"];
        }

        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(s.SignatureStage))
        {
            errors.Add("signature stage must not be empty");
        }

        if (string.IsNullOrWhiteSpace(s.Status))
        {
            errors.Add("status must not be empty");
        }

        return errors;
    }

    public override string ToString() => $"{GetType().Name} ({View})";

    private static string Binary(string expression) => $"NLSSORT({expression}, 'NLS_SORT=BINARY')";
}

/// <summary>Дополнительная колонка вьюхи: имя колонки и как её значение попадает в JSON атрибутов.</summary>
/// <param name="Column">Колонка вьюхи; идентификатор без кавычек. Ключ атрибута — имя в нижнем регистре.</param>
public sealed record FeedAttribute(string Column, FeedAttributeKind Kind)
{
    /// <summary><c>VARCHAR2</c>, <c>NVARCHAR2</c>, <c>CHAR</c>, <c>NCHAR</c>, <c>CLOB</c>, <c>NCLOB</c> → строка.</summary>
    public static FeedAttribute String(string column) => new(column, FeedAttributeKind.String);

    /// <summary><c>NUMBER</c>, <c>FLOAT</c> → число (больше 28 значащих цифр округляются).</summary>
    public static FeedAttribute Number(string column) => new(column, FeedAttributeKind.Number);

    /// <summary><c>BINARY_FLOAT</c>, <c>BINARY_DOUBLE</c> → число (<c>NaN</c>, <c>Inf</c> — строкой).</summary>
    public static FeedAttribute BinaryNumber(string column) => new(column, FeedAttributeKind.BinaryNumber);

    /// <summary><c>DATE</c> → строка <c>yyyy-MM-ddTHH:mm:ss</c> без часового пояса.</summary>
    public static FeedAttribute Date(string column) => new(column, FeedAttributeKind.Date);

    /// <summary><c>TIMESTAMP</c> → строка <c>yyyy-MM-ddTHH:mm:ss[.fffffff]</c> без часового пояса.</summary>
    public static FeedAttribute Timestamp(string column) => new(column, FeedAttributeKind.Timestamp);

    /// <summary><c>TIMESTAMP WITH [LOCAL] TIME ZONE</c> → строка в UTC <c>yyyy-MM-ddTHH:mm:ss[.fffffff]Z</c>.</summary>
    public static FeedAttribute TimestampWithTimeZone(string column) => new(column, FeedAttributeKind.TimestampWithTimeZone);
}

/// <summary>Как значение колонки вьюхи передаётся в JSON атрибутов документа.</summary>
public enum FeedAttributeKind
{
    String,
    Number,
    BinaryNumber,
    Date,
    Timestamp,
    TimestampWithTimeZone,
}

/// <summary>
/// Проверенное описание ленты: вьюха, процедура, список выборки. В выборке сначала идут базовые колонки
/// (doc_id, doc_type, file_name, content_hash, created_at), затем дополнительные.
/// </summary>
internal sealed class FeedLayout
{
    /// <summary>Идентификатор документа строкой: <c>NUMBER</c> приводится к десятичной строке.</summary>
    public const string DocId = "TO_CHAR(d.doc_id)";

    public const string DocType = "d.doc_type";

    /// <summary><c>created_at</c> в UTC.</summary>
    public const string CreatedAt = "SYS_EXTRACT_UTC(d.created_at)";

    private const int FirstExtra = 5;

    private readonly IReadOnlyList<FeedAttribute> _extras;
    private readonly IReadOnlyList<string> _keys;

    private FeedLayout(string view, string procedure, IReadOnlyList<FeedAttribute> extras)
    {
        View = view;
        Procedure = procedure;
        _extras = extras;
        _keys = extras.Select(c => c.Column.ToLowerInvariant()).ToArray();
        SelectList = string.Join(", ", new[] { DocId, DocType, "d.file_name", "d.content_hash", CreatedAt }
            .Concat(extras.Select(c => c.Kind == FeedAttributeKind.TimestampWithTimeZone
                ? $"SYS_EXTRACT_UTC(d.{c.Column})"
                : $"d.{c.Column}")));
    }

    /// <summary>Вьюха в нижнем регистре.</summary>
    public string View { get; }

    public string Procedure { get; }

    public string SelectList { get; }

    /// <exception cref="InvalidOperationException">Имя вьюхи, процедуры или колонки не годится для подстановки в SQL.</exception>
    public static FeedLayout Create(string feed, string view, string procedure, IReadOnlyList<FeedAttribute> attributes)
    {
        // Имена подставляются прямо в текст SQL, поэтому ограничены безопасными идентификаторами.
        var errors = new List<string>();
        if (!DatabaseIdentifier.IsValid(view))
        {
            errors.Add($"view '{view}' must be an unquoted Oracle identifier");
        }

        var parts = procedure?.Split('.') ?? [];
        if (parts.Length is < 1 or > 2 || !parts.All(DatabaseIdentifier.IsValid))
        {
            errors.Add($"procedure '{procedure}' must be 'name' or 'package.name' of unquoted Oracle identifiers");
        }

        foreach (var attribute in attributes)
        {
            if (attribute is null || !DatabaseIdentifier.IsValid(attribute.Column))
            {
                errors.Add($"attribute column '{attribute?.Column}' must be an unquoted Oracle identifier");
            }
            else if (IncomingViewColumns.All.Contains(attribute.Column, StringComparer.OrdinalIgnoreCase))
            {
                errors.Add($"attribute column '{attribute.Column}' is a base column");
            }
            else if (!Enum.IsDefined(attribute.Kind))
            {
                errors.Add($"attribute column '{attribute.Column}' has unknown kind {attribute.Kind}");
            }
        }

        errors.AddRange(attributes
            .Where(a => a is not null)
            .GroupBy(a => a.Column, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1)
            .Select(g => $"attribute column '{g.Key}' is listed more than once"));

        if (errors.Count > 0)
        {
            throw new InvalidOperationException($"Feed {feed} is invalid: {string.Join("; ", errors)}.");
        }

        return new FeedLayout(view.ToLowerInvariant(), procedure!, attributes);
    }

    /// <summary>Дополнительные колонки текущей строки JSON-объектом; null, если таких колонок нет.</summary>
    public string? ReadAttributes(OracleDataReader reader)
    {
        if (_extras.Count == 0)
        {
            return null;
        }

        var buffer = new ArrayBufferWriter<byte>();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            for (var i = 0; i < _extras.Count; i++)
            {
                json.WritePropertyName(_keys[i]);
                WriteValue(json, reader, FirstExtra + i, _extras[i].Kind);
            }

            json.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static void WriteValue(Utf8JsonWriter json, OracleDataReader reader, int ordinal, FeedAttributeKind kind)
    {
        if (reader.IsDBNull(ordinal))
        {
            json.WriteNullValue();
            return;
        }

        switch (kind)
        {
            case FeedAttributeKind.String:
                json.WriteStringValue(reader.GetString(ordinal));
                break;
            case FeedAttributeKind.Number:
                json.WriteNumberValue(reader.GetDecimal(ordinal));
                break;
            case FeedAttributeKind.BinaryNumber:
                var number = Convert.ToDouble(reader.GetValue(ordinal), CultureInfo.InvariantCulture);
                if (double.IsFinite(number))
                {
                    json.WriteNumberValue(number);
                }
                else
                {
                    json.WriteStringValue(number.ToString(CultureInfo.InvariantCulture));
                }

                break;
            case FeedAttributeKind.Date:
                json.WriteStringValue(reader.GetDateTime(ordinal).ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture));
                break;
            case FeedAttributeKind.Timestamp:
                json.WriteStringValue(reader.GetDateTime(ordinal).ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture));
                break;
            case FeedAttributeKind.TimestampWithTimeZone:
                // Выбрано через SYS_EXTRACT_UTC.
                json.WriteStringValue(reader.GetDateTime(ordinal).ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", CultureInfo.InvariantCulture));
                break;
            default:
                throw new InvalidOperationException($"Attribute kind {kind} cannot be read.");
        }
    }
}

/// <summary>Базовые колонки вьюхи входящих документов (db/contract): они есть в каждой вьюхе.</summary>
public static class IncomingViewColumns
{
    public const string DocId = "doc_id";
    public const string DocType = "doc_type";
    public const string FileName = "file_name";
    public const string ContentHash = "content_hash";
    public const string CreatedAt = "created_at";

    public static IReadOnlyList<string> All { get; } = [DocId, DocType, FileName, ContentHash, CreatedAt];
}

internal static class P
{
    public static OracleParameter Str(string name, string? value) =>
        new(name, OracleDbType.Varchar2) { Value = (object?)value ?? DBNull.Value };

    public static OracleParameter Int(string name, int? value) =>
        new(name, OracleDbType.Int32) { Value = (object?)value ?? DBNull.Value };}

internal static class OracleTime
{
    /// <summary>Преобразует значение, прочитанное через <c>SYS_EXTRACT_UTC</c>, в <see cref="DateTimeOffset"/>.</summary>
    public static DateTimeOffset FromUtc(DateTime value) =>
        new(DateTime.SpecifyKind(value, DateTimeKind.Utc));
}

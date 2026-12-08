using System.Buffers;
using System.Text;
using System.Text.Json;
using Invest.Sign.Router.Core.Abstractions;
using Invest.Sign.Router.Core.Discovery;
using Invest.Sign.Router.Core.Routing;
using Oracle.ManagedDataAccess.Client;

namespace Invest.Sign.Router.OracleDb;

/// <summary>
/// Читает одну вьюху входящих документов постранично по <c>(created_at, doc_type, doc_id)</c>, только строки типов
/// <see cref="DocTypes"/>. Таблицы сервиса не используются: состояние документов хранится в другой базе.
/// </summary>
/// <remarks>
/// <para>
/// Колонки вьюхи читаются из словаря (<c>ALL_TAB_COLUMNS</c>) при первом обращении и запоминаются: набор колонок
/// вьюхи не меняется. Базовые колонки (<see cref="IncomingViewColumns"/>) становятся полями документа, все остальные —
/// JSON-объектом атрибутов с именами колонок в нижнем регистре.
/// </para>
/// <para>
/// Метки времени передаются параметрами <c>TIMESTAMP</c> (а не <c>DATE</c>):
/// доли секунды нужны для точного сравнения позиции в ленте. Строки сравниваются и упорядочиваются побайтно
/// (<c>NLSSORT … BINARY</c>), независимо от языковых настроек сессии: иначе порядок и условие «после позиции»
/// могли бы разойтись и строки на границе страницы терялись бы.
/// </para>
/// </remarks>
public sealed class OracleIncomingDocumentFeed : IIncomingDocumentFeed
{
    private readonly OracleOptions _options;
    private ViewLayout? _layout;

    /// <param name="sourceView">Вьюха во внешней схеме; идентификатор без кавычек.</param>
    /// <param name="docTypes">Типы документов, которые читаются из вьюхи; строки остальных типов пропускаются.</param>
    public OracleIncomingDocumentFeed(OracleOptions options, string sourceView, IReadOnlyCollection<string> docTypes)
    {
        options.EnsureValid();
        if (!DatabaseIdentifier.IsValid(sourceView))
        {
            throw new ArgumentException($"View '{sourceView}' must be an unquoted Oracle identifier.", nameof(sourceView));
        }

        ArgumentNullException.ThrowIfNull(docTypes);
        if (docTypes.Count == 0 || docTypes.Any(string.IsNullOrWhiteSpace))
        {
            throw new ArgumentException("At least one document type is required, none empty.", nameof(docTypes));
        }

        _options = options;
        SourceView = sourceView.ToLowerInvariant();
        DocTypes = docTypes.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
    }

    public string SourceView { get; }

    public IReadOnlyList<string> DocTypes { get; }

    public async Task<IReadOnlyList<IncomingDocument>> ReadAsync(
        DateTimeOffset? since, FeedPosition? after, int limit, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);

        await using var connection = new OracleConnection(_options.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        var layout = _layout ??= await LoadLayoutAsync(connection, cancellationToken);

        var parameters = new List<OracleParameter> { P.Int("limit", limit) };
        var typeNames = DocTypes.Select((type, i) =>
        {
            parameters.Add(P.Str($"t{i}", type));
            return $":t{i}";
        });
        var conditions = new List<string> { $"{layout.DocType} IN ({string.Join(", ", typeNames)})" };

        if (since is not null)
        {
            conditions.Add($"{layout.CreatedAt} >= :since");
            parameters.Add(P.Utc("since", since));
        }

        if (after is not null)
        {
            var type = Binary(layout.DocType);
            var id = Binary(layout.DocId);
            conditions.Add($"""
                ({layout.CreatedAt} > :after_at
                    OR ({layout.CreatedAt} = :after_at
                        AND ({type} > {Binary(":after_type")}
                            OR ({type} = {Binary(":after_type")} AND {id} > {Binary(":after_id")}))))
                """);
            parameters.Add(P.Utc("after_at", after.CreatedAt));
            parameters.Add(P.Str("after_type", after.DocType));
            parameters.Add(P.Str("after_id", after.DocId));
        }

        await using var command = connection.CreateCommand();
        command.BindByName = true;
        command.CommandTimeout = _options.CommandTimeoutSeconds;
        command.CommandText = $"""
            SELECT {layout.SelectList}
              FROM {_options.ExternalSchema}.{SourceView} d
             WHERE {string.Join(" AND ", conditions)}
             ORDER BY {layout.CreatedAt}, {Binary(layout.DocType)}, {Binary(layout.DocId)}
             FETCH FIRST :limit ROWS ONLY
            """;
        command.Parameters.AddRange(parameters.ToArray());

        var result = new List<IncomingDocument>();
        await using var reader = (OracleDataReader)await command.ExecuteReaderAsync(cancellationToken);

        // NUMBER точнее decimal: такие значения округляются, а не обрывают чтение всей ленты.
        reader.SuppressGetDecimalInvalidCastException = true;
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(new IncomingDocument(
                SourceView,
                reader.GetString(0),
                reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                layout.ReadAttributes(reader),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                OracleTime.FromUtc(reader.GetDateTime(4))));
        }

        return result;
    }

    private static string Binary(string expression) => $"NLSSORT({expression}, 'NLS_SORT=BINARY')";

    private async Task<ViewLayout> LoadLayoutAsync(OracleConnection connection, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.BindByName = true;
        command.CommandTimeout = _options.CommandTimeoutSeconds;
        command.CommandText = """
            SELECT column_name, data_type
              FROM all_tab_columns
             WHERE owner = :owner AND table_name = :name
             ORDER BY column_id
            """;
        command.Parameters.Add(P.Str("owner", _options.ExternalSchema.ToUpperInvariant()));
        command.Parameters.Add(P.Str("name", SourceView.ToUpperInvariant()));

        var columns = new List<ViewColumn>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            columns.Add(new ViewColumn(reader.GetString(0), reader.GetString(1)));
        }

        return ViewLayout.Create($"{_options.ExternalSchema}.{SourceView}", columns);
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

/// <summary>Колонка вьюхи из словаря Oracle: имя как в словаре и <c>DATA_TYPE</c>.</summary>
internal sealed record ViewColumn(string Name, string DataType)
{
    public string Quoted => $"d.\"{Name}\"";

    public bool Is(string name) => string.Equals(Name, name, StringComparison.OrdinalIgnoreCase);

    public ColumnKind Kind => DataType switch
    {
        "VARCHAR2" or "NVARCHAR2" or "CHAR" or "NCHAR" or "CLOB" or "NCLOB" => ColumnKind.String,
        "NUMBER" or "FLOAT" => ColumnKind.Number,
        "BINARY_FLOAT" or "BINARY_DOUBLE" => ColumnKind.BinaryNumber,
        "DATE" => ColumnKind.Date,
        _ when DataType.StartsWith("TIMESTAMP", StringComparison.Ordinal)
            && DataType.EndsWith("TIME ZONE", StringComparison.Ordinal) => ColumnKind.TimestampWithTimeZone,
        _ when DataType.StartsWith("TIMESTAMP", StringComparison.Ordinal) => ColumnKind.Timestamp,
        _ => ColumnKind.Unsupported,
    };
}

internal enum ColumnKind
{
    Unsupported,
    String,
    Number,
    BinaryNumber,
    Date,
    Timestamp,
    TimestampWithTimeZone,
}

/// <summary>
/// Как читать вьюху: выражения базовых колонок, список выборки и дополнительные колонки, из которых собирается JSON.
/// В выборке сначала идут базовые колонки (doc_id, doc_type, file_name, content_hash, created_at), затем дополнительные.
/// </summary>
internal sealed class ViewLayout
{
    private const int FirstExtra = 5;

    private readonly IReadOnlyList<ViewColumn> _extras;
    private readonly IReadOnlyList<string> _keys;

    private ViewLayout(string docId, string docType, string createdAt, string selectList, IReadOnlyList<ViewColumn> extras)
    {
        DocId = docId;
        DocType = docType;
        CreatedAt = createdAt;
        SelectList = selectList;
        _extras = extras;
        _keys = extras.Select(c => c.Name.ToLowerInvariant()).ToArray();
    }

    /// <summary>Выражение идентификатора документа: строка (NUMBER приводится к строке).</summary>
    public string DocId { get; }

    public string DocType { get; }

    /// <summary>Выражение <c>created_at</c> в UTC.</summary>
    public string CreatedAt { get; }

    public string SelectList { get; }

    /// <exception cref="InvalidOperationException">Вьюхи нет, нет прав, нет базовой колонки или тип колонки не поддерживается.</exception>
    public static ViewLayout Create(string view, IReadOnlyList<ViewColumn> columns)
    {
        if (columns.Count == 0)
        {
            throw new InvalidOperationException(
                $"View {view} is not found or the service account has no SELECT privilege on it.");
        }

        var errors = new List<string>();
        ViewColumn? Base(string name, params ColumnKind[] kinds)
        {
            var column = columns.FirstOrDefault(c => c.Is(name));
            if (column is null)
            {
                errors.Add($"required column {name} is missing");
            }
            else if (!kinds.Contains(column.Kind))
            {
                errors.Add($"column {name} has unsupported type {column.DataType}");
            }

            return column;
        }

        var docId = Base(IncomingViewColumns.DocId, ColumnKind.String, ColumnKind.Number);
        var docType = Base(IncomingViewColumns.DocType, ColumnKind.String);
        var fileName = Base(IncomingViewColumns.FileName, ColumnKind.String);
        var contentHash = Base(IncomingViewColumns.ContentHash, ColumnKind.String);
        var createdAt = Base(IncomingViewColumns.CreatedAt, ColumnKind.TimestampWithTimeZone);

        var extras = columns.Where(c => !IncomingViewColumns.All.Any(c.Is)).ToArray();
        errors.AddRange(extras
            .Where(c => c.Kind == ColumnKind.Unsupported)
            .Select(c => $"column {c.Name} has unsupported type {c.DataType}"));

        if (errors.Count > 0)
        {
            throw new InvalidOperationException($"View {view} does not match the contract: {string.Join("; ", errors)}.");
        }

        var docIdExpression = docId!.Kind == ColumnKind.Number ? $"TO_CHAR({docId.Quoted})" : docId.Quoted;
        var createdAtExpression = $"SYS_EXTRACT_UTC({createdAt!.Quoted})";
        var select = new[] { docIdExpression, docType!.Quoted, fileName!.Quoted, contentHash!.Quoted, createdAtExpression }
            .Concat(extras.Select(c => c.Kind == ColumnKind.TimestampWithTimeZone ? $"SYS_EXTRACT_UTC({c.Quoted})" : c.Quoted));

        return new ViewLayout(
            docIdExpression, docType.Quoted, createdAtExpression, string.Join(", ", select), extras);
    }

    /// <summary>Дополнительные колонки текущей строки JSON-объектом; null, если таких колонок во вьюхе нет.</summary>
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

    private static void WriteValue(Utf8JsonWriter json, OracleDataReader reader, int ordinal, ColumnKind kind)
    {
        if (reader.IsDBNull(ordinal))
        {
            json.WriteNullValue();
            return;
        }

        switch (kind)
        {
            case ColumnKind.String:
                json.WriteStringValue(reader.GetString(ordinal));
                break;
            case ColumnKind.Number:
                json.WriteNumberValue(reader.GetDecimal(ordinal));
                break;
            case ColumnKind.BinaryNumber:
                var number = Convert.ToDouble(reader.GetValue(ordinal), System.Globalization.CultureInfo.InvariantCulture);
                if (double.IsFinite(number))
                {
                    json.WriteNumberValue(number);
                }
                else
                {
                    json.WriteStringValue(number.ToString(System.Globalization.CultureInfo.InvariantCulture));
                }

                break;
            case ColumnKind.Date:
                json.WriteStringValue(reader.GetDateTime(ordinal).ToString("yyyy-MM-dd'T'HH:mm:ss",
                    System.Globalization.CultureInfo.InvariantCulture));
                break;
            case ColumnKind.Timestamp:
                json.WriteStringValue(reader.GetDateTime(ordinal).ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF",
                    System.Globalization.CultureInfo.InvariantCulture));
                break;
            case ColumnKind.TimestampWithTimeZone:
                // Выбрано через SYS_EXTRACT_UTC.
                json.WriteStringValue(reader.GetDateTime(ordinal).ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'",
                    System.Globalization.CultureInfo.InvariantCulture));
                break;
            default:
                throw new InvalidOperationException($"Column kind {kind} cannot be read.");
        }
    }
}

internal static class P
{
    public static OracleParameter Str(string name, string? value) =>
        new(name, OracleDbType.Varchar2) { Value = (object?)value ?? DBNull.Value };

    public static OracleParameter Int(string name, int? value) =>
        new(name, OracleDbType.Int32) { Value = (object?)value ?? DBNull.Value };

    /// <summary>Метка времени UTC для сравнения с <c>SYS_EXTRACT_UTC(...)</c>.</summary>
    public static OracleParameter Utc(string name, DateTimeOffset? value) =>
        new(name, OracleDbType.TimeStamp) { Value = value is { } v ? v.UtcDateTime : DBNull.Value };
}

internal static class OracleTime
{
    /// <summary>Преобразует значение, прочитанное через <c>SYS_EXTRACT_UTC</c>, в <see cref="DateTimeOffset"/>.</summary>
    public static DateTimeOffset FromUtc(DateTime value) =>
        new(DateTime.SpecifyKind(value, DateTimeKind.Utc));
}

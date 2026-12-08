using System.Text.Json;
using Invest.Sign.Router.Core.Abstractions;
using Invest.Sign.Router.Core.Routing;
using Oracle.ManagedDataAccess.Client;

namespace Invest.Sign.Router.OracleDb;

/// <summary>
/// Этап-действие, обычно последний в маршруте: передаёт результат во внешнюю систему — вызывает процедуру вьюхи
/// документа (<see cref="OracleWriteBackStageHandler"/>), которая ставит документу статус и записывает подпись.
/// Подпись берётся из этапа <see cref="SignatureStage"/>, который её сохранил (например, ожидание подписи).
/// </summary>
/// <remarks>
/// У каждой вьюхи входящих документов — одна такая процедура; маршруты одной вьюхи указывают одну и ту же.
/// Контракт процедуры — db/contract.
/// </remarks>
public abstract class OracleWriteBackStage : RouteStage<OracleWriteBackStageHandler>
{
    /// <summary>
    /// Процедура во внешней схеме (<c>Oracle:ExternalSchema</c>): имя или <c>пакет.имя</c>, идентификаторы без кавычек.
    /// </summary>
    protected abstract string Procedure { get; }

    /// <summary>Ключ этапа, сохранившего подпись. Должен стоять в маршруте раньше этого этапа.</summary>
    protected abstract string SignatureStage { get; }

    /// <summary>Статус, который процедура ставит документу.</summary>
    protected virtual string Status => OracleWriteBackStageSettings.Signed;

    public sealed override IReadOnlyList<string> Inputs => [SignatureStage];

    public sealed override object? Settings => new OracleWriteBackStageSettings(Procedure, SignatureStage, Status);
}

/// <summary>Настройки этапа записи результата в Oracle.</summary>
/// <param name="Procedure">Процедура во внешней схеме: имя или <c>пакет.имя</c>.</param>
/// <param name="SignatureStage">Ключ этапа, сохранившего подпись.</param>
/// <param name="Status">Статус документа, передаётся в <c>p_status</c>.</param>
public sealed record OracleWriteBackStageSettings(string Procedure, string SignatureStage, string Status = OracleWriteBackStageSettings.Signed)
{
    public const string Signed = "SIGNED";
}

/// <summary>
/// Вызывает процедуру записи результата в отдельной транзакции Oracle и фиксирует её. Процедура обязана быть
/// идемпотентной: если сервис упадёт после фиксации в Oracle, но до фиксации перехода, шаг повторится с теми же
/// аргументами (включая <c>p_request_id</c>).
/// </summary>
/// <remarks>
/// Ошибка Oracle — техническая ошибка с повтором; после <c>Engine:MaxAttempts</c> маршрут завершается с
/// <c>ATTEMPTS_EXHAUSTED</c>. Отсутствие подписи у этапа <see cref="OracleWriteBackStageSettings.SignatureStage"/> —
/// бизнес-ошибка: повтор её не исправит.
/// </remarks>
public sealed class OracleWriteBackStageHandler : IStageHandler
{
    private readonly OracleOptions _options;
    private readonly IStoredSignatures _signatures;

    public OracleWriteBackStageHandler(OracleOptions options, IStoredSignatures signatures)
    {
        options.EnsureValid();
        _options = options;
        _signatures = signatures;
    }

    public async Task<StageOutcome> ExecuteAsync(StageContext stage, CancellationToken cancellationToken)
    {
        var settings = stage.GetSettings<OracleWriteBackStageSettings>();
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
              {_options.ExternalSchema}.{settings.Procedure}(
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
            new OracleParameter("p_signature", OracleDbType.Blob) { Value = signature.Content },
            // Разделители обоих видов независимо от ОС: путь мог прийти с общего ресурса Windows (\\share\...).
            P.Str("p_signature_name", signature.SourceRef[(signature.SourceRef.LastIndexOfAny(['/', '\\']) + 1)..]),
            P.Str("p_signature_sha256", signature.Sha256),
            P.Str("p_request_id", stage.RequestId),
        });

        await command.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return new StageOutcome.Done(Data: JsonSerializer.Serialize(new
        {
            procedure = settings.Procedure,
            status = settings.Status,
            signatureSha256 = signature.Sha256,
        }));
    }

    public IReadOnlyList<string> ValidateSettings(object? settings)
    {
        if (settings is not OracleWriteBackStageSettings s)
        {
            return [$"expected {nameof(OracleWriteBackStageSettings)}, got {settings?.GetType().Name ?? "null"}"];
        }

        var errors = new List<string>();

        // Имя процедуры подставляется прямо в текст PL/SQL, поэтому ограничено безопасными идентификаторами.
        var parts = s.Procedure?.Split('.') ?? [];
        if (parts.Length is < 1 or > 2 || !parts.All(DatabaseIdentifier.IsValid))
        {
            errors.Add($"procedure '{s.Procedure}' must be 'name' or 'package.name' of unquoted Oracle identifiers");
        }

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
}

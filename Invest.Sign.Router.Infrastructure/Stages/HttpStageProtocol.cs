using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Invest.Sign.Router.Core.Abstractions;

namespace Invest.Sign.Router.Infrastructure.Stages;

/// <summary>Общее для HTTP-этапов: разбор ответа и данные, которые этап отправки передаёт этапу ожидания.</summary>
/// <remarks>
/// <para>Протокол:</para>
/// <list type="bullet">
/// <item><c>POST {Path}</c> с заголовком <c>Idempotency-Key: {requestId}</c> и телом
/// <c>{ requestId, docId, docType, stageKey, attributes }</c> создаёт запрос (<see cref="HttpSubmitStageHandler"/>).</item>
/// <item><c>GET {Path}/{id}</c> возвращает состояние запроса (<see cref="HttpWaitStageHandler"/>); <c>id</c> — из ответа
/// на POST, иначе <c>requestId</c> этапа отправки. Ресурс доступен и после завершения запроса.</item>
/// <item><c>DELETE {Path}/{id}</c> отменяет запрос по истечении срока этапа ожидания; 404 и 410 считаются успехом.</item>
/// <item>Ответ 2xx: <c>{ "status": "DONE" | "PENDING" | "REJECTED" | "FAILED", "id": "...", "reason": "..." }</c>.</item>
/// </list>
/// <para>
/// Ответы 408, 429, 5xx, сетевые ошибки и тайм-ауты — технические ошибки, движок повторяет шаг; благодаря
/// <c>Idempotency-Key</c> повтор POST безопасен. Остальные 4xx — бизнес-ошибка <see cref="StageOutcome.Failed"/>.
/// </para>
/// </remarks>
internal static class HttpStageProtocol
{
    private const int MaxBodyInReason = 500;

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>Исход по ответу сервиса; <see cref="StageOutcome.Waiting"/> — запрос ещё выполняется.</summary>
    public static async Task<(StageOutcome Outcome, string? Id)> ReadAsync(
        HttpResponseMessage response, StageContext stage, CancellationToken cancellationToken)
    {
        var code = (int)response.StatusCode;
        if (code is 408 or 429 or >= 500)
        {
            throw new HttpRequestException(
                $"Stage '{stage.StageKey}' request returned {code}.", null, response.StatusCode);
        }

        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            return (new StageOutcome.Failed(
                $"HTTP {code}: {(body.Length <= MaxBodyInReason ? body : body[..MaxBodyInReason])}"), null);
        }

        StageResponse? result;
        try
        {
            result = await response.Content.ReadFromJsonAsync<StageResponse>(Json, cancellationToken);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"Stage '{stage.StageKey}' response is not valid JSON.", ex);
        }

        StageOutcome outcome = result?.Status?.ToUpperInvariant() switch
        {
            "DONE" => new StageOutcome.Done(),
            "PENDING" => new StageOutcome.Waiting(),
            "REJECTED" => new StageOutcome.Rejected(result.Reason),
            "FAILED" => new StageOutcome.Failed(result.Reason),
            _ => throw new InvalidOperationException(
                $"Stage '{stage.StageKey}' response has unknown status '{result?.Status}'."),
        };
        return (outcome, string.IsNullOrEmpty(result?.Id) ? null : result.Id);
    }

    public static string SerializeId(string id) => JsonSerializer.Serialize(new SubmitResult(id), Json);

    public static string? ParseId(string? data) =>
        data is null ? null : JsonSerializer.Deserialize<SubmitResult>(data, Json)?.Id;

    public static IEnumerable<string> ValidatePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            yield return "path must not be empty";
        }
        else if (!Uri.TryCreate(path, UriKind.Relative, out _) || path.StartsWith('/'))
        {
            yield return $"path '{path}' must be relative to the base address and must not start with '/'";
        }
    }

    private sealed record StageResponse(
        [property: JsonPropertyName("status")] string? Status,
        [property: JsonPropertyName("id")] string? Id,
        [property: JsonPropertyName("reason")] string? Reason);

    private sealed record SubmitResult([property: JsonPropertyName("id")] string Id);
}

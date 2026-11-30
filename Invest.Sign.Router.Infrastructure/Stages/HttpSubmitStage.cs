using System.Net.Http.Json;
using System.Text.Json;
using Invest.Sign.Router.Core.Abstractions;
using Invest.Sign.Router.Core.Routing;

namespace Invest.Sign.Router.Infrastructure.Stages;

/// <summary>
/// Этап-действие: отправляет запрос HTTP-сервису (<see cref="HttpSubmitStageHandler"/>) и сразу завершается.
/// Результата ждёт отдельный этап — <see cref="HttpWaitStage"/>. Адрес сервиса — секция <c>HttpStage</c>,
/// обработчики подключаются <c>AddHttpStages()</c>.
/// </summary>
public abstract class HttpSubmitStage : RouteStage<HttpSubmitStageHandler>
{
    /// <summary>Путь ресурса относительно <c>HttpStage:BaseAddress</c>, например <c>subscriptions</c>.</summary>
    protected abstract string Path { get; }

    public sealed override object? Settings => new HttpSubmitStageSettings(Path);
}

/// <summary>Настройки этапа отправки HTTP-запроса.</summary>
/// <param name="Path">Путь ресурса относительно <see cref="HttpStageOptions.BaseAddress"/>.</param>
public sealed record HttpSubmitStageSettings(string Path);

/// <summary>
/// Отправляет <c>POST</c>, протокол — в <see cref="HttpStageProtocol"/>. Ответы <c>PENDING</c> и <c>DONE</c> означают,
/// что запрос принят. В данных этапа остаётся <c>{"id": "..."}</c> для этапа ожидания.
/// </summary>
public sealed class HttpSubmitStageHandler(HttpClient client) : IStageHandler
{
    public async Task<StageOutcome> ExecuteAsync(StageContext stage, CancellationToken cancellationToken)
    {
        var settings = stage.GetSettings<HttpSubmitStageSettings>();
        using var attributes = JsonDocument.Parse(stage.Document.AttributesJson);
        using var request = new HttpRequestMessage(HttpMethod.Post, settings.Path)
        {
            Content = JsonContent.Create(new
            {
                requestId = stage.RequestId,
                docId = stage.Document.ExternalDocId,
                docType = stage.Document.DocType,
                stageKey = stage.StageKey,
                attributes = attributes.RootElement,
            }, options: HttpStageProtocol.Json),
        };
        request.Headers.Add("Idempotency-Key", stage.RequestId);

        using var response = await client.SendAsync(request, cancellationToken);
        var (outcome, id) = await HttpStageProtocol.ReadAsync(response, stage, cancellationToken);
        return outcome is StageOutcome.Waiting or StageOutcome.Done
            ? new StageOutcome.Done(Data: HttpStageProtocol.SerializeId(id ?? stage.RequestId))
            : outcome;
    }

    public IReadOnlyList<string> ValidateSettings(object? settings) => settings is HttpSubmitStageSettings s
        ? [.. HttpStageProtocol.ValidatePath(s.Path)]
        : [$"expected {nameof(HttpSubmitStageSettings)}, got {settings?.GetType().Name ?? "null"}"];
}

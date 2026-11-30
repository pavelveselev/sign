using System.Net;
using Invest.Sign.Router.Core.Abstractions;
using Invest.Sign.Router.Core.Routing;

namespace Invest.Sign.Router.Infrastructure.Stages;

/// <summary>
/// Этап ожидания: опрашивает запрос, созданный этапом <see cref="SubmitStageKey"/> (<see cref="HttpWaitStageHandler"/>).
/// По истечении срока запрос отменяется.
/// </summary>
public abstract class HttpWaitStage : RouteStage<HttpWaitStageHandler>
{
    /// <summary>Сколько ждать результат. У этапа ожидания срок обязателен.</summary>
    public abstract override TimeSpan? Timeout { get; }

    /// <summary>Путь ресурса относительно <c>HttpStage:BaseAddress</c>, как у этапа отправки.</summary>
    protected abstract string Path { get; }

    /// <summary>Ключ этапа <see cref="HttpSubmitStage"/>, создавшего запрос.</summary>
    protected abstract string SubmitStageKey { get; }

    public sealed override object? Settings => new HttpWaitStageSettings(Path, SubmitStageKey);

    public sealed override IReadOnlyList<string> Inputs => [SubmitStageKey];
}

/// <summary>Настройки этапа ожидания HTTP-запроса.</summary>
/// <param name="Path">Путь ресурса относительно <see cref="HttpStageOptions.BaseAddress"/>.</param>
/// <param name="SubmitStageKey">Ключ этапа, создавшего запрос.</param>
public sealed record HttpWaitStageSettings(string Path, string SubmitStageKey);

/// <summary>
/// Опрашивает <c>GET</c> и отменяет запрос через <c>DELETE</c> по истечении срока, протокол — в
/// <see cref="HttpStageProtocol"/>. Если этап отправки был пропущен, ждать нечего — бизнес-ошибка.
/// </summary>
public sealed class HttpWaitStageHandler(HttpClient client) : IStageHandler
{
    public async Task<StageOutcome> ExecuteAsync(StageContext stage, CancellationToken cancellationToken)
    {
        if (ResourceUri(stage) is not { } uri)
        {
            return new StageOutcome.Failed(
                $"Stage '{stage.GetSettings<HttpWaitStageSettings>().SubmitStageKey}' has not submitted a request.");
        }

        using var response = await client.GetAsync(uri, cancellationToken);
        return (await HttpStageProtocol.ReadAsync(response, stage, cancellationToken)).Outcome;
    }

    public async Task CancelAsync(StageContext stage, CancellationToken cancellationToken)
    {
        if (ResourceUri(stage) is not { } uri)
        {
            return;
        }

        using var response = await client.DeleteAsync(uri, cancellationToken);
        if (response.IsSuccessStatusCode || response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
        {
            return;
        }

        throw new HttpRequestException(
            $"Cancelling stage '{stage.StageKey}' returned {(int)response.StatusCode}.", null, response.StatusCode);
    }

    public IReadOnlyList<string> ValidateSettings(object? settings) => settings is HttpWaitStageSettings s
        ? [.. HttpStageProtocol.ValidatePath(s.Path)]
        : [$"expected {nameof(HttpWaitStageSettings)}, got {settings?.GetType().Name ?? "null"}"];

    private static string? ResourceUri(StageContext stage)
    {
        var settings = stage.GetSettings<HttpWaitStageSettings>();
        return HttpStageProtocol.ParseId(stage.FindResult(settings.SubmitStageKey)) is { } id
            ? $"{settings.Path.TrimEnd('/')}/{Uri.EscapeDataString(id)}"
            : null;
    }
}

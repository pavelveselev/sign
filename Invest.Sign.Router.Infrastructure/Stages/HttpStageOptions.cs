namespace Invest.Sign.Router.Infrastructure.Stages;

/// <summary>Настройки HTTP-клиента HTTP-этапов.</summary>
public sealed class HttpStageOptions
{
    public const string SectionName = "HttpStage";

    /// <summary>Абсолютный адрес сервиса (http или https); пути этапов задаются относительно него.</summary>
    public string BaseAddress { get; set; } = "";

    /// <summary>Тайм-аут одного HTTP-запроса. Должен быть меньше <c>Engine:LeaseDuration</c>.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary><see cref="BaseAddress"/> с завершающим <c>/</c>, чтобы относительные пути добавлялись к нему, а не заменяли последний сегмент.</summary>
    public Uri GetBaseUri() => new(BaseAddress.EndsWith('/') ? BaseAddress : BaseAddress + "/", UriKind.Absolute);

    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        if (!Uri.TryCreate(BaseAddress, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
        {
            errors.Add($"{nameof(BaseAddress)} must be an absolute http or https URI, got '{BaseAddress}'.");
        }

        if (Timeout <= TimeSpan.Zero)
        {
            errors.Add($"{nameof(Timeout)} must be positive.");
        }

        return errors;
    }
}

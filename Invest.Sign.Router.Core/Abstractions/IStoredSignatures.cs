namespace Invest.Sign.Router.Core.Abstractions;

/// <summary>
/// Подписи, уже сохранённые движком (<see cref="StageOutcome.Done.File"/> выполненного этапа). Нужны этапам, которые
/// передают подпись дальше, например во внешнюю систему.
/// </summary>
public interface IStoredSignatures
{
    /// <summary>
    /// Подпись, сохранённая этапом <paramref name="stageKey"/> экземпляра маршрута <paramref name="routeId"/>;
    /// null, если этот этап подписи не сохранял (например, был пропущен).
    /// </summary>
    Task<StoredSignature?> FindAsync(long routeId, string stageKey, CancellationToken cancellationToken);
}

/// <summary>Сохранённая подпись.</summary>
/// <param name="SourceRef">Имя файла подписи или путь, откуда она прочитана.</param>
/// <param name="Sha256">SHA-256 содержимого, hex в нижнем регистре.</param>
public sealed record StoredSignature(string StageKey, string SourceRef, byte[] Content, string Sha256);

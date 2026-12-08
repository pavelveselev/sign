using Invest.Sign.Router.Core.Abstractions;

namespace Invest.Sign.Router.Core.Discovery;

/// <summary>Документы, уже известные сервису (у них есть экземпляр маршрута).</summary>
public interface IKnownDocuments
{
    /// <summary>
    /// Самое позднее <c>created_at</c> из вьюхи <paramref name="sourceView"/> среди известных документов;
    /// null, если документов из неё нет.
    /// </summary>
    Task<DateTimeOffset?> GetWatermarkAsync(string sourceView, CancellationToken cancellationToken);

    /// <summary>Те из <paramref name="keys"/>, которые уже известны сервису.</summary>
    Task<IReadOnlySet<DocumentKey>> FindKnownAsync(IReadOnlyCollection<DocumentKey> keys, CancellationToken cancellationToken);
}

/// <summary>
/// Новые документы одной вьюхи, когда лента и состояние сервиса живут в разных базах и анти-соединение невозможно.
/// Лента начитывается (<see cref="IIncomingDocFeed.ReadAsync"/>), прочитанное сверяется с водяным знаком вьюхи
/// (самое позднее <c>created_at</c> известного документа из неё) минус <see cref="Lookback"/>, с типами маршрутов вьюхи
/// и с уже известными документами.
/// </summary>
/// <remarks>
/// Водяной знак — свой у каждой вьюхи: у вьюх разные источники и разное время строк, общий водяной знак отрезал бы
/// документы вьюхи, которая отстаёт.
/// Окно <see cref="Lookback"/> страхует от строк, которые стали видны позже строк с бо́льшим <c>created_at</c>
/// (например, транзакция внешней стороны зафиксирована с опозданием). Документ, ставший видимым позже, чем через
/// <see cref="Lookback"/> после водяного знака, обнаружен не будет.
/// Лента читается один раз за такт, без постраничного дочитывания: строки, отсеянные сверкой (известные, старше
/// водяного знака, других типов), занимают место в лимите. Поэтому вьюха должна отдавать только строки, которые ещё
/// ждут обработки, — после процедуры простановки статуса строка из неё уходит.
/// </remarks>
public sealed class WatermarkIncomingDocumentSource
{
    private readonly IIncomingDocFeed _feed;
    private readonly IKnownDocuments _known;
    private readonly HashSet<string> _docTypes;

    /// <param name="docTypes">Типы маршрутов вьюхи: строки других типов пропускаются.</param>
    public WatermarkIncomingDocumentSource(
        IIncomingDocFeed feed, IReadOnlyCollection<string> docTypes, IKnownDocuments known, TimeSpan lookback)
    {
        ArgumentNullException.ThrowIfNull(feed);
        ArgumentNullException.ThrowIfNull(docTypes);
        if (docTypes.Count == 0 || docTypes.Any(string.IsNullOrWhiteSpace))
        {
            throw new ArgumentException("At least one document type is required, none empty.", nameof(docTypes));
        }

        if (lookback < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(lookback), lookback, "Lookback must not be negative.");
        }

        _feed = feed;
        _known = known;
        _docTypes = new HashSet<string>(docTypes, StringComparer.Ordinal);
        DocTypes = _docTypes.Order(StringComparer.Ordinal).ToArray();
        Lookback = lookback;
    }

    public string SourceView => _feed.SourceView;

    /// <summary>Типы документов, которые берутся из ленты.</summary>
    public IReadOnlyList<string> DocTypes { get; }

    public TimeSpan Lookback { get; }

    public async Task<IReadOnlyList<IncomingDocument>> GetNewAsync(int limit, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);

        var watermark = await _known.GetWatermarkAsync(SourceView, cancellationToken);
        var since = watermark - Lookback;

        var rows = await _feed.ReadAsync(limit, cancellationToken);
        var candidates = rows
            .Where(d => _docTypes.Contains(d.DocType))
            .Where(d => since is null || d.CreatedAt >= since)
            .ToList();
        if (candidates.Count == 0)
        {
            return [];
        }

        var known = await _known.FindKnownAsync(candidates.Select(d => d.Key).ToList(), cancellationToken);
        return candidates.Where(d => !known.Contains(d.Key)).Take(limit).ToList();
    }
}

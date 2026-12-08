using Invest.Sign.Router.Core.Abstractions;
using Invest.Sign.Router.Core.Routing;

namespace Invest.Sign.Router.Core.Discovery;

/// <summary>
/// Вьюха входящих документов во внешней системе: небольшой класс на каждую вьюху. Он читает строки вьюхи
/// (<see cref="ReadAsync"/>) и передаёт результат подписания обратно — вызывает процедуру простановки статуса вьюхи
/// (<see cref="IStageHandler.ExecuteAsync"/>, этап <see cref="SigningRoute{TDocFeed}.WriteBackStage"/>).
/// Маршрут указывает свою вьюху типом: <see cref="SigningRoute{TDocFeed}"/>.
/// </summary>
/// <remarks>
/// Класс регистрируется в DI под своим конкретным типом, как любой обработчик этапа. Лента только начитывает строки;
/// сервис сверяет прочитанное с водяным знаком вьюхи и уже известными документами
/// (<see cref="WatermarkIncomingDocumentSource"/>), а затем, в конце маршрута, вызывает процедуру простановки статуса.
/// </remarks>
public interface IIncomingDocFeed : IStageHandler
{
    /// <summary>Вьюха, которую читает лента, в нижнем регистре; документы помечаются ею.</summary>
    string SourceView { get; }

    /// <summary>Не более <paramref name="limit"/> строк вьюхи, самые старые первыми (по <c>created_at</c>).</summary>
    Task<IReadOnlyList<IncomingDocument>> ReadAsync(int limit, CancellationToken cancellationToken);
}

/// <summary>Настройки этапа записи результата лентой (<see cref="SigningRoute{TDocFeed}.WriteBackStage"/>).</summary>
/// <param name="SignatureStage">Ключ этапа, сохранившего подпись.</param>
/// <param name="Status">Статус, который процедура вьюхи ставит документу.</param>
public sealed record FeedWriteBackSettings(string SignatureStage, string Status = FeedWriteBackSettings.Signed)
{
    public const string Signed = "SIGNED";
}

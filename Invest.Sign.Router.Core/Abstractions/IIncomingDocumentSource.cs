namespace Invest.Sign.Router.Core.Abstractions;

/// <summary>
/// Источник новых документов для движка: все вьюхи входящих документов, на которые ссылаются маршруты.
/// </summary>
public interface IIncomingDocumentSource
{
    /// <summary>
    /// Возвращает документы, у которых ещё нет экземпляра маршрута, начиная с самых старых, не более <paramref name="limit"/>.
    /// Другая реплика может одновременно вставить тот же документ; движок это обрабатывает.
    /// Сбой одной вьюхи не мешает читать остальные: он попадает в <see cref="IncomingDocumentBatch.Failures"/>.
    /// </summary>
    Task<IncomingDocumentBatch> GetNewAsync(int limit, CancellationToken cancellationToken);
}

/// <summary>Новые документы и вьюхи, которые не удалось прочитать.</summary>
public sealed record IncomingDocumentBatch(
    IReadOnlyList<IncomingDocument> Documents,
    IReadOnlyList<IncomingSourceFailure> Failures)
{
    public static IncomingDocumentBatch Of(IReadOnlyList<IncomingDocument> documents) => new(documents, []);
}

/// <summary>Вьюху <paramref name="Source"/> не удалось прочитать.</summary>
public sealed record IncomingSourceFailure(string Source, Exception Error);

/// <summary>
/// Строка вьюхи входящих документов. Строки никогда не меняются и не исчезают.
/// Документ однозначно определяется парой <see cref="Key"/> (тип, идентификатор): идентификаторы разных типов могут совпадать.
/// </summary>
/// <param name="SourceView">Вьюха, из которой прочитан документ.</param>
/// <param name="FileName">Имя файла или полный путь к нему; может отсутствовать.</param>
/// <param name="Attributes">Остальные колонки вьюхи JSON-объектом.</param>
public sealed record IncomingDocument(
    string SourceView,
    string DocId,
    string DocType,
    string? FileName,
    string? Attributes,
    string? ContentHash,
    DateTimeOffset CreatedAt)
{
    public DocumentKey Key => new(DocType, DocId);
}

/// <summary>Ключ документа: идентификатор уникален только в пределах типа.</summary>
public readonly record struct DocumentKey(string DocType, string DocId)
{
    public override string ToString() => $"{DocType}/{DocId}";
}

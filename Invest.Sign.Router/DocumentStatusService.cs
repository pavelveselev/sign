using Invest.Sign.Router.PosDb;

namespace Invest.Sign.Router;

/// <summary>Точка входа для чтения статусов документов из базы состояния.</summary>
public sealed class DocumentStatusService(DocumentStatusReader reader)
{
    /// <summary>
    /// Текущий статус документа и история изменения его статусов по возрастанию времени.
    /// </summary>
    /// <param name="docType">Тип документа (<c>doc_type</c> вьюхи входящих документов).</param>
    /// <param name="docId">Идентификатор документа во внешней системе (<c>doc_id</c>); уникален в пределах типа.</param>
    /// <returns>Null, если сервис ещё не обнаружил такой документ.</returns>
    public Task<DocumentStatusHistory?> GetStatusHistoryAsync(
        string docType, string docId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(docType);
        ArgumentException.ThrowIfNullOrWhiteSpace(docId);
        return reader.GetAsync(docType, docId, cancellationToken);
    }
}

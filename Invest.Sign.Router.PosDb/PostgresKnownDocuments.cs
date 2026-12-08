using Invest.Sign.Router.Core.Abstractions;
using Invest.Sign.Router.Core.Discovery;
using Microsoft.EntityFrameworkCore;

namespace Invest.Sign.Router.PosDb;

/// <summary>Документы, уже заведённые в <c>sign_document</c>, для обнаружения новых документов по водяному знаку.</summary>
public sealed class PostgresKnownDocuments(IDocumentDbContextFactory contexts) : IKnownDocuments
{
    public async Task<DateTimeOffset?> GetWatermarkAsync(string sourceView, CancellationToken cancellationToken)
    {
        await using var db = contexts.CreateDbContext();
        return await db.Documents
            .Where(d => d.SourceView == sourceView)
            .MaxAsync(d => d.SourceCreatedAt, cancellationToken);
    }

    public async Task<IReadOnlySet<DocumentKey>> FindKnownAsync(
        IReadOnlyCollection<DocumentKey> keys, CancellationToken cancellationToken)
    {
        if (keys.Count == 0)
        {
            return new HashSet<DocumentKey>();
        }

        // Пары в EF не передать, поэтому выбираются строки по типам и идентификаторам по отдельности
        // (надмножество), а точные пары отбираются в памяти. В странице ленты типов единицы.
        var types = keys.Select(k => k.DocType).Distinct().ToList();
        var ids = keys.Select(k => k.DocId).Distinct().ToList();

        await using var db = contexts.CreateDbContext();
        var candidates = await db.Documents
            .Where(d => types.Contains(d.DocType) && ids.Contains(d.ExternalDocId))
            .Select(d => new { d.DocType, d.ExternalDocId })
            .ToListAsync(cancellationToken);

        var requested = keys.ToHashSet();
        return candidates
            .Select(c => new DocumentKey(c.DocType, c.ExternalDocId))
            .Where(requested.Contains)
            .ToHashSet();
    }
}

using Invest.Sign.Router.Core.Abstractions;
using Microsoft.EntityFrameworkCore;

namespace Invest.Sign.Router.PosDb;

/// <summary>Подписи из <c>sign_signature</c>.</summary>
public sealed class PostgresStoredSignatures(IDocumentDbContextFactory contexts) : IStoredSignatures
{
    public async Task<StoredSignature?> FindAsync(long routeId, string stageKey, CancellationToken cancellationToken)
    {
        await using var db = contexts.CreateDbContext();

        // Ключ этапа уникален в версии маршрута, поэтому подпись этапа одна; последняя — на всякий случай.
        return await db.Signatures.AsNoTracking()
            .Where(s => s.DocumentId == routeId && s.StageKey == stageKey)
            .OrderByDescending(s => s.Id)
            .Select(s => new StoredSignature(s.StageKey, s.SourceRef, s.Content, s.Sha256))
            .FirstOrDefaultAsync(cancellationToken);
    }
}

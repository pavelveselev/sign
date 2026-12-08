using Invest.Sign.Router.Core.Abstractions;

namespace Invest.Sign.Router.Core.Discovery;

/// <summary>
/// Новые документы из нескольких вьюх. Вьюхи читаются параллельно, каждая — не более лимита; результат собирается
/// по кругу (по одному документу из каждой вьюхи), чтобы загруженная вьюха не вытесняла остальные.
/// </summary>
/// <remarks>
/// Не попавшие в лимит документы ничего не теряют: у каждой вьюхи берётся начало её упорядоченной выборки, поэтому
/// водяной знак вьюхи не уходит дальше них, и следующий такт прочитает их снова.
/// Сбой одной вьюхи попадает в <see cref="IncomingDocumentBatch.Failures"/>, остальные вьюхи читаются как обычно.
/// </remarks>
public sealed class MultiViewIncomingDocumentSource : IIncomingDocumentSource
{
    private readonly IReadOnlyList<WatermarkIncomingDocumentSource> _sources;

    public MultiViewIncomingDocumentSource(IEnumerable<WatermarkIncomingDocumentSource> sources)
    {
        ArgumentNullException.ThrowIfNull(sources);
        _sources = sources.ToArray();

        var duplicate = _sources
            .GroupBy(s => s.SourceView, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null)
        {
            throw new ArgumentException($"View '{duplicate.Key}' is read by more than one source.", nameof(sources));
        }
    }

    public IReadOnlyList<string> SourceViews => _sources.Select(s => s.SourceView).ToArray();

    public async Task<IncomingDocumentBatch> GetNewAsync(int limit, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);

        var reads = await Task.WhenAll(_sources.Select(s => ReadAsync(s, limit, cancellationToken)));
        cancellationToken.ThrowIfCancellationRequested();

        var documents = new List<IncomingDocument>(limit);
        for (var i = 0; documents.Count < limit; i++)
        {
            var added = false;
            foreach (var (page, _) in reads)
            {
                if (i < page.Count && documents.Count < limit)
                {
                    documents.Add(page[i]);
                    added = true;
                }
            }

            if (!added)
            {
                break;
            }
        }

        var failures = reads
            .Select((r, index) => r.Error is null ? null : new IncomingSourceFailure(_sources[index].SourceView, r.Error))
            .OfType<IncomingSourceFailure>()
            .ToList();
        return new IncomingDocumentBatch(documents, failures);
    }

    private static async Task<(IReadOnlyList<IncomingDocument> Page, Exception? Error)> ReadAsync(
        WatermarkIncomingDocumentSource source, int limit, CancellationToken cancellationToken)
    {
        try
        {
            return (await source.GetNewAsync(limit, cancellationToken), null);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            return ([], ex);
        }
    }
}

using LocalDocumentOcr.Core;
using LocalDocumentOcr.Output;

namespace LocalDocumentOcr.Extractors;

/// <summary>Shared paging rules: start page, page cap, and stopping early on the time budget.</summary>
internal static class PageWindow
{
    public static IEnumerable<int> Pages(ExtractionContext ctx, int totalPages, TimeSpan perPageReserve)
        => Pages(ctx, totalPages, () => perPageReserve);

    public static IEnumerable<int> Pages(ExtractionContext ctx, int totalPages, Func<TimeSpan> perPageReserve)
    {
        var o = ctx.Options;
        int first = Math.Max(1, o.StartPage);
        var proc = ctx.Result.Processing;
        proc.StartPage = first;
        if (first > totalPages)
        {
            ctx.Result.Errors.Add(new Issue("START_PAGE_OUT_OF_RANGE",
                $"startPage {first} is beyond the last page ({totalPages})."));
            yield break;
        }
        int last = o.MaxPages is int m && m > 0 ? Math.Min(totalPages, first + m - 1) : totalPages;

        for (int p = first; p <= last; p++)
        {
            // Always do at least one page; afterwards stop while there is still time to return.
            if (p > first && ctx.Deadline.LessThan(perPageReserve()))
            {
                proc.Truncated = true;
                proc.NextStartPage = p;
                ctx.Warn("TIME_BUDGET_REACHED",
                    $"Stopped before page {p} to stay within the time limit. Call again with startPage={p}.");
                yield break;
            }
            proc.EndPage = p;
            yield return p;
        }
        if (last < totalPages) proc.NextStartPage = last + 1;
    }

    /// <summary>An extractor found it cannot finish page <paramref name="p"/> in time: stop cleanly before it.</summary>
    public static void StopBefore(ExtractionContext ctx, int p)
    {
        var proc = ctx.Result.Processing;
        proc.Truncated = true;
        proc.NextStartPage = p;
        proc.EndPage = p - 1;
        ctx.Warn("TIME_BUDGET_REACHED",
            $"Stopped before page {p} to stay within the time limit. Call again with startPage={p}.");
    }
}

using System.Diagnostics;

namespace LocalDocumentOcr.Core;

/// <summary>
/// Cooperative time budget. ODC kills an external action after 95 s; we stop starting new work
/// well before that and return what we have, with nextStartPage so the caller can continue.
/// </summary>
internal sealed class Deadline
{
    private readonly Stopwatch _sw = Stopwatch.StartNew();
    public TimeSpan Budget { get; }

    public Deadline(TimeSpan budget) => Budget = budget;

    public TimeSpan Elapsed => _sw.Elapsed;
    public TimeSpan Remaining => Budget - _sw.Elapsed;
    public bool Expired => _sw.Elapsed >= Budget;

    /// <summary>True when less than <paramref name="needed"/> is left.</summary>
    public bool LessThan(TimeSpan needed) => Remaining < needed;
}

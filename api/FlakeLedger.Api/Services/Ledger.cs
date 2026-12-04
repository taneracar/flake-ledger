using FlakeLedger.Api.Data;
using FlakeLedger.Api.Domain;
using Microsoft.EntityFrameworkCore;

namespace FlakeLedger.Api.Services;

public sealed record TestSummary(
    string TestId,
    string Suite,
    string Name,
    Verdict Verdict,
    string Reason,
    int Runs,
    int Failures,
    double FlipRate,
    int SameCommitFlips,
    int TrailingFailures,
    Outcome LastOutcome,
    double AvgDurationSec,
    string? TopFingerprint,
    bool Quarantined);

public sealed record HistoryEntry(
    long RunSeq, string RunId, int Attempt, string Commit, Outcome Outcome, bool FlakyInRun,
    double DurationSec, string? Message, string? Fingerprint);

public sealed record FingerprintCount(string Fingerprint, int Count);

public sealed record QuarantineView(
    string TestId, string Reason, string Owner, DateTimeOffset CreatedAt,
    int ConsecutivePasses, int ReleaseAfter, bool ReadyToRelease);

public sealed record TestDetail(
    TestSummary Summary, IReadOnlyList<HistoryEntry> History,
    IReadOnlyList<FingerprintCount> Fingerprints, QuarantineView? Quarantine);

public sealed class Ledger(LedgerDb db, ClassifierOptions options)
{
    private sealed record Row(
        string TestId, string Suite, string Name, string Commit, long RunSeq, string RunId, int Attempt,
        Outcome Outcome, bool FlakyInRun, double DurationSec, string? Message, string? Fingerprint);

    // Filters go before the projection: EF cannot translate a Where on a constructor-projected record.
    private IQueryable<Row> Rows(string branch, string? testId = null) =>
        db.Results.Where(r => r.Run.Branch == branch && (testId == null || r.TestId == testId)).Select(r => new Row(
            r.TestId, r.Suite, r.Name, r.Run.Commit, r.RunSeq, r.Run.ExternalRunId, r.Run.Attempt,
            r.Outcome, r.FlakyInRun, r.DurationSec, r.Message, r.Fingerprint));

    private static readonly Dictionary<Verdict, int> Severity = new()
    {
        [Verdict.Broken] = 0, [Verdict.Flaky] = 1, [Verdict.Suspect] = 2, [Verdict.Insufficient] = 3, [Verdict.Stable] = 4,
    };

    public async Task<IReadOnlyList<TestSummary>> ListAsync(string branch, CancellationToken ct = default)
    {
        var rows = await Rows(branch).ToListAsync(ct);
        var quarantined = (await db.Quarantines.Select(q => q.TestId).ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);

        return rows
            .GroupBy(r => r.TestId, StringComparer.Ordinal)
            .Select(g => Summarise(g.ToList(), quarantined.Contains(g.Key)))
            .OrderBy(s => Severity[s.Verdict])
            .ThenByDescending(s => s.SameCommitFlips)
            .ThenByDescending(s => s.FlipRate)
            .ThenBy(s => s.TestId, StringComparer.Ordinal)
            .ToList();
    }

    public async Task<TestDetail?> DetailAsync(string testId, string branch, CancellationToken ct = default)
    {
        var rows = await Rows(branch, testId).ToListAsync(ct);
        if (rows.Count == 0) return null;

        var q = await db.Quarantines.FindAsync([testId], ct);
        var summary = Summarise(rows, q is not null);

        var history = rows
            .OrderByDescending(r => r.RunSeq)
            .Take(50)
            .Select(r => new HistoryEntry(r.RunSeq, r.RunId, r.Attempt, r.Commit, r.Outcome, r.FlakyInRun, r.DurationSec, r.Message, r.Fingerprint))
            .ToList();

        var fingerprints = rows
            .Where(r => r.Fingerprint is not null)
            .GroupBy(r => r.Fingerprint!)
            .Select(g => new FingerprintCount(g.Key, g.Count()))
            .OrderByDescending(f => f.Count).ThenBy(f => f.Fingerprint, StringComparer.Ordinal)
            .ToList();

        return new TestDetail(summary, history, fingerprints, q is null ? null : await ViewAsync(q, ct));
    }

    public async Task<IReadOnlyList<QuarantineView>> QuarantinesAsync(CancellationToken ct = default)
    {
        var list = await db.Quarantines.ToListAsync(ct);
        var views = new List<QuarantineView>(list.Count);
        foreach (var q in list.OrderBy(q => q.TestId, StringComparer.Ordinal))
            views.Add(await ViewAsync(q, ct));
        return views;
    }

    private async Task<QuarantineView> ViewAsync(Quarantine q, CancellationToken ct)
    {
        // Release readiness looks at every branch: a pass on a feature branch is still a pass.
        var since = await db.Results
            .Where(r => r.TestId == q.TestId && r.RunSeq > q.SinceRunSeq)
            .Select(r => new Observation(r.Run.Commit, r.RunSeq, r.Outcome, r.FlakyInRun))
            .ToListAsync(ct);
        var (passes, ready) = FlakeClassifier.ReleaseCheck(since, q.SinceRunSeq, options);
        return new QuarantineView(q.TestId, q.Reason, q.Owner, q.CreatedAt, passes, options.ReleaseAfterPasses, ready);
    }

    private TestSummary Summarise(List<Row> rows, bool quarantined)
    {
        var a = FlakeClassifier.Classify(rows.Select(r => new Observation(r.Commit, r.RunSeq, r.Outcome, r.FlakyInRun)), options);
        var latest = rows.MaxBy(r => r.RunSeq)!;
        var ran = rows.Where(r => r.Outcome != Outcome.Skipped).ToList();
        var top = rows.Where(r => r.Fingerprint is not null)
            .GroupBy(r => r.Fingerprint!)
            .OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => g.Key).FirstOrDefault();
        return new TestSummary(
            latest.TestId, latest.Suite, latest.Name, a.Verdict, a.Reason, a.Runs, a.Failures, a.FlipRate,
            a.SameCommitFlips, a.TrailingFailures, latest.Outcome,
            ran.Count == 0 ? 0 : Math.Round(ran.Average(r => r.DurationSec), 3), top, quarantined);
    }
}

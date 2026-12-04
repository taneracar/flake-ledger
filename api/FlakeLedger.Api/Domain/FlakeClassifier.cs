namespace FlakeLedger.Api.Domain;

/// <summary>One recorded result of one test in one CI run.</summary>
public sealed record Observation(string Commit, long RunSeq, Outcome Outcome, bool FlakyInRun);

public enum Verdict { Insufficient, Stable, Suspect, Flaky, Broken }

public sealed record ClassifierOptions
{
    /// <summary>How many most-recent non-skipped results to look at.</summary>
    public int Window { get; init; } = 30;
    /// <summary>Below this many results, flip rate alone is not trusted.</summary>
    public int MinRuns { get; init; } = 5;
    /// <summary>Trailing consecutive failures that mean "broken", not "flaky".</summary>
    public int BrokenStreak { get; init; } = 3;
    /// <summary>Flip rate at or above which a test is suspect without same-commit evidence.</summary>
    public double SuspectFlipRate { get; init; } = 0.2;
    /// <summary>Consecutive passes after quarantine before it is safe to release.</summary>
    public int ReleaseAfterPasses { get; init; } = 10;

    public static ClassifierOptions Default { get; } = new();
}

public sealed record Assessment(
    Verdict Verdict,
    int Runs,
    int Failures,
    double FlipRate,
    int SameCommitFlips,
    int TrailingFailures,
    string Reason);

/// <summary>
/// Pure classification of a test's recent history. The strongest evidence of flakiness is the
/// same commit producing both a pass and a failure: the code did not change, the result did.
/// Flip rate (pass/fail transitions between consecutive runs) is weaker evidence because a real
/// regression followed by a fix also flips.
/// </summary>
public static class FlakeClassifier
{
    public static Assessment Classify(IEnumerable<Observation> history, ClassifierOptions? options = null)
    {
        var o = options ?? ClassifierOptions.Default;

        // Oldest → newest, skipped results ignored, limited to the window.
        var window = history
            .Where(h => h.Outcome != Outcome.Skipped)
            .OrderBy(h => h.RunSeq)
            .TakeLast(o.Window)
            .ToList();

        var n = window.Count;
        var failures = window.Count(h => h.Outcome == Outcome.Failed);

        var flips = 0;
        for (var i = 1; i < n; i++)
            if (window[i].Outcome != window[i - 1].Outcome) flips++;
        var flipRate = n > 1 ? (double)flips / (n - 1) : 0;

        var mixedCommits = window
            .GroupBy(h => h.Commit, StringComparer.OrdinalIgnoreCase)
            .Count(g => g.Any(h => h.Outcome == Outcome.Passed) && g.Any(h => h.Outcome == Outcome.Failed));
        var inRun = window.Count(h => h.FlakyInRun);
        var sameCommitFlips = mixedCommits + inRun;

        var trailing = 0;
        for (var i = n - 1; i >= 0 && window[i].Outcome == Outcome.Failed; i--) trailing++;

        Assessment Make(Verdict v, string reason) =>
            new(v, n, failures, Math.Round(flipRate, 3), sameCommitFlips, trailing, reason);

        if (n == 0)
            return Make(Verdict.Insufficient, "No non-skipped results yet.");

        // Broken wins: a test failing every time right now needs a fix, not a quarantine.
        if (trailing >= o.BrokenStreak)
            return Make(Verdict.Broken, $"Failed the last {trailing} runs in a row.");

        if (sameCommitFlips > 0)
            return Make(Verdict.Flaky, Describe(mixedCommits, inRun));

        if (n < o.MinRuns)
            return Make(Verdict.Insufficient, $"Only {n} result(s); need {o.MinRuns} to judge flip rate.");

        if (flipRate >= o.SuspectFlipRate)
            return Make(Verdict.Suspect, $"Outcome flipped in {flips} of {n - 1} consecutive run pairs, but never on the same commit.");

        return Make(Verdict.Stable, failures == 0 ? "Passed every run in the window." : $"{failures} failure(s), no flakiness signal.");
    }

    private static string Describe(int mixedCommits, int inRun)
    {
        var parts = new List<string>();
        if (mixedCommits > 0) parts.Add($"{mixedCommits} commit(s) both passed and failed");
        if (inRun > 0) parts.Add($"{inRun} run(s) passed only after a retry");
        return string.Join("; ", parts) + ".";
    }

    /// <summary>
    /// Counts passes since the quarantine began (results from runs after <paramref name="sinceRunSeq"/>).
    /// Any failure resets the count. Ready when the count reaches the threshold.
    /// </summary>
    public static (int ConsecutivePasses, bool ReadyToRelease) ReleaseCheck(
        IEnumerable<Observation> history, long sinceRunSeq, ClassifierOptions? options = null)
    {
        var o = options ?? ClassifierOptions.Default;
        var streak = 0;
        foreach (var h in history.Where(h => h.RunSeq > sinceRunSeq && h.Outcome != Outcome.Skipped).OrderBy(h => h.RunSeq))
            streak = h.Outcome == Outcome.Passed && !h.FlakyInRun ? streak + 1 : 0;
        return (streak, streak >= o.ReleaseAfterPasses);
    }
}

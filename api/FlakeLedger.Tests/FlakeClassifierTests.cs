using FlakeLedger.Api.Domain;

namespace FlakeLedger.Tests;

public class FlakeClassifierTests
{
    private const Outcome P = Outcome.Passed;
    private const Outcome F = Outcome.Failed;
    private const Outcome S = Outcome.Skipped;

    /// <summary>One run per commit unless a commit is repeated. Seq = position.</summary>
    private static List<Observation> Runs(params (string Commit, Outcome Outcome)[] items) =>
        items.Select((x, i) => new Observation(x.Commit, i + 1, x.Outcome, false)).ToList();

    private static List<Observation> Distinct(params Outcome[] outcomes) =>
        Runs(outcomes.Select((o, i) => ($"c{i}", o)).ToArray());

    [Fact]
    public void No_history_is_insufficient()
    {
        Assert.Equal(Verdict.Insufficient, FlakeClassifier.Classify([]).Verdict);
    }

    [Fact]
    public void Only_skipped_results_are_insufficient()
    {
        var a = FlakeClassifier.Classify(Distinct(S, S, S, S, S, S));
        Assert.Equal(Verdict.Insufficient, a.Verdict);
        Assert.Equal(0, a.Runs);
    }

    [Fact]
    public void All_passes_is_stable()
    {
        var a = FlakeClassifier.Classify(Distinct(P, P, P, P, P));
        Assert.Equal(Verdict.Stable, a.Verdict);
        Assert.Equal(0, a.FlipRate);
    }

    [Fact]
    public void Few_runs_without_evidence_are_insufficient()
    {
        Assert.Equal(Verdict.Insufficient, FlakeClassifier.Classify(Distinct(P, F, P, P)).Verdict);
    }

    [Fact]
    public void Same_commit_pass_and_fail_is_flaky_even_with_two_runs()
    {
        var a = FlakeClassifier.Classify(Runs(("abc", F), ("abc", P)));
        Assert.Equal(Verdict.Flaky, a.Verdict);
        Assert.Equal(1, a.SameCommitFlips);
        Assert.Contains("1 commit(s) both passed and failed", a.Reason);
    }

    [Fact]
    public void Commit_comparison_ignores_case()
    {
        Assert.Equal(Verdict.Flaky, FlakeClassifier.Classify(Runs(("ABC123", F), ("abc123", P))).Verdict);
    }

    [Fact]
    public void A_pass_after_an_in_job_retry_is_flaky()
    {
        var obs = Distinct(P, P, P, P, P);
        obs[2] = obs[2] with { FlakyInRun = true };
        var a = FlakeClassifier.Classify(obs);
        Assert.Equal(Verdict.Flaky, a.Verdict);
        Assert.Contains("passed only after a retry", a.Reason);
    }

    [Fact]
    public void Three_trailing_failures_is_broken_even_with_older_flake_evidence()
    {
        var obs = Runs(("a", F), ("a", P), ("b", P), ("c", F), ("d", F), ("e", F));
        var a = FlakeClassifier.Classify(obs);
        Assert.Equal(Verdict.Broken, a.Verdict);
        Assert.Equal(3, a.TrailingFailures);
    }

    [Fact]
    public void Two_trailing_failures_on_different_commits_are_not_broken()
    {
        var a = FlakeClassifier.Classify(Distinct(P, P, P, P, F, F));
        Assert.NotEqual(Verdict.Broken, a.Verdict);
        Assert.Equal(2, a.TrailingFailures);
    }

    [Fact]
    public void Frequent_flips_across_commits_are_suspect_not_flaky()
    {
        var a = FlakeClassifier.Classify(Distinct(P, F, P, P, F, P, P, F, P, P));
        Assert.Equal(Verdict.Suspect, a.Verdict);
        Assert.Equal(6.0 / 9, a.FlipRate, 3);
    }

    [Fact]
    public void A_regression_and_its_fix_stays_stable()
    {
        // 20 runs: one block of failures in the middle = 2 flips / 19 pairs ≈ 0.105.
        var outcomes = Enumerable.Repeat(P, 20).ToArray();
        outcomes[8] = outcomes[9] = F;
        var a = FlakeClassifier.Classify(Distinct(outcomes));
        Assert.Equal(Verdict.Stable, a.Verdict);
        Assert.Equal(2, a.Failures);
        Assert.Contains("no flakiness signal", a.Reason);
    }

    [Fact]
    public void Flip_rate_exactly_at_threshold_is_suspect()
    {
        // 11 runs with one failure in the middle = 2 flips / 10 pairs = 0.2.
        var outcomes = Enumerable.Repeat(P, 11).ToArray();
        outcomes[5] = F;
        var a = FlakeClassifier.Classify(Distinct(outcomes));
        Assert.Equal(0.2, a.FlipRate);
        Assert.Equal(Verdict.Suspect, a.Verdict);
    }

    [Fact]
    public void Skipped_results_do_not_break_up_or_count_as_flips()
    {
        var a = FlakeClassifier.Classify(Distinct(P, S, P, S, P, P, P));
        Assert.Equal(Verdict.Stable, a.Verdict);
        Assert.Equal(5, a.Runs);
    }

    [Fact]
    public void Evidence_older_than_the_window_is_forgotten()
    {
        var obs = Runs(("old", F), ("old", P));
        obs.AddRange(Enumerable.Range(0, 30).Select(i => new Observation($"n{i}", 100 + i, P, false)));
        var a = FlakeClassifier.Classify(obs);
        Assert.Equal(Verdict.Stable, a.Verdict);
        Assert.Equal(30, a.Runs);
    }

    [Fact]
    public void Orders_by_run_sequence_not_input_order()
    {
        var obs = new List<Observation>
        {
            new("c", 3, F, false), new("a", 1, P, false), new("e", 5, F, false),
            new("b", 2, P, false), new("d", 4, F, false),
        };
        Assert.Equal(Verdict.Broken, FlakeClassifier.Classify(obs).Verdict);
    }

    [Fact]
    public void Options_change_the_thresholds()
    {
        var opt = new ClassifierOptions { BrokenStreak = 2, MinRuns = 2 };
        Assert.Equal(Verdict.Broken, FlakeClassifier.Classify(Distinct(P, F, F), opt).Verdict);
    }

    [Fact]
    public void Release_check_counts_passes_after_quarantine_and_resets_on_failure()
    {
        var obs = Distinct(F, F, P, P, F, P, P, P);
        var (passes, ready) = FlakeClassifier.ReleaseCheck(obs, sinceRunSeq: 2, new ClassifierOptions { ReleaseAfterPasses = 3 });
        Assert.Equal(3, passes);
        Assert.True(ready);
    }

    [Fact]
    public void Release_check_ignores_runs_before_quarantine_and_treats_retry_passes_as_not_clean()
    {
        var obs = Distinct(P, P, P, P, P);
        obs[4] = obs[4] with { FlakyInRun = true };
        var (passes, ready) = FlakeClassifier.ReleaseCheck(obs, sinceRunSeq: 1);
        Assert.Equal(0, passes);
        Assert.False(ready);
    }

    [Fact]
    public void Release_check_is_not_ready_below_threshold()
    {
        var (passes, ready) = FlakeClassifier.ReleaseCheck(Distinct(P, P, P), 0);
        Assert.Equal(3, passes);
        Assert.False(ready);
    }
}

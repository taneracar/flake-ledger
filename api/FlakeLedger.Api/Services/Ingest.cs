using System.Text.RegularExpressions;
using FlakeLedger.Api.Data;
using FlakeLedger.Api.Domain;
using Microsoft.EntityFrameworkCore;

namespace FlakeLedger.Api.Services;

public sealed record RunMeta(string RunId, int Attempt, string Commit, string Branch);

public sealed record IngestSummary(long RunSeq, int Tests, int Passed, int Failed, int Skipped, int FlakyInRun, bool Duplicate);

public abstract record IngestResult
{
    public sealed record Created(IngestSummary Summary) : IngestResult;
    public sealed record Duplicate(IngestSummary Summary) : IngestResult;
    public sealed record Invalid(Dictionary<string, string[]> Errors) : IngestResult;
    public sealed record BadReport(string Detail) : IngestResult;
    public sealed record Conflict(string Detail) : IngestResult;
}

public sealed partial class Ingest(LedgerDb db, TimeProvider clock)
{
    public static Dictionary<string, string[]> Validate(string? runId, int? attempt, string? commit, string? branch)
    {
        var errors = new Dictionary<string, string[]>();
        if (string.IsNullOrWhiteSpace(runId) || runId.Length > 100)
            errors["runId"] = ["Required, at most 100 characters."];
        if (attempt is < 1 or > 100)
            errors["attempt"] = ["Must be between 1 and 100."];
        if (commit is null || !Sha().IsMatch(commit))
            errors["commit"] = ["Must be a 7–40 character hex commit SHA."];
        if (string.IsNullOrWhiteSpace(branch) || branch.Length > 200)
            errors["branch"] = ["Required, at most 200 characters."];
        return errors;
    }

    public async Task<IngestResult> RunAsync(RunMeta meta, Stream xml, CancellationToken ct = default)
    {
        var errors = Validate(meta.RunId, meta.Attempt, meta.Commit, meta.Branch);
        if (errors.Count > 0) return new IngestResult.Invalid(errors);
        var commit = meta.Commit.ToLowerInvariant();

        IReadOnlyList<ParsedCase> cases;
        try { cases = JUnitParser.Parse(xml); }
        catch (JUnitFormatException ex) { return new IngestResult.BadReport(ex.Message); }

        var existing = await FindAsync(meta, ct);
        if (existing is not null) return Replay(existing, commit);

        var run = new Run
        {
            ExternalRunId = meta.RunId,
            Attempt = meta.Attempt,
            Commit = commit,
            Branch = meta.Branch,
            ReceivedAt = clock.GetUtcNow(),
            Results = cases.Select(c => new Result
            {
                TestId = c.TestId,
                Suite = c.Suite,
                Name = c.Name,
                Outcome = c.Outcome,
                DurationSec = c.DurationSec,
                FlakyInRun = c.FlakyInRun,
                Message = c.FailureMessage,
                Fingerprint = Fingerprint.Of(c.FailureMessage),
            }).ToList(),
        };
        db.Runs.Add(run);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            // Lost a race with a concurrent upload of the same (runId, attempt).
            db.ChangeTracker.Clear();
            existing = await FindAsync(meta, ct);
            if (existing is null) throw;
            return Replay(existing, commit);
        }

        return new IngestResult.Created(Summarise(run.Seq, run.Results, duplicate: false));
    }

    private Task<Run?> FindAsync(RunMeta meta, CancellationToken ct) =>
        db.Runs.Include(r => r.Results)
            .FirstOrDefaultAsync(r => r.ExternalRunId == meta.RunId && r.Attempt == meta.Attempt, ct);

    private static IngestResult Replay(Run existing, string commit) =>
        existing.Commit != commit
            ? new IngestResult.Conflict($"Run {existing.ExternalRunId} attempt {existing.Attempt} was already recorded for commit {existing.Commit}.")
            : new IngestResult.Duplicate(Summarise(existing.Seq, existing.Results, duplicate: true));

    private static IngestSummary Summarise(long seq, List<Result> results, bool duplicate) => new(
        seq,
        results.Count,
        results.Count(r => r.Outcome == Outcome.Passed),
        results.Count(r => r.Outcome == Outcome.Failed),
        results.Count(r => r.Outcome == Outcome.Skipped),
        results.Count(r => r.FlakyInRun),
        duplicate);

    [GeneratedRegex("^[0-9a-fA-F]{7,40}$")]
    private static partial Regex Sha();
}

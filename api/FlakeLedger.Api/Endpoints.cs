using FlakeLedger.Api.Data;
using FlakeLedger.Api.Domain;
using FlakeLedger.Api.Services;
using Microsoft.EntityFrameworkCore;

namespace FlakeLedger.Api;

public sealed record QuarantineRequest(string? TestId, string? Reason, string? Owner);

public static class Endpoints
{
    public static void MapLedgerEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api");

        api.MapGet("/health", () => Results.Ok(new { status = "ok" }));

        // CI uploads one JUnit report per job attempt:
        //   curl -X POST "$URL/api/runs?runId=$RUN&attempt=$ATTEMPT&commit=$SHA&branch=main" \
        //        -H 'Content-Type: application/xml' --data-binary @junit.xml
        api.MapPost("/runs", async (HttpRequest req, Ingest ingest, string? runId, int? attempt, string? commit, string? branch, CancellationToken ct) =>
        {
            var ctype = req.ContentType?.Split(';')[0].Trim().ToLowerInvariant();
            if (ctype is not ("application/xml" or "text/xml"))
                return Results.Problem("Send the JUnit report as application/xml.", statusCode: StatusCodes.Status415UnsupportedMediaType);

            var errors = Ingest.Validate(runId, attempt ?? 1, commit, branch);
            if (errors.Count > 0) return Results.ValidationProblem(errors);

            using var body = new MemoryStream();
            var buffer = new byte[81920];
            int read;
            while ((read = await req.Body.ReadAsync(buffer, ct)) > 0)
            {
                if (body.Length + read > Program.MaxReportBytes)
                    return Results.Problem($"Report is larger than {Program.MaxReportBytes / 1024 / 1024} MB.", statusCode: StatusCodes.Status413PayloadTooLarge);
                body.Write(buffer, 0, read);
            }
            body.Position = 0;

            var result = await ingest.RunAsync(new RunMeta(runId!, attempt ?? 1, commit!, branch!), body, ct);
            return result switch
            {
                IngestResult.Created c => Results.Created($"/api/runs/{c.Summary.RunSeq}", c.Summary),
                IngestResult.Duplicate d => Results.Ok(d.Summary),
                IngestResult.Invalid i => Results.ValidationProblem(i.Errors),
                IngestResult.BadReport b => Results.Problem(b.Detail, title: "Invalid JUnit report", statusCode: StatusCodes.Status400BadRequest),
                IngestResult.Conflict c => Results.Problem(c.Detail, statusCode: StatusCodes.Status409Conflict),
                _ => throw new InvalidOperationException(),
            };
        });

        api.MapGet("/branches", async (LedgerDb db, CancellationToken ct) =>
            Results.Ok(await db.Runs.Select(r => r.Branch).Distinct().OrderBy(b => b).ToListAsync(ct)));

        api.MapGet("/tests", async (Ledger ledger, string? branch, string? verdict, string? q, CancellationToken ct) =>
        {
            Verdict? filter = null;
            if (!string.IsNullOrEmpty(verdict))
            {
                if (!Enum.TryParse<Verdict>(verdict, ignoreCase: true, out var v) || !Enum.IsDefined(v))
                    return Results.ValidationProblem(new Dictionary<string, string[]> { ["verdict"] = [$"Unknown verdict '{verdict}'."] });
                filter = v;
            }
            var all = await ledger.ListAsync(string.IsNullOrWhiteSpace(branch) ? "main" : branch, ct);
            var items = all.Where(t => filter is null || t.Verdict == filter)
                .Where(t => string.IsNullOrWhiteSpace(q) || t.TestId.Contains(q.Trim(), StringComparison.OrdinalIgnoreCase));
            return Results.Ok(items);
        });

        // Test ids contain '::', '.', '/' and spaces, so they travel as a query parameter.
        api.MapGet("/test", async (Ledger ledger, string? id, string? branch, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(id))
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["id"] = ["Required."] });
            var detail = await ledger.DetailAsync(id, string.IsNullOrWhiteSpace(branch) ? "main" : branch, ct);
            return detail is null ? Results.NotFound() : Results.Ok(detail);
        });

        api.MapGet("/quarantine", async (Ledger ledger, CancellationToken ct) => Results.Ok(await ledger.QuarantinesAsync(ct)));

        // Plain text, one id per line: what a CI step reads to skip quarantined tests.
        api.MapGet("/quarantine/skiplist", async (LedgerDb db, CancellationToken ct) =>
        {
            var ids = await db.Quarantines.Select(q => q.TestId).ToListAsync(ct);
            ids.Sort(StringComparer.Ordinal);
            return Results.Text(ids.Count == 0 ? "" : string.Join('\n', ids) + "\n", "text/plain");
        });

        api.MapPost("/quarantine", async (QuarantineRequest body, LedgerDb db, Ledger ledger, TimeProvider clock, CancellationToken ct) =>
        {
            var errors = new Dictionary<string, string[]>();
            if (string.IsNullOrWhiteSpace(body.TestId)) errors["testId"] = ["Required."];
            if (string.IsNullOrWhiteSpace(body.Reason) || body.Reason.Length > 500) errors["reason"] = ["Required, at most 500 characters."];
            if (string.IsNullOrWhiteSpace(body.Owner) || body.Owner.Length > 100) errors["owner"] = ["Required, at most 100 characters."];
            if (errors.Count > 0) return Results.ValidationProblem(errors);

            var testId = body.TestId!;
            if (!await db.Results.AnyAsync(r => r.TestId == testId, ct)) return Results.NotFound();
            if (await db.Quarantines.AnyAsync(q => q.TestId == testId, ct))
                return Results.Problem("Test is already quarantined.", statusCode: StatusCodes.Status409Conflict);

            var since = await db.Runs.MaxAsync(r => (long?)r.Seq, ct) ?? 0;
            db.Quarantines.Add(new Quarantine
            {
                TestId = testId, Reason = body.Reason!.Trim(), Owner = body.Owner!.Trim(),
                CreatedAt = clock.GetUtcNow(), SinceRunSeq = since,
            });
            try { await db.SaveChangesAsync(ct); }
            catch (DbUpdateException) { return Results.Problem("Test is already quarantined.", statusCode: StatusCodes.Status409Conflict); }

            var view = (await ledger.QuarantinesAsync(ct)).Single(q => q.TestId == testId);
            return Results.Created($"/api/quarantine?id={Uri.EscapeDataString(testId)}", view);
        });

        api.MapDelete("/quarantine", async (LedgerDb db, string? id, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(id)) return Results.ValidationProblem(new Dictionary<string, string[]> { ["id"] = ["Required."] });
            var removed = await db.Quarantines.Where(q => q.TestId == id).ExecuteDeleteAsync(ct);
            return removed == 0 ? Results.NotFound() : Results.NoContent();
        });
    }
}

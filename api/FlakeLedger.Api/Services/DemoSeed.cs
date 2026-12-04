using System.Security;
using System.Text;
using FlakeLedger.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace FlakeLedger.Api.Services;

/// <summary>
/// SYNTHETIC demo data for local development only (enabled by Seed:Demo in
/// appsettings.Development.json). Every run is generated from a fixed random seed and written as a
/// JUnit XML string, then ingested through the same <see cref="Ingest"/> path as a real upload.
/// None of it comes from a real CI system.
/// </summary>
public static class DemoSeed
{
    private enum Kind { Stable, Flaky, FlakyInRun, BrokenFrom, Regression, Skipped, NewFrom }

    private sealed record Spec(string Suite, string Name, Kind Kind, double P = 0, int From = 0, int To = 0, string? Message = null);

    private static readonly Spec[] Specs =
    [
        new("api.CheckoutTests", "creates order from cart", Kind.Stable),
        new("api.CheckoutTests", "calculates tax for CA", Kind.Regression, From: 12, To: 14, Message: "Expected 7.25 but got 7.75"),
        new("api.CheckoutTests", "rejects expired card", Kind.Stable),
        new("api.CheckoutTests", "splits shipment by warehouse", Kind.NewFrom, From: 38),
        new("api.InventoryTests", "reserves stock concurrently", Kind.FlakyInRun, P: 0.25, Message: "Deadlock detected on row {n}"),
        new("api.InventoryTests", "releases reservation on cancel", Kind.Stable),
        new("api.InventoryTests", "lists low stock items", Kind.Stable),
        new("web.LoginSpec", "logs in with password", Kind.Stable),
        new("web.LoginSpec", "remembers device for 30 days", Kind.Flaky, P: 0.18, Message: "Cookie 'device_id' expired at {time}"),
        new("web.LoginSpec", "signs in with SSO", Kind.Skipped),
        new("web.CartSpec", "applies coupon after reload", Kind.Flaky, P: 0.22, Message: "Timeout after {ms}ms waiting for selector '.coupon-total'"),
        new("web.CartSpec", "updates quantity", Kind.Stable),
        new("web.CartSpec", "shows empty state", Kind.Stable),
        new("jobs.ExportJobTests", "writes csv with utc dates", Kind.BrokenFrom, From: 36, Message: "Expected '2026-11-30T08:00:00Z' but got '2026-11-30T00:00:00-08:00'"),
        new("jobs.ExportJobTests", "streams large export", Kind.Stable),
        new("jobs.SyncWorkerTests", "retries on 503", Kind.Flaky, P: 0.12, Message: "Expected 3 calls but got {calls}"),
        new("jobs.SyncWorkerTests", "dead-letters after max attempts", Kind.Stable),
        new("jobs.SyncWorkerTests", "resumes from checkpoint", Kind.Stable),
    ];

    public static async Task RunAsync(Ingest ingest, LedgerDb db)
    {
        if (await db.Runs.AnyAsync()) return;
        var rng = new Random(42);
        var runNo = 1000;

        async Task Push(string branch, int commitIndex, string sha)
        {
            for (var attempt = 1; attempt <= 2; attempt++)
            {
                var (xml, anyFailed) = Report(rng, commitIndex);
                await ingest.RunAsync(new RunMeta($"demo-{runNo}", attempt, sha, branch), new MemoryStream(Encoding.UTF8.GetBytes(xml)));
                // Like many CI setups, only some failed jobs get a manual or automatic retry.
                if (!anyFailed || rng.NextDouble() > 0.6) break;
            }
            runNo++;
        }

        for (var i = 0; i < 40; i++) await Push("main", i, Sha(rng));
        for (var i = 0; i < 6; i++) await Push("feat/bulk-export", 34 + i, Sha(rng));
    }

    private static string Sha(Random rng)
    {
        var bytes = new byte[20];
        rng.NextBytes(bytes);
        return Convert.ToHexStringLower(bytes);
    }

    private static (string Xml, bool AnyFailed) Report(Random rng, int commit)
    {
        var sb = new StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<testsuites>\n");
        var anyFailed = false;
        foreach (var suite in Specs.GroupBy(s => s.Suite))
        {
            sb.Append($"  <testsuite name=\"{suite.Key}\">\n");
            foreach (var s in suite)
            {
                if (s.Kind == Kind.NewFrom && commit < s.From) continue;
                var time = (0.05 + rng.NextDouble() * 1.5).ToString("0.000", System.Globalization.CultureInfo.InvariantCulture);
                var open = $"    <testcase classname=\"{s.Suite}\" name=\"{SecurityElement.Escape(s.Name)}\" time=\"{time}\"";
                var msg = s.Message is null ? "" : SecurityElement.Escape(Fill(s.Message, rng));
                switch (s.Kind)
                {
                    case Kind.Skipped:
                        sb.Append(open).Append("><skipped message=\"needs IdP sandbox\"/></testcase>\n");
                        break;
                    case Kind.Flaky when rng.NextDouble() < s.P:
                    case Kind.BrokenFrom when commit >= s.From:
                    case Kind.Regression when commit >= s.From && commit <= s.To:
                        anyFailed = true;
                        sb.Append(open).Append($"><failure message=\"{msg}\" type=\"AssertionError\"/></testcase>\n");
                        break;
                    case Kind.FlakyInRun when rng.NextDouble() < s.P:
                        sb.Append(open).Append($"><flakyFailure message=\"{msg}\" type=\"DbException\"/></testcase>\n");
                        break;
                    default:
                        sb.Append(open).Append("/>\n");
                        break;
                }
            }
            sb.Append("  </testsuite>\n");
        }
        return (sb.Append("</testsuites>\n").ToString(), anyFailed);
    }

    private static string Fill(string template, Random rng) => template
        .Replace("{n}", rng.Next(1000, 9999).ToString())
        .Replace("{ms}", rng.Next(4900, 5200).ToString())
        .Replace("{calls}", rng.Next(0, 2) == 0 ? "2" : "4")
        .Replace("{time}", new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero).AddMinutes(rng.Next(0, 40000)).ToString("yyyy-MM-ddTHH:mm:ssZ"));
}

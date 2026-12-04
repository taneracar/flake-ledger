using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;

namespace FlakeLedger.Tests;

/// <summary>Each test class instance gets its own in-memory SQLite database.</summary>
public sealed class LedgerFactory : WebApplicationFactory<Program>
{
    private readonly bool _seed;
    public LedgerFactory(bool seed) : this() => _seed = seed;

    private readonly string _cs = $"Data Source=file:ledger-{Guid.NewGuid():N}?mode=memory&cache=shared";
    private readonly SqliteConnection _keepAlive;

    public LedgerFactory()
    {
        _keepAlive = new SqliteConnection(_cs);
        _keepAlive.Open();
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("ConnectionStrings:Ledger", _cs);
        builder.UseSetting("Seed:Demo", _seed ? "true" : "false");
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing) _keepAlive.Dispose();
    }
}

public sealed class ApiTests : IDisposable
{
    private readonly LedgerFactory _factory = new();
    private readonly HttpClient _http;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public ApiTests() => _http = _factory.CreateClient();
    public void Dispose() => _factory.Dispose();

    private static string Report(params (string Name, bool Pass)[] cases)
    {
        var sb = new StringBuilder("<testsuite name=\"suite\">");
        foreach (var (name, pass) in cases)
            sb.Append(pass
                ? $"<testcase classname=\"Cart\" name=\"{name}\" time=\"0.1\"/>"
                : $"<testcase classname=\"Cart\" name=\"{name}\" time=\"0.2\"><failure message=\"Timeout after {Random.Shared.Next(4000, 6000)}ms\"/></testcase>");
        return sb.Append("</testsuite>").ToString();
    }

    private Task<HttpResponseMessage> Upload(string xml, string runId, string commit, int attempt = 1, string branch = "main", string contentType = "application/xml")
    {
        var content = new StringContent(xml, Encoding.UTF8, contentType);
        return _http.PostAsync($"/api/runs?runId={runId}&attempt={attempt}&commit={commit}&branch={Uri.EscapeDataString(branch)}", content);
    }

    private async Task<JsonElement> GetJson(string url)
    {
        var res = await _http.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return await res.Content.ReadFromJsonAsync<JsonElement>(Json);
    }

    private static string Sha(int i) => i.ToString("x7");

    [Fact]
    public async Task Upload_returns_201_with_counts()
    {
        var res = await Upload(Report(("a", true), ("b", false)), "r1", "abc1234");
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        var body = await res.Content.ReadFromJsonAsync<JsonElement>(Json);
        Assert.Equal(2, body.GetProperty("tests").GetInt32());
        Assert.Equal(1, body.GetProperty("passed").GetInt32());
        Assert.Equal(1, body.GetProperty("failed").GetInt32());
        Assert.False(body.GetProperty("duplicate").GetBoolean());
        Assert.StartsWith("/api/runs/", res.Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task Re_uploading_the_same_attempt_is_idempotent()
    {
        var xml = Report(("a", true));
        var first = await (await Upload(xml, "r1", "abc1234")).Content.ReadFromJsonAsync<JsonElement>(Json);
        var again = await Upload(xml, "r1", "ABC1234");
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        var body = await again.Content.ReadFromJsonAsync<JsonElement>(Json);
        Assert.True(body.GetProperty("duplicate").GetBoolean());
        Assert.Equal(first.GetProperty("runSeq").GetInt64(), body.GetProperty("runSeq").GetInt64());

        var list = await GetJson("/api/tests");
        Assert.Equal(1, list[0].GetProperty("runs").GetInt32());
    }

    [Fact]
    public async Task Same_run_id_with_a_different_commit_is_a_conflict()
    {
        await Upload(Report(("a", true)), "r1", "abc1234");
        var res = await Upload(Report(("a", true)), "r1", "def5678");
        Assert.Equal(HttpStatusCode.Conflict, res.StatusCode);
    }

    [Fact]
    public async Task A_new_attempt_of_the_same_run_is_a_new_result()
    {
        await Upload(Report(("a", false)), "r1", "abc1234", attempt: 1);
        var res = await Upload(Report(("a", true)), "r1", "abc1234", attempt: 2);
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        var t = (await GetJson("/api/tests"))[0];
        Assert.Equal("flaky", t.GetProperty("verdict").GetString());
    }

    [Fact]
    public async Task Rejects_non_xml_content_type()
    {
        var res = await Upload(Report(("a", true)), "r1", "abc1234", contentType: "application/json");
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, res.StatusCode);
    }

    [Theory]
    [InlineData("runId=&attempt=1&commit=abc1234&branch=main", "runId")]
    [InlineData("runId=r&attempt=0&commit=abc1234&branch=main", "attempt")]
    [InlineData("runId=r&attempt=1&commit=xyz&branch=main", "commit")]
    [InlineData("runId=r&attempt=1&commit=abc1234", "branch")]
    public async Task Validates_run_metadata(string query, string field)
    {
        var res = await _http.PostAsync($"/api/runs?{query}", new StringContent(Report(("a", true)), Encoding.UTF8, "application/xml"));
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        var body = await res.Content.ReadFromJsonAsync<JsonElement>(Json);
        Assert.True(body.GetProperty("errors").TryGetProperty(field, out _));
    }

    [Fact]
    public async Task Malformed_report_is_400_and_stores_nothing()
    {
        var res = await Upload("<testsuite><testcase name=", "r1", "abc1234");
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        Assert.Equal(0, (await GetJson("/api/tests")).GetArrayLength());
    }

    [Fact]
    public async Task Oversized_report_is_413()
    {
        var huge = "<testsuite name=\"s\">" + new string(' ', (int)Program.MaxReportBytes) + "</testsuite>";
        var res = await Upload(huge, "r1", "abc1234");
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, res.StatusCode);
    }

    private async Task SeedHistory()
    {
        // 6 commits on main. "steady" always passes; "coupon" fails then passes on a retry of commit 2;
        // "csv" fails the last 3 runs; "fresh" only exists in the last 2 runs.
        for (var i = 0; i < 6; i++)
        {
            var cases = new List<(string, bool)> { ("steady", true), ("coupon", i != 2), ("csv", i < 3) };
            if (i >= 4) cases.Add(("fresh", true));
            await Upload(Report(cases.ToArray()), $"run{i}", Sha(i));
        }
        await Upload(Report(("steady", true), ("coupon", true), ("csv", false)), "run2", Sha(2), attempt: 2);
        // A feature branch with its own history that must not leak into main.
        await Upload(Report(("steady", false)), "feat1", Sha(99), branch: "feat/x");
    }

    [Fact]
    public async Task Lists_tests_by_severity_with_verdicts()
    {
        await SeedHistory();
        var list = await GetJson("/api/tests?branch=main");
        var verdicts = list.EnumerateArray().Select(t => (t.GetProperty("name").GetString()!, t.GetProperty("verdict").GetString()!)).ToList();
        Assert.Equal(
            [("csv", "broken"), ("coupon", "flaky"), ("fresh", "insufficient"), ("steady", "stable")],
            verdicts);
        var coupon = list[1];
        Assert.Equal("Cart::coupon", coupon.GetProperty("testId").GetString());
        Assert.Equal("timeout after <n>ms", coupon.GetProperty("topFingerprint").GetString());
    }

    [Fact]
    public async Task Branches_are_isolated()
    {
        await SeedHistory();
        var feat = await GetJson("/api/tests?branch=feat%2Fx");
        Assert.Equal(1, feat.GetArrayLength());
        Assert.Equal(1, feat[0].GetProperty("failures").GetInt32());
        var branches = await GetJson("/api/branches");
        Assert.Equal(["feat/x", "main"], branches.EnumerateArray().Select(b => b.GetString()!).ToArray());
    }

    [Fact]
    public async Task Filters_by_verdict_and_search()
    {
        await SeedHistory();
        var flaky = await GetJson("/api/tests?verdict=Flaky");
        Assert.Equal("coupon", Assert.Single(flaky.EnumerateArray()).GetProperty("name").GetString());
        var q = await GetJson("/api/tests?q=STEAD");
        Assert.Equal("steady", Assert.Single(q.EnumerateArray()).GetProperty("name").GetString());
        var bad = await _http.GetAsync("/api/tests?verdict=wobbly");
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        var numeric = await _http.GetAsync("/api/tests?verdict=42");
        Assert.Equal(HttpStatusCode.BadRequest, numeric.StatusCode);
    }

    [Fact]
    public async Task Detail_has_history_newest_first_and_fingerprint_counts()
    {
        await SeedHistory();
        var d = await GetJson("/api/test?id=" + Uri.EscapeDataString("Cart::coupon"));
        var history = d.GetProperty("history");
        Assert.Equal(7, history.GetArrayLength());
        var seqs = history.EnumerateArray().Select(h => h.GetProperty("runSeq").GetInt64()).ToList();
        Assert.Equal(seqs.OrderDescending(), seqs);
        var fp = Assert.Single(d.GetProperty("fingerprints").EnumerateArray());
        Assert.Equal(1, fp.GetProperty("count").GetInt32());
        Assert.Equal(JsonValueKind.Null, d.GetProperty("quarantine").ValueKind);
    }

    [Fact]
    public async Task Detail_for_unknown_test_is_404()
    {
        Assert.Equal(HttpStatusCode.NotFound, (await _http.GetAsync("/api/test?id=nope")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _http.GetAsync("/api/test")).StatusCode);
    }

    [Fact]
    public async Task Quarantine_lifecycle_and_skiplist()
    {
        await SeedHistory();
        var req = new { testId = "Cart::coupon", reason = "Times out on slow runners", owner = "taner" };

        var created = await _http.PostAsJsonAsync("/api/quarantine", req);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var view = await created.Content.ReadFromJsonAsync<JsonElement>(Json);
        Assert.Equal(0, view.GetProperty("consecutivePasses").GetInt32());
        Assert.False(view.GetProperty("readyToRelease").GetBoolean());

        Assert.Equal(HttpStatusCode.Conflict, (await _http.PostAsJsonAsync("/api/quarantine", req)).StatusCode);
        Assert.Equal("Cart::coupon\n", await _http.GetStringAsync("/api/quarantine/skiplist"));
        Assert.True((await GetJson("/api/tests?verdict=flaky"))[0].GetProperty("quarantined").GetBoolean());

        // Ten clean passes after quarantining make it releasable.
        for (var i = 0; i < 10; i++)
            await Upload(Report(("coupon", true)), $"after{i}", Sha(100 + i));
        var q = Assert.Single((await GetJson("/api/quarantine")).EnumerateArray());
        Assert.Equal(10, q.GetProperty("consecutivePasses").GetInt32());
        Assert.True(q.GetProperty("readyToRelease").GetBoolean());

        // One failure resets it.
        await Upload(Report(("coupon", false)), "after-fail", Sha(200));
        q = (await GetJson("/api/quarantine"))[0];
        Assert.Equal(0, q.GetProperty("consecutivePasses").GetInt32());

        var del = await _http.DeleteAsync("/api/quarantine?id=" + Uri.EscapeDataString("Cart::coupon"));
        Assert.Equal(HttpStatusCode.NoContent, del.StatusCode);
        Assert.Equal("", await _http.GetStringAsync("/api/quarantine/skiplist"));
        Assert.Equal(HttpStatusCode.NotFound, (await _http.DeleteAsync("/api/quarantine?id=x")).StatusCode);
    }

    [Fact]
    public async Task Quarantine_validates_input_and_unknown_tests()
    {
        var bad = await _http.PostAsJsonAsync("/api/quarantine", new { testId = "", reason = "", owner = "" });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        var errors = (await bad.Content.ReadFromJsonAsync<JsonElement>(Json)).GetProperty("errors");
        Assert.True(errors.TryGetProperty("testId", out _));
        Assert.True(errors.TryGetProperty("reason", out _));
        Assert.True(errors.TryGetProperty("owner", out _));

        var unknown = await _http.PostAsJsonAsync("/api/quarantine", new { testId = "Nope::x", reason = "r", owner = "o" });
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    [Fact]
    public async Task Health_is_ok()
    {
        Assert.Equal("ok", (await GetJson("/api/health")).GetProperty("status").GetString());
    }
}

public sealed class DemoSeedTests
{
    [Fact]
    public async Task Synthetic_demo_seed_produces_every_verdict_through_the_real_ingest_path()
    {
        using var factory = new LedgerFactory(seed: true);
        var http = factory.CreateClient();
        var list = await http.GetFromJsonAsync<JsonElement>("/api/tests?branch=main");
        var byName = list.EnumerateArray().ToDictionary(t => t.GetProperty("name").GetString()!, t => t.GetProperty("verdict").GetString());
        Assert.Equal("broken", byName["writes csv with utc dates"]);
        Assert.Equal("flaky", byName["reserves stock concurrently"]);
        Assert.Equal("insufficient", byName["splits shipment by warehouse"]);
        Assert.Equal("insufficient", byName["signs in with SSO"]);
        Assert.Equal("stable", byName["calculates tax for CA"]);
        Assert.Equal("stable", byName["creates order from cart"]);
        var branches = await http.GetFromJsonAsync<string[]>("/api/branches");
        Assert.Equal(["feat/bulk-export", "main"], branches!);
    }
}

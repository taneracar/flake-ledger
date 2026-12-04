using System.Globalization;
using System.Xml;

namespace FlakeLedger.Api.Domain;

public enum Outcome { Passed, Failed, Skipped }

/// <summary>One test case from one JUnit report, after merging duplicates.</summary>
public sealed record ParsedCase(
    string TestId,
    string Suite,
    string Name,
    Outcome Outcome,
    double DurationSec,
    bool FlakyInRun,
    string? FailureMessage);

public sealed class JUnitFormatException(string message) : Exception(message);

/// <summary>
/// Streaming JUnit XML reader. Handles &lt;testsuites&gt; and a bare &lt;testsuite&gt; root,
/// nested suites, &lt;failure&gt;/&lt;error&gt;/&lt;skipped&gt;, and Maven Surefire rerun
/// elements (&lt;flakyFailure&gt;, &lt;flakyError&gt;, &lt;rerunFailure&gt;, &lt;rerunError&gt;).
/// DTDs are refused, so XXE / entity-expansion payloads are rejected.
/// </summary>
public static class JUnitParser
{
    public const int MaxMessageLength = 500;

    public static IReadOnlyList<ParsedCase> Parse(Stream xml)
    {
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            IgnoreComments = true,
            IgnoreWhitespace = true,
        };

        var raw = new List<RawCase>();
        var suiteStack = new Stack<string>();
        var sawRoot = false;

        try
        {
            using var reader = XmlReader.Create(xml, settings);
            while (reader.Read())
            {
                if (reader.NodeType == XmlNodeType.EndElement && reader.LocalName == "testsuite")
                {
                    if (suiteStack.Count > 0) suiteStack.Pop();
                    continue;
                }
                if (reader.NodeType != XmlNodeType.Element) continue;

                if (!sawRoot)
                {
                    if (reader.LocalName is not ("testsuites" or "testsuite"))
                        throw new JUnitFormatException($"Root element must be <testsuites> or <testsuite>, got <{reader.LocalName}>.");
                    sawRoot = true;
                }

                switch (reader.LocalName)
                {
                    case "testsuite":
                        var suiteName = reader.GetAttribute("name") ?? "";
                        if (reader.IsEmptyElement) break; // empty suite: nothing to push or pop
                        suiteStack.Push(suiteName);
                        break;
                    case "testcase":
                        raw.Add(ReadCase(reader, suiteStack.Count > 0 ? suiteStack.Peek() : ""));
                        break;
                }
            }
        }
        catch (XmlException ex)
        {
            throw new JUnitFormatException($"Malformed XML: {ex.Message}");
        }

        if (!sawRoot) throw new JUnitFormatException("Empty document.");
        return Merge(raw);
    }

    private sealed record RawCase(string TestId, string Suite, string Name, Outcome Outcome, double Duration, bool FlakyInRun, string? Message);

    private static RawCase ReadCase(XmlReader reader, string suite)
    {
        var name = reader.GetAttribute("name");
        if (string.IsNullOrWhiteSpace(name))
            throw new JUnitFormatException("<testcase> without a name attribute.");
        var classname = reader.GetAttribute("classname");
        var group = string.IsNullOrWhiteSpace(classname) ? suite : classname;
        var duration = double.TryParse(reader.GetAttribute("time"), NumberStyles.Float, CultureInfo.InvariantCulture, out var t) && t >= 0 ? t : 0;

        var failed = false;
        var skipped = false;
        var flakyRerun = false;
        string? message = null;

        if (!reader.IsEmptyElement)
        {
            var depth = reader.Depth;
            while (reader.Read() && !(reader.NodeType == XmlNodeType.EndElement && reader.Depth == depth))
            {
                if (reader.NodeType != XmlNodeType.Element || reader.Depth != depth + 1) continue;
                switch (reader.LocalName)
                {
                    case "failure":
                    case "error":
                    case "rerunFailure":
                    case "rerunError":
                        failed = true;
                        message ??= MessageOf(reader);
                        break;
                    case "flakyFailure":
                    case "flakyError":
                        // Surefire: failed at least once, then passed on a rerun in the same job.
                        flakyRerun = true;
                        message ??= MessageOf(reader);
                        break;
                    case "skipped":
                        skipped = true;
                        break;
                }
            }
        }

        var outcome = failed ? Outcome.Failed : skipped ? Outcome.Skipped : Outcome.Passed;
        return new RawCase($"{group}::{name}", group, name, outcome, duration, flakyRerun && !failed, Truncate(message));
    }

    private static string? MessageOf(XmlReader reader)
    {
        var msg = reader.GetAttribute("message");
        if (string.IsNullOrWhiteSpace(msg)) msg = reader.GetAttribute("type");
        return string.IsNullOrWhiteSpace(msg) ? null : msg.Trim();
    }

    private static string? Truncate(string? s) =>
        s is null ? null : s.Length <= MaxMessageLength ? s : s[..MaxMessageLength];

    /// <summary>
    /// The same test id can appear more than once in one report (reruns written as separate
    /// testcases, or parametrised tests with identical names). Merge rule: any failure makes the
    /// case Failed; a mix of passes and failures inside the same report is in-run flakiness.
    /// </summary>
    private static List<ParsedCase> Merge(List<RawCase> raw)
    {
        return raw
            .GroupBy(r => r.TestId, StringComparer.Ordinal)
            .Select(g =>
            {
                var first = g.First();
                var anyFail = g.Any(r => r.Outcome == Outcome.Failed);
                var anyPass = g.Any(r => r.Outcome == Outcome.Passed);
                var allSkipped = g.All(r => r.Outcome == Outcome.Skipped);
                var outcome = anyFail ? Outcome.Failed : allSkipped ? Outcome.Skipped : Outcome.Passed;
                var flaky = g.Any(r => r.FlakyInRun) || (anyFail && anyPass);
                var message = g.Select(r => r.Message).FirstOrDefault(m => m is not null);
                return new ParsedCase(first.TestId, first.Suite, first.Name, outcome, g.Sum(r => r.Duration), flaky, message);
            })
            .ToList();
    }
}

using System.Text;
using FlakeLedger.Api.Domain;

namespace FlakeLedger.Tests;

public class JUnitParserTests
{
    private static IReadOnlyList<ParsedCase> Parse(string xml) => JUnitParser.Parse(new MemoryStream(Encoding.UTF8.GetBytes(xml)));

    [Fact]
    public void Reads_testsuites_root_with_pass_fail_error_and_skip()
    {
        var cases = Parse("""
            <testsuites>
              <testsuite name="Cart">
                <testcase classname="web.Cart" name="adds item" time="0.5"/>
                <testcase classname="web.Cart" name="removes item" time="1.25"><failure message="expected 1 got 2">stack</failure></testcase>
                <testcase classname="web.Cart" name="crashes"><error type="NullReferenceException"/></testcase>
                <testcase classname="web.Cart" name="later"><skipped/></testcase>
              </testsuite>
            </testsuites>
            """);

        Assert.Equal(4, cases.Count);
        var byName = cases.ToDictionary(c => c.Name);
        Assert.Equal(Outcome.Passed, byName["adds item"].Outcome);
        Assert.Equal(0.5, byName["adds item"].DurationSec);
        Assert.Equal(Outcome.Failed, byName["removes item"].Outcome);
        Assert.Equal("expected 1 got 2", byName["removes item"].FailureMessage);
        Assert.Equal(Outcome.Failed, byName["crashes"].Outcome);
        Assert.Equal("NullReferenceException", byName["crashes"].FailureMessage); // falls back to type
        Assert.Equal(Outcome.Skipped, byName["later"].Outcome);
        Assert.Equal("web.Cart::adds item", byName["adds item"].TestId);
    }

    [Fact]
    public void Reads_bare_testsuite_root_and_falls_back_to_suite_name_without_classname()
    {
        var cases = Parse("""<testsuite name="vitest"><testcase name="sums"/></testsuite>""");
        var c = Assert.Single(cases);
        Assert.Equal("vitest::sums", c.TestId);
        Assert.Equal("vitest", c.Suite);
    }

    [Fact]
    public void Nested_suites_use_the_innermost_suite_and_pop_correctly()
    {
        var cases = Parse("""
            <testsuites>
              <testsuite name="outer">
                <testsuite name="inner"><testcase name="a"/></testsuite>
                <testsuite name="empty"/>
                <testcase name="b"/>
              </testsuite>
            </testsuites>
            """);
        Assert.Equal(["inner::a", "outer::b"], cases.Select(c => c.TestId).Order().ToArray());
    }

    [Fact]
    public void Surefire_flakyFailure_is_a_pass_with_in_run_flakiness()
    {
        var c = Assert.Single(Parse("""
            <testsuite name="s"><testcase classname="Inv" name="reserve">
              <flakyFailure message="Deadlock detected" type="DbException"/>
            </testcase></testsuite>
            """));
        Assert.Equal(Outcome.Passed, c.Outcome);
        Assert.True(c.FlakyInRun);
        Assert.Equal("Deadlock detected", c.FailureMessage);
    }

    [Fact]
    public void Surefire_rerunFailure_is_a_failure_not_a_flake()
    {
        var c = Assert.Single(Parse("""
            <testsuite name="s"><testcase classname="Inv" name="reserve">
              <rerunFailure message="still broken"/>
            </testcase></testsuite>
            """));
        Assert.Equal(Outcome.Failed, c.Outcome);
        Assert.False(c.FlakyInRun);
    }

    [Fact]
    public void Duplicate_cases_in_one_report_merge_and_mixed_results_count_as_in_run_flake()
    {
        var cases = Parse("""
            <testsuite name="s">
              <testcase classname="A" name="x" time="1"><failure message="boom"/></testcase>
              <testcase classname="A" name="x" time="2"/>
              <testcase classname="A" name="y"><skipped/></testcase>
              <testcase classname="A" name="y"/>
            </testsuite>
            """);
        var x = cases.Single(c => c.Name == "x");
        Assert.Equal(Outcome.Failed, x.Outcome);
        Assert.True(x.FlakyInRun);
        Assert.Equal(3, x.DurationSec);
        var y = cases.Single(c => c.Name == "y");
        Assert.Equal(Outcome.Passed, y.Outcome);
        Assert.False(y.FlakyInRun);
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("-3")]
    [InlineData("")]
    public void Bad_or_negative_time_becomes_zero(string time)
    {
        var c = Assert.Single(Parse($"""<testsuite name="s"><testcase name="t" time="{time}"/></testsuite>"""));
        Assert.Equal(0, c.DurationSec);
    }

    [Fact]
    public void Long_messages_are_truncated()
    {
        var msg = new string('m', 2000);
        var c = Assert.Single(Parse($"""<testsuite name="s"><testcase name="t"><failure message="{msg}"/></testcase></testsuite>"""));
        Assert.Equal(JUnitParser.MaxMessageLength, c.FailureMessage!.Length);
    }

    [Theory]
    [InlineData("""<testsuite name="s"><testcase classname="A"/></testsuite>""", "without a name")]
    [InlineData("""<html><body/></html>""", "Root element")]
    [InlineData("""<testsuite name="s"><testcase name="a">""", "Malformed")]
    [InlineData("", "Malformed")]
    public void Rejects_invalid_reports(string xml, string expected)
    {
        var ex = Assert.Throws<JUnitFormatException>(() => Parse(xml));
        Assert.Contains(expected, ex.Message);
    }

    [Fact]
    public void Refuses_DTDs_so_external_entities_cannot_be_read()
    {
        var xxe = """
            <?xml version="1.0"?>
            <!DOCTYPE testsuite [<!ENTITY xxe SYSTEM "file:///etc/passwd">]>
            <testsuite name="s"><testcase name="t"><failure message="&xxe;"/></testcase></testsuite>
            """;
        Assert.Throws<JUnitFormatException>(() => Parse(xxe));
    }

    [Fact]
    public void Refuses_any_DOCTYPE_even_without_entities()
    {
        // Prohibit, not Ignore: a report never needs a DTD, so any DOCTYPE is rejected outright.
        Assert.Throws<JUnitFormatException>(() => Parse("""<!DOCTYPE testsuite><testsuite name="s"><testcase name="t"/></testsuite>"""));
    }
}

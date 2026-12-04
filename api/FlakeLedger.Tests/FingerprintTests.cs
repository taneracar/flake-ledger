using FlakeLedger.Api.Domain;

namespace FlakeLedger.Tests;

public class FingerprintTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Empty_messages_have_no_fingerprint(string? msg) => Assert.Null(Fingerprint.Of(msg));

    [Fact]
    public void Numbers_are_normalised_so_timings_group_together()
    {
        Assert.Equal(
            Fingerprint.Of("Timeout after 5023ms waiting for '.total'"),
            Fingerprint.Of("Timeout after 4981ms waiting for '.total'"));
        Assert.Equal("timeout after <n>ms waiting for '.total'", Fingerprint.Of("Timeout after 5023ms waiting for '.total'"));
    }

    [Fact]
    public void Guids_timestamps_and_hex_are_replaced()
    {
        Assert.Equal(
            "order <guid> failed at <time> (ptr <hex>, sha <hex>)",
            Fingerprint.Of("Order 3f2504e0-4f89-11d3-9a0c-0305e82c3301 failed at 2026-12-04T08:15:30.123Z (ptr 0x7ffe12, sha a1b2c3d4e5f6a7b8)"));
    }

    [Fact]
    public void Only_the_first_line_counts()
    {
        Assert.Equal("assertion failed", Fingerprint.Of("Assertion failed\n   at Foo.Bar() line 42\n   at Baz()"));
    }

    [Fact]
    public void Different_failures_stay_different()
    {
        Assert.NotEqual(Fingerprint.Of("Expected 3 calls but got 2"), Fingerprint.Of("Connection refused"));
    }

    [Fact]
    public void Long_messages_are_capped()
    {
        Assert.Equal(Fingerprint.MaxLength, Fingerprint.Of(new string('x', 500))!.Length);
    }
}

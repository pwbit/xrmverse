using FluentAssertions;
using Xrmd.Schema.Apps;

namespace Xrmd.Schema.Tests.Apps;

public class AppIdsTests
{
    [Fact]
    public void Same_input_gives_same_id()
    {
        AppIds.Of("ac", "form", "ac_project|main").Should().Be(AppIds.Of("ac", "form", "ac_project|main"));
    }

    [Fact]
    public void Case_does_not_matter()
    {
        var lower = AppIds.Of("ac", "form", "ac_project|main");
        AppIds.Of("AC", "form", "ac_project|main").Should().Be(lower);
        AppIds.Of("ac", "Form", "ac_project|main").Should().Be(lower);
        AppIds.Of("ac", "form", "AC_Project|Main").Should().Be(lower);
    }

    [Fact]
    public void Different_kind_gives_different_id()
    {
        AppIds.Of("ac", "form", "ac_project").Should().NotBe(AppIds.Of("ac", "view", "ac_project"));
    }

    [Fact]
    public void Is_version_5()
    {
        var id = AppIds.Of("ac", "app", "ac_projecttracker");
        id.ToString("N")[12].Should().Be('5');
        // Variant 10xx: the high nibble of byte 8 (the clock_seq_hi_and_reserved byte) is 8, 9, a or b.
        var variantByte = id.ToByteArray()[8];
        (variantByte & 0xC0).Should().Be(0x80);
    }

    [Fact]
    public void Known_vector()
    {
        // Computed with Python: uuid.uuid5(uuid.UUID('6f3b2a1e-4c8d-5e9f-a0b1-c2d3e4f5a6b7'), 'ac|form|ac_project|main')
        AppIds.Of("ac", "form", "ac_project|main").Should().Be(new Guid("6dac225e-ccb6-5019-b2fb-07f6745367c1"));
    }
}

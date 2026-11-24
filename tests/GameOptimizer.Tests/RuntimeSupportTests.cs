using GameOptimizer.Core.Models;

namespace GameOptimizer.Tests;

public class RuntimeSupportTests
{
    private static readonly DateOnly Today = new(2026, 11, 24);

    [Theory]
    [InlineData(8, RuntimeSupportStatus.EndOfSupport)]
    [InlineData(9, RuntimeSupportStatus.EndOfSupport)]
    [InlineData(10, RuntimeSupportStatus.Supported)]
    [InlineData(11, RuntimeSupportStatus.Supported)]
    [InlineData(12, RuntimeSupportStatus.Unknown)]
    public void Lifecycle_status_matches_microsoft_policy(int major, RuntimeSupportStatus expected) =>
        Assert.Equal(expected, RuntimeSupport.Evaluate(new Version(major, 0, 0), $".NET {major}", Today).Status);

    [Fact]
    public void Warns_ninety_days_before_end_of_support() =>
        Assert.Equal(RuntimeSupportStatus.EndingSoon,
            RuntimeSupport.Evaluate(new Version(10, 0, 15), ".NET 10", new DateOnly(2028, 10, 1)).Status);

    [Theory]
    [InlineData(0xFFFEL)]
    [InlineData(-1L)]
    public void Affinity_mask_roundtrips_on_64bit(long mask)
    {
        Assert.True(Environment.Is64BitProcess);
        Assert.Equal(mask, (long)GameOptimizer.Infrastructure.Processes.ProcessTweaker.ToNativeMask(mask));
    }

    [Fact]
    public void Tests_run_on_a_supported_runtime()
    {
        var current = RuntimeSupport.Current();
        Assert.True(current.Status is RuntimeSupportStatus.Supported or RuntimeSupportStatus.Unknown, current.ToString());
    }
}

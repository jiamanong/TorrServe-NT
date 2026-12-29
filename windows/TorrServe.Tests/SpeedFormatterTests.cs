using TorrServe.Windows.Settings;
using Xunit;

namespace TorrServe.Tests;

public sealed class SpeedFormatterTests
{
    private const double Kilobyte = 1024.0;
    private const double Megabyte = 1024.0 * 1024.0;

    [Theory]
    [InlineData(0, "0 KB/s")]
    [InlineData(512 * 1024, "512 KB/s")]
    [InlineData(1024 * 1024 - 1, "1024 KB/s")]
    [InlineData(1024 * 1024, "1.0 MB/s")]
    [InlineData(1.5 * 1024 * 1024, "1.5 MB/s")]
    public void Automatic_MatchesMacOSFormatter(double bytesPerSecond, string expected)
    {
        Assert.Equal(expected, SpeedFormatter.Format(bytesPerSecond, SpeedDisplayUnit.Automatic));
    }

    [Theory]
    [InlineData(0, "0.00 MB/s")]
    [InlineData(1536 * 1024, "1.50 MB/s")]
    public void Megabytes_AlwaysUsesTwoDecimals(double bytesPerSecond, string expected)
    {
        Assert.Equal(expected, SpeedFormatter.Format(bytesPerSecond, SpeedDisplayUnit.Megabytes));
    }

    [Theory]
    [InlineData(0, "0.0 Mbit/s")]
    [InlineData(125_000, "1.0 Mbit/s")]
    [InlineData(1_000_000, "8.0 Mbit/s")]
    public void Megabits_ConvertsBytesPerSecondToMegabits(double bytesPerSecond, string expected)
    {
        Assert.Equal(expected, SpeedFormatter.Format(bytesPerSecond, SpeedDisplayUnit.Megabits));
    }

    [Fact]
    public void InvalidAndNegativeInput_IsTreatedAsZero()
    {
        Assert.Equal("0 KB/s", SpeedFormatter.Format(-1, SpeedDisplayUnit.Automatic));
        Assert.Equal("0 KB/s", SpeedFormatter.Format(double.NaN, SpeedDisplayUnit.Automatic));
        Assert.Equal("0 KB/s", SpeedFormatter.Format(double.PositiveInfinity, SpeedDisplayUnit.Automatic));
        Assert.Equal("0.00 MB/s", SpeedFormatter.Format(-1, SpeedDisplayUnit.Megabytes));
        Assert.Equal("0.0 Mbit/s", SpeedFormatter.Format(double.NaN, SpeedDisplayUnit.Megabits));
    }

    [Fact]
    public void Automatic_ThresholdIsExactlyOneMegabyte()
    {
        Assert.Equal("1024 KB/s", SpeedFormatter.Format(Megabyte - 1, SpeedDisplayUnit.Automatic));
        Assert.Equal("1.0 MB/s", SpeedFormatter.Format(Megabyte, SpeedDisplayUnit.Automatic));
        Assert.Equal("1.0 MB/s", SpeedFormatter.Format(Kilobyte * 1024, SpeedDisplayUnit.Automatic));
    }
}

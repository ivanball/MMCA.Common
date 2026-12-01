using AwesomeAssertions;
using MMCA.Common.UI.Services.Capabilities.Files;

namespace MMCA.Common.UI.Tests.Services.Capabilities.Files;

/// <summary>
/// <see cref="SafeFileName.Reduce"/>: a suggested name is cut down to a bare file name, so it cannot
/// steer a staging write out of its folder, and a value with nothing usable left is null.
/// </summary>
public sealed class SafeFileNameTests
{
    [Theory]
    [InlineData("user-data-42.json", "user-data-42.json")]
    [InlineData("  user-data-42.json  ", "user-data-42.json")]
    [InlineData("../../etc/user-data-42.json", "user-data-42.json")]
    [InlineData("exports/user-data-42.json", "user-data-42.json")]
    public void Reduce_KeepsOnlyTheFileName(string suggested, string expected) =>
        SafeFileName.Reduce(suggested).Should().Be(expected);

    [Fact]
    public void Reduce_RootedPath_KeepsOnlyTheFileName() =>
        SafeFileName.Reduce(Path.Combine(Path.GetTempPath(), "user-data-42.json")).Should().Be("user-data-42.json");

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("exports/")]
    public void Reduce_NothingUsableLeft_ReturnsNull(string? suggested) =>
        SafeFileName.Reduce(suggested).Should().BeNull();
}

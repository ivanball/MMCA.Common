using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MMCA.Common.Testing.Registrations;
using MMCA.Common.UI.Common;
using MMCA.Common.UI.Common.Interfaces;
using MudBlazor.Services;

namespace MMCA.Common.UI.Tests.Registrations;

/// <summary>
/// Golden registration graph of the shared UI composition (<c>AddUIShared</c>, the localizer
/// decoration, an <c>AddUIModule</c> scan), captured with <see cref="RegistrationGraphSnapshot"/>.
/// Regenerate deliberately with <c>MMCA_UPDATE_REGISTRATION_SNAPSHOTS=1</c>, then review the diff.
/// </summary>
public sealed class UIRegistrationSnapshotTests
{
    private const string UpdateVariable = "MMCA_UPDATE_REGISTRATION_SNAPSHOTS";

    [Fact]
    public void SharedUiComposition_MatchesTheGoldenRegistrationGraph()
    {
        var configuration = new ConfigurationBuilder().Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddMudServices();
        services.AddUIShared(configuration);
        services.AddUIModule<SnapshotModule>();

        var actual = RegistrationGraphSnapshot.CaptureText(services);
        var goldenPath = GoldenPath(string.Create(CultureInfo.InvariantCulture, $"UI.net{Environment.Version.Major}.registrations.txt"));

        if (string.Equals(Environment.GetEnvironmentVariable(UpdateVariable), "1", StringComparison.Ordinal))
        {
            File.WriteAllText(goldenPath, actual);
            return;
        }

        File.Exists(goldenPath).Should().BeTrue($"generate the golden file with {UpdateVariable}=1 and review it");
        actual.Should().Be(
            File.ReadAllText(goldenPath).ReplaceLineEndings("\n"),
            $"the UI registration graph changed; if intended, regenerate with {UpdateVariable}=1 and review the diff");
    }

    private static string GoldenPath(string fileName, [CallerFilePath] string callerPath = "") =>
        Path.Combine(Path.GetDirectoryName(callerPath)!, fileName);

    public sealed class SnapshotModule : IUIModule
    {
        public IReadOnlyList<NavItem> NavItems { get; } = [];

        public Assembly Assembly => typeof(SnapshotModule).Assembly;
    }
}

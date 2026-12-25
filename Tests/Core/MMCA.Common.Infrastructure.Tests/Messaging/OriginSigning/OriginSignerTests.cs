using System.Diagnostics.Metrics;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using MMCA.Common.Infrastructure.Context;
using MMCA.Common.Infrastructure.Messaging.OriginSigning;
using MMCA.Common.Infrastructure.Tests.TestDoubles;
using MMCA.Common.Shared.Auth;

namespace MMCA.Common.Infrastructure.Tests.Messaging.OriginSigning;

/// <summary>
/// STRIDE-S-001/T-001: the origin signature. Every restored field is covered (a change to any of them
/// fails verification), the subject and hop are bound, keys rotate, and the three modes and the
/// <c>EnforceAfterUtc</c> cutoff decide what an unsigned or failed origin restores.
/// </summary>
public sealed class OriginSignerTests
{
    internal const string KeyA = "key-a-0123456789-0123456789-0123456789";
    internal const string KeyB = "key-b-9876543210-9876543210-9876543210";

    private static readonly DateTimeOffset Now = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);

    private static readonly OriginEnvelope Origin = OriginEnvelope.ForRow(
        OriginHop.Outbox,
        Guid.NewGuid(),
        "Orders.OrderPlaced",
        "{\"orderId\":1}",
        42,
        "Admin,Manager",
        "[\"orders.read\",\"orders.write\"]",
        "tenant-a",
        "corr-1");

    public static TheoryData<string> TamperedFields => ["user", "roles", "permissions", "tenant", "correlation", "payload", "subject", "type", "hop"];

    [Fact]
    public void ASignedOrigin_Verifies()
    {
        var signer = Signer();

        var signature = signer.Sign(Origin);

        signature.Should().StartWith("v1.a.");
        signer.Verify(Origin, signature).Should().Be(OriginVerdict.Verified);
    }

    [Theory]
    [MemberData(nameof(TamperedFields))]
    public void AChangeToAnySignedField_FailsVerification(string field)
    {
        var signer = Signer();
        var signature = signer.Sign(Origin);

        var tampered = field switch
        {
            "user" => Origin with { UserId = "1" },
            "roles" => Origin with { Roles = "Admin,Manager,SuperAdmin" },
            "permissions" => Origin with { Permissions = "[\"orders.read\",\"orders.write\",\"users.delete\"]" },
            "tenant" => Origin with { TenantId = "tenant-b" },
            "correlation" => Origin with { CorrelationId = "corr-2" },
            "payload" => Origin with { PayloadHash = OriginEnvelope.ForRow(OriginHop.Outbox, Guid.Empty, null, "{\"orderId\":2}", null, null, null, null, null).PayloadHash },
            "subject" => Origin with { SubjectId = Guid.NewGuid().ToString("D") },
            "type" => Origin with { SubjectType = "Users.UserDeleted" },
            _ => Origin with { Hop = OriginHop.InternalCommand },
        };

        signer.Verify(tampered, signature).Should().Be(OriginVerdict.Rejected, "the {0} is signed", field);
    }

    [Fact]
    public void FieldsCannotBeShiftedIntoTheirNeighbor()
    {
        var signer = Signer();
        var signature = signer.Sign(Origin with { Roles = "Admin", TenantId = "x" });

        signer.Verify(Origin with { Roles = "Admi", TenantId = "nx" }, signature).Should().Be(OriginVerdict.Rejected);
    }

    [Fact]
    public void TheViewAsClaims_AreSigned()
    {
        var signer = Signer();
        var viewAs = Origin with { Permissions = ViewAs("staff-1", "grant-1") };
        var signature = signer.Sign(viewAs);

        signer.Verify(viewAs, signature).Should().Be(OriginVerdict.Verified);
        signer.Verify(viewAs with { Permissions = ViewAs("staff-2", "grant-1") }, signature).Should().Be(OriginVerdict.Rejected);
        signer.Verify(viewAs with { Permissions = "[\"orders.read\",\"orders.write\"]" }, signature)
            .Should().Be(OriginVerdict.Rejected, "dropping the view-as marker turns a read-only support session into the user");
    }

    [Fact]
    public void TheSignatureCarriedInTheRow_DoesNotChangeWhatIsSigned()
    {
        var signer = Signer();
        var signature = signer.Sign(Origin)!;
        var stored = OriginClaims.WithSignature(Origin.Permissions, signature);

        OriginClaims.Parse(stored).Signature.Should().Be(signature);
        OriginClaims.Parse(stored).Permissions.Should().Equal("orders.read", "orders.write");
        signer.Verify(Origin with { Permissions = stored }, signature).Should().Be(OriginVerdict.Verified);
    }

    [Fact]
    public void ASignatureUnderAnotherKey_IsRejected()
    {
        var signature = Signer(keys: new() { ["a"] = KeyB }).Sign(Origin);

        Signer().Verify(Origin, signature).Should().Be(OriginVerdict.Rejected);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("v1.a")]
    [InlineData("v2.a.AAAA")]
    [InlineData("v1.a.not-base64!")]
    [InlineData("v1.a.AAAA")]
    [InlineData("v1.unknown.AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    public void AMissingOrMalformedSignature_IsRejectedUnderEnforcement(string? signature) =>
        Signer().Verify(Origin, signature).Should().Be(OriginVerdict.Rejected);

    [Fact]
    public void AfterRotation_TheRetiredKeyStillVerifies_AndNewOriginsUseTheCurrentOne()
    {
        var before = Signer().Sign(Origin);
        var rotated = Signer(keys: new() { ["a"] = KeyA, ["b"] = KeyB }, currentKeyId: "b");

        rotated.Verify(Origin, before).Should().Be(OriginVerdict.Verified, "rows queued before the rotation still drain");
        rotated.Sign(Origin).Should().StartWith("v1.b.");
        Signer(keys: new() { ["b"] = KeyB }, currentKeyId: "b").Verify(Origin, before)
            .Should().Be(OriginVerdict.Rejected, "a key removed from the set verifies nothing");
    }

    [Fact]
    public void Permissive_ToleratesAnUnsignedOrigin_AndLogsAWarning()
    {
        var log = new RecordingLogger<OriginSigner>();
        var signer = Signer(mode: OriginSigningMode.Permissive, logger: log);

        signer.Verify(Origin, null).Should().Be(OriginVerdict.Tolerated);
        log.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning && e.Message.Contains("unsigned"));
    }

    [Fact]
    public void Enforce_RejectsAnUnsignedOrigin_AndLogsAnError()
    {
        var log = new RecordingLogger<OriginSigner>();

        Signer(logger: log).Verify(Origin, null).Should().Be(OriginVerdict.Rejected);
        log.Entries.Should().ContainSingle(e => e.Level == LogLevel.Error && e.Message.Contains("unsigned"));
    }

    // A refused origin has its own alert, on the phrase below. The dead-letter alert matches
    // "dead-lettered", and a refused row runs with no user: it is not a dead letter.
    [Theory]
    [InlineData(nameof(OriginHop.Broker))]
    [InlineData(nameof(OriginHop.Outbox))]
    [InlineData(nameof(OriginHop.InternalCommand))]
    public void ARefusedOrigin_LogsItsOwnErrorText_NotTheDeadLetterOne(string hop)
    {
        var log = new RecordingLogger<OriginSigner>();

        Signer(logger: log).Verify(Origin with { Hop = Enum.Parse<OriginHop>(hop) }, null).Should().Be(OriginVerdict.Rejected);

        var refused = log.Entries.Should().ContainSingle(e => e.Level == LogLevel.Error).Which.Message;
        refused.Should().Contain("and origin signing is enforced", "the refused-origin alert matches this phrase");
        refused.Should().NotContainEquivalentOf("lettered", "the dead-letter alert would page for it");
    }

    [Fact]
    public void AToleratedOrigin_DoesNotUseTheRefusedText()
    {
        var log = new RecordingLogger<OriginSigner>();

        Signer(mode: OriginSigningMode.Permissive, logger: log).Verify(Origin, null).Should().Be(OriginVerdict.Tolerated);

        log.Entries.Should().ContainSingle().Which.Message.Should().NotContain("and origin signing is enforced");
    }

    [Fact]
    public void Enforce_ToleratesUntilEnforceAfterUtc_AndRejectsFromIt()
    {
        var time = new FakeTimeProvider(Now);
        var signer = Signer(enforceAfter: Now.AddHours(24), time: time);

        signer.IsGraceOpen.Should().BeTrue();
        signer.Verify(Origin, null).Should().Be(OriginVerdict.Tolerated);

        time.SetUtcNow(Now.AddHours(24).AddTicks(-1));
        signer.Verify(Origin, null).Should().Be(OriginVerdict.Tolerated);

        time.SetUtcNow(Now.AddHours(24));
        signer.IsGraceOpen.Should().BeFalse();
        signer.Verify(Origin, null).Should().Be(OriginVerdict.Rejected);
    }

    [Fact]
    public void Off_OrNoKey_SignsAndChecksNothing()
    {
        var off = Signer(mode: OriginSigningMode.Off);
        off.IsActive.Should().BeFalse();
        off.Sign(Origin).Should().BeNull();
        off.Verify(Origin, null).Should().Be(OriginVerdict.NotChecked);

        var unconfigured = Signer(keys: [], currentKeyId: null);
        unconfigured.IsActive.Should().BeFalse();
        unconfigured.Verify(Origin, "v1.a.forged").Should().Be(OriginVerdict.NotChecked);
    }

    [Fact]
    public void AnOriginCarryingNothing_IsNeitherSignedNorChecked()
    {
        var anonymous = Origin with { UserId = null, Roles = null, Permissions = "[]", TenantId = null };
        var signer = Signer();

        signer.Sign(anonymous).Should().BeNull();
        signer.Verify(anonymous, null).Should().Be(OriginVerdict.NotChecked, "it restores the anonymous context whatever it claims");
    }

    [Fact]
    public void EveryCheckedOrigin_IsCountedByHopOutcomeAndAction()
    {
        var measurements = new List<Dictionary<string, object?>>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == OriginSigningMetrics.MeterName)
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            var copy = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var tag in tags)
            {
                copy[tag.Key] = tag.Value;
            }

            if (Equals(copy["hop"], "outbox") && Equals(copy["outcome"], "mismatch"))
            {
                lock (measurements)
                {
                    measurements.Add(copy);
                }
            }
        });
        listener.Start();
        var signer = Signer();

        signer.Verify(Origin with { TenantId = "tenant-b" }, signer.Sign(Origin));

        measurements.Should().ContainSingle().Which["action"].Should().Be("rejected");
    }

    internal static OriginSigner Signer(
        OriginSigningMode mode = OriginSigningMode.Enforce,
        Dictionary<string, string>? keys = null,
        string? currentKeyId = "a",
        DateTimeOffset? enforceAfter = null,
        TimeProvider? time = null,
        ILogger<OriginSigner>? logger = null) =>
        new(
            Options.Create(Settings(mode, keys, currentKeyId, enforceAfter)),
            time ?? new FakeTimeProvider(Now),
            logger ?? new RecordingLogger<OriginSigner>());

    internal static OriginSigningSettings Settings(
        OriginSigningMode mode = OriginSigningMode.Enforce,
        Dictionary<string, string>? keys = null,
        string? currentKeyId = "a",
        DateTimeOffset? enforceAfter = null)
    {
        var settings = new OriginSigningSettings { Mode = mode, CurrentKeyId = currentKeyId, EnforceAfterUtc = enforceAfter };
        foreach (var (id, key) in keys ?? new() { ["a"] = KeyA })
        {
            settings.Keys[id] = key;
        }

        return settings;
    }

    private static string ViewAs(string actor, string grant) =>
        $"{{\"permissions\":[\"orders.read\",\"orders.write\"],\"{AuthClaimTypes.ViewAsActor}\":\"{actor}\",\"{AuthClaimTypes.ViewAsGrant}\":\"{grant}\"}}";
}

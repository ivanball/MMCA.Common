using Microsoft.AspNetCore.Mvc;
using MMCA.Common.API.Concurrency;
using MMCA.Common.API.Idempotency;
using MMCA.Common.Testing.Architecture;

namespace MMCA.Common.Architecture.Tests.Cqrs;

/// <summary>
/// Verifies the <c>PostActionsDeclareIdempotencyIntent</c> fitness function against fake controllers:
/// it flags a POST that declares nothing, and accepts one covered directly, one covered through an
/// inherited base action, and one that opted out with a justification.
/// </summary>
public sealed class IdempotencyFitnessTests
{
    [Fact]
    public void Rule_FlagsThePostThatDeclaresNothing()
    {
        var act = () => ArchitectureRules.PostActionsDeclareIdempotencyIntent(new IdempotencyTestMap());

        var exception = act.Should().Throw<Exception>().Which;
        exception.Message.Should().Contain(
            $"{nameof(UndeclaredFitnessController)}.{nameof(UndeclaredFitnessController.CreateThingAsync)}",
            "a POST with neither attribute is exactly what the gate exists to catch");
    }

    [Fact]
    public void Rule_AcceptsDirectAndInheritedAndOptedOutDeclarations()
    {
        var act = () => ArchitectureRules.PostActionsDeclareIdempotencyIntent(new IdempotencyTestMap());

        var exception = act.Should().Throw<Exception>().Which;
        exception.Message.Should().NotContain(
            nameof(IdempotentFitnessController),
            "[Idempotent] on the action itself is the primary way to declare intent");
        exception.Message.Should().NotContain(
            nameof(InheritingFitnessController),
            "a derived controller reflects the base's action, so the base's attribute covers it");
        exception.Message.Should().NotContain(
            nameof(NonIdempotentFitnessController),
            "a justified opt-out is a declaration, not an omission");
    }

    [Fact]
    public void Rule_SkipsAbstractControllers()
    {
        var act = () => ArchitectureRules.PostActionsDeclareIdempotencyIntent(new IdempotencyTestMap());

        act.Should().Throw<Exception>().Which.Message.Should().NotContain(
            nameof(AbstractUndeclaredFitnessControllerBase),
            "an abstract base is a declaration site; its concrete subclasses are what route");
    }

    [Fact]
    public void PutRule_FlagsAVersionedPutThatDeclaresNothing_WhereverTheVersionCheckIsDeclared()
    {
        var act = () => ArchitectureRules.ConditionalPutActionsDeclareIdempotencyIntent(new IdempotencyTestMap());

        var message = act.Should().Throw<Exception>().Which.Message;
        message.Should().Contain($"{nameof(PutFitnessController)}.{nameof(PutFitnessController.UndeclaredAsync)}");
        message.Should().Contain(
            $"{nameof(VersionedPutFitnessController)}.{nameof(VersionedPutFitnessController.UndeclaredByClassAsync)}",
            "[SupportsIfMatch] on the controller guards every action on it");
    }

    [Fact]
    public void PutRule_AcceptsADeclaredPut_AndIgnoresOneWithNoVersionCheck()
    {
        var act = () => ArchitectureRules.ConditionalPutActionsDeclareIdempotencyIntent(new IdempotencyTestMap());

        var message = act.Should().Throw<Exception>().Which.Message;
        message.Should().NotContain(nameof(PutFitnessController.DeclaredAsync));
        message.Should().NotContain(nameof(PutFitnessController.OptedOutAsync));
        message.Should().NotContain(
            nameof(PutFitnessController.UnversionedAsync),
            "a PUT with no version check can run twice with the same outcome");
        message.Should().NotContain(nameof(UndeclaredFitnessController), "a POST belongs to the other rule");
    }

    private sealed class IdempotencyTestMap : ArchitectureMapBase
    {
        public override string RepoToken => "MMCA.Common";

        protected override IEnumerable<LayerRef> DefineLayers() =>
            [Framework(Layer.Api, typeof(IdempotencyFitnessTests).Assembly)];
    }

    /// <summary>Declares intent on the action itself.</summary>
    public sealed class IdempotentFitnessController : ControllerBase
    {
        /// <summary>A covered create.</summary>
        /// <returns>An empty 200.</returns>
        [HttpPost]
        [Idempotent]
        public IActionResult CreateThingAsync() => Ok();
    }

    /// <summary>Declares intent once, for every controller that inherits the action.</summary>
    public abstract class AbstractFitnessControllerBase : ControllerBase
    {
        /// <summary>A covered create, inherited rather than redeclared.</summary>
        /// <returns>An empty 200.</returns>
        [HttpPost("inherited")]
        [Idempotent]
        public virtual IActionResult CreateInheritedAsync() => Ok();
    }

    /// <summary>
    /// Breaks the rule and has no concrete subclass, so only the skip of abstract types keeps it out.
    /// </summary>
    public abstract class AbstractUndeclaredFitnessControllerBase : ControllerBase
    {
        /// <summary>An undeclared create on a type that never routes.</summary>
        /// <returns>An empty 200.</returns>
        [HttpPost]
        public IActionResult CreateThingAsync() => Ok();
    }

    /// <summary>PUT actions, with and without the version check and the declaration.</summary>
    public sealed class PutFitnessController : ControllerBase
    {
        /// <summary>The offender: versioned, and nothing declared.</summary>
        /// <returns>An empty 200.</returns>
        [HttpPut("a")]
        [SupportsIfMatch]
        public IActionResult UndeclaredAsync() => Ok();

        /// <summary>A covered update.</summary>
        /// <returns>An empty 200.</returns>
        [HttpPut("b")]
        [Idempotent]
        [SupportsIfMatch]
        public IActionResult DeclaredAsync() => Ok();

        /// <summary>An update that opted out, with a reason.</summary>
        /// <returns>An empty 200.</returns>
        [HttpPut("c")]
        [NonIdempotent("Test data.")]
        [SupportsIfMatch]
        public IActionResult OptedOutAsync() => Ok();

        /// <summary>An update with no version check.</summary>
        /// <returns>An empty 200.</returns>
        [HttpPut("d")]
        public IActionResult UnversionedAsync() => Ok();
    }

    /// <summary>Declares the version check once, for the whole controller.</summary>
    [SupportsIfMatch]
    public sealed class VersionedPutFitnessController : ControllerBase
    {
        /// <summary>The offender: versioned through its controller, and nothing declared.</summary>
        /// <returns>An empty 200.</returns>
        [HttpPut]
        public IActionResult UndeclaredByClassAsync() => Ok();
    }

    /// <summary>Inherits the base action and, with it, the base's declaration.</summary>
    public sealed class InheritingFitnessController : AbstractFitnessControllerBase;

    /// <summary>Opts out, with a reason.</summary>
    public sealed class NonIdempotentFitnessController : ControllerBase
    {
        /// <summary>A deliberately non-replayable POST.</summary>
        /// <returns>An empty 200.</returns>
        [HttpPost]
        [NonIdempotent("Issues a token; a replayed response would hand back credentials minted for an earlier call.")]
        public IActionResult IssueTokenAsync() => Ok();
    }

    /// <summary>Declares nothing: the offender.</summary>
    public sealed class UndeclaredFitnessController : ControllerBase
    {
        /// <summary>An undeclared create.</summary>
        /// <returns>An empty 200.</returns>
        [HttpPost]
        public IActionResult CreateThingAsync() => Ok();
    }
}

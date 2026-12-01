using MMCA.Common.Application.InternalCommands;
using MMCA.Common.Domain.Entities;

namespace MMCA.Common.Architecture.Tests.PayloadPurityFixtures.InternalCommands;

/// <summary>
/// A deliberately BAD internal command that holds an entity DIRECTLY on its persisted payload. Exists
/// so the internal-command payload rule can be proved to fire: an entity graph is how a payload
/// acquires the reference cycle the internal-command serializer refuses at schedule time.
/// </summary>
/// <param name="Order">The entity the command should have carried as an identifier.</param>
internal sealed record FixtureEntityHoldingInternalCommand(AuditableBaseEntity<int>? Order) : IInternalCommand;

/// <summary>
/// A deliberately BAD internal command whose payload reaches an entity one level down, through a
/// nested record: burying the entity hides it without removing it.
/// </summary>
/// <param name="Payload">The nested payload that carries the leak.</param>
internal sealed record FixtureLeakingInternalCommand(FixtureLeakedCommandPayload? Payload) : IInternalCommand;

/// <summary>The nested payload of <see cref="FixtureLeakingInternalCommand"/>, typed on an entity.</summary>
/// <param name="Entity">The leaked domain type.</param>
internal sealed record FixtureLeakedCommandPayload(AuditableBaseEntity<int>? Entity);

/// <summary>A well-shaped internal command beside the bad ones: an identifier only.</summary>
/// <param name="OrderId">The identifier the handler reloads the aggregate by.</param>
internal sealed record FixtureCleanInternalCommand(int OrderId) : IInternalCommand;

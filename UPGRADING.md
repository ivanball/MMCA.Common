# Upgrading

Breaking changes in MMCA.Common ship as **MINOR** bumps (see the
[versioning policy](https://ivanball.github.io/docs/guides/common-VERSIONING.html)). This file is
the durable companion to [CHANGELOG.md](CHANGELOG.md): one section per release that breaks a
consumer, newest first, holding the full old-to-new map and the mechanical fix. The changelog entry
for the same release names each break under its bold **Breaking:** line; the map here is the
complete one.

There is no dual-namespace grace release and no `[Obsolete]` shim for a namespace move: C# cannot
forward a type across namespaces inside one assembly, so the old namespaces stop existing in the
release that introduces the new ones. Pin an exact version and upgrade deliberately.

## The mechanical fix for a namespace move

1. Replace every `using OldNamespace;` (also `global using` and Razor `@using`) with the `using`
   line of **each** successor namespace listed for it below. Adding all successors is safe: the
   build then reports the ones a file does not need as IDE0005, and `dotnet format` (or the
   compiler's fixer) removes them.
2. Search for fully qualified references (`OldNamespace.TypeName`) in code, doc comments and
   `nameof` expressions and re-qualify them.
3. Rebuild. Every remaining error is a `using` a file gained through the old namespace implicitly
   (a type that used to sit beside it); add the successor `using` the error names.

Example for one namespace, from a POSIX shell at the consumer's root:

```sh
grep -rl --include='*.cs' --include='*.razor' 'using MMCA.Common.Application.UseCases;' . \
  | xargs sed -i 's/^\(\s*\)\(global \)\?using MMCA.Common.Application.UseCases;/\1\2using MMCA.Common.Application.UseCases;\n\1\2using MMCA.Common.Application.UseCases.Contracts;\n\1\2using MMCA.Common.Application.UseCases.Markers;\n\1\2using MMCA.Common.Application.UseCases.Crud;/'
```

The first-party consumers (MMCA.ADC, MMCA.Store, MMCA.Helpdesk) are swept by the workspace script
`Tools/Scripts/move-namespace.ps1` in the same release, which does exactly the three steps above.

## [1.365.0] - 2027-01-01

No migration, and nothing to do for an app without tenants that uses the framework's registrations. In an app with tenants:

- **Links that were mailed before the upgrade stop working**: password reset, email confirmation, sign-in and invitation links. The user asks for a new one; a pending invitation is sent again. Failed sign-in counts and lockouts start from zero once.
- **A link has to open at an address that resolves to the tenant that sent it.** One address for all tenants in `ResetUrl`, `ConfirmationUrl` or `SignInUrl` worked before when the request then ran in another tenant, and is refused now. Compose the link per tenant: override `ComposeResetLink` and `ComposeConfirmationLink`. The sign-in mail has one `SignInUrl`, so there override `ComposeBody` and put the tenant's address into the link it receives.
- **Code that constructs one of the four services itself** passes the scope's `ITenantContext` as the last argument. Without it the keys carry no tenant.
- **Code that constructs `MachineClientService` itself**, with or without tenants, passes the `ISoftDeletedUserMarkerWriter` where it passed the `ICacheService`. `AddMachineClients` needs no change.
- **A cache key of your own that names an account** by email address or user id goes through `TenantCacheKey.Scope`.

When a tenant also has its **own accounts database** (`Tenancy:Tenants:{id}:DataSources` overrides the source the `User` entity is in):

- **Upgrade the other services before Identity.** Identity starts to write the marker of a deleted or locked account with the tenant in it, which a service on the old version does not read: until that service is upgraded, such an account's access token works there until it expires.
- **An app that mints access tokens from `ITokenService` itself** adds the tenant claim (`Tenancy:ClaimType`) and `AuthClaimTypes.AccountTenant`, both with the tenant. The sign-in, view-as and machine-client tokens of the framework have them.
- **The `User` entity implements `IAuthUser`, `IEmailIdentifiedUser` or `IErasableUser`**, as every shared account workflow but user administration already requires. An entity with none of them is not recognized as the account, and its markers stay without a tenant.

## [1.364.0] - 2027-01-01

One migration, and nothing that breaks.

- **Every database with the `InternalCommands` table gets one new column**: `UiCulture`, `varchar(85)`, nullable. Add one migration per service database (`dotnet ef migrations add AddInternalCommandUiCulture`). It only adds, so the old version keeps running against the new schema while the app is deployed. Apply it before the new version starts, because that version reads and writes the column. Rows without a value run as they did before.
- **`MmcaThemeProviders` no longer wraps the snackbar provider in an element of its own.** A test that looked for that wrapper's `role="status"` finds MudBlazor's own region instead.

## [1.362.0] - 2026-12-30

No migration. Two things to do, both small.

- **A MAUI app adds one script to its `wwwroot/index.html`**, right after `blazor.webview.js`: `<script src="_content/MMCA.Common.UI/start-watchdog.js"></script>`. Without it the app keeps its old behaviour, a loading placeholder that sometimes stays for good.
- **A state field built on `MudSelect`** moves to `UsStateSelect` (`MMCA.Common.UI.Components.Forms`), with `@bind-Value`, `Label`, `Required` and `RequiredError` as before. Its input now shows the state's name, so a test that read the name from the field's markup reads the input's value.

Tests that assert on the history of a sign-in see one entry less, because it is replaced now.

## [1.361.0] - 2026-12-30

No migration, and nothing to do for most apps.

- **An app that uses a Serilog package it never referenced** has to reference it now: Serilog.AspNetCore (`UseSerilogRequestLogging`, `UseSerilog`), Serilog.Settings.Configuration (`ReadFrom.Configuration`), Serilog.Formatting.Compact or Serilog.Sinks.Debug. They came along with MMCA.Common.Aspire before.
- **An Android app with a central version of its own for Xamarin.Firebase.Messaging** raises it to 125.0.2 (`net11.0`) or 125.0.0.1 (`net10.0`), or removes the row. A direct reference to Xamarin.GooglePlayServices.Tasks that was there only to avoid IL6001 can go.

## [1.359.0] - 2026-12-28

No migration.

### What the compiler finds

Only in an app that implements one of these interfaces itself; a mock needs nothing.

| Interface | New member |
| --- | --- |
| `IAuditTrailWriter` | `Task<bool> RecordWithNoteAsync(entityType, entityKey, operation, actorId, noteName, note, cancellationToken)`: true when the row was saved |
| `IUserSessionsAdministrationService` | `Task SignOutEverywhereAsync(userId, cancellationToken)`: revokes every live session of the account |
| `IUserAdminActionsUIService` | `Task<Result<TwoFactorRemovalResponse>> RemoveTwoFactorAsync(userId, identityCheck, cancellationToken)` |

### What it does not find

1. **An app that mounts `UsersAdminControllerBase` has one more operation**, `POST {userId}/two-factor/remove`: generate
   its OpenAPI baseline again. It answers 404 until you register an `ITwoFactorRemovalService`, and then needs the audit
   trail (`AddAuditTrail` with `AuditTrail:Enabled`), because a removal that cannot be recorded is refused.
2. **A test that pins the service registrations of a host** needs its list generated again: `IConflictRetry` and a second
   `ILoggerFactory` are registered.
3. **A log search for a duplicate value finds nothing any more.** The value now reads `(withheld)`; search for the index
   name.
4. **A web address of spaces only passes `EnsureUrlIsWellFormed`, `EnsureUrlIsAbsoluteHttps` and `AbsoluteUrlRules`.** They
   check and do not change the value, so an aggregate that assigns it as it came now stores the spaces. Turn blank into
   null before you assign it:

   ```csharp
   Website = string.IsNullOrWhiteSpace(website) ? null : website;
   ```

   A required address needs its own rule for "not empty", as before. A test that expects a refusal for spaces changes.
5. **Outside pictures may be missing since 1.358.0.** The default Content-Security-Policy has named
   `img-src 'self' data:` since that release. Outside pictures were refused before it as well, through `default-src`. But
   an app that adds its own `img-src` only when the policy names none now adds nothing, and the browser refuses its outside
   pictures. Replace the directive instead of adding it:

   ```csharp
   settings.ContentSecurityPolicy = string.Join("; ", (settings.ContentSecurityPolicy ?? string.Empty)
       .Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
       .Where(directive => !directive.StartsWith("img-src", StringComparison.OrdinalIgnoreCase))
       .Append("img-src 'self' data: https:"));
   ```

   `https:` allows a picture from any https address. When you know the hosts of your pictures, name them there instead.
   Do this where you set the policy (the `configure` argument of `AddCommonSecurityHeaders`), and skip it when the policy is
   empty, which means that none is sent. A second `img-src` at the end does not help: a browser reads only the first. The
   Blazor policy of MMCA.Common.UI.Web allows any https picture and is not affected.
6. **A detail page can newly fail `WhenTheRouteIdChangesBeforeTheFirstFetchCompletes_TheStaleResultIsDropped`.** The fault is in
   the page: it shows the record the reader left. Take a result over only when `CompleteLoad` returns true.
7. **An integration fixture that set `Tenancy__Tenants__{tenant}__DataSources__{source}__SQLServerConnectionString` to its own
   database** can delete that line: the base does it.

### The layer guard

A project that sets `<MmcaLayerEnforcement>false</MmcaLayerEnforcement>` now fails the architecture tests until it is
listed. Remove the forbidden reference and the setting; or, when the exception is meant to stay, list the project with the
reason in your `CrossModuleReferenceTestsBase` subclass:

```csharp
protected override IReadOnlyDictionary<string, string> AllowedLayerEnforcementOptOuts { get; } =
    new Dictionary<string, string> { ["MyApp.Billing.Domain"] = "why this project may break the layer rule" };
```

A setting in a shared file (`Directory.Build.props`, any `.props` or `.targets`) cannot be listed: move it to the
project it is for. An app without the setting has nothing to do.

## [1.358.0] - 2026-12-26

No migration, and nothing the compiler finds.

1. **A test that pins the service registrations of a host** needs its list generated again: every host registers the
   hold on background work, its options and its notice.
2. **A sweep of your own is not held back by itself.** Return the hold from it, or the notice names it while sweeps
   are held:

   ```csharp
   protected override IBackgroundWorkHold? WorkHold => hold;
   ```

To hold work back after a restore, set `BackgroundWork:Held` to `All` (or to some kinds, separated by commas) before the
hosts start, and name the commands your check needs in `BackgroundWork:AllowedCommands`. Set it to `None` when the data
is right. A message receiver asks only when it starts: a hold that is set while the program runs does not stop one that
already takes messages. A broker transport of your own has to ask by itself.

While commands are held, the queue's depth metric counts only the commands that may run.

## [1.357.0] - 2026-12-26

No migration.

### What the compiler finds

| Old | New |
| --- | --- |
| a custom `IRefreshSessionStore.TryRotateAsync(presented, successor, revokedAt, cancellationToken)` | add `string rotationReason` before the token and store it as `ReasonRevoked` |
| `reason == RefreshSession.ReasonRotated` in your own code | `RefreshSession.IsRotation(reason)` |

The compiler does not find the second row. A stored session can now carry the reason `Recovered`; code that lists ended
sessions and knows only `Rotated` would show it as one.

### What nothing reports before it happens

1. **View-as during a cache outage.** The view-as session is refused until the shared cache can be read again. The
   administrator's own session is not affected.
2. **Idempotency keys and formats.** An endpoint that offers XML or CSV answers JSON when the request carries a key.
3. **Calendar files on Android.** List the calendar type under `<queries>` in the head's `AndroidManifest.xml`.
   Android 11 and later otherwise hides the calendar apps, and every calendar file goes to the share sheet, which
   offers none of them:

   ```xml
   <intent>
       <action android:name="android.intent.action.VIEW" />
       <data android:mimeType="text/calendar" />
   </intent>
   ```

4. **Internal commands.** A failure with `Error.RetryAfter` waits that long, up to one day, and still uses one attempt.

### Gates that can turn red

- `ConditionalPutActions_ShouldDeclare_IdempotencyIntent` names each PUT with `[SupportsIfMatch]` and no declaration.
  Add `[Idempotent]`, and make the client send an `Idempotency-Key` that stays the same on a retry.
- `ReviewedUndeclaredRequests` no longer needs `GetUserPreferencesQuery`: remove the entry.
- A request handled only by a class derived from one of your own abstract handler bases is now scanned: declare its
  authorization.
- `Host_StopsGracefully_FiringLifetimeEventsWithinTimeout` fails for a background service that ignores its stopping
  token: pass the token on.
- `ProtoContracts_ShouldNotBreak_ThePublishedContract` names the lines of a deleted contract file: restore it, or name
  them in `AcceptedBreakingChanges` with the reason.

## [1.356.0] - 2026-12-25

No migration. The compiler finds the first group. Nothing reports the second one before the host starts or a user
meets it, so read it.

### What the compiler, or the first resolve, finds

| Old | New |
| --- | --- |
| a constructor that takes `IRepository<TEntity, TIdentifierType>` | take `IUnitOfWork` and call `GetRepository<TEntity, TIdentifierType>()` |
| a hand-written `IProcessTimeoutScheduler`, test doubles included | add `ArmForAsync<TOwner, TProcessId>(timeout, after, cancellationToken)` |
| a custom `IRefreshSessionStore` | add `GetSignInStartsAsync(userId, signInIds, cancellationToken)` |
| `SetUserRolesRequestValidator`, `SetRolePermissionsRequestValidator` | delete the use |
| an override of `AuditHistoryControllerBase.GetHistoryAsync(string entity, string key, ...)` | `string? key` |

**Repositories.** The compiler does not see a constructor that still takes `IRepository<,>`: it fails when the service
is resolved. Search for the type before you run the host.

**Process timeouts.** In a host with a database per module, call `ArmForAsync<TAggregate, TId>(command, window,
cancellationToken)` instead of `ArmAsync`. `ArmAsync` writes to the default data source, which can be another
module's database and outside the caller's transaction.

**Refresh sessions.** Return, per requested sign-in, the earliest `CreatedAt` among the rows of that user with that
`SignInId`, revoked and expired rows included, and leave out a sign-in with no row.

### What nothing reports before it happens

1. **Keys.** Outside Development, set `Jwt:RsaPrivateKeyPem` and `Jwt:RsaPublicKeyPem` (or `Jwt:EcPrivateKeyPem` and
   `Jwt:EcPublicKeyPem` for ES384), and with `Jwks:Enabled` the matching `Jwks:` key, to real PEM keys, or the host
   stops at startup. Remove a placeholder of a key the host does not use; an unset key is not checked. This includes
   test hosts under an environment name other than Development. Replace an EC key on another curve:
   `openssl ecparam -name secp384r1 -genkey`.
2. **Output cache.** Check every endpoint under `PublicEndpointOutputCachePolicy`. One whose answer depends on the
   host name (an absolute link built from the request, a brand per host) must leave the policy, or use a policy of its
   own that keeps the host in the key.
3. **Origin signing.** A host whose only alert on a refused origin matched "dead-lettered" needs its own alert, in the
   same deploy. Match `and origin signing is enforced`: the old text has it too, so the alert works while old and new
   hosts run side by side. Expect the dead-letter alert to fire for an unreadable internal command payload, which was
   a Warning before.
4. **Addresses.** Handle the failure of every `Address.Create`, and bind form fields to
   `AddressInvariants.*MaxLength`.
5. **Role permissions.** A caller that sends blank names to `PUT .../{role}/permissions` drops them itself. Send an
   empty list to remove every stored grant.
6. **Account deletion.** On a lost connection, a 401 or a 404 the delete page warns that the outcome is unknown and asks
   the person to sign in again to check. A test that expects the "failed" message there needs the new text.
7. **Detail pages.** Put `Disabled="IsSaving"` on the Delete button of every page built on `EditableDetailPageBase`,
   and do not set `IsSaving` before you call `DeleteRecordAsync`.

### Gates that can turn red

- **Registration snapshots** lose the `IRepository<,>` line and the lines of the two validators. Regenerate them with
  `MMCA_UPDATE_REGISTRATION_SNAPSHOTS=1` and review the diff.
- **OpenAPI documents** of an app that mounts the user administration controller gain a 409 on the role change.
- `ServiceContracts_ShouldNotDependOn_ServiceInternals` names a misplaced contract: move it to the module's Shared (or
  Contracts) namespace.
- `AuditedSecretsAreMarked` names an internal or private secret on an audited entity: mark it `[Sensitive]`.
- The OpenAPI conformance test reports a change behind a shared response: treat it like any other breaking change.

### Outside links in a phone app

Replace a hand-written `MudLink` or `MudButton` with `Target="_blank"` by `ExternalLink`, and drop `Target` and `rel`.
The component checks the scheme and opens the system browser once.

```razor
<ExternalLink Href="@url" aria-label="@name">@name</ExternalLink>
<ExternalLink Href="@url" Variant="Variant.Filled" Color="Color.Primary" StartIcon="@Icons.Material.Filled.OpenInNew">@text</ExternalLink>
```

An Android app needs an `https` entry under `<queries>` in its manifest to open web links outside the app.

## [1.355.0] - 2026-12-25

No signature changes and no migration. The first two breaks are behavior; the third shows in a test.

**Breaking (MMCA.Common.Application):** `UserAdministrationServiceBase.SetLockedAsync(..., locked: true)` on an
account that is already locked writes the marker, revokes the sessions and answers success. It saves nothing and does
not call `ApplyLockState`.

| Old | New |
| --- | --- |
| a second lock answers what the aggregate answers, for example 409 `User.AlreadyDeactivated` | 204 |
| a test asserting that failure on a second lock | assert success, no save and a written marker |

Unlocking an account that is not locked is unchanged.

**Breaking (MMCA.Common.Application):** `AddNotificationApplicationServices()` throws `InvalidOperationException` when
`AddApplicationDecorators()` has already run on the collection. Move the call before it, or register the module inside
`AddMmcaApplicationPipeline(...)`.

**Registration snapshots.** A host composed by `AddMmcaServiceHost` now binds the `Idempotency` section, so its
registration snapshot gains the option registrations of `IdempotencySettings`. Regenerate it with
`MMCA_UPDATE_REGISTRATION_SNAPSHOTS=1` and review the diff. A host that composes itself passes its configuration:
`services.AddAPI(modulesSettings, builder.Configuration)`.

**SQLite.** Delete a `UseAutoincrement()` added to a key only to get past `PendingModelChangesWarning`. Leaving it is
harmless, and no migration is needed either way.

## [1.354.0] - 2026-12-24

The compiler finds the signature changes of the outside sign-in and of the token freshness check. Three gates
can turn red: the OpenAPI documents, the controller rule and the registration snapshot. Nothing reports the last
section: with tenancy on, read it for every event handler that opens its own scope.

### Outside sign-in with a second factor

**Breaking:** an outside sign-in (Google, Apple, GitHub, OIDC) of an account with a second factor asks for the
code on `/auth/oauth-complete` and signs in with it. The three strings are required, so every call names them.

| Old | New |
| --- | --- |
| `IAuthenticationService.ExternalLoginAsync(string loginProvider, string providerKey, string email, string firstName, string lastName, bool emailVerified, CancellationToken cancellationToken = default)` | `ExternalLoginAsync(string loginProvider, string providerKey, string email, string firstName, string lastName, bool emailVerified, string? twoFactorCode, string? ipAddress, string? userAgent, CancellationToken cancellationToken = default)` |
| `AuthenticationServiceBase<TUser>.ExternalLoginAsync` (abstract) | the same new signature |
| `AuthenticationServiceBase<TUser>.IssueTokensAsync(TUser user, string? ipAddress = null, string? userAgent = null, CancellationToken cancellationToken = default)` | `IssueTokensAsync(TUser user, string? twoFactorCode, string? ipAddress, string? userAgent, CancellationToken cancellationToken = default)` |
| `IAuthUIService.ExchangeOAuthCodeAsync(string code, string? codeVerifier, CancellationToken cancellationToken = default)`, and the same on `AuthUIService` | `ExchangeOAuthCodeAsync(string code, string? codeVerifier, string? twoFactorCode, CancellationToken cancellationToken = default)` |

**Mechanical fix.**

1. Change the `ExternalLoginAsync` override to the new signature and pass the three new values on wherever it
   issues tokens. Do not answer the second factor yourself: `IssueTokensAsync` runs the challenge, the lockout
   check and the wrong-code count, and records the address and the user agent on the session.

   ```csharp
   return await IssueTokensAsync(user, twoFactorCode, ipAddress, userAgent, cancellationToken);
   ```

2. Return the errors of `IssueTokensAsync` unchanged. The completion waits for a code only when
   `Authentication.TwoFactorRequired` is the one error of the refusal.
3. Keep the account checks (a deactivated account, for example) in `ExternalLoginAsync`. It runs again, with the
   same identity, when the user sends the code.
4. A call of `IssueTokensAsync` outside an outside sign-in passes `twoFactorCode: null` and its caller's address
   and user agent.
5. A test double or a page of your own that calls `ExchangeOAuthCodeAsync` passes `twoFactorCode`, `null` on the
   first call.

An app that built its own code step for outside sign-ins can drop it. The completion no longer redirects to
`/login?error=Authentication.TwoFactorRequired`, so a page that reacted to that address is not reached any more.

### Token freshness on a given clock

**Breaking:** the check has no overload without a clock.

| Old | New |
| --- | --- |
| `JwtTokenInfo.IsFresh(string? token, TimeSpan skew)` | `JwtTokenInfo.IsFresh(string? token, TimeSpan skew, TimeProvider timeProvider)` |

**Mechanical fix.** Pass the `TimeProvider` the class was given, or `TimeProvider.System`.
`SecureStoreTokenStorageService`, `ApiUserPreferenceReader`, `ApiUserPreferenceWriter` and
`JwtAuthenticationStateProvider` take an optional `TimeProvider` as their last constructor argument, so a call that
constructs one keeps compiling. A test that registers a fixed `TimeProvider` in a UI host now decides with it
whether a token is still good.

### Notification routes only where notifications are hosted

**Breaking:** a host built with `AddAPI` serves each of the framework's notification controllers only when it
registered the services that controller takes.

| Routes | Served when the host registered |
| --- | --- |
| `Notifications/Inbox` and below | the four inbox handlers (`AddNotificationApplicationServices`) |
| `Notifications` (send, history) | the send and history handlers (`AddNotificationApplicationServices`) |
| `Notifications/Devices` | an `IPushDeviceRegistrar`; `AddInfrastructure` registers an inert one, so nothing changes there |

In any other host the routes answer 404 and are absent from its OpenAPI document.

**Mechanical fix.** Regenerate the committed OpenAPI document and the breaking-change baseline of every host
without notifications: the inbox and sender paths disappear. A host that should serve them calls
`AddNotificationApplicationServices`, before or after `AddAPI`.

### Exemptions for framework controller bases are stale

**Breaking (build gate):** `ControllerConventionTestsBase` accepts a controller on any base in
`MMCA.Common.API.Controllers`, so no exemption is needed for one.

| Failure line | Fix |
| --- | --- |
| `every ControllersExemptFromApiControllerBase entry must name a module controller that bypasses ...` followed by the entries | delete each listed entry, typically the app's `OAuthController` and `ServiceInfoController` |
| `controllers must inherit ApiControllerBase/EntityControllerBase ...` for a controller on a base of the app's own | derive that base from a framework one; a matching name is not enough |

### Registration snapshots refuse a captured scoped service

**Breaking (build gate):** `RegistrationGraphSnapshot.Capture` and `CaptureText` throw
`InvalidOperationException` when a singleton's constructor ends up with a scoped service.

| Failure line | Fix |
| --- | --- |
| `singleton <handler> holds scoped <service>` | take `IServiceScopeFactory` and open a scope per call, or register the singleton as scoped |

### An event handler's own scope has the saver's tenant

**Breaking:** a scope that a handler opens with `CreateScope()` or `CreateAsyncScope()`, and the scope that
`ScopedIntegrationEventHandlerBase` or `ProcessDomainEventHandlerBase` hands to it, now starts with the tenant and
the correlation id of the scope that saved or published, when the event is handled in the process that raised it.
Outbox, broker and internal-command deliveries already did this. With tenancy off only the correlation id changes.

With tenancy on, and a saver that has a tenant:

| In the handler's own scope | Before, during a web request | Now |
| --- | --- | --- |
| reads of tenant-owned rows | none | the saver's tenant's rows |
| writes of tenant-owned rows | refused | stamped with the saver's tenant |
| a tenant with its own database | the shared database | the tenant's database |
| live message to a user | reached nobody | reaches that user in the tenant |
| `BroadcastAsync` | reached the connections of every tenant | reaches the tenant's connections |
| webhooks | subscriptions with no tenant | the tenant's subscriptions |
| `SetAllTenants()`, or `SetTenant` with another tenant | worked | throws `InvalidOperationException` |

A saver with no tenant, or one that declared all tenants, still hands down no tenant.

**Mechanical fix.** Search the event handlers for `SetAllTenants` and `SetTenant`. A `SetTenant` with the saver's own
tenant can stay or go. For another tenant, or for all of them, open the scope with `CreateTenantScope`:

```csharp
// using MMCA.Common.Infrastructure.Persistence.DataSources;
var source = DataSourceKey.Default(DataSource.SQLServer);

// one other tenant
using var other = scopeFactory.CreateTenantScope(new TenantDataSourceTarget(source, "globex"));

// all tenants of the shared database
using var all = scopeFactory.CreateTenantScope(new TenantDataSourceTarget(source, TenantId: null));
all.ServiceProvider.GetRequiredService<ITenantContext>().SetAllTenants();
```

The source only describes the target: the scope opens no database by itself. A tenant with its own database is not
in the shared one, so it needs a scope of its own (`TenantDataSourceTargets.Expand` lists them). The method is in
`MMCA.Common.Infrastructure`, which an Application project may not reference: put such a handler in the module's
Infrastructure project, or the work behind an interface that is implemented there. A handler that broadcasts to every
tenant on purpose does it from such a scope too.

## [1.353.0] - 2026-12-23

Second ways to do the same thing are gone. The compiler finds every place but three: the test of
"Scope providers", the overrides of `GetReadSpecificationAsync` and the numbers in "Behavior a consumer
can notice".

### Generic reads take a request object

**Breaking:** `IEntityQueryService<TEntity, TEntityDTO, TIdentifierType>`.

| Before | After |
| --- | --- |
| `GetAllAsync(includeFKs, includeChildren, specification, filters, sortColumn, sortDirection, fields, pageNumber, pageSize, asTracking, ct)` | `GetAllAsync(new EntityListRequest<TEntity, TId> { ... }, ct)` |
| `GetByIdAsync(id, includeFKs, includeChildren, specification, fields, asTracking, ct)` | `GetByIdAsync(new EntityByIdRequest<TEntity, TId> { Id = id, ... }, ct)` |
| `GetAllForLookupAsync(nameProperty, where, asTracking, ct)` | `GetAllForLookupAsync(nameProperty, where, ct)` |
| `GetEntityByIdAsync(...)` | a repository read in a query handler |
| `DTOMapper` | inject `IEntityDTOMapper<,,>` |

**Mechanical fix.** Every property is optional except `Id` and has the old default, so name only what the
call passed. A mock matches `It.IsAny<EntityListRequest<TEntity, TId>>()`, or `It.Is<...>` on the
properties the test cares about.

### One raw query, explicit tracking

**Breaking:** `IReadRepository` keeps `TableNoTracking`. For `Table`, load through `GetByIdAsync` or
`GetAllAsync`; for the single and split variants, use `TableNoTracking`,
with `IQueryableExecutor.AsSplitQuery` for the split one. `GetByIdAsync(id, includes, asTracking, ct)` needs its third argument: pass `true` when
the code changes the entity. The old default was `false`, while the overload without includes tracks.

### One version of each mutate hook

**Breaking:** add `MutationContext context` before the `CancellationToken` (and at the end of `LogMutated`)
to each override in a `MutateEntityHandlerCore` descendant. Ignore it when the handler does not need it.

### Session claims travel in a context

**Breaking:** in a class derived from `AuthenticationServiceBase<TUser>`:

1. `CreateAccessToken(user)` becomes `CreateAccessToken(user, AccessTokenContext context)` and returns
   `MintAccessToken(user, role, context, additionalClaims)`, which adds the session, second-factor and
   sign-in time claims.
2. Implement `GetDisplayNameAsync(user, ct)`. It runs before the session opens. `context.DisplayName`
   carries the answer, so a field that held the name can go.
3. A direct call of `IAuthSessionIssuer.IssueAsync` passes a callback with the session id and the sign-in
   instant. `MintForSession` is gone: build an `AccessTokenContext`.

### User administration knows who acts

**Breaking:** pass the acting `ClaimsPrincipal` first to `SetLockedAsync` and `SetRolesAsync`. A service
derived from `UserAdministrationServiceBase` takes `UserAdministrationRules` (registered by
`AddApplication`) in its constructor and passes it to the base. For `GetRoleAsync`, read the account.
`MultiFactorAuthorizationSettings` is now in `MMCA.Common.Application.Auth.TwoFactor`.

### Only the aggregate raises its events

**Breaking:** `AddDomainEvent` is protected. Move an outside call into the method of the aggregate that
makes the change, or give the aggregate a method for it. A static factory of the aggregate may call it.

### Scope providers

**Breaking:** `GetExportSpecification` is removed; override `GetReadSpecificationAsync`, which scopes the
list, by-id, lookup, cursor, change-feed and export reads. An override replaces a registered
`IEntityScopeProvider` for those reads, while the old hook yielded to the provider: keep only one of them,
or combine both in the override.

`ScanModuleApplicationServices` now registers the providers in the assembly, so a manual `AddScoped` can
go. A provider that was written but never registered starts to scope.

`EntityReadScopeDeclarationTestsBase` compares the declared providers with `RegisteredServiceTypes`. Build
the module's services in the test and return the service types.

### Smaller removals

| Removed | Use |
| --- | --- |
| `IDbContextFactory.BeginTransaction`, `CommitTransaction`, `RollbackTransaction` | `ExecuteInTransactionAsync` |
| `QueryFieldService.ApplyFieldSelection`, `EntityQueryParameters.Fields` | the response is shaped after mapping |
| `INavigationMetadata` | `NavigationMetadata` |
| `MarkNotificationReadHandler` constructor argument for the repository | `(IUnitOfWork, TimeProvider)` |

### Behavior a consumer can notice

- `cqrs.query.duration` gains the names `read:{Entity}.{List|ById|Lookup|Cursor|Changes}`. A chart or an
  alert over all names counts more reads.
- A mock of `IQueryableExecutor` behind a real `EntityQueryPipeline` returns an empty query from the new
  `TagWithUseCase` unless it is set up to return its argument.
- `fields=` with a name that is not on the response answers 400.
- Only when a role is listed in `Authorization:MultiFactor:RequiredForRoles`: a request that names several
  roles gets the application's own 400 instead of 409, and on a host without a permission registry a
  missing account answers 404 instead of 409.
- `DomainEventHandlersDoNotSave` walks seven calls instead of six.
- Registration snapshots gain `UserAdministrationRules`, `IAccountUIService` and each scope provider.

## [1.352.0] - 2026-12-23

One interface gains a member. Applications that use the shipped session store change nothing.

### A refresh session store ends a whole sign-in

**Breaking:** `IRefreshSessionStore` gains
`Task<bool> RevokeSignInAsync(RefreshSession session, DateTime revokedAt, CancellationToken cancellationToken = default)`
with no default implementation.

**Mechanical fix.** Only a store of your own, or a hand-written test double, needs it. Revoke, as
`RefreshSession.ReasonSignedOut`, every un-revoked row of the same user with the same `SignInId`, plus
the row itself, and return whether a row was revoked. Do it as one conditional write and repeat it while
a live row remains: a read followed by a save lets a concurrent renewal keep the device signed in. A row
with a null `SignInId` stands only for itself.

### Behavior a consumer can notice

- A Redis command fails after two seconds instead of five. Name `syncTimeout` in the connection string to
  choose another value; `asyncTimeout` follows it unless it is named too.
- A request answers 503 where it answered 500 when an internal call found its peer unavailable. A client
  that retries on 503 now retries these.
- `GET /auth/oauth/{provider}` answers 404 for a built-in provider without credentials.
- Registration snapshots gain lines: `ViewAsGrantRetention` where `AddAuditTrail` is called, the keyed
  distributed cache of the two-level cache, and the exception handler for unavailable peers.
- A page derived from `DetailPageBase` ends its edit when an id parameter changes (one whose name ends in
  `Id`). A page whose route names its record by another parameter calls `EndEdit` before it loads another.
- The address of the users page no longer carries the search or the column filters.

## [1.350.0] - 2026-12-22

No signature breaks. Two defaults get stricter: one stops an AI host from starting, one can fail an
architecture test.

### An AI host must redact personal data

**Breaking:** `Ai:RequirePiiRedaction` (default `true`) makes `AddMmcaChatClient` throw at registration
when `Ai:Enabled` is true and no `IChatGuardrail` or `IChatRequestRedactor` registration has an
implementation type marked `IPiiRedactor`.

**Mechanical fix.** Call `services.AddPiiRedactionGuardrail()` before `AddMmcaChatClient`. A host with
its own redactor marks that class with `IPiiRedactor`. A host whose prompts never carry personal data
sets `Ai:RequirePiiRedaction` to `false`. Nothing to do with `Ai:Enabled` false. A test that composes an
enabled client with no guardrail sets the switch to `false` beside `Ai:RequireGuardrail`.

### `[ServiceContract]` is mandatory on what an adapter serves

**Breaking (build gate):** `ServiceContractPurityTestsBase` gains
`ServedInterfaces_ShouldCarry_ServiceContract`. An interface declared in a module's Shared assembly and
implemented by a class in a `Layer.Contracts` assembly must carry `[ServiceContract]`.

**Mechanical fix.** Register each `*.Contracts` assembly in the architecture map
(`Module("Catalog", Layer.Contracts, Assembly.Load("App.Catalog.Contracts"))`, plus a project reference
from the test project), then mark each interface the fact names. A repo with no Contracts assembly and
no marked interface has nothing to do.

### Behavior a consumer can notice

- `POST /auth/session/token` can answer 503 with `Retry-After`. The framework's own client handles it; a
  script of your own that calls the endpoint must treat only a 401 as "no session".
- `AddUIShared` registers one more scoped service, so a registration snapshot gains a line.
- A caller of the `cyclonedx-sbom` action that sets `tool-version` must also set `tool-sha512`.

## [1.349.0] - 2026-12-21

Two signatures break. The rest of this section is behaviour a consumer can meet on the first build
or the first run after the bump: two architecture gates that report more, registration snapshots
that gain lines, and the limits of the new capabilities.

### The event buses take `FrameworkTableTargets`

**Breaking:** the constructors of `InProcessEventBus` and `BrokerEventBus` take a
`FrameworkTableTargets` where they took an `IDataSourceResolver` (same position, parameter name
`tableTargets`), because the one helper now names both the configured target and the database of an
owner.

| Old | New |
| --- | --- |
| `InProcessEventBus(IDbContextFactory dbContextFactory, IDomainEventDispatcher domainEventDispatcher, IDataSourceResolver dataSourceResolver, IOptions<OutboxSettings> outboxOptions, TimeProvider timeProvider, ILogger<InProcessEventBus> logger, IOptions<MessageBusSettings>? messageBusOptions = null)` | `InProcessEventBus(IDbContextFactory dbContextFactory, IDomainEventDispatcher domainEventDispatcher, FrameworkTableTargets tableTargets, IOptions<OutboxSettings> outboxOptions, TimeProvider timeProvider, ILogger<InProcessEventBus> logger, IOptions<MessageBusSettings>? messageBusOptions = null)` |
| `BrokerEventBus(IDbContextFactory dbContextFactory, IOutboxSignal outboxSignal, IDataSourceResolver dataSourceResolver, IOptions<OutboxSettings> outboxOptions)` | `BrokerEventBus(IDbContextFactory dbContextFactory, IOutboxSignal outboxSignal, FrameworkTableTargets tableTargets, IOptions<OutboxSettings> outboxOptions)` |

**Mechanical fix.** Nothing for a host that resolves `IEventBus` from the container:
`AddInfrastructure` already registers `FrameworkTableTargets`. Code that builds either class by hand
(a test, typically) passes `new FrameworkTableTargets(entityDataSourceRegistry, dataSourceResolver)`
in place of the resolver.

### The cursor action takes the filter dictionary

**Breaking:** the cursor action `EntityControllerBase<TEntity, TEntityDTO,
TIdentifierType>.GetCursorPageAsync` takes the filter dictionary before the cancellation token.

| Old | New |
| --- | --- |
| `GetCursorPageAsync(string? sortColumn = null, string? sortDirection = null, string? cursor = null, int pageSize = 10, CancellationToken cancellationToken = default)` | `GetCursorPageAsync(string? sortColumn = null, string? sortDirection = null, string? cursor = null, int pageSize = 10, Dictionary<string, (string Operator, string Value)>? filters = null, CancellationToken cancellationToken = default)` |

**Mechanical fix.** A controller that overrides the action stops compiling; add
`[ModelBinder(typeof(QueryFilterModelBinder))] Dictionary<string, (string Operator, string Value)>? filters = null`
before the token and pass `filters` to `base.GetCursorPageAsync`. A caller that names the token, or
omits it, needs nothing. An app whose committed OpenAPI document includes the cursor action (a
controller carrying `[SupportsCursorPaging]`) regenerates the document: it gains the `filters` query
parameter.

Limits of the filtered cursor read:

- The cursor does not carry the filters. A caller sends the same filters with every page.
- A `DTOToEntityPropertyMap` entry whose value is an expression, not a property path, is accepted
  by the paged read and refused by the cursor read with a 400.
- `KeysetPageRequest.Filters` is not a data member, so it does not travel in a serialized request.
- A caller of `IReadRepository.GetPageByCursorAsync` keys the filters by entity property paths; the
  rewrite from DTO keys happens in `EntityQueryService`.
- The enumeration filter (member names, the operators `EQUALS`, `NOT EQUALS`, `IS`, `IS NOT`, `IN`,
  `IS EMPTY`, `IS NOT EMPTY`) is proven on SQLite. Its `IN` shape and a text-stored enumeration on
  SQL Server and PostgreSQL are not proven by a test of this release.

### Two architecture gates report more

Both are fitness tests a consumer inherits by subclassing; a build that was green can go red on the
bump with no code change.

- **`CryptographyUsageTestsBase`** also reports a type outside `AllowedCryptographyUsers` that calls
  `IncrementalHash.CreateHMAC` or `CryptographicOperations.HmacData`, `HmacDataAsync`,
  `TryHmacData`, `VerifyHmac` or `VerifyHmacAsync`. Way out: review the key use and add the type to
  `AllowedCryptographyUsers`, or route the work through a type already on the list.
- **`EntityReadScopeDeclarationTestsBase`** counts an override of `GetReadSpecificationAsync` or
  `GetExportSpecification` only when its compiled code reads a caller source (`CallerSources`). Way
  out: when the override does scope by the caller through an accessor of the app's own, add that
  type to `CallerSources` (`[.. base.CallerSources, "MyApp.ICallerContext"]`); when it reads nothing
  about the caller, list the controller in `ReviewedUnscopedControllers` with a reason. Known blind
  spot: a caller read hidden behind a static helper of another type is not seen, and costs a
  `CallerSources` entry naming that helper.

### Registration snapshots gain lines

An app that keeps registration snapshot goldens regenerates them. Three lines move:

- `AuthenticationValidators [Scoped]` is new (`AddApplication()` registers the bundle).
- `IEntityCacheInvalidator [Scoped]` is new.
- `IAuthSessionIssuer` is registered through a factory, so its line reads `[Scoped] factory`.

### Live delivery and tokens on a multi-tenant host

Nothing changes with `Tenancy:Enabled` off. With it on:

- A sender with no resolved tenant reaches no tenant's user: it fails closed. Resolve
  `IPushNotificationSender` from the scope the work runs in. A singleton or a hosted service that
  holds the sender from the root provider has no tenant and delivers nothing.
- An access token issued before this release has no tenant claim. Its connection receives nothing
  until the token is renewed (the next refresh stamps it).
- Tokens minted from `ITokenService` directly (view-as, machine clients) are not stamped.
- Channel groups are not qualified by tenant: two tenants that use one channel key share the
  group. A multi-tenant app puts the tenant in its channel keys and checks it in its
  `IChannelJoinAuthorizer`. A channel key that starts with `mmca.tenant:` is refused.
- An app's own `Clients.User(userId)` call no longer reaches a connection whose identifier
  `ClaimBasedUserIdProvider` qualified with its tenant: send through `IPushNotificationSender`.
- Three constructors gained optional parameters (`ClaimBasedUserIdProvider`, `NotificationHub`,
  `SignalRPushNotificationSender`): source compatible, binary breaking for hand construction.
- Not proven by a test of this release: the path with a real signed token over a Redis backplane.

### A first administrator with no password

`SeedAccount.Password` is `string?`. Code that reads it sees a nullable string and may need a null
check to compile under warnings-as-errors.

- An account seeded with no password can be entered only through the password reset flow; the app
  sends the invitation or reset email, and its reset flow must accept an account that never had a
  usable password.
- `OnlyWhenRoleUnheld` needs an override of `RoleHolderExistsAsync`; the default throws, naming the
  hook and the role.
- Two replicas that start together with two different marked emails for one role can both insert.
  Mark one email per role, or seed from one replica.

### Owner-routed publish and schedule

`IEventBus.PublishForAsync<TOwner>` and `IInternalCommandScheduler.ScheduleForAsync<TOwner>` are
additive, and a hand-written implementation of either interface keeps compiling: the new members
are default interface members that fall back to the owner-less call until it overrides them.

- An owner no entity type configuration registers never falls back to the configured source: the
  buses throw `InvalidOperationException`, the scheduler returns `InternalCommands.UnknownOwner`.
- `ScheduleForAsync<TOwner>` for an owner stored in a non-relational source throws from EF Core, as
  the owner-less call does for a non-relational configured source. It is not a failure result.
- `OwnerRoutedMessagingTestsBase` is opt-in. Adopted, it reports every type in the module layers
  that calls the owner-less `PublishAsync` or `ScheduleAsync` until the call names its owner or the
  type is listed in `ReviewedOwnerlessCallers`. It does not see a call made through a type of the
  app's own that implements either interface; the forwarding type is reported instead.
- Proven on two SQLite databases through the real transactional decorator. The SQL Server proof
  runs in this repo's `sqlserver-integration` job.

### Integration fixtures

- `SqlServerIntegrationTestFixtureBase` and `CrossServiceFixtureBase` take one process-wide gate
  for their whole life. Two such fixtures alive on one test class or collection wait for
  `EnvironmentGateTimeout` (default 30 minutes) and then throw: give each its own collection.
- With `UseDatabasePerDataSource` on, a `DataSources` key that holds a quote or a bracket breaks the
  drop of its database, and `{database}_{source}` must fit SQL Server's 128-character name limit.

## [1.347.0] - 2026-12-19

### Audit history takes an order

**Breaking:** three audit-history members gain an `AuditHistoryOrder order` parameter
(`MMCA.Common.Shared.Auditing`) before the cancellation token, and the old signatures are removed,
with no overload kept:

| Old | New |
| --- | --- |
| `IAuditTrailReader.GetForEntityAsync(string entityType, string entityKey, int page = 1, int pageSize = 50, CancellationToken cancellationToken = default)` | `IAuditTrailReader.GetForEntityAsync(string entityType, string entityKey, int page = 1, int pageSize = 50, AuditHistoryOrder order = AuditHistoryOrder.NewestFirst, CancellationToken cancellationToken = default)` |
| `AuditHistoryControllerBase.GetHistoryAsync(string entity, string key, int page = 1, int pageSize = 50, CancellationToken cancellationToken = default)` | `AuditHistoryControllerBase.GetHistoryAsync(string entity, string key, int page = 1, int pageSize = 50, AuditHistoryOrder order = AuditHistoryOrder.NewestFirst, CancellationToken cancellationToken = default)` |
| `IAuditHistoryUIService.GetPageAsync(string routePrefix, string entityAlias, string entityKey, int page, int pageSize, CancellationToken cancellationToken = default)` (and `AuditHistoryService.GetPageAsync`) | `IAuditHistoryUIService.GetPageAsync(string routePrefix, string entityAlias, string entityKey, int page, int pageSize, AuditHistoryOrder order = AuditHistoryOrder.NewestFirst, CancellationToken cancellationToken = default)` |

The default keeps the earlier behavior (newest first, and the UI client's request URL is unchanged).
Mechanical fixes:

1. A call that passes the cancellation token by position adds the order argument before it
   (`AuditHistoryOrder.NewestFirst` keeps the earlier order), or names the token
   (`cancellationToken: ct`). A call that names the token or omits it needs nothing.
2. A Moq `Setup` or `Verify` on one of these members adds `It.IsAny<AuditHistoryOrder>()` before
   the token matcher: an expression tree cannot use the optional parameter.
3. A class that implements `IAuditTrailReader` or `IAuditHistoryUIService`, or overrides
   `GetHistoryAsync`, adds the `AuditHistoryOrder order = AuditHistoryOrder.NewestFirst` parameter
   before the token and honors it (the reader throws `ArgumentOutOfRangeException` for an undefined
   value).
4. Add `using MMCA.Common.Shared.Auditing;` where the file does not have it.

**Behavior change, no code change needed:** `broker.fault.count` counts every message the framework dead-letters and carries a `reason` tag.

- An alert on the counter can fire for `unknown-event`, `poison`, `past-inbox-horizon` and `origin-unverified` messages, which were dead-lettered before without reaching it. Check the dead-letter queues before adopting the release: a leftover broker subscription that steadily feeds unknown events will show up as a steady count. Filter on `reason` to keep the earlier scope (`handler-failed` and, on PostgreSQL, `delivery-limit`).
- On the PostgreSQL transport, a `delivery-limit` dead letter is tagged with the event's type name, like every other reason, instead of the event name from the message header.

## [1.346.0] - 2026-12-17

**Migration required (hosts that map `UserNotification`):** the entity gains a non-unique, unfiltered index on `(PushNotificationId, UserId)`. No public API breaks.

1. In each such host, add a migration in the version-bump PR: `dotnet ef migrations add AddUserNotificationPushIndex`, against the data source that holds the notification tables. It contains one `CreateIndex`.
2. A host that does not map the entity needs nothing.

**Behavior changes, no action needed:**

- `UseMmcaBlazorWebPipeline` compresses responses outside Development. A host that added its own `UseResponseCompression()` for pages removes it.
- The notification badge polls every 10 minutes, not every 30 seconds, while real-time pushes are arriving, and reads the API 2 to 4 seconds after a push. To keep the earlier behavior, set `NotificationBell:ConnectedPollInterval` and `NotificationBell:PushRefreshWindow` to `00:00:00`.

## [1.345.0] - 2026-12-13

**Breaking (implementers of `ISignInLinkTokenService`):** the interface gains `Task<bool> HasOutstandingAsync(string email, SignInLinkPurpose purpose, CancellationToken cancellationToken = default)`. A host that uses the framework's `SignInLinkTokenService` changes nothing.

**Behavior change (`NamingConventionTestsBase`):** the new `LogTemplates_ShouldNotUse_ReservedPropertyNames` fails on any `[LoggerMessage]` template that names `{EventId}` (any case, with or without `@` or `$`), because the logger's own EventId overwrites it.

Mechanical fixes:

1. An implementation of `ISignInLinkTokenService` adds `HasOutstandingAsync`: true when a redeemable token of that purpose exists for the normalized address. A test double built with Moq needs nothing unless the code under test calls it.
2. Rename each flagged placeholder for what the id is (`{ConferenceEventId}`, `{WebhookEventId}`), and rename the logging method's parameter to match, since the generator pairs placeholders with parameters by name. A query or dashboard that read the old property reads the new name.

## [1.343.0] - 2026-12-10

### Passkey delete requires a recent sign-in

`DELETE /auth/passkeys/{id}` (`PasskeysControllerBase.DeleteAsync`) now answers **403** with the
error code `Passkeys.StepUpRequired` when the access token's sign-in (`auth_time`) is older than the
step-up window (`PasskeyStepUp.MaxSignInAge`, 10 minutes), or carries no `auth_time`. It is the same check, window and code that registering a
passkey already uses.

- A client that already handles a refused registration (sign the user in again, then retry) needs
  no change: route the delete failure through the same handler. The `MMCA.Common.UI`
  `PasskeysPanel` already does.
- A client that treats every non-2xx delete as a generic error should look for the
  `Passkeys.StepUpRequired` code and prompt for a fresh sign-in.
- Renaming a passkey (`PATCH /auth/passkeys/{id}`) is not affected.

### Passkey origins: https outside loopback, and inside the relying party

**Breaking:** with `Passkeys:Enabled` true, `AddPasskeys` now refuses at startup (an
`OptionsValidationException` naming `Passkeys:Origins`):

- an `http` origin whose host is not loopback. `http` stays allowed for `localhost`, any
  `*.localhost` name, `127.0.0.1` and `[::1]`, in every environment;
- an origin whose host is neither `Passkeys:RelyingPartyId` nor a subdomain of it (for
  `RelyingPartyId` `example.com`: `https://example.com` and `https://app.example.com` pass,
  `https://example.org` and `https://example.com.attacker.test` fail).

The fix:

1. Serve the ceremony pages over https and list the `https://` origin. For local development on
   a name other than localhost, use a `*.localhost` name or the ASP.NET Core development
   certificate.
2. Remove any origin outside the relying party. Browsers already refuse a ceremony whose `rp.id`
   is not the origin's host or a parent of it, so such an origin never worked.

### Background hops verify the identity they restore

Nothing changes until a key is configured: the default `MessageBus:OriginSigning` is Permissive with
no key, which signs and checks nothing. To turn the protection on:

1. Generate one random key of at least 32 characters per environment (for example 48 random bytes,
   base64) and store it in the secret store each service already reads (Key Vault, Secrets
   Manager), never in `appsettings.json` or source control.
2. Give **every service that shares a broker or a database** the same settings:
   `MessageBus__OriginSigning__Keys__<id>` (the secret), `MessageBus__OriginSigning__CurrentKeyId=<id>`,
   `MessageBus__OriginSigning__Mode=Enforce` and `MessageBus__OriginSigning__EnforceAfterUtc` set
   24 to 48 hours after the deployment (ISO 8601, UTC). A key id holds only letters, digits, `-` and `_`.
3. Deploy every service together. Until `EnforceAfterUtc`, an unsigned or failed origin still runs
   (one Warning per origin), so messages and rows written by the previous version drain normally,
   and the internal-command processor signs pending rows due after the cutoff once at startup.
4. Before the cutoff, watch `mmca.origin.verifications`: `outcome=unsigned` should fall to zero
   and `outcome=mismatch` should never appear. A mismatch means two services hold different keys.

From the cutoff, a broker message that fails verification is dead-lettered with reason
`origin-unverified`, and an outbox or internal-command row that fails runs with no user and no
tenant (one Error each). To rotate a key, add the new one beside the old, move `CurrentKeyId` to it,
and remove the old key once no message or row signed with it can still be pending.

A consumer test that publishes through `BrokerMessageBus` or seeds outbox or internal-command rows
is unaffected unless it configures `MessageBus:OriginSigning`. The startup validation fails on a key
shorter than 32 characters, a `CurrentKeyId` that names no key, or Enforce with no key.

### Move a read scope into an entity scope provider

Opt-in, nothing changes until you register a provider. A controller that scopes rows by
overriding `GetReadSpecificationAsync` (or `GetExportSpecification`) still has its built-in
update and delete checked against that scope, but only through the controller; a command sent by
any other path loads by id alone. To scope every write path:

1. Move the scope into a class implementing
   `IEntityScopeProvider<TEntity, TIdentifierType>` (`MMCA.Common.Application.UseCases.Crud.Scoping`),
   returning the same specification from `GetScopeAsync` (`null` for an unscoped caller, such as
   an administrator or a system context), and register it scoped:
   `services.AddScoped<IEntityScopeProvider<Order, OrderIdentifierType>, OrderScopeProvider>();`
2. Delete the controller's `GetReadSpecificationAsync` override. The default now returns the
   provider's scope, so the read endpoints and the export keep the same filter.
   `EntityReadScopeDeclarationTestsBase` counts a concrete provider for the controller's entity as
   its declaration; when the providers live outside the scanned controller assemblies (usually in
   the Application assemblies), override `ScopeProviderAssemblies` to name them.
3. A handler that overrides `LoadAsync` loads through
   `EntityScope.LoadAsync(unitOfWork, repository, id, includes, asTracking, unscopedLoad, ct)` (or
   applies `EntityScope.ById(scope, id)`), or it bypasses the scope.

With a provider registered the built-in update, delete and child-entity handlers filter the
target by the scope in the query that loads it, and the built-in endpoints skip their pre-check
read, so a scoped write costs one query. `RefuseOutOfScopeWriteAsync` in a custom action still
runs its check against the same scope, now as defense in depth. An out-of-scope id still answers
404.

### Anonymous traffic is metered per client address

**Behavior change:** the global limiter now allows 300 anonymous requests a minute per client
address (IPv6 /64) outside the hub paths, where it allowed any number. Decide per service:

- **A service behind `MmcaGateway`**: set `RateLimiting__AnonymousPermitLimit=0`. The gateway already
  meters anonymous traffic per visitor at the edge, and where `X-Forwarded-For` does not survive the
  internal hop a window in the service would count all visitors as one client.
- **An API exposed directly that a Blazor Server UI host calls**: give the API
  `RateLimiting__TrustedCallerSecret` with the same secret the UI host has as
  `GatewayRateLimiting__TrustedCallerSecret` (from the secret store, never from source). The UI
  host's `AddTrustedCallerHeader` stamps it on calls to `Api:ApiEndpoint`, and those calls then
  count per visitor it forwards. Without it, all of the UI host's anonymous calls share one window.
- **An API exposed directly to browsers and apps** (the sample deployment): nothing to change.
  Raise `RateLimiting__AnonymousPermitLimit` if legitimate clients share an address (a corporate
  NAT) and exceed 300 a minute.

A test that floods an anonymous route from a fixed address (not an in-process TestServer, whose
address is unknown and never limited) sets `RateLimiting:AnonymousPermitLimit` to 0 or higher.

### Sign-in lockout counts per client network

Nothing to change for a host that signs in through `AuthControllerBase`: it already passes
`ClientIpAddress`, which is the caller's address when the forwarded-headers step runs (the service
pipeline's does; a custom host behind a proxy must call `UseForwardedHeaders` first, or every caller
shares the proxy's network). What changes:

- A lockout tripped from one network (IPv4 /24, IPv6 /64) refuses only that network. The account is
  locked everywhere only at `LoginProtection:MaxFailedAttemptsPerAccount` failures (default 50 in
  `FailedAttemptWindowMinutes`); keep it well above `MaxFailedAttempts`.
- A password reset or an email-confirmation claim clears the per-account count and the
  unknown-network bucket. A lockout on a specific network is not lifted by them; it expires on its
  own, after `MaxLockoutSeconds` at most.
- Code that calls `ILoginProtectionService` directly gets CS0618 on the email-only overloads under
  `TreatWarningsAsErrors`: pass the client address (or `clientIpAddress: null` where there is none).
  A test that mocks the interface sets up the three-argument overloads, since a loose mock answers the
  unconfigured ones with a null result. An implementation of the interface keeps compiling unchanged.

### Native OAuth completions require PKCE

**Breaking:** when the OAuth completion would redirect to a custom scheme listed in
`OAuth:AllowedReturnUrlSchemes`, the challenge request must carry an S256 proof key.
Otherwise the completion redirects to `<native callback>?error=code_challenge_required`, and the
user is not signed in.

The fix for a native client:

1. Generate a random `code_verifier` (43 to 128 characters of `[A-Za-z0-9-._~]`) for each
   sign-in attempt.
2. Start the challenge with `code_challenge=<base64url(SHA-256(verifier)), no padding>` and
   `code_challenge_method=S256` on the provider login URL (for example
   `/auth/oauth/google?returnUrl=myapp://oauth-complete&code_challenge=...&code_challenge_method=S256`).
3. Send the same verifier as `codeVerifier` in the `POST /auth/oauth/exchange` body.

`MMCA.Common.UI.Maui`'s `MauiExternalAuthBroker` already does all three. Web completions (to
`OAuth:UIBaseUrl`) do not need PKCE and are unchanged. A consumer test that drives a native
completion through `CompleteAsync` must put a `codeChallenge` item on the ticket's properties.

## [1.342.0] - 2026-12-08

**Behavior change (entity controllers):** the built-in `UpdateAsync` (`CrudEntityControllerBase`) and `DeleteAsync` (`AggregateRootEntityControllerBase`) now refuse an entity the caller's read specification excludes, answering 404 as `GET {id}` does, and send no command. Nothing changes for a controller that overrides neither `GetReadSpecificationAsync` nor `GetExportSpecification`, or for a caller whose specification is `null`.

Mechanical fixes:

1. A controller whose writes are deliberately broader than its reads (for example, editors may change rows the public read hides) overrides `protected override bool ScopeWritesToReadSpecification => false;`.
2. A custom write action on an entity controller that loads an entity by id gets the same check by starting with `if (await RefuseOutOfScopeWriteAsync(id, cancellationToken).ConfigureAwait(false) is { } refusal) return refusal;`.
3. A test that drives the built-in update or delete on a scoped controller sets up `IEntityQueryService.GetByIdAsync` for the scoped lookup, or the write now answers the lookup's failure.

## [1.339.0] - 2026-12-07

**Breaking (validation wire codes):** the framework request validators answer under framework-namespaced codes (`<Request>.<Property>.<Rule>`) instead of the generic codes synthesized from a bare property name, and the shared `AddressValidator` answers under `Address.<Field>.<Rule>` wherever the address sits. A generic code such as `Email.Required` or `Title.Required` is also what a consumer's own validator emits, and the error localizer translates by code in every culture, so a framework resource key under it would have replaced the consumer's message. Every new code carries an English key equal to the message the rule shows today (an English response reads as before) and a Spanish key in `ErrorResources.es.resx`. Messages, status codes and `target` values are unchanged; only `code` moves. The address rule classes (`AddressLine1Rules<T>`, `AddressLine2Rules<T>`, `CityRules<T>`, `StateRules<T>`, `ZipCodeRules<T>`, `CountryRules<T>`) gain an optional `codePrefix` constructor parameter (source compatible; recompile), and without one keep the old codes. `ChangePreferencesHandlerBase` refuses a missing request with `User.Preferences.Required` (the code its validator uses) instead of failing on a null reference.

| Validator | Old code | New code |
|---|---|---|
| `LoginRequestValidator` | `Email.Required` | `Login.Email.Required` |
| | `Email.MaxLength` | `Login.Email.MaxLength` |
| | `Email.Email` | `Login.Email.Invalid` |
| | `Password.Required` | `Login.Password.Required` |
| | `Password.MaxLength` | `Login.Password.MaxLength` |
| | `TwoFactorCode.MaxLength` | `Login.TwoFactorCode.MaxLength` |
| `RefreshTokenRequestValidator` | `AccessToken.Required` | `RefreshToken.AccessToken.Required` |
| | `RefreshToken.Required` | `RefreshToken.RefreshToken.Required` |
| `ForgotPasswordRequestValidator` | `Email.Required` | `ForgotPassword.Email.Required` |
| | `Email.Email` | `ForgotPassword.Email.Invalid` |
| `ResetPasswordRequestValidator` | `Email.Required` | `ResetPassword.Email.Required` |
| | `Email.Email` | `ResetPassword.Email.Invalid` |
| | `Token.Required` | `ResetPassword.Token.Required` |
| | `NewPassword.Required` | `ResetPassword.NewPassword.Required` |
| | `NewPassword.MinLength` | `ResetPassword.NewPassword.MinLength` |
| | `NewPassword.MaxLength` | `ResetPassword.NewPassword.MaxLength` |
| | `NewPassword.Format` | `ResetPassword.NewPassword.Uppercase`, `.Lowercase`, `.Digit` or `.SpecialCharacter` (one code per character class) |
| `SendEmailConfirmationRequestValidator` | `Email.Required` | `SendEmailConfirmation.Email.Required` |
| | `Email.Email` | `SendEmailConfirmation.Email.Invalid` |
| `ConfirmEmailRequestValidator` | `Email.Required` | `ConfirmEmail.Email.Required` |
| | `Email.Email` | `ConfirmEmail.Email.Invalid` |
| | `Token.Required` | `ConfirmEmail.Token.Required` |
| | `CurrentPassword.MaxLength` | `ConfirmEmail.CurrentPassword.MaxLength` |
| | `NewPassword.Empty` | `ConfirmEmail.NewPassword.NotAllowed` |
| | `NewPassword.Required` | `ConfirmEmail.NewPassword.Required` |
| | `NewPassword.MinLength` | `ConfirmEmail.NewPassword.MinLength` |
| | `NewPassword.MaxLength` | `ConfirmEmail.NewPassword.MaxLength` |
| | `NewPassword.Format` | `ConfirmEmail.NewPassword.Uppercase`, `.Lowercase`, `.Digit` or `.SpecialCharacter` (one code per character class) |
| `SendSignInLinkRequestValidator` | `Email.Required` | `SendSignInLink.Email.Required` |
| | `Email.Email` | `SendSignInLink.Email.Invalid` |
| `RedeemSignInLinkRequestValidator` | `Email.Required` | `RedeemSignInLink.Email.Required` |
| | `Email.Email` | `RedeemSignInLink.Email.Invalid` |
| | `Token.Required` | `RedeemSignInLink.Token.Required` |
| `TwoFactorCodeRequestValidator` | `Code.Required` | `TwoFactorCode.Code.Required` |
| | `Code.MaxLength` | `TwoFactorCode.Code.MaxLength` |
| `SetUserRolesRequestValidator` | `Roles.Required` (null list) | `SetUserRoles.Roles.Required` |
| | `Roles[n].Required` | `SetUserRoles.RoleName.Required` |
| | `Roles[n].MaxLength` | `SetUserRoles.RoleName.MaxLength` |
| `SetRolePermissionsRequestValidator` | `Permissions.Required` (null list) | `SetRolePermissions.Permissions.Required` |
| | `Permissions[n].Required` | `SetRolePermissions.PermissionName.Required` |
| | `Permissions[n].MaxLength` | `SetRolePermissions.PermissionName.MaxLength` |
| `SendPushNotificationRequestValidator` | `Title.Required` | `SendPushNotification.Title.Required` |
| | `Title.MaxLength` | `SendPushNotification.Title.MaxLength` |
| | `Body.Required` | `SendPushNotification.Body.Required` |
| | `Body.MaxLength` | `SendPushNotification.Body.MaxLength` |
| | `ScopeKey.MaxLength` | `SendPushNotification.ScopeKey.MaxLength` |
| | `ScopeKey.Invalid` | `SendPushNotification.ScopeKey.Invalid` |
| `AddressValidator` run directly, or under a property not named `Address` (`{P}` below; nothing under `Address` changes) | `{P}.AddressLine1.Required` (`AddressLine1.Required` when run directly) | `Address.AddressLine1.Required` |
| | `{P}.AddressLine1.MaxLength` | `Address.AddressLine1.MaxLength` |
| | `{P}.AddressLine2.MaxLength` | `Address.AddressLine2.MaxLength` |
| | `{P}.City.MaxLength` | `Address.City.MaxLength` |
| | `{P}.State.MaxLength` | `Address.State.MaxLength` |
| | `{P}.ZipCode.MaxLength` | `Address.ZipCode.MaxLength` |
| | `{P}.Country.MaxLength` | `Address.Country.MaxLength` |

Mechanical fix: search the consumer for each old code as a string literal (`.cs`, `.razor`, `.ts`, `.json`) and as a resource key (`.resx` `name="..."`), then:

1. A `.resx` override of a framework message keyed by an old code is re-keyed to the new code. An entry keyed by an old code that the consumer's OWN validator emits stays: that is the consumer's code, not the framework's.
2. A test that asserts an old code on a response from a framework endpoint (login, refresh, password reset, email confirmation, sign-in link, two-factor, user and role administration, push send, an address) asserts the new code.
3. A client that maps a code to a field or a message (a form that switches on `Email.Required`) maps the new code.
4. A direct construction of an address rule class needs no change; pass `codePrefix` to have it answer under a namespaced code.

**Breaking (Testing.Architecture):** `ProtoContractTestsBase` gains `ProtoContracts_ShouldNotBreak_ThePublishedContract`, which reads the published `.proto` files through git at the merge base with `origin/<GITHUB_BASE_REF>` (pull requests) or `origin/main`. A pull-request job whose checkout cannot read that base FAILS CLOSED; outside a pull request the fact skips with the reason.

**Breaking (privacy):** `PiiAttribute` now derives from `Microsoft.Extensions.Compliance.Classification.DataClassificationAttribute` (classification `PiiAttribute.PiiClassification`), so `MMCA.Common.Domain` takes a dependency on `Microsoft.Extensions.Compliance.Abstractions`, and `AddServiceDefaults()` enables log redaction: a `[Pii]` member logged through a source-generated logger (`[LoggerMessage]` with `[LogProperties]`) is erased unless the host maps the classification to another redactor. Ad-hoc `Log*` calls, destructuring and interpolated messages are not classified.

**Breaking (configuration):** `AuditTrail:Enabled=true` without a call to `AddAuditTrail()` now fails startup and names the call, like the other capability tripwires.

**Behavior (UI and API):** a throttled top-level navigation to `/auth/oauth*` (challenge or callback) is redirected to `/login?error=oauth_throttled` instead of answering a bodiless 429; every other throttled request keeps 429 + `Retry-After`. The session-cookie endpoints answer a cross-site request with 403 even on a host that re-executes status codes.

5. Every job that runs a `ProtoContractTestsBase` subclass on pull requests checks out with `fetch-depth: 0` (or fetches the base branch). A breaking change you intend is listed in `AcceptedBreakingChanges` as the exact published line, with the reason.
6. Pin `Microsoft.Extensions.Compliance.Abstractions` with the other `Microsoft.Extensions.*` packages if the consumer uses central package management with transitive pinning, and regenerate lock files (every project whose closure includes `MMCA.Common.Domain` gains it). To keep a `[Pii]` value visible in logs, map `PiiAttribute.PiiClassification` to a redactor of your choice with `AddRedaction`.
7. A host that sets `AuditTrail:Enabled=true` calls `AddAuditTrail()`, or removes the setting.
8. Optional: a host that configures `Localization:SupportedCultures` beyond `en-US` and `es` registers its translations of the framework resources with `AddUiResourceTranslations<TFrameworkResource, TTranslations>()` and subclasses `AddedCultureTranslationTestsBase` so a missing translation fails its build.

## [1.335.0] - 2026-12-05

**Breaking (AI):** `IAiTokenEstimator` is removed and `BoundedChatClient.EstimateInputTokens(messages, options)` loses its estimator parameter: the estimate is the built-in heuristic over message text, tool calls and tool results.

**Breaking (UI):** `IPushDeviceTokenProvider` gains `Task RequestPermissionAsync(CancellationToken)`, which shows the platform's notification-permission prompt; registration calls it outside the registration lock and never times it out, because it waits on the user. `ApiFileDownloadButton.StagingFolderName` is removed: on a native head the button saves through `ISensitiveFileSaver`, which stages in its own folder and purges it on every identity transition.

**Breaking (Testing.Architecture):** `DomainEventHandlerSaveTestsBase.AllowedSavingTypes` defaults to empty, and the framework types that save by design are the fixed `FrameworkWalkExclusions`, so the walk now reaches into framework helpers. `RawQueryableConventionTestsBase.AllowedFiles` entries are repo-relative paths resolved against the new virtual `RepoRoot`, and a stale entry fails. `ErrorCatalogTestsBase` reads each module's Domain, Application, Shared, API and Infrastructure assemblies. `CryptographyUsageTestsBase` scans only module layers when the map declares modules, restricts HKDF, KMAC and the post-quantum types, and fails an allow-list entry that matches nothing.

Mechanical fixes:

1. Delete any `IAiTokenEstimator` registration or implementation, and drop the estimator argument from calls to `BoundedChatClient.EstimateInputTokens`.
2. A custom `IPushDeviceTokenProvider` implements `RequestPermissionAsync` by awaiting the platform's notification-permission request (a provider with no prompt returns `Task.CompletedTask`).
3. Remove any `StagingFolderName` assignment on `ApiFileDownloadButton`; a test of the native path asserts what the component hands to `ISensitiveFileSaver`.
4. In each `DomainEventHandlerSaveTests` subclass, delete a restated `"MMCA.Common"` entry. A handler the wider walk now reports is either an own-scope independent write (accept it with a one-line reason) or a defect to fix.
5. Rewrite each `RawQueryableConventionTests.AllowedFiles` entry as its path from the repository root (`Source/Modules/.../File.cs`).
6. For a new ErrorCatalog failure, share one definition when two sites mean the same failure, or add the code's prefix to the allowed list; never rename a code that a UI, a mobile client or a test reads.
7. A `CryptographyUsageTests` subclass that listed a framework type deletes the entry; an application with no key-holding type of its own passes with an empty list.

## [1.334.0] - 2026-12-05

**Breaking (modules):** `IModule.RegisterDisabledStubs` is removed: a module disabled in `ModulesSettings` now registers nothing. A contract an enabled module still resolves is registered by the host (a remote client; list the module in `RemoteDependencies` when the consumer sets `RequiresDependencies`). `ModuleConformanceTestsBase.Module_ShouldRegister_ExpectedDisabledStubs` and `AssertDisabledStubs` are removed.

**Breaking (UI):** `AuthUIService` loses its `ILocalCacheStore? localCache` constructor parameter. The device-local cache is wiped by `JwtAuthenticationStateProvider` through the new `IIdentityTransitionParticipant` on sign-in, sign-out and a session ended on the server.

Mechanical fixes:

1. Delete every `RegisterDisabledStubs` override, every `AssertDisabledStubs` override in `ModuleConformanceTestsBase` subclasses, the `Disabled*` stub types they registered and those types' tests. A host that loads a module disabled and still resolves its contract registers the remote client itself.
2. Drop any `localCache:` argument passed to `AuthUIService`; providers built through DI need no change.
3. To clear app-owned client state (memoized lookups, scheduled local notifications, per-user preferences) when the identity changes, implement `IIdentityTransitionParticipant` and register it with `services.TryAddEnumerable(ServiceDescriptor.Scoped<IIdentityTransitionParticipant, T>())`. It may run off the renderer's thread.
4. Tests that drive `AuthorizationGate`, or code that calls `HoldsPermission`, give the principal an authenticated identity and role claims; mocking `ICurrentUserService.Roles` no longer grants anything.

## [1.332.0] - 2026-12-04

**Breaking (identity):** `ConfirmEmailHandlerBase` takes `(IUnitOfWork, IEmailConfirmationTokenService, ILogger, ICurrentUserService, IAccountClaimService)`; `IAccountClaimService` is new and registered by `AddEmailConfirmation`. Confirming an unconfirmed account that holds a password now needs proof of the account (signed in as it, its current password, or a new password that claims it and ends every session and second factor), else `EmailConfirmation.PasswordRequired` and nothing changes. `IEmailConfirmationTokenService` adds `ValidateAsync`; `IEmailConfirmationUIService` adds `ConfirmEmailWithPasswordAsync`. `IAuthenticationService.ExternalLoginAsync` gains `bool emailVerified` before the token and is abstract on `AuthenticationServiceBase` (CS0534 until an app implements it); `Auth.ExternalLoginNotSupported` is gone. `IMachineClientService.CreateAsync` / `RotateAsync` take an optional caller-permission predicate, and the admin endpoints answer 403 `UserAdministration.PrivilegeCeiling` when the client's role grants a permission the caller lacks.

**Breaking (tokens and keys):** outside Development, start-up fails on any configured RSA key (signing, JWKS or additional) below `Jwt:MinimumRsaKeySizeBits` (default 3072, never below 2048) and on any EC key not on P-384. Framework JWT validators allow 30 seconds of clock skew (was 5 minutes). `JwksAdditionalKey.CreateValidationKey()` returns `AsymmetricSecurityKey` and `JwksSettings.CreateAdditionalValidationKeys()` an `IReadOnlyList<AsymmetricSecurityKey>`; `RsaJwksProvider` gains an optional `IOptions<JwtSettings>?` constructor parameter (recompile). `JwtTokenGenerator.DefaultPrivateKeyPem` / `DefaultPublicKeyPem` are a new 3072-bit pair and `EphemeralRsaKeyPair.KeySizeInBits` is 3072.

**Breaking (API edge):** `MapJwksEndpoint` and `MapOidcDiscoveryEndpoint` require the `wellknown` rate-limit policy, which `AddCommonRateLimiting` registers (`AddMmcaServiceHost` already calls it). `/openapi/v1.json` is served only in Development unless `OpenApi:ExposeOutsideDevelopment` is true. JSON bodies above `Api:MaxJsonBodyBytes` (1 MiB) to an endpoint without request-size metadata answer 413, through the new `JsonBodySizeLimit` pipeline step after `Routing`.

**Breaking (UI):** `IAuthUIService.ExchangeOAuthCodeAsync` / `AuthUIService.ExchangeOAuthCodeAsync` gain `string? codeVerifier` before the token. `MauiLocalCacheStore` has no public constructor (register it through `AddMauiDeviceCapabilities`).

Mechanical fixes:

1. `ConfirmEmailHandlerBase` subclasses: inject `ICurrentUserService` and `IAccountClaimService` and pass them after the logger. A custom `IEmailConfirmationTokenService` adds `ValidateAsync` (the check of `ValidateAndConsumeAsync` without removing the token); a custom `IEmailConfirmationUIService` adds `ConfirmEmailWithPasswordAsync`. An end-to-end test that confirms a password account's email anonymously now sees the password prompt.
2. `AuthenticationServiceBase` subclasses implement `public override Task<Result<AuthenticationResponse>> ExternalLoginAsync(string loginProvider, string providerKey, string email, string firstName, string lastName, bool emailVerified, CancellationToken cancellationToken = default)`. An app with no external sign-in returns a refusal of its own. With `emailVerified` false, never mark a new account confirmed and never link to an existing account by address. Moq setups add `It.IsAny<bool>()`.
3. Callers of `IMachineClientService.CreateAsync` / `RotateAsync` that pass a `CancellationToken` positionally name it (`cancellationToken:`).
4. Keys: generate 3072-bit RSA pairs (`openssl genpkey -algorithm RSA -pkeyopt rsa_keygen_bits:3072`). To rotate without signing anyone out, sign with the new key, keep the old public key as a `Jwks:AdditionalKeys` entry until its tokens expire, and set `Jwt:MinimumRsaKeySizeBits=2048` only while that older key is configured. Anything that hard-coded the old test PEM text uses the `JwtTokenGenerator` constants instead.
5. Clock skew: hosts that relied on the 5-minute grace configure their own `TokenValidationParameters.ClockSkew` through `PostConfigure`.
6. Code declaring `RsaSecurityKey` for `CreateValidationKey()` / `CreateAdditionalValidationKeys()` results changes the type to `AsymmetricSecurityKey`.
7. A host that runs `UseRateLimiter` and maps JWKS or discovery without `AddMmcaServiceHost` calls `services.AddCommonRateLimiting(configuration)`. A gateway that meters `/.well-known` adds `MmcaGateway:RateLimiterPolicies:wellknown` and names it on those routes.
8. A non-Development host that must serve `/openapi/v1.json` sets `OpenApi:ExposeOutsideDevelopment=true` (`ServiceHostTestFactory` sets it for the Testing environment).
9. Endpoints that accept JSON over 1 MiB declare `[RequestSizeLimit(n)]` or `[DisableRequestSizeLimit]`, or the host raises `Api:MaxJsonBodyBytes`. A `MiddlewarePipelineOrderTestsBase` subclass that overrides `ExpectedStepNames` adds `JsonBodySizeLimit` after `Routing`.
10. `IAuthUIService` implementers add `string? codeVerifier` and forward it as `new OAuthCodeExchangeRequest(code) { CodeVerifier = codeVerifier }`; callers pass `null` for a web flow. Moq setups add `It.IsAny<string?>()`.
11. MAUI heads: set `android:allowBackup="false"` (or backup rules that exclude shared preferences) so a restored backup never carries SecureStorage entries the new device cannot decrypt. With app lock on, Android screenshots and screen sharing of the app stop working by design.

## [1.331.0] - 2026-12-03

**Breaking (inbox):** a custom `IInboxStore` replaces `IsProcessedAsync` with `GetProcessedConsumersAsync(Guid messageId, CancellationToken)`, returning every consumer name recorded for the message (`""` for a legacy message-wide row). A test fake that stubbed `IsProcessedAsync` stubs the set instead.

**Breaking (user erasure):** a `DeleteUserHandler` deriving from `DeleteUserHandlerBase` injects `IRefreshSessionStore`, `IViewAsGrantStore` and `IInternalCommandScheduler` as non-nullable parameters and passes all three to the base, the grant store before the scheduler. Common registers each on every host. Handler tests construct all three (an `InMemoryRefreshSessionStore` and mocks serve).

**Breaking (notification recipients):** an `INotificationRecipientProvider` implements `GetRecipientPageAsync(afterUserId, take)` and `CountRecipientsAsync` in place of `GetRecipientUserIdsAsync`. Order by user id, return ids after `afterUserId`, and return a full page of `take` ids unless the walk has ended: a provider that filters in memory over-fetches until the page is full. `CountRecipientsAsync` applies the same filter. Delete any handler of `PushNotificationCreated`.

**Breaking (navigation):** an `FKNavigationDescriptor` declaration renames `ChildForeignKeySelector` to `ChildKeySelector`, types `ParentKeySelector` as `Func<TEntity, object?>` and `AssignAction` as `Action<TEntity, TChild?>`. A child set larger than 10000 rows per load throws: page it instead of populating it.

**Breaking (removed surface):** `CacheOptions.DefaultExpiration` / `Create`: set the entry duration through `Cache:DefaultDuration` or pass it explicitly. The one-argument `SmtpEmailSender` constructor: use the DI registration. `MiddlewarePipelineStepNames.PreForwardedCapture`: delete `Remove`/`Insert` calls and expected-step entries that name it. `JwtForwardingDelegatingHandler`: use the service-token path. `IApiSettings`: inject `IOptions<ApiSettings>`. `NotificationRoutePaths.NotificationInboxItem(int)`: build `$"{NotificationRoutePaths.NotificationInbox}/{id}"` with the invariant culture. `IAuthUIService.TryRefreshTokenAsync`: delete the call (the token storages and `AuthDelegatingHandler` renew); drop the `ITokenRefresher` argument from a direct `new AuthUIService(...)`.

**Breaking (signatures):** `SetStoredPermissionsAsync` callers pass `callerHoldsPermission` (or `null`) and implementers add it; a mock setup adds `It.IsAny<Func<string, bool>?>()`. Code deconstructing `IdempotencyRecord` takes six outputs. A hand-written `IAuthSessionIssuer` implements `SignOutByRefreshTokenAsync`.

**Breaking (module DI):** the module Application registration methods no longer take the reserved `applicationSettings` parameter; drop it from each method and its callers (and from any API compose method that only forwarded it).

**Breaking (behavior):** a client reusing an `Idempotency-Key` on a different path or query gets 422 `target_mismatch`; use a new key per request target. Settings with `Cache:DefaultDuration` under 1 second or a cache key prefix not ending in `:` fail at start-up: fix the value. A test host that disables every module now throws. Clients sending a malformed notification `ScopeKey` get a validation error.

**Contracts and snapshots:** Identity OpenAPI baselines gain `POST /Auth/session/end` (and the `EndSessionRequest` schema); registration snapshot goldens gain `IValidateOptions<CacheKeyPrefixOptions>`: regenerate both. A host whose `/client-config` added its own `OAuth` extra deletes it (Common serves the section).

**Operations:** a deployment that sets `Telemetry__TracesSampleRatio` now really samples at that percentage; re-check trace volume and cost after the upgrade. Per-IP limits count one IPv6 /64 as one client.

## [1.330.0] - 2026-12-02

**Breaking (MMCA.Common.Shared, money):** `Money.Create` refuses an amount with more decimal places than `Currency.MinorUnits` (`Money.ExcessScale`). Fix: round computed amounts to `currency.MinorUnits` before `Create`, and add the same scale rule to every validator of a request DTO that carries `Money` (JSON binding bypasses `Create`).

**Breaking (removed surface):** `DomainHelper`: use the identifier type's own `TryParse`. `UsCityRules<T>`: use `RequiredStringRules<T>`. `IDbSeeder`: reference `DbSeeder`. `GetByIdOrFailAsync`: call `GetByIdAsync` and map null to `Error.NotFound`. `SoftDeletedUserCache.MarkDeletedAsync`: use `MarkDeletedForAsync`. `NullableEnumerationValueConverter<T>` / `NullableStronglyTypedIdValueConverter<TSelf, TValue>`: map an optional column with `.HasConversion((ValueConverter)new EnumerationValueConverter<T>()).IsRequired(false)` (EF lifts the strongly typed id converter over `Nullable<T>` itself). The contract-less `ApplyFilters`, `ValidateFilters`, `ApplySorting` and `Validate(fields, map, allowWriteableFields)` overloads: pass a `QueryFieldContract?` (the response contract, or `fieldContract: null` as an explicit opt-out when every key is server-authored). `GetSignedInUserIdsAsync`: call `GetSignedInFilterAsync<TUser>(signedIn)` and apply the returned predicate.

**Breaking (abstract members):** implement `IRepository.TouchConcurrencyToken`, `IEntityQueryService.GetPageByCursorAsync` / `GetChangesSinceAsync` and the token, session-issuer and refresh-session store members in any hand-written implementation or test fake (the shipped implementations already do).

**Breaking (constructors):** pass an `ILoggerFactory` as the fourth `AuthenticationValidators` argument when constructing it by hand (`NullLoggerFactory.Instance` in tests); DI registration is unchanged. Registration snapshot goldens gain `InboxSettings` options and the `InboxPosture` singleton: regenerate them.

**Breaking (behavior):** a seeder or system job that writes tenant-owned rows with no resolved tenant runs inside `SetAllTenants`. Bulk updates that bypass soft delete name the filter: `IgnoreQueryFilters(["SoftDelete"])`. A test asserting a `Request.`-prefixed validation code drops the prefix. Clients and manual suites that expected 401 from the registration, forgot-password, email-confirmation or sign-in-link throttle expect 429 with `Retry-After`; OpenAPI documents drop the register 401 and add 503 (user lock) and 409 (role permission replace), so refresh contract baselines. A broker host that replays dead letters older than `Inbox:RetentionDays` (default 30) sees them dead-lettered again by design; raise the setting before such a replay.

**Migration:** add `IX_RefreshSessions_ExpiresAt` (ExpiresAt) and `IX_RefreshSessions_RevokedAt` (RevokedAt) on `RefreshSessions` with `dotnet ef migrations add` against the database that holds the table.

## [1.329.0] - 2026-12-02

**Breaking (binary only, MMCA.Common.Azure):** the type forwards for `AzureKeyVaultConfigurationExtensions`, `AzureMonitorExporterExtensions` and `AzureDataProtectionExtensions` are removed from `MMCA.Common.Azure` (13 forwarded PublicAPI entries). The three classes live in `MMCA.Common.Azure.Startup` under the same namespace `MMCA.Common.Azure`, and `MMCA.Common.Azure` still references that package, so source is unchanged. Only an assembly compiled against an `MMCA.Common.Azure` older than the move and run against this one without a rebuild loses them. Fix: rebuild the host against this version (every MMCA.Common package is upgraded in lockstep anyway).

| Type (namespace `MMCA.Common.Azure`) | Old assembly (forwarded) | Assembly now (only) |
| --- | --- | --- |
| `AzureKeyVaultConfigurationExtensions` (`AddAzureKeyVaultConfiguration()`) | MMCA.Common.Azure | MMCA.Common.Azure.Startup |
| `AzureMonitorExporterExtensions` (`AddAzureMonitorExporter()`, `ConnectionStringKey`) | MMCA.Common.Azure | MMCA.Common.Azure.Startup |
| `AzureDataProtectionExtensions` (`AddAzureDataProtection()`) | MMCA.Common.Azure | MMCA.Common.Azure.Startup |

A package reference to `MMCA.Common.Azure` keeps bringing `MMCA.Common.Azure.Startup` in transitively; no `using`, call or package reference changes. A tool that resolves the types by assembly-qualified name (`"..., MMCA.Common.Azure"`) names `MMCA.Common.Azure.Startup` instead.

## [1.328.0] - 2026-12-02

**Breaking (MMCA.Common.UI, MMCA.Common.UI.Web, MMCA.Common.UI.Maui):** `IFormFactor` is removed together with `WasmFormFactor`, `WebFormFactor`, `MauiFormFactor` and their registration helpers `AddWasmFormFactor()`, `AddCommonWebFormFactor()` and `AddMauiFormFactor()`. Nothing in the framework or the consumers read it, and `AddMmcaBlazorWebHost` no longer registers one. Fix: delete the `AddWasmFormFactor()` call in the WASM client `Program.cs` and the `AddMauiFormFactor()` call in `MauiProgram.cs`; there is no replacement.

**Breaking (MMCA.Common.UI):** `IDevicePreferences.IsPersistent` is removed (with `InMemoryDevicePreferences`, `BrowserDevicePreferences` and `MauiDevicePreferences.IsPersistent`). No component gated on it. Fix: delete the member from any custom `IDevicePreferences` implementation or test double.

**Breaking (MMCA.Common.UI):** `ILocalCacheStore.ClearAsync` is no longer a default interface member. The no-op default failed open: a custom store that forgot it kept the previous account's offline snapshots after sign-out. Fix: implement `Task ClearAsync(CancellationToken cancellationToken = default)` on any custom `ILocalCacheStore` (delete every entry the store holds).

**Breaking (MMCA.Common.UI.Maui):** `MauiLocalCacheStore` takes its folder in the constructor, `new MauiLocalCacheStore(string directory)`, and exposes `MauiLocalCacheStore.FolderName` (`mmca-cache`). `UseMauiDeviceCapabilities` / `AddMauiDeviceCapabilities` register it over `Path.Combine(FileSystem.AppDataDirectory, MauiLocalCacheStore.FolderName)`, so a head using those calls changes nothing. Fix (only for a head that constructs the type itself): pass that path.

**Breaking (MMCA.Common.Testing.Architecture):** `ArchitectureRules.PinnedPackageMajorBelow` (both overloads) and the two-argument `ArchitectureRules.ModulesDeclareLayers(map, required)` are removed. The first had no use left after the MassTransit exit; a banned package family uses `ArchitectureRules.NoPackageVersionWithPrefix`. Fix for the second: call `ModulesDeclareLayers(map, required, overrides: null)`; `LayerDependencyTestsBase` already does.

**Breaking (MMCA.Common.Testing, MMCA.Common.Testing.E2E):** `FeatureManagementTestExtensions.ConfigureTestFeatureFlags` is removed (set `FeatureManagement:*` configuration directly), and `ResetPasswordPage.ResetAsync` and `ResetPasswordPage.SuccessAlert` are removed (no caller).

## [1.327.0] - 2026-12-01

**Breaking (MMCA.Common.Application, MMCA.Common.Domain, identity):** the find-the-account-by-address read is the framework's. `AuthenticationServiceBase<TUser>`, `ForgotPasswordHandlerBase<TUser, TCommand>`, `SendEmailConfirmationHandlerBase<TUser, TCommand>`, `SendSignInLinkHandlerBase<TUser, TCommand>` and `RedeemSignInLinkHandlerBase<TUser, TCommand>` no longer declare the abstract `FindUntrackedByEmailAsync`; `TUser` must implement the new `MMCA.Common.Domain.Auth.Credentials.IEmailIdentifiedUser` (`Email Email { get; }`, met by the aggregate's mapped `Email` property), and every base reads through `UserEmailLookup` (untracked, soft-delete filter on, through `GetReadRepository`). `UserEmailLookup.HasEmail<TUser>(Email?)` is public for an app's own existence check. `RedeemSignInLinkHandlerBase.OnEmailOwnershipProvedAsync` takes a `bool confirmedByThisRedemption` before the cancellation token (true when this redemption ran the aggregate's confirm transition), replacing state an app had to record inside its lookup override. Fix: add `IEmailIdentifiedUser` to the `User` aggregate, delete each `FindUntrackedByEmailAsync` override, add the new parameter to any `OnEmailOwnershipProvedAsync` override, and point mocked unit-of-work tests at `GetReadRepository<User, ...>().FirstOrDefaultAsync(predicate, includes, asTracking: false, ignoreQueryFilters: false, ct)`.

**Breaking (MMCA.Common.Application, personal-data export):** `ExportUserDataHandlerBase<TUser, TQuery>`'s constructor takes an `IAuditTrailWriter` after `sections`: `(IUnitOfWork unitOfWork, IEnumerable<IUserDataExportSection> sections, IAuditTrailWriter auditTrailWriter, TimeProvider timeProvider, ILogger logger)`. Fix: add an `IAuditTrailWriter auditTrailWriter` parameter (namespace `MMCA.Common.Application.Interfaces`) to the app's `ExportUserDataHandler` and pass it to the base; `AddInfrastructure` registers it, and unit tests pass a mock.

**Breaking (MMCA.Common.UI.Maui):** `UseMauiDeviceCapabilities` and `AddMauiDeviceCapabilities` take the head's sensitive-file staging folder name (required). The call now registers the native `ISensitiveFileSaver` and an app-start purge of that folder. Fix: pass the folder the head already stages its personal-data export in, so files a previous version staged still purge (`builder.UseMauiDeviceCapabilities("mmca-exports")`), delete the head's hand-written app-start purge, and replace the data card's native stage-and-share branch and browser save with one `ISensitiveFileSaver.SaveAsync` call.

**Breaking (binary only, MMCA.Common.UI):** `NotifyOnFailure` and `NotifyOnFailure<T>` gained a trailing optional `string? fallback = null`, and `SendRequestAsync` moved from `EntityServiceBase` to its base `AuthenticatedServiceBase` (with `CreateRequestClientAsync`, now protected). Existing calls compile unchanged; a consumer member with the same signature as one of the new protected members now hides it (CS0108, an error under TreatWarningsAsErrors). Fix: recompile; delete such a copy and use the inherited member.

## [1.326.0] - 2026-12-01

**Breaking (MMCA.Common.API, MMCA.Common.UI.Web, view-as):** the view-as overlay cookie `mmca_view_as` (ADR-137) is protected with ASP.NET Core DataProtection under the new constant `ViewAsOverlayCookie.ProtectionPurpose` (`"MMCA.Common.API.SessionCookies.ViewAsOverlayCookie"`), distinct from `SessionCookieEndpoints.AccessTokenCookieProtectionPurpose`, so a value written into one cookie never unprotects as the other. Its readers never validate the JWT signature, so a raw token a browser planted used to be trusted as the viewed user by server rendering, `POST /auth/session/token`, the Blazor Server handoff and the proxy's forwarded bearer. `ViewAsOverlayCookie.TryRead(HttpRequest, DateTimeOffset, out string?, out DateTime)` becomes `ViewAsOverlayCookie.TryRead(HttpRequest, IDataProtectionProvider, DateTimeOffset, out string?, out DateTime)`, and `ViewAsOverlayCookie.Write(HttpContext, string, DateTime, SameSiteMode)` becomes `ViewAsOverlayCookie.Write(HttpContext, IDataProtectionProvider, string, DateTime, SameSiteMode)`; the purpose is bound inside the class. A value that does not unprotect reads as no overlay, exactly like an expired one (the proxy deletes it and forwards the staff user's own session bearer); `IsPresent` stays a plain presence check. A raw overlay cookie already in a browser reads as no overlay after deploy, which ends that view-as session; there is no compatibility shim. `MapSessionCookieEndpoints()` now resolves `IDataProtectionProvider` for `POST /auth/session/token`, which every host that registers the session-cookie refresher already has. Fix: pass the host's `IDataProtectionProvider` to `TryRead` and `Write`, and protect a test-seeded `mmca_view_as` value with that provider and `ViewAsOverlayCookie.ProtectionPurpose`.

**Breaking (MMCA.Common.Grpc, MMCA.Common.Shared, gRPC):** `RpcException.ToResult()` and `ToResult<T>()` take the call's `CancellationToken` as a required first parameter; when the call ended with `StatusCode.Cancelled` and that token is cancelled they throw `OperationCanceledException` (inner exception: the `RpcException`) instead of returning a failure. `ResultGrpcExtensions.UnwrapOrThrow<T>()` is removed (no callers). `ServiceContractAttribute(string version)` and `ServiceContractAttribute.Version` are removed (never set or read). Fix: `ex.ToResult<T>(cancellationToken)` and delete any hand-written `when (ex.StatusCode == StatusCode.Cancelled && cancellationToken.IsCancellationRequested)` filter; replace `UnwrapOrThrow` with `TryGetValue` plus `throw new ResultFailureException(result.Errors)`; use the bare `[ServiceContract]`.

**Breaking (behavior, MMCA.Common.Grpc):** a gRPC transport fault without structured trailers decodes by status. Unauthenticated, PermissionDenied and Unimplemented (a rejected service or forwarded token, a refused edge policy, a contract mismatch) stay `ErrorType.Unexpected` (HTTP 500); every other status (peer down, deadline expired, an open circuit breaker reported as Internal, a connection reset and the rest) is now `ErrorType.Unavailable` (HTTP 503) instead of `Unexpected`. Errors decoded from the peer's own `error-{i}-*` trailers are unchanged. Such a fault carries a fixed message, never the transport detail (an exception chain naming internal hosts), because the edge writes the message into the Problem Details a page shows; the status stays in the code `Grpc.{StatusCode}`. `AddTypedGrpcClient` clients now put `HttpResilienceDefaults.GrpcCallDeadline` (5 s, below the 8 s attempt timeout) on every unary call that sets no deadline (a caller-set deadline wins), and their circuit breaker opens on gRPC status Unavailable, Internal, Unknown or DeadlineExceeded and on calls ended by their own deadline (it previously saw only refused connections). The service-token bearer validates with a 30 s clock skew (was the 5 min library default) and `Grpc:ServiceToken:LifetimeMinutes` must be 2 to 60 (was 1 to 60). Fix: tests that expected a 500 for a peer outage expect a 503; drop hand-rolled per-adapter deadline constants that equal the default.

**Breaking (MMCA.Common.Application, module system):** `ModuleLoader` no longer adds `modules.{name}.json` or `modules.{name}.{environment}.json` configuration sources before calling `IModule.Register`; a module reads the host's configuration only (such a file used to override Key Vault and environment variables). `ModuleLoader.DiscoverAndRegister` loses its `environmentName` parameter: `DiscoverAndRegister(IServiceCollection, IConfigurationBuilder, ApplicationSettings, ModulesSettings, IEnumerable<Assembly>)`. `ModuleLoader.ValidateRemoteDependencies(IServiceProvider)` is removed (it could never fire: an extracted host never discovers its peers). `MMCA.Common.Application` no longer references `Microsoft.Extensions.Configuration.Json`. `ModulesSettings` matches module names case-insensitively, as `ModuleLoader` already did. `AddModuleHost` no longer registers `IOptions<ModulesSettings>` (nothing resolved it). Fix: delete the environment-name argument (or switch to `AddModuleHost` plus `pipeline.Register(moduleHost.RegisterModules)`); move per-module JSON into the host's `appsettings*.json`; delete any `ValidateRemoteDependencies` call; a project that called `AddJsonFile` and got the package only through `MMCA.Common.Application` adds its own `Microsoft.Extensions.Configuration.Json` reference.

**Breaking (MMCA.Common.Infrastructure, messaging):** `MessageBus:PrefetchCount` and `MessageBus:ConcurrentMessageLimit` fail startup below 1 (`[Range(1, int.MaxValue)]`, validated on start) instead of being silently ignored; unset still keeps the transport default. `BrokerTransportPolicies.ResolvePrefetchCount` and `ResolveConcurrentMessageLimit` are removed. Fix: read `MessageBusSettings.PrefetchCount` / `ConcurrentMessageLimit` directly in a custom `IBrokerTransport`; remove zero or negative values from configuration.

**Breaking (MMCA.Common.UI):** `NavigationHistoryService` is removed with its `AddUIShared` registration and the `historyLength` / `historyBack` exports of `_content/MMCA.Common.UI/nav-interop.js` (nothing called it; the MAUI back gesture uses `MauiBackNavigationBridge`). The legacy constructors `ServerTokenStorageService(IHttpContextAccessor, CookieTokenReader, ISessionCookieSync, ITokenRefresher)` and `WasmTokenStorageService(ISessionCookieSync, ITokenRefresher)` are removed; DI needs a registered `TimeProvider`, which `AddUIShared` provides. `DeleteConfirmation.ShowAsync(string? entityName)` returns `Task<bool>` (cancel and Escape answer `false`, not `null`) and asks through `IAppDialogService`, which gains `ConfirmAsync(string title, string message, string confirmText, string cancelText, bool destructive, string confirmTestId)`. Fix: use `NavigationManager`; use the remaining token-storage constructor; a hand-written `IAppDialogService` adds the overload; a page test that substitutes `IAppDialogService` answers the delete prompt through the substitute (`destructive: true`, `"confirm-delete"`) instead of clicking a rendered dialog.

**Breaking (behavior, MMCA.Common.Aspire, MMCA.Common.Gateway, MMCA.Common.Testing, hosting):** gateway downstream health checks from `AddGatewayDownstreamHealthChecks` are tagged `optional` instead of `ready`: they still run on `/health` and still fail as Unhealthy (availability tests still alert), but one unreachable service no longer takes the gateway, and every healthy route, out of readiness. The `MmcaGatewayHardeningTestsBase` fact `Readiness_IncludesADownstreamCheckPerService` is renamed `Health_ReportsADownstreamCheckPerService_OutsideReadiness`. `AddCommonSerilog` removes the default `ConsoleLoggerProvider` (only it), so each log line reaches stdout once; a log query that matched the default provider's `info: Category[id]` format matches the Serilog format instead. The startup tripwire for the retired `DataProtection:SsmParameterPrefix` key is removed. Fix: none in code; re-point any console-log query at the Serilog line format.

## [1.325.0] - 2026-11-30

**Breaking (MMCA.Common.API, MMCA.Common.UI.Web, session cookies):** every host is claims-only toward the browser and the server is the only writer of the auth cookies. `SessionCookieSettings.ClaimsOnlyBrowserTokens`, `SessionCookieEndpoints.SessionCookieRequest`, the `POST /auth/session-cookie` route and the `mmcaAuthCookie.set` script function are removed; `DELETE /auth/session-cookie` answers 403 to a `Sec-Fetch-Site: cross-site` request. The access-token cookie is protected with ASP.NET Core DataProtection (purpose `SessionCookieEndpoints.AccessTokenCookieProtectionPurpose`); a value that does not unprotect reads as no access cookie, so a raw cookie already in a browser is re-issued through the refresh cookie rather than signing the user out. `CookieTokenReader(IHttpContextAccessor)` becomes `CookieTokenReader(IHttpContextAccessor, IDataProtectionProvider)`. A multi-replica UI host needs a shared key ring (`AddAzureDataProtection()` or the AWS/GCP equivalent). Fix: a test that writes `mmca_auth_access` must protect the value with the host's `IDataProtectionProvider` and that purpose.

**Breaking (MMCA.Common.API, MMCA.Common.Infrastructure, auth):** `OAuthControllerBase(IAuthenticationService, ICacheService, IConfiguration)` is removed and the remaining constructor takes a non-nullable `IDistributedLock`. An HS256 `JwtSettings.SecretForKey` must be Base64 that decodes to at least 32 bytes, checked at startup (`JwtSettings.DecodeHmacSigningKey`; it was a 32-character check). `NotificationHub(IOptions<PushNotificationSettings>, IChannelJoinAuthorizer?)` becomes `NotificationHub(IOptions<PushNotificationSettings>, ILogger<NotificationHub>, IChannelJoinAuthorizer?)`, and a channel join with no `IChannelJoinAuthorizer` registered is refused instead of allowed.

**Breaking (MMCA.Common.Application, MMCA.Common.Infrastructure, counters and caching):** `ICacheService.IncrementAsync` is removed. Counters use the new `ICounterStore` (`IncrementAsync(key, window)`, `GetAsync`, `ResetAsync`), registered by `AddCaching`: atomic on Redis (one Lua script shared with the fixed-window rate limiter, keys `{prefix}ctr:{key}`) and in memory otherwise, with a FIXED window (the first increment sets the expiry; it used to slide on every increment). `LoginProtectionService`, `EmailConfirmationTokenService`, `PasswordResetTokenService` and `SignInLinkTokenService` take `ICounterStore` as their second constructor parameter. `ICacheService.TryGetAsync<T>`, `GetFromSharedStoreAsync<T>` and `GetOrCreateAsync<T>` are abstract, so a hand-written `ICacheService` (typically a test double) must implement them. `AddCommonHybridCache()` throws unless a non-memory `IDistributedCache` is registered first (call `AddRedisCaching()` before it). Live counters restart once at deploy (they move from `hc:` entries to `ctr:` keys). With `RateLimiting:Distributed` on, the `auth-ip` partition is one shared Redis window per client IP across replicas, counting per instance only while Redis is faulted. Fix: replace `cache.IncrementAsync(key, ttl)` with `counterStore.IncrementAsync(key, window)` and add the three members to test doubles.

**Breaking (MMCA.Common.Application, MMCA.Common.Infrastructure, notifications):** `SendPushNotificationHandler` no longer fans out inside its request: it saves the `PushNotification` and schedules `DeliverPushNotificationPageInternalCommand`, which delivers recipients in pages (`Notifications:DeliveryPageSize`, default 500), each page in its own transaction, so the POST answers with Status `Pending` and the last page marks it `Sent`. `NullNotificationRecipientProvider` is removed: a host that calls `AddNotificationApplicationServices()` must register an `INotificationRecipientProvider` or fail at startup. `PushNotification.RecordNativePushOutcome` becomes `AddNativePushOutcome` (it adds per page). `AddNotificationInfrastructure()` becomes `AddNotificationInfrastructure(IConfiguration)` and registers `NotificationCleanupService`, which soft-deletes `UserNotification` and orphaned `PushNotification` rows older than `Notifications:RetentionDays` (90; `RetentionEnabled`, `CleanupIntervalHours`).

**Breaking (MMCA.Common.Application, account emails):** `ForgotPasswordHandlerBase`, `SendEmailConfirmationHandlerBase` and `SendSignInLinkHandlerBase` take an `IInternalCommandScheduler` after the email sender, and their `TCommand` must implement `IInternalCommand` (with `[InternalCommandName]`). Called from an endpoint they schedule themselves and answer at once; the lookup, token issue and send run when the internal-command processor executes the row, and a failed send retries. Throttled forgot-password and sign-in-link requests complete without mail; a throttled email confirmation retries.

**Breaking (MMCA.Common.Application, MMCA.Common.Infrastructure, navigation populators):** `AddApplication` registers `NullNavigationPopulator<>` for every entity (a closed registration still wins), so per-entity Null registrations can go. `DeclarativeNavigationPopulator<TEntity>` takes an `ILogger<DeclarativeNavigationPopulator<TEntity>>` third and logs a navigation it has no descriptor for. `NavigationPopulatorStartupValidator` fails startup when a navigation that is unsupported for its data source (cross-database, non-relational, or an unmapped target) has no populator that handles it (`INavigationPopulatorCoverage`).

**Breaking (MMCA.Common.Application, validation):** `RegisterRequestValidator` and `ChangePasswordRequestValidator` ship in Common and are registered by `AddApplication`; delete consumer copies of the same validators, or both run and every error is reported twice. Error codes are `Register.{Email|Password|FirstName|LastName}.*`, `ChangePassword.CurrentPassword.Required` and `ChangePassword.NewPassword.*`.

**Breaking (behavior, MMCA.Common.Infrastructure, in-process bus):** `InProcessEventBus.PublishAsync` with several events dispatches each event separately through the same loop the save interceptor uses: with the outbox on, the delivered rows are marked processed and the rest (and later events sharing a failed `OrderingKey`) are released to the processor; with it off, a failing event is logged at Error and the next one runs. A handler failure no longer throws to the publisher. The bus inserts its rows under the `Outbox:LeaseSeconds` lease, and its constructor takes an `ILogger<InProcessEventBus>` after `TimeProvider`.

**Breaking (behavior, MMCA.Common.Infrastructure, MMCA.Common.Testing.Architecture, internal commands):** `InternalCommandMessage` no longer serializes with `ReferenceHandler.IgnoreCycles`, so a command whose payload holds a reference cycle (typically an entity graph) makes `IInternalCommandScheduler.ScheduleAsync` throw `JsonException` inside the caller's transaction instead of queueing a command with the back-reference written as null. `EventConventionTestsBase.InternalCommands_ShouldNotHold_Entities` (rule `ArchitectureRules.InternalCommandPayloadsHoldNoEntities`) reports the usual cause. Fix: carry identifiers and reload in the handler. Existing rows still deserialize.

## [1.324.0] - 2026-11-30

**Breaking (MMCA.Common.Application, namespace move):** nine public types under `Services/` move into concern folders, and their namespaces follow the folders. `EntityQueryService<TEntity, TEntityDTO, TIdentifierType>` and `QueryFieldService` move from `MMCA.Common.Application.Services` to `MMCA.Common.Application.Services.Query`; `DomainEventDispatcher` and `EventUpcasterRegistry` from `MMCA.Common.Application.Services` to `MMCA.Common.Application.Services.Events`; `BestEffort` (with its internal `BestEffortLog` and `BestEffortMetrics`) from `MMCA.Common.Application.Services` to `MMCA.Common.Application.Services.Resilience`; `NavigationLoader` and `NullNavigationPopulator<TEntity>` from `MMCA.Common.Application.Services` to `MMCA.Common.Application.Services.Navigation`; `INavigationMetadataProvider` and `NavigationMetadataProvider` from `MMCA.Common.Application.Services.Query` to `MMCA.Common.Application.Services.Navigation`. No type is left directly in `MMCA.Common.Application.Services`. Members, behavior and DI registrations are unchanged, and `PublicAPI.Shipped.txt` carries the new namespaces in place.

**Breaking (MMCA.Common.Application, MMCA.Common.Infrastructure, MMCA.Common.API, tenancy):** the `Tenant` query filter fails closed. It is `IsAllTenantsScope || TenantId == CurrentTenantId`, so a scope that resolved no tenant reads no tenant-owned rows; it used to read every tenant's rows, while the write guard already refused an untenanted insert. `ITenantContext` gains `IsAllTenants` and `SetAllTenants()`, the explicit system scope for processors, seeders and sweeps: it is set-once, and `SetTenant` and `SetAllTenants` each throw `InvalidOperationException` once the other has been called on the scope. `TenantContext` implements both, `ApplicationDbContext.IsAllTenantsScope` exposes the flag the filter reads, and `DbContextFactory` wires it live beside the tenant id, so one compiled model still serves every scope. `TenancySettings.TrustTenantHeader` (`Tenancy:TrustTenantHeader`, default false) gates the `Header` strategy: `TenantResolutionMiddleware` ignores the header unless it is trusted, and startup validation fails when `Tenancy:ResolutionOrder` lists `Header` without it. `TenantResolutionStrategy.Host` (defined, never implemented) is removed, and a `Tenancy:ResolutionOrder` entry that names no defined strategy (`Host`, a typo) fails startup instead of being dropped by the configuration binder. With `Tenancy:RequireTenant` false an unscoped request still runs, and reaches only global data.

**Breaking (MMCA.Common.Application, MMCA.Common.Infrastructure, inbox and outbox schema):** the consumer-side inbox is keyed per handler. `InboxMessage` gains a required `Consumer` (non-Unicode, 256, database default `''`), and the unique index `IX_InboxMessages_MessageId` is replaced by the unique `IX_InboxMessages_MessageId_Consumer` on (`MessageId`, `Consumer`). A handler's consumer name is its `[InboxConsumerName]` value, else its full type name (`InboxConsumer.NameOf`), so a redelivery runs only the handlers that have not succeeded yet; a legacy row with an empty `Consumer` still means every handler ran. `IInboxStore` is `IsProcessedAsync(messageId, consumer, cancellationToken)` plus `RecordAsync(messageId, eventType, consumer, cancellationToken)`: `AlreadyProcessedAsync`, `MarkProcessedAsync`, `TryBeginAsync`, `CompleteAsync` and `Abandon` are removed from `IInboxStore` and `EfInboxStore`. Outbox dead letters are an explicit state: `OutboxMessage` gains `DeadLetteredOn` and `DeadLetterReason` (`retries_exhausted` or `type_unresolvable`; non-Unicode, 256), the processor stamps both when it abandons a row, and the claim, the ordering check, `IOutboxAdministration` (the dead-letter listing, the replay and the pending count) and the dead-letter retention sweep key on `DeadLetteredOn` instead of comparing `RetryCount` with `Outbox:MaxRetries`, so changing `MaxRetries` no longer revives or abandons existing rows. A replay clears both columns, and the retention window runs from `DeadLetteredOn`. `OutboxDeadLetter` gains the positional `DeadLetteredOn` and `DeadLetterReason`, and the `IX_OutboxMessages_Pending` and `IX_OutboxMessages_Ordering` indexes include `DeadLetteredOn` in place of `RetryCount`. `OutboxOrigin` takes `UserPermissions` as a positional constructor parameter (after `UserRoles`) in place of an init-only property. Every relational source that holds the outbox and inbox tables needs a migration, with a dead-letter backfill.

**Breaking (behavior, MMCA.Common.Infrastructure, MMCA.Common.Testing.Architecture, event serialization):** the outbox payload serializer (`OutboxMessage`) and the broker wire serializer (`BrokerWire`) use the System.Text.Json defaults instead of `ReferenceHandler.IgnoreCycles`, so an event payload with a reference cycle throws `JsonException` inside the save that raises it; it used to be written with the back-reference silently nulled. Rows written under the old options still read back. `EventConventionTestsBase` gains `IntegrationEvents_ShouldNotHold_Entities` (rule `ArchitectureRules.IntegrationEventPayloadsHoldNoEntities`), so every subclass now fails on an integration event whose wire shape holds an entity.

**Breaking (behavior, MMCA.Common.Application, MMCA.Common.Testing, query caching):** query caching is a host opt-in (ADR-026). `AddApplicationDecorators()` registers `CachingCommandDecorator` and `CachingQueryDecorator` only when the host has called `AddQueryCaching()`, before `AddMmcaApplicationPipeline(...)` or inside its callback; after the pipeline seals, `AddQueryCaching()` throws. Without it `IQueryCacheable` and `ICacheInvalidating` are inert: no query result is cached and a write makes no `ICacheService` call. Opted in, the ADR-014 order is unchanged. `DecoratorPipelineOrderTestsBase` gains `protected virtual bool UsesQueryCaching` (default false), and expects the caching pair only when it returns true.

**Breaking (MMCA.Common.Application, MMCA.Common.API, querying):** `IReadRepository<TEntity, TIdentifierType>` gains `QueryFor(ISpecification<TEntity, TIdentifierType>)`, the queryable a specification scopes: its criteria, soft-delete scope, includes and tracking, without its ordering or `Skip`/`Take`. `EntityQueryService` starts the list read, and a by-id read that carries a specification, from it. On the list read the request's sort and paging win, a specification's ordering is the default when the request sends no sort, the specification's own `Skip`/`Take` does not page the read, and `TotalCount` counts the filtered set. `QueryFilterService.RegisterStrategy` and its process-wide mutable registry are removed; the built-in strategies are a frozen map. `PagingMath.Clamp` returns a `PageWindow` (`PageNumber`, `PageSize`, `Skip`, `Take`) in place of the `(int Skip, int Take)` tuple. An `IN` filter with any item that does not parse is a validation error with code `Filter.Value.Invalid` (the code `BETWEEN` already returns) instead of silently narrowing the result. A request with more than `QueryFilterService.MaxFilters` (50) filters answers 400 with `Filter.TooMany` (translated in `ErrorResources.resx` and `ErrorResources.es.resx`) instead of `QueryFilterModelBinder` silently dropping the surplus, which widened the result; `QueryFilterModelBinder.MaxFilters` equals `QueryFilterService.MaxFilters`.

**Breaking (MMCA.Common.Application, MMCA.Common.UI, validation):** `ToErrors` replaces a FluentValidation default error code (the validator class name, any code ending in `Validator`, which a rule that sets no code of its own carries) with `{PropertyPath}.{Rule}`: `NotEmptyValidator` and `NotNullValidator` become `{PropertyPath}.Required`, `MaximumLengthValidator` `.MaxLength`, `MinimumLengthValidator` `.MinLength`, `PredicateValidator` and `AsyncPredicateValidator` `.Invalid`, `RegularExpressionValidator` `.Format`, and so on (a rule with no property answers under the rule word alone). A code a rule sets explicitly passes through unchanged. `RequiredStringRules<T>`, `EmailRules<T>`, `AbsoluteUrlRules<T>`, `StrongPasswordRules<T>`, `UsCityRules<T>`, `UsStateRules<T>` and `UsZipCodeRules<T>` take an optional trailing `codePrefix`, under which each rule answers as `{codePrefix}.Required`, `.MinLength`, `.MaxLength`, `.Invalid`, `.Unknown`, `.Uppercase`, `.Lowercase`, `.Digit` or `.SpecialCharacter` (each class documents its set); the constructors without it are gone (a binary break, source compatible), and passing both `errorCode` and `codePrefix` throws `ArgumentException`. `EmailRules<T>` and `OptionalEmailAttribute` (MMCA.Common.UI) check the format through `EmailInvariants.EnsureEmailIsValid`, the check the `Email` value object's factory runs, so they are stricter than FluentValidation's `EmailAddress()` (`a@b` is rejected), and with no code supplied a malformed address fails under `Email.InvalidFormat`. `PasswordRules<T>` (the weaker required, 8 to 128 rule set) and `UsAddressValidator` are removed, so the framework scan no longer registers `UsAddressValidator` as an `IValidator<Address>`; `UsCityRules<T>`, `UsStateRules<T>` and `UsZipCodeRules<T>` stay.

**Breaking (MMCA.Common.Application, MMCA.Common.Infrastructure, removals):** `IRequiresMfa` and the step-up branch of `AuthorizationGate` are removed (no adopter); the `mfa` claim and `HasMultiFactor()` stay for the API and UI. `CosmosIntIdValueGenerator` is removed, and a Cosmos DB entity marked `[IdValueGenerated]` now fails at model build with an `InvalidOperationException` naming the entity: Cosmos DB generates no keys and a client-side counter cannot be unique across instances, so a Cosmos entity assigns its own id.

**Breaking (package dependencies, MMCA.Common.Application, MMCA.Common.UI):** Scrutor leaves the package graph. Assembly scanning and decoration (the module scans, the CQRS decorator pipeline and the profiling pair, the entity configuration scan, the `ICurrentUserService`, `IPermissionRegistry`, `IFeatureDefinitionProvider` and UI localizer decorations, and the `AddUIModule` scan) run on the framework's own internal helpers, held identical to the Scrutor registrations by a differential test and per-runtime golden registration graphs. A consumer that calls Scrutor's `Scan` or `Decorate` itself through the transitive reference adds its own Scrutor `PackageReference`.

Namespace map (apply it with the mechanical fix for a namespace move at the top of this file):

| Type | Old namespace | New namespace |
|---|---|---|
| `EntityQueryService<TEntity, TEntityDTO, TIdentifierType>` | `MMCA.Common.Application.Services` | `MMCA.Common.Application.Services.Query` |
| `QueryFieldService` | `MMCA.Common.Application.Services` | `MMCA.Common.Application.Services.Query` |
| `DomainEventDispatcher` | `MMCA.Common.Application.Services` | `MMCA.Common.Application.Services.Events` |
| `EventUpcasterRegistry` | `MMCA.Common.Application.Services` | `MMCA.Common.Application.Services.Events` |
| `BestEffort` (and the internal `BestEffortLog`, `BestEffortMetrics`) | `MMCA.Common.Application.Services` | `MMCA.Common.Application.Services.Resilience` |
| `NavigationLoader` | `MMCA.Common.Application.Services` | `MMCA.Common.Application.Services.Navigation` |
| `NullNavigationPopulator<TEntity>` | `MMCA.Common.Application.Services` | `MMCA.Common.Application.Services.Navigation` |
| `INavigationMetadataProvider` | `MMCA.Common.Application.Services.Query` | `MMCA.Common.Application.Services.Navigation` |
| `NavigationMetadataProvider` | `MMCA.Common.Application.Services.Query` | `MMCA.Common.Application.Services.Navigation` |

| Old `using` | Successor `using` lines |
|---|---|
| `using MMCA.Common.Application.Services;` | `using MMCA.Common.Application.Services.Query;`, `using MMCA.Common.Application.Services.Events;`, `using MMCA.Common.Application.Services.Resilience;`, `using MMCA.Common.Application.Services.Navigation;` (the old line no longer imports any type; delete it) |
| `using MMCA.Common.Application.Services.Query;` in a file that names `INavigationMetadataProvider` or `NavigationMetadataProvider` | keep it and add `using MMCA.Common.Application.Services.Navigation;` |

| Old | New |
|---|---|
| a background service, seeder, sweep or operator flow that reads tenant-owned rows with no tenant resolved | call `tenantContext.SetAllTenants()` on that scope before its first read (a fresh scope: it throws after `SetTenant`); inserts still set `TenantId` on each row |
| an `ITenantContext` implementation (a test fake) | add `bool IsAllTenants { get; }` and `void SetAllTenants()` |
| `Tenancy:ResolutionOrder` listing `Header` | also set `Tenancy:TrustTenantHeader` to `true`, only when every request reaches the host through a gateway or a server-side client that sets the header itself; otherwise remove `Header` and resolve the tenant from the signed claim |
| `Tenancy:ResolutionOrder` listing `Host`, or `TenantResolutionStrategy.Host` in code | delete it (it never resolved a tenant) |
| `inboxStore.AlreadyProcessedAsync(id, ct)` / `inboxStore.TryBeginAsync(id, eventType, ct)` | `inboxStore.IsProcessedAsync(id, InboxConsumer.NameOf(handler.GetType()), ct)` |
| `inboxStore.MarkProcessedAsync(id, eventType, ct)` / `inboxStore.CompleteAsync(id, eventType, ct)` | `inboxStore.RecordAsync(id, eventType, InboxConsumer.NameOf(handler.GetType()), ct)` |
| `inboxStore.Abandon(id)` | delete it; a handler that fails is simply not recorded |
| `new InboxMessage { ... }` | also set the required `Consumer` |
| renaming or moving an integration event handler class | first add `[InboxConsumerName("<its current full type name>")]`, or accept that a message redelivered across the rename runs that handler once more |
| `new OutboxOrigin(userId, roles, tenantId, correlationId) { UserPermissions = permissions }` | `new OutboxOrigin(userId, roles, permissions, tenantId, correlationId)` |
| `new OutboxDeadLetter(...)` or a seven-element deconstruction of it | add `DeadLetteredOn` and `DeadLetterReason` (nine elements) |
| code or SQL that treats `RetryCount >= Outbox:MaxRetries` as dead-lettered | `DeadLetteredOn IS NOT NULL` (and `ProcessedOn IS NULL`) |
| an integration event that holds an entity, or a payload with a reference cycle | carry scalar ids or a DTO; a cycle now throws `JsonException` at save |
| a host that relies on query caching (`IQueryCacheable` results served from the cache, `ICacheInvalidating` commands evicting) | call `services.AddQueryCaching()` before `AddMmcaApplicationPipeline(...)`, or `pipeline.Register(s => s.AddQueryCaching())` inside its callback |
| a `DecoratorPipelineOrderTestsBase` subclass in a host that calls `AddQueryCaching()` | `protected override bool UsesQueryCaching => true;` |
| a custom `IReadRepository<TEntity, TIdentifierType>` implementation (an in-memory test repository, a hand-written decorator), or a mock of it that a list or by-id read reaches | implement or set up `QueryFor(specification)`: apply the criteria, soft-delete scope, includes and tracking, never the ordering or `Skip`/`Take` |
| a list endpoint or test that passes a specification with `OrderBy` and no sort, and expects the previous order | the specification's ordering now applies when the request sends no sort; update the expectation, or send an explicit sort |
| `QueryFilterService.RegisterStrategy(type, strategy)` | delete it; no replacement (the built-in and identifier strategies are the supported set) |
| `var (skip, take) = PagingMath.Clamp(page, size, max);` | `var window = PagingMath.Clamp(page, size, max);` then `window.Skip` and `window.Take`; `window.PageNumber` and `window.PageSize` are the clamped page and size for pagination metadata |
| a client or test that expects an `IN` filter with an unparseable item to narrow, or more than 50 filters to succeed | expect 400 with `Filter.Value.Invalid` or `Filter.TooMany` |
| a client, page or test that switches on a FluentValidation default code (`NotEmptyValidator`, `MaximumLengthValidator`, `PredicateValidator`, ...) | switch on `{PropertyPath}.{Rule}` (`Email.Required`, `Name.MaxLength`, `{PropertyPath}.Invalid`), or set an explicit code on the rule |
| a read of `ValidationFailure.ErrorCode` outside `ToErrors` | map the failures with `ToErrors(source)` and read `Error.Code` |
| a field whose rules must answer under distinct codes | pass `codePrefix:` to the rule class instead of `errorCode:` (never both) |
| `PasswordRules<T>` | `StrongPasswordRules<T>` |
| `UsAddressValidator`, or a resolved `IValidator<Address>` relied on for its US rules | an app validator that includes `AddressValidator` and composes `RequiredStringRules<T>` for the city (`UsCityRules<T>` was removed in 1.330.0), `UsStateRules<T>` and `UsZipCodeRules<T>` (each with an optional `codePrefix`) under the app's own US-country condition |
| a test that expects `EmailRules<T>` or `OptionalEmailAttribute` to accept a loose address such as `a@b`, or the old default email code | the `Email` value object's rule applies; the default format code is `Email.InvalidFormat` |
| `IRequiresMfa` on a command or query | delete the marker; where a step-up is required, check `User.HasMultiFactor()` in the API or UI |
| `CosmosIntIdValueGenerator`, or `[IdValueGenerated]` on a Cosmos DB entity | remove the attribute and assign the id in the entity's factory (a Guid key is the usual choice) |
| a call to Scrutor's `Scan` or `Decorate` | add `<PackageReference Include="Scrutor" />` (and its `PackageVersion` under Central Package Management) |
| a test or tool that builds a context from a hand-assembled service provider and expects an optional table (refresh sessions, permission grants, view-as grants, passkeys, feature-flag overrides, machine clients, webhook subscriptions, scheduled jobs, the audit trail) | register it through the feature's call (`AddInfrastructure`, `AddStoredPermissionGrants`, ...) or build it with `DesignTimeDbContextHelper` and the matching `Enable*` option; its settings alone no longer map the table |

The migration, once per relational source (every relational context maps `OutboxMessages` and `InboxMessages` unconditionally): scaffold it with `dotnet ef migrations add` against this version. It adds `InboxMessages.Consumer` (non-Unicode 256, not null, default `''`), drops the unique `IX_InboxMessages_MessageId` and creates the unique `IX_InboxMessages_MessageId_Consumer` on (`MessageId`, `Consumer`), adds `OutboxMessages.DeadLetteredOn` (nullable `DateTime`) and `OutboxMessages.DeadLetterReason` (nullable, non-Unicode 256), and rebuilds `IX_OutboxMessages_Pending` (included columns `DeadLetteredOn`, `LockedUntil`) and `IX_OutboxMessages_Ordering` (included column `DeadLetteredOn`). The old `MessageId` index cannot stay as an expand step, since it would reject a second handler's row for the same message, so it is dropped in the same migration. Existing inbox rows get `Consumer = ''`, which reads as "every handler ran", so no recorded message runs again. Then add the dead-letter backfill to the same migration's `Up` with `migrationBuilder.Sql(...)`, after the columns exist, with the host's `Outbox:MaxRetries` in place of `5` (the default). Without it, rows the old rule treated as dead letters (`RetryCount >= MaxRetries`) are claimed again and appear in no dead-letter listing:

```sql
-- SQL Server
UPDATE [dbo].[OutboxMessages]
SET [DeadLetteredOn] = COALESCE([LockedUntil], [OccurredOn]),
    [DeadLetterReason] = 'retries_exhausted'
WHERE [ProcessedOn] IS NULL AND [RetryCount] >= 5;
```

```sql
-- PostgreSQL
UPDATE "dbo"."OutboxMessages"
SET "DeadLetteredOn" = COALESCE("LockedUntil", "OccurredOn"),
    "DeadLetterReason" = 'retries_exhausted'
WHERE "ProcessedOn" IS NULL AND "RetryCount" >= 5;
```

On SQLite, which has no schemas, the table is `"OutboxMessages"`.

The mechanical fix: run the namespace fix above, then build the consumer. Every removed member, changed signature and new interface member is a compile error at its site; pick each replacement from the table. Add and apply the migration with its backfill per relational source. Then review behavior a compile cannot show: set `Tenancy:TrustTenantHeader` where the header is honoured and call `SetAllTenants()` in system scopes that read tenant-owned rows; call `AddQueryCaching()` in a host that relies on query caching and set `UsesQueryCaching` to match; update tests and clients that assert FluentValidation default codes, the old email format, an `IN` filter that narrowed, more than 50 filters, or a list order that ignored the specification's `OrderBy`. Finally add `CqrsContractTestsBase` and `ValidationErrorCodeTestsBase` subclasses (MMCA.Common.Testing.Architecture) beside the other governance tests; the existing `EventConventionTestsBase` subclass gains `IntegrationEvents_ShouldNotHold_Entities` without a change.

## [1.323.0] - 2026-11-29

**Breaking (MMCA.Common.Shared, error taxonomy):** `ErrorType.Failure` ("general/unclassified", HTTP 400) and its factory `Error.Failure(...)` are removed, and `ErrorType.Unavailable` with `Error.Unavailable(code, message, source, target)` is added: a dependency failed or did not answer in time, the request was fine, and retrying later can succeed. It answers HTTP 503 (`ErrorHttpMapping`), gRPC `StatusCode.Unavailable` (`ResultGrpcExtensions`, both directions), and ranks 65 in `ErrorTypeSeverity` (below `Unexpected` 70, above `Unauthorized` 60), so a `[Validation, Unavailable]` failure answers 503. There is no unclassified bucket any more: `Validation`, `Invariant` or `UnprocessableEntity` when the caller can fix the request, `Unavailable` when retrying later can succeed, `Unexpected` when neither holds. The member values are pinned explicitly (`Unexpected = 8`, `TooManyRequests = 9`, `Unavailable = 10`; 7 is retired), so no existing in-process or persisted value moves; the HTTP and gRPC wire forms carry the member name. `Error.RetryAfter` on an `Unavailable` error is answered as the `Retry-After` header of the 503 (`ApiControllerBase.HandleFailure`), as it already was for a 429. `ProblemDetailsResultReader.FromHttpStatusCode` reads 503 as `Unavailable` and any other unmapped 4xx as `Validation` (was `Failure`); the reverse mapping is now lossy only between `Validation` and `Invariant`. The gRPC trailer decoder rebuilds an unknown `error-{i}-type` as `Unexpected` (was `Failure`). `OfflineWriteQueue` treats an `Unavailable` send failure as transient, so a queued write is kept and retried through an outage. `ArchitectureRules.ErrorCatalog` recognizes the `Unavailable` factory in place of `Failure`. `HttpResultExecutor` transport and timeout errors and the trailer-less gRPC transport error stay `Unexpected`.

**Breaking (behavior, framework error types and status codes):** every framework site that returned `Error.Failure` now names its meaning. To `Unavailable` (was 400, now 503): `Request.TimedOut` from `TimeoutQueryDecorator` and `TimeoutCommandDecorator`; `FileStorage.UploadFailed` and `FileStorage.DeleteFailed` from the Azure Blob, Google Cloud Storage and S3 storage adapters; `PushDevice.UpsertFailed` and `PushDevice.DeleteFailed` from the FCM, SNS and Azure Notification Hubs registrars; `Webhooks.DeliveryFailed` for a failed remote delivery (`DeliverWebhookInternalCommandHandler`); `InternalCommands.ReceiverCoolingDown` (`InternalCommandLaneProcessor`). To `Unexpected` (was 400, now 500): `FileStorage.NotConfigured` (`NullFileStorageService`); `Webhooks.SecretUnreadable` (`DataProtectionWebhookSecretProtector`, `WebhookSignature`, and the delivery handler); the two-factor secret unprotect failure (`DataProtectionTwoFactorSecretProtector`); `Webhooks.DeliveryFailed` while webhooks are disabled in the host; `InternalCommands.NotSerializable` (`InternalCommandScheduler`); `ViewAs.NotConfigured` (`ViewAsService`); `OfflineWrites.Unavailable` (`OfflineWriteQueue`); and the load-failure fixtures of `RoleAdminListPageTestsBase` and `DetailPageLoadStateTestsBase` (MMCA.Common.Testing.UI). To `Validation` (still 400): `Auth.ExternalLoginNotSupported` (`IAuthenticationService`), the passkeys-not-supported error (`PasskeyErrors`) and `SignInLinkErrors.NotSupported`. To `TooManyRequests` (was 400, now 429): `OfflineWrites.QueueFull`. A dependency outage now reaches 5xx alerting instead of reading as a client error.

**Breaking (MMCA.Common.Shared, Result):** the unused railway helpers are removed: `ResultExtensions` (the `BindAsync`, `MapAsync`, `MatchAsync` and `TapAsync` extensions over `Task<Result<T>>`), `Result<T>.Ensure`, `Result<T>.Tap`, `Result<T>.MatchAsync` and `Result.OnFailure`. `Match`, `Map`, `Bind`, `BindAsync`, `Combine`, `TryGetValue` and the implicit conversions stay. The `Result()` constructor and `Result.AddErrors` are now `private protected`: a `Result` is built only through its factories and `Result<T>`, and cannot be subclassed outside MMCA.Common.Shared.

**Breaking (MMCA.Common.Shared, MMCA.Common.API, domain exceptions):** `DomainException` and `DomainInvariantViolationException` (the whole `MMCA.Common.Shared.Exceptions` namespace) and `DomainExceptionHandler` (MMCA.Common.API) are removed, since nothing threw them. `AddCommonExceptionHandlers()` registers four handlers: `OperationCanceledExceptionHandler`, `DbUpdateExceptionHandler`, `ValidationExceptionHandler` and `GlobalExceptionHandler`.

**Breaking (MMCA.Common.Shared, MMCA.Common.Infrastructure, MMCA.Common.API, unused value objects):** `DateRange` and `DateTimeRange` (the whole `MMCA.Common.Shared.ValueObjects.Time` namespace), `PhoneNumber` and `PhoneNumberInvariants` (`MMCA.Common.Shared.ValueObjects.Contact`), `PhoneNumberValueConverter` and `NullablePhoneNumberValueConverter` (`MMCA.Common.Infrastructure.Persistence.Conversions`), and the error translations only they emitted (`PhoneNumber.Empty`, `PhoneNumber.InvalidLength`, `PhoneNumber.InvalidFormat`, `DateRange.Invalid`, `DateTimeRange.Invalid`, in `ErrorResources.resx` and `ErrorResources.es.resx`) are removed. A consumer that emits one of those codes itself supplies its own translation.

**Breaking (MMCA.Common.Domain):** `PiiRedactor.Redact` and `PiiRedactor.RedactToString` are removed (no caller); `PiiRedactor` keeps `HasPii(Type)` and `RedactedToken`, which the audit trail uses, and still records `RedactedToken` for `[Pii]` and `[Sensitive]` properties.

| Old | New |
|---|---|
| `Error.Failure(code, message, ...)` where the caller can fix the request (bad input, a flow this host does not offer) | `Error.Validation(code, message, ...)` (or `Invariant` / `UnprocessableEntity` when that is the meaning); still 400 |
| `Error.Failure(...)` for a dependency that failed or did not answer in time (storage, push, a remote API, a timeout, a circuit breaker) | `Error.Unavailable(...)`, 503; add `with { RetryAfter = ... }` when the wait is known |
| `Error.Failure(...)` for host misconfiguration, an unreachable branch or corrupt state | `Error.Unexpected(...)`, 500 |
| `Error.Failure(...)` for a refusal that passes with time (a queue or quota that is full) | `Error.TooManyRequests(...)`, 429 |
| `ErrorType.Failure` in a `switch`, a pattern or `HasErrorType(...)` | the type the producer now returns; `ErrorType.Unavailable` for a retry-later outage |
| a stored or in-process `(ErrorType)7` | no member; values 0 to 6 and 8 to 9 are unchanged and 10 is `Unavailable` |
| `result.Ensure(predicate, error)` | `if (!result.TryGetValue(out var value)) return Result.Failure<T>(result.Errors);` then `if (!predicate(value)) return error;` |
| `result.Tap(action)` | `if (result.TryGetValue(out var value)) action(value);` |
| `result.MatchAsync(onSuccess, onFailure)` | `result.TryGetValue(out var value) ? await onSuccess(value) : await onFailure(result.Errors)` |
| `result.OnFailure(action)` | `if (result.IsFailure) action(result.Errors);` |
| `task.BindAsync(...)`, `task.MapAsync(...)`, `task.MatchAsync(...)`, `task.TapAsync(...)` (`ResultExtensions`) | `var result = await task;` then the early-return forms above (`result.BindAsync`, `result.Map` and `result.Bind` on the awaited result stay) |
| a class deriving from `Result`, or a call to `AddErrors` | build results through `Result.Success`, `Result.Failure`, `Result.Combine` or the implicit conversions |
| `throw new DomainException(...)` / `throw new DomainInvariantViolationException(...)` | return a `Result` failure (`Error.Invariant(...)` for a broken business rule) |
| `catch (DomainException)`, `services.AddExceptionHandler<DomainExceptionHandler>()` | delete it; `AddCommonExceptionHandlers()` no longer registers a Domain step |
| `using MMCA.Common.Shared.Exceptions;` | delete it |
| `DateRange`, `DateTimeRange` (`using MMCA.Common.Shared.ValueObjects.Time;`) | an app-owned value object, or two `DateOnly` / `DateTime` properties checked with `CommonInvariants.EnsureEndIsNotBeforeStart` |
| `PhoneNumber`, `PhoneNumberInvariants`, `PhoneNumberValueConverter`, `NullablePhoneNumberValueConverter` | an app-owned value object and converter, or a `string` property |
| a code `PhoneNumber.*`, `DateRange.Invalid` or `DateTimeRange.Invalid` emitted by app code | add the translation to the app's own error resources |
| `PiiRedactor.Redact(value)`, `PiiRedactor.RedactToString(value)` | log scalar identifiers rather than whole entities; `PiiRedactor.HasPii(type)` still answers whether a type carries `[Pii]` |

The mechanical fix: build the consumer; every `Error.Failure`, `ErrorType.Failure`, removed combinator and removed type is a compile error at its site. Pick each replacement from the table by what the error means, never by keeping the old 400. Then update the tests whose fixtures used `Error.Failure` (an arbitrary failure in a test becomes `Error.Validation`) and any test that asserted a 400 for a dependency outage (it now answers 503 or 500). Add an `AuditedSecretConventionTestsBase` subclass (MMCA.Common.Testing.Architecture) beside the other governance tests, and mark any audited secret it names with `[Sensitive]`.

## [1.318.0] - 2026-11-24

**Breaking (MMCA.Common.Testing.Architecture):** the package no longer depends on NetArchTest.eNhancedEdition (or Mono.Cecil). Its rules run on an own engine over System.Reflection.Metadata with the same verdicts, and the NetArchTest type leaves the public API: `ArchitectureAssert.NoViolations(NetArchTest.Rules.TestResult, string)` is replaced by `ArchitectureAssert.NoViolations(ArchitectureRuleResult, string)`. A consumer that only subclasses the `*TestsBase` classes (ADC, Store, Helpdesk) deletes `global using NetArchTest.Rules;` and its NetArchTest PackageReference, and changes nothing else. A consumer that wrote its own NetArchTest rules either keeps its own NetArchTest reference or moves them to the new entry point: `Types.InAssembly(a)` becomes `ArchitectureTypes.InAssembly(a)`, `.GetResult()` is dropped (the condition returns the `ArchitectureRuleResult` directly), and `FailingTypes` becomes `FailingTypeNames` (nested types spelled `Outer+Inner`). The engine covers `That`, `HaveName`, `HaveNameEndingWith`, `HaveAttribute`, `DoNotHaveDependencyOnAny`, `Should` / `ShouldNot` with `HaveDependencyOnAny` / `HaveDependencyOnAll`, and `GetTypeNames`.

**Breaking (MMCA.Common.Azure):** native push talks to Azure Notification Hubs through an own REST client instead of the Microsoft.Azure.NotificationHubs SDK (no release since February 2024). The HTTP traffic is the SDK's, request for request, including its retry policy. `AzureNotificationHubDeviceRegistrar` and `AzureNotificationHubNativePushSender` become internal and `INotificationHubClient` is no longer registered: a host that resolved or constructed either type directly calls `AddAzureNotificationHubsPush(configuration)` and resolves `IPushDeviceRegistrar` / `INativePushSender` instead. The `NativePush` configuration (`Enabled`, `ConnectionString`, `HubName`) is unchanged. A malformed connection string still fails on first use, now as a `FormatException`.

**Breaking (MMCA.Common.Aws, configuration):** `AddAwsDataProtection()` persists the DataProtection key ring to one S3 object instead of Systems Manager Parameter Store, and the Amazon.AspNetCore.DataProtection.SSM dependency is gone. The gate key `DataProtection:SsmParameterPrefix` is replaced by `DataProtection:S3ObjectUri` (`s3://bucket/path/keys.xml`); `DataProtection:KmsKeyId` now selects SSE-KMS for that object (without it the bucket's default encryption applies), and `DataProtection:ApplicationName` is unchanged. Writes are conditional (`If-None-Match` / `If-Match`), so concurrent replicas never lose a key. The identity needs `s3:GetObject` and `s3:PutObject` on the object and `s3:ListBucket` on the bucket (without it a missing object reads as 403 and the first start fails), plus `kms:GenerateDataKey` and `kms:Decrypt` when a key is set. With no `IAmazonS3` registered the default client uses the SDK default region and credential chain. Keys already in Parameter Store are not read: a deployment that used the old key moves to the new one by letting the ring regenerate (users sign in again once) or by copying the XML elements into the object before the switch. A host that still sets `DataProtection:SsmParameterPrefix` now fails startup, naming the new key.

## [1.317.0] - 2026-11-24

**Breaking (MMCA.Common.AI, startup behavior):** `Ai:RequireGuardrail` (default `true`) is now satisfied only by a prompt-injection defense: an `IChatGuardrail` or `IChatRequestRedactor` registration whose implementation type implements the new marker interface `IPromptInjectionGuardrail` (`MMCA.Common.AI.Guardrails`). `ContentPolicyGuardrail` implements it; `PiiRedactionGuardrail` does not, because it strips contact details and lets injected instructions through. An enabled host whose only guardrail is `AddPiiRedactionGuardrail()` (or any unmarked guardrail or redactor) now throws `InvalidOperationException` from `AddMmcaChatClient`. Fix, one of: call `services.AddContentPolicyGuardrail(configuration)` before `AddMmcaChatClient` (keep `AddPiiRedactionGuardrail()` beside it if the host wants both); or implement `IPromptInjectionGuardrail` on the host's own injection defense and register it by implementation type, instance, or a factory typed as the implementation (a keyed registration, or a factory typed only as the interface, is not recognized); or set `Ai:RequireGuardrail` to `false` deliberately.

**Breaking (MMCA.Common.AI.Testing):** `GoldenReplayCase` gains a required fourth positional parameter, `PromptContractHash`: the `PromptContract.Hash` the case's recording was made against. `GoldenReplayTestsBase` gains the abstract `CurrentContract` (the `PromptContract` the code under test sends) and the fact `EveryGoldenCase_WasRecordedAgainstTheCurrentContract`, which fails, naming every case, when a case's recorded hash is not `CurrentContract.Hash`, and asks for a re-recording. Fix: in each subclass add `protected override PromptContract CurrentContract => <the contract the service sends>;`, and pass the hash as the fourth argument of every case, as a string literal (`new("id", "what it pins", "Evaluation/Golden/case.json", "5c7c...")`). The value is the one `PromptContractPinTestsBase`'s pin file already records for `<Name>@<Version>`. Do not pass `CurrentContract.Hash` itself: a computed hash always matches and the gate passes vacuously. If the gate fails after upgrading, the recordings predate the current prompt: re-record them, then update the literal.

## [1.316.0] - 2026-11-24

**Breaking (MMCA.Common.Infrastructure, MMCA.Common.Azure, MMCA.Common.Aws, broker messaging):** MassTransit is gone (ADR-118, Amendment 2026-11-23). The four broker transports (RabbitMQ and PostgreSQL built in, Azure Service Bus in MMCA.Common.Azure, Amazon SQS/SNS in MMCA.Common.Aws) are framework code over the vendor SDKs behind the unchanged `IMessageBus` and `IEventBus`, and one framework receive pipeline owns origin restore, the inbox, in-process retry, second-level redelivery and the dead-letter decision for all of them. `AddBrokerMessaging(configuration, configureConsumers)` takes an `Action<IBrokerConsumerBuilder>` (`MMCA.Common.Infrastructure.Messaging.Broker`) instead of an `Action<IBusRegistrationConfigurator>`: a consumer host swaps the lambda's parameter type where it names one and drops `using MassTransit;`. `RegisterIntegrationEventConsumer<TEvent>()`, `RegisterUpcastedIntegrationEventConsumer<TEvent>()` and `RegisterOutputCacheEvictionConsumer()` lose their `registerFaultConsumer` and `configureEndpoint` parameters: a host has exactly one queue, named by `MessageBus:QueueName` (else derived from the host's application name), with no per-consumer endpoint. `FaultIntegrationEventConsumer<TEvent>` is removed: a message that exhausts its retries and redeliveries is dead-lettered by the pipeline, which logs one Error and adds `broker.fault.count` (tags `event_type`, `queue`). `MessageBusSettings` loses `EndpointPrefix`, `PreserveDefaultEndpointNames` and `EnableDelayedRedelivery` and gains `QueueName` (at most 50 characters) and `ProvisionTopology` (default true; false means infrastructure as code creates every entity). `IBrokerTransport` replaces `Configure(IBusRegistrationConfigurator, BrokerTransportContext)` with `Register(IServiceCollection, BrokerTransportContext)` and adds `MaxRedeliveryDelay`; `BrokerTransportContext` takes and exposes the `BrokerTopology`. `BrokerTransportPolicies` drops `ApplyReceivePolicies`, `ApplyMessageRetry`, `ApplyBackpressure` and `BuildRedeliveryIntervals(settings, defaultIntervalsSeconds)` for `RetryDelay`, `ResolvePrefetchCount`, `ResolveConcurrentMessageLimit` and `BuildRedeliveryIntervals(settings, maxRedeliveryDelay)`. `BrokerMessageBus` takes an `IBrokerPublisher` and the `BrokerTopology` instead of an `IPublishEndpoint`, and `IntegrationEventConsumer<TEvent>` and `UpcastingIntegrationEventConsumer<TEvent>` expose `ConsumeAsync(integrationEvent, headers, cancellationToken)` instead of `Consume(ConsumeContext<TEvent>)`.

**Breaking (broker entity names and topology, every transport):** entity names now come from `BrokerNaming`, not from MassTransit. The event name is the `[EventName]` declared name, else the CLR full name, in lower kebab case (runs outside `[a-z0-9]` and a lower-to-upper boundary become one `-`). A topic is `{kebab(ns)}-{event name}`, where `ns` is `Application:Namespace`, which a broker host must configure (see the application namespace entry below). The host queue is `MessageBus:QueueName`, else the kebab-case application name with a trailing `-service` removed (`MMCA.ADC.Engagement.Service` gives `mmca-adc-engagement`). A name longer than a broker's limit is cut to `name[..(max - 9)]`, trailing `-` trimmed, plus `-` and the first 8 hex digits of its SHA-256 (`BrokerNaming.Fit`). Existing MassTransit queues, exchanges, topics, subscriptions, `_error` queues and transport tables are not reused and nothing reads them after the upgrade: a deployment either drains them before the cutover, or, after the new revision is live, publishes the overlap again with `IOutboxAdministration.RepublishProcessedAsync(fromUtc, toUtc)` (the inbox absorbs the duplicates), inspects the old error queues and then deletes the old entities. Per transport:
- **Azure Service Bus:** one topic per event (`Fit(topic, 260)`); per consumed topic one subscription named after the queue (`Fit(queue, 50)`) with the default match-all rule, forwarding (`ForwardTo`) to the host queue (`Fit(queue, 260)`); redelivery is a scheduled message on the host queue; a dead letter goes to the queue's native dead-letter sub-queue with its reason and detail. A queue the transport creates has duplicate detection OFF, because a scheduled redelivery reuses the message id, so a pre-provisioned queue must not enable it either. With `ProvisionTopology` true the identity needs Manage rights on the namespace (Azure Service Bus Data Owner).
- **RabbitMQ:** one durable fanout exchange per event, the durable host queue bound to each consumed exchange, an error queue `{queue}-error` (was MassTransit's `_error`), and one delay queue per redelivery interval, `{queue}-delay-{n}s` (`x-message-ttl`, dead-lettered back to the host queue), declared on first use. The delayed-message exchange plugin is no longer needed, which is why `EnableDelayedRedelivery` is gone.
- **Amazon SQS/SNS:** one SNS topic per event (`Fit(topic, 256)`), the host SQS queue (`Fit(queue, 80)`) subscribed with raw message delivery, and an error queue `Fit(queue + "-error", 80)`. Every header travels packed in ONE message attribute, `mmca-headers`, since SNS and SQS cap a message at 10 attributes. Redelivery is a `SendMessage` with `DelaySeconds`, so redelivery intervals are clamped to 15 minutes: the default becomes `[60, 600, 900]` (MassTransit era: `[60, 300, 900]`), and a configured interval over 900 seconds is shortened instead of failing `AddBrokerMessaging`. The queue access policy is rewritten on every start to allow exactly the consumed topics, replacing any statement added by hand.
- **PostgreSQL:** the tables `subscriptions`, `messages` and `dead_letters` in the schema `MessageBus:PostgreSql:Schema`, owned by the role `MessageBus:PostgreSql:Role`. Both default to `transport`, the same defaults the MassTransit SQL transport used, but the tables are different and nothing from the old schema is read. With `MessageBus:PostgreSql:MigrateOnStartup` (default true) the schema is created at startup, which needs CREATEROLE (or an existing role the connecting user is a member of) and CREATE on the database, as before.

**Breaking (MMCA.Common.Infrastructure, broker messaging, application namespace):** `AddBrokerMessaging` throws an `InvalidOperationException` at registration when `MessageBus:Provider` selects a broker (anything but `InProcess`) and `Application:Namespace` is not configured. Every topic is prefixed with the application namespace, and its fallback, the host's own application name, is different in every service, so the services of one application would publish and subscribe on different topics and lose every cross-service event without an error. Set Application:Namespace to the same value on every service of the application (`"Application": { "Namespace": "contoso-shop" }` in appsettings.json, or `Application__Namespace=contoso-shop`). A service that relied on the per-service fallback to keep its cache and lock keys apart from its siblings sets `Cache:KeyPrefix` per service, which the cache prefers over the namespace. An in-process host is unaffected.

**Breaking (MMCA.Common.Testing.Azure):** `ServiceBusEmulatorFixtureBase` drops `BusControl`, `HostAddress` and `ConfigureReceiveEndpoint(IServiceBusReceiveEndpointConfigurator)`. It adds `ConnectionString`, `AdminEndpoint`, `Services` (the transport host's provider; throws when `ReceiveQueueName` is null), `PublishAsync(IIntegrationEvent, CancellationToken)`, the static `ComposeHostConfiguration(connectionString, adminEndpoint, queueName)`, the protected virtual `ConfigureConsumers(IBrokerConsumerBuilder, IServiceCollection)` and `ConfigureHost(IDictionary<string, string?>)`, and the protected `RecordConsumed<TEvent>(IBrokerConsumerBuilder, IServiceCollection)`. The constants, `Client`, `AdminClient`, `Consumed`, `InitializeAsync`, `DisposeAsync`, `ComposeAdminConnectionString` and the five protected virtual properties keep their shape and defaults. With `ReceiveQueueName` set the fixture runs a generic host on the native transport (`MessageBus:QueueName`, `Application:Namespace` and the application name all equal `ReceiveQueueName`, inbox off) and waits until every consumed topic's subscription exists. The package now references MMCA.Common.Azure (and through it MMCA.Common.Infrastructure) and the ASP.NET Core shared framework.

**Breaking (MMCA.Common.Infrastructure, outbox and internal-command schema):** `OutboxMessage` and `InternalCommandMessage` gain a nullable `TraceFlags` (`byte?`), the W3C trace flags of the request that wrote the row, so both processors keep an unsampled request unsampled. Consumers add one migration per relational database: a column `TraceFlags` on `OutboxMessages` and on `InternalCommands`, nullable with no default, typed `tinyint` on SQL Server, `smallint` on PostgreSQL and `INTEGER` on SQLite. Existing rows read back null, treated as not sampled; no index changes.

**Breaking (MMCA.Common.Application, MMCA.Common.Infrastructure, outbox administration):** `IOutboxAdministration` gains `RepublishProcessedAsync(DateTime fromUtc, DateTime toUtc, CancellationToken)`, which returns the integration-event rows processed inside `[fromUtc, toUtc)` (UTC bounds, at most 7 days apart) to the pending pool on every source the host owns, so they publish again; domain-event rows are never reset. A third-party implementer of the interface adds the member. The call refuses with `Outbox.RepublishRequiresInbox` (a Conflict) and touches nothing when the consumer inbox is off (`MessageBusSettings.IsInboxEnabled` false, which is the in-process default), because without the inbox a republish runs the handlers again. `OutboxAdministration` takes `IOptions<MessageBusSettings>` as its sixth constructor argument; DI supplies it.

**Breaking (MMCA.Common.Testing.Architecture, MMCA.Common.Shared build rules):** `DependencyVersionTestsBase.MassTransit_MustNotExceed_MajorVersion8` and its `MassTransitPackageIds` override point are replaced by `MassTransit_MustNotBeReferenced`, which fails on any `MassTransit*` `PackageVersion` in `Directory.Packages.props` (the rule is the new `ArchitectureRules.NoPackageVersionWithPrefix`). The core-layer transport rule (`ArchitectureRules.TransportDependencies`, run by `MicroserviceExtractionTestsBase`) now also forbids `RabbitMQ.Client`, `Azure.Messaging.ServiceBus`, `Amazon.SQS` and `Amazon.SimpleNotificationService` in Domain, Application and Shared, and the consumer layer rules in `MMCA.Common.Shared.targets` refuse the matching packages (`RabbitMQ.Client`, `Azure.Messaging.ServiceBus`, `AWSSDK.SQS`, `AWSSDK.SimpleNotificationService`) in those layers.

**Breaking (dependencies):** no package depends on MassTransit any more. MassTransit, MassTransit.RabbitMQ and MassTransit.SqlTransport.PostgreSQL leave MMCA.Common.Infrastructure (Dapper, which arrived through the SQL transport, goes with them), MassTransit.Azure.ServiceBus.Core leaves MMCA.Common.Azure and MMCA.Common.Testing.Azure, and MassTransit.AmazonSQS leaves MMCA.Common.Aws. MMCA.Common.Infrastructure references RabbitMQ.Client 7.2.2 directly and MMCA.Common.Aws references AWSSDK.SQS 4.1.0.2 directly. A consumer that pins any `MassTransit*` package deletes the pins and regenerates its lock files.

| Old | New |
|---|---|
| `services.AddBrokerMessaging(configuration, (IBusRegistrationConfigurator x) => ...)` | `services.AddBrokerMessaging(configuration, (IBrokerConsumerBuilder x) => ...)`; an untyped lambda `x => ...` compiles unchanged |
| `using MassTransit;` | delete it; add `using MMCA.Common.Infrastructure.Messaging.Broker;` only where `IBrokerConsumerBuilder` is named |
| `x.RegisterIntegrationEventConsumer<TEvent>(registerFaultConsumer: ..., configureEndpoint: ...)` | `x.RegisterIntegrationEventConsumer<TEvent>()` |
| `x.RegisterUpcastedIntegrationEventConsumer<TEvent>(registerFaultConsumer: ..., configureEndpoint: ...)` | `x.RegisterUpcastedIntegrationEventConsumer<TEvent>()` |
| `x.RegisterOutputCacheEvictionConsumer(registerFaultConsumer: ...)` | `x.RegisterOutputCacheEvictionConsumer()` |
| `FaultIntegrationEventConsumer<TEvent>` and the `Fault<T>` topics | removed; the pipeline logs one Error and adds `broker.fault.count` (tags `event_type`, `queue`) per dead letter |
| `MessageBus:EndpointPrefix`, `MessageBus:PreserveDefaultEndpointNames` | `MessageBus:QueueName` (one queue per host, at most 50 characters; default from the application name) |
| `MessageBus:EnableDelayedRedelivery` | delete it; redelivery needs no broker plugin |
| `Application:Namespace` unset on a broker host (the host application name was the fallback) | set `Application:Namespace` to the same value on every service of the application; startup throws without it |
| (none) | `MessageBus:ProvisionTopology` (default true; set false only when infrastructure as code creates every entity) |
| `IBrokerTransport.Configure(IBusRegistrationConfigurator, BrokerTransportContext)` | `IBrokerTransport.Register(IServiceCollection, BrokerTransportContext)` plus `TimeSpan? MaxRedeliveryDelay` |
| `new BrokerTransportContext(settings, connectionString, configuration)` | `new BrokerTransportContext(settings, connectionString, configuration, topology)`; `context.Topology` |
| `BrokerTransportPolicies.ApplyReceivePolicies`, `ApplyMessageRetry`, `ApplyBackpressure` | removed; the pipeline applies retry and redelivery, and a transport reads `ResolvePrefetchCount(settings)` and `ResolveConcurrentMessageLimit(settings)` |
| `BrokerTransportPolicies.BuildRedeliveryIntervals(settings, defaultIntervalsSeconds)` | `BrokerTransportPolicies.BuildRedeliveryIntervals(settings, maxRedeliveryDelay)` |
| `new BrokerMessageBus(IPublishEndpoint, ...)` | `new BrokerMessageBus(IBrokerPublisher, BrokerTopology, ...)` |
| `IntegrationEventConsumer<TEvent>.Consume(ConsumeContext<TEvent>)` (and `UpcastingIntegrationEventConsumer<TEvent>`) | `ConsumeAsync(TEvent, IReadOnlyDictionary<string, string>, CancellationToken)` |
| `ServiceBusEmulatorFixtureBase.ConfigureReceiveEndpoint(IServiceBusReceiveEndpointConfigurator endpoint)` | `ConfigureConsumers(IBrokerConsumerBuilder consumers, IServiceCollection services)`, calling `RecordConsumed<TEvent>(consumers, services);` per consumed contract |
| `emulator.BusControl.Publish(message, ct)` | `emulator.PublishAsync(message, ct)` |
| `emulator.HostAddress` | `emulator.ConnectionString` and `emulator.AdminEndpoint` |
| `DependencyVersionTestsBase.MassTransit_MustNotExceed_MajorVersion8`, `MassTransitPackageIds` | `MassTransit_MustNotBeReferenced` (no override point) |
| `new OutboxAdministration(scopeFactory, logger, outboxOptions, tableTargets, outboxSignal)` | add `IOptions<MessageBusSettings>` as the sixth argument |
| `MassTransit*` `PackageVersion` pins | delete them |

### Consumer migration recipe (native broker transports)

1. **Packages.** Bump every `MMCA.Common.*` entry together. Delete every `MassTransit*` `PackageVersion` from `Directory.Packages.props`, and drop any `MassTransit*` ignore from `dependabot.yml`. Regenerate the lock files in package mode (`dotnet restore <slnx> --force-evaluate`, `local.props` set aside).
2. **Consumer registration.** In each service host, delete `using MassTransit;` from the file that calls `AddBrokerMessaging`, change a typed lambda parameter from `IBusRegistrationConfigurator` to `IBrokerConsumerBuilder`, and delete every `registerFaultConsumer:` and `configureEndpoint:` argument. An `IBrokerTransport` registration (`AddAzureServiceBusTransport()`, `AddAmazonSqsTransport()`) still runs BEFORE `AddBrokerMessaging`.
3. **Configuration.** Delete `MessageBus:EndpointPrefix`, `MessageBus:PreserveDefaultEndpointNames` and `MessageBus:EnableDelayedRedelivery` from appsettings, Bicep and AppHost wiring. Set Application:Namespace to the same value on every service of the application. Set `MessageBus:QueueName` only when the derived name (the kebab-case application name minus `-service`) is not the one you want, or when it is over 50 characters. On Amazon SQS a configured `MessageBus:RedeliveryIntervalsSeconds` entry over 900 is now shortened to 900 instead of failing startup.
4. **Pre-provisioned infrastructure.** With `MessageBus:ProvisionTopology` true (the default) the host creates its own entities and its identity needs the management rights listed above (Azure: Service Bus Data Owner; AWS: `sns:CreateTopic`, `sns:Subscribe`, `sns:SetSubscriptionAttributes`, `sns:ListSubscriptionsByTopic`, `sqs:CreateQueue`, `sqs:SetQueueAttributes`). With it false, infrastructure as code creates every entity named above (topics, the host queue, the subscriptions or bindings, the error queue, and on Azure no duplicate detection on the queue).
5. **Schema.** Add one EF migration per relational database for the nullable `TraceFlags` column on `OutboxMessages` and `InternalCommands` (`tinyint` SQL Server, `smallint` PostgreSQL, `INTEGER` SQLite).
6. **Service Bus emulator tests.** In each `ServiceBusEmulatorFixtureBase` subclass, replace `ConfigureReceiveEndpoint` with a `ConfigureConsumers` override that calls `RecordConsumed<TEvent>(consumers, services)` per contract, replace `BusControl.Publish` with `PublishAsync`, and swap `using MassTransit;` for `using MMCA.Common.Infrastructure.Messaging.Broker;` and `using Microsoft.Extensions.DependencyInjection;`.
7. **Cutover, per application.** Deploy the new revision. Check the old MassTransit entities for active messages; then call `IOutboxAdministration.RepublishProcessedAsync(fromUtc, toUtc)` from the moment the deployment started to the moment the old revision stopped (inbox on, which is the broker default; the call refuses otherwise), so the events the old revision published to entities nothing consumes any more are published again through the new topology. Inspect the old `_error` queues (or dead-letter sub-queues), and delete the old entities once nothing needs them.

## [1.315.0] - 2026-11-22

**Breaking (net11.0 consumers, EF Core and Npgsql):** on net11.0 the packages now depend on Entity Framework Core 11.0.0 and on Npgsql and Npgsql.EntityFrameworkCore.PostgreSQL 11.0.0; net10.0 stays on EF Core 10.0.15 and Npgsql 10.0.4. A consumer that builds for net11.0 and pins the EF Core packages itself must set its own EF Core version to 11.0.0 for net11.0 in the same upgrade, or restore fails with NU1605 (package downgrade).

The fix, for a consumer that keeps per-framework versions in `Directory.Packages.props` the way MMCA.Common does: add the EF Core value to the net11.0 property group (and the Npgsql value, if the consumer pins Npgsql).

```xml
<PropertyGroup Condition="'$(TargetFramework)' != '' And $([MSBuild]::IsTargetFrameworkCompatible('$(TargetFramework)', 'net11.0'))">
  <MmcaEfCoreVersion>11.0.0</MmcaEfCoreVersion>
</PropertyGroup>
```

Then regenerate the lock files (`dotnet restore <solution> --force-evaluate`). A consumer that builds only for net10.0 needs no change.

## [1.314.0] - 2026-11-22

**Breaking (MMCA.Common.Application, MMCA.Common.Infrastructure, two-factor):** calling `AddTwoFactorAuthentication` now arms the sign-in second-factor challenge by itself. The container builds `AuthenticationValidators` through a new constructor that carries the registered `ITwoFactorAuthenticator`, and `AuthenticationServiceBase` uses it whenever its own `twoFactor` constructor argument is null; an explicit argument still wins. Before, the call changed nothing about sign-in until the app's `AuthenticationService` passed the authenticator to its base constructor. A host that calls `AddTwoFactorAuthentication` registers its `ITwoFactorStore` (the authenticator cannot be built without one, so sign-in fails to resolve otherwise), and a host that wants the enrollment endpoints without a challenge at sign-in overrides `ChallengeSecondFactorAsync`. The app's `AuthenticationService` constructor does not change. ADC, Store and Helpdesk do not call `AddTwoFactorAuthentication` today, so nothing changes for them until they adopt it.

**Breaking (MMCA.Common.Application, MMCA.Common.API, registration):** with `Authentication:EmailConfirmation:RequireConfirmedEmail` set and a `User` that implements `IEmailConfirmableUser`, registration creates the account and opens no session: `RegisterAsync` returns a success carrying `RegistrationOutcome.ConfirmationPending` (no token pair, no refresh session), and the base register action answers 202 with `RegistrationPendingResponse` (the address as typed) instead of 201 with tokens. The rule is the sign-in gate itself (`CheckEmailConfirmed`), so registration opens no session exactly when sign-in would refuse the new account. A consumer that overrides the register action returns the new `AuthControllerBase.RegistrationResult(result, request.Email)` in place of writing the 201 itself, and adds the 202 to its own response annotations (the base action adds none, so a consumer that does not adopt keeps its OpenAPI document unchanged). With the setting off, or a user type without confirmation, registration is unchanged. Both ADC and Store run with the setting off.

## [1.313.0] - 2026-11-21

**Breaking (MMCA.Common.Application, sign-in links):** redeeming a sign-in link or an invitation for an account that is still unconfirmed and already holds a password now revokes the account's refresh sessions and then removes that password in the save that confirms it; the owner sets a password through forgot password. The link proves the mailbox, not the password that was set before the address was confirmed. A `User` aggregate reachable by sign-in links implements the new `IPasswordClearableUser` (`MMCA.Common.Domain.Auth.Credentials`, one member, `Result ClearPassword()`, which empties the hash and salt); for an aggregate that does not, such a redemption is refused with the generic invalid-link answer and nothing is saved. The sessions are revoked through the existing `IAuthenticationService.RevokeAllSessionsAsync` before the account is changed, so a subclass of `RedeemSignInLinkHandlerBase<TUser, TCommand>` passes nothing new; when that revocation fails the redemption fails and the account is untouched. A confirmed account, an account with no password, and the confirm-email link are unchanged.

**Breaking (MMCA.Common.Application, token issuance):** on a host that configured two-factor, `AuthenticationServiceBase.IssueTokensAsync` (the issuance an app-level external login mints through) refuses an account with an enrolled second factor with `Authentication.TwoFactorRequired`. That path has no code parameter yet, so an enrolled account cannot complete an external sign-in on such a host. A host with no two-factor configured is unchanged.

**Breaking (MMCA.Common.API, MMCA.Common.Application, user administration):** `UsersAdminControllerBase<TUserDto>` enforces a privilege ceiling wherever the host registers an `IPermissionRegistry`: assigning a role, locking and unlocking are refused with 403 `UserAdministration.PrivilegeCeiling` when the requested role, or the target account's current role, grants a permission the caller does not hold (by claim, by role or by stored grant). The refusal names no permission. A request naming zero or several roles still gets its existing 400, and a role-only host is unchanged. `IUserAdministrationService<TUserDto>` gains `GetRoleAsync(userId)`, which `UserAdministrationServiceBase` implements; a service that implements the interface directly adds it.

**Breaking (MMCA.Common.Application, two-factor):** `BeginTwoFactorEnrollmentHandlerBase<TCommand>` takes an `ITwoFactorSecretProtector` as its third constructor argument, between the store and the logger; pass the one `AddTwoFactorAuthentication` registers. The framework now hands `ITwoFactorStore.StartEnrollmentAsync` the shared secret in its protected form (ASP.NET Core Data Protection) and expects the store to return it unchanged as `ITwoFactorUserState.TwoFactorSecret`, so a multi-replica host needs a shared key ring. No store in ADC, Store or Helpdesk holds a secret from an earlier release, so there is nothing to migrate.

**Breaking (MMCA.Common.Aspire, gateway rate limiting):** a request that proves the trusted-caller secret and forwards a visitor address in `X-Forwarded-For` (a server-rendered UI host calling the gateway for a visitor) is no longer exempt from the per-IP window and the named route policies: it is counted in that visitor's own window, the one a direct request from the same address uses. Behind a shared NAT that is more traffic per partition than before, so raise `GatewayRateLimiting:PermitLimit` or set `GatewayRateLimiting:TrustedCallerMode` to `Exempt` to restore the previous behavior. A trusted-caller request with no visitor address, and the concurrency ceiling, are unchanged.

**Breaking (MMCA.Common.UI.Web, UI rate limiter):** a path is no longer exempt from the UI host's limiters because its last segment has a file extension. Only the existing exempt prefixes and requests whose matched endpoint is a static asset mapped by `MapStaticAssets` are exempt; any other path (a missing file, or a file served only by `UseStaticFiles` outside those prefixes) is counted by both the per-IP window and the concurrency ceiling.

**Breaking (MMCA.Common.UI, external sign-in):** `OAuthFlowStateStore.TryCompleteAsync` refuses the completion when no device-local storage is registered, instead of accepting it. A host that runs the OAuth flow registers `AddBrowserDeviceCapabilities` (web) or the MAUI store.

**Breaking (MMCA.Common.Mcp):** `MapCommonMcp` refuses to start when a registered tool carries neither `[McpToolPermission]` nor `[McpToolPublic]`, naming the tool. `McpToolAccessDeclarationTestsBase` already enforced the declaration for hosts that adopted it.

**Breaking (MMCA.Common.AI):** `Ai:Endpoint` must be https outside Development; an http endpoint fails options validation at startup.

**Breaking (MMCA.Common.Grpc):** the identity a service token authenticates carries `AuthenticationType` `ServiceToken` (`ServiceTokenDefaults.AuthenticationScheme`) instead of the JwtBearer default. Code that read the authentication type of a service-token principal sees the new value.

**Breaking (MMCA.Common.Aspire.Hosting):** `WithMmcaServiceInfrastructure` no longer marks a backend service's HTTP endpoints external; the gateway and UI helpers still do. An AppHost that relied on reaching a service from outside chains `.WithExternalHttpEndpoints()` after the call.

**Breaking (samples/deployment):** `main.bicep` provisions SQL with Microsoft Entra-only authentication and no longer creates the allow-all-Azure (`0.0.0.0`) firewall rule. The `sqlAdminLogin` and `sqlAdminPassword` parameters are replaced by `sqlEntraAdminLogin`, `sqlEntraAdminObjectId` and `sqlEntraAdminPrincipalType`; the app connects as its managed identity. A consumer who copied the template runs the one-time contained-user step in `DEPLOYMENT.md` and adds a network rule for its own network, since nothing can reach the server until it does.

## [1.308.0] - 2026-11-19

**Breaking (MMCA.Common.Domain):** the unused `MMCA.Common.Domain.AssemblyReference` and `MMCA.Common.Domain.ClassReference` anchor types are removed. Nothing in the framework or in ADC, Store or Helpdesk resolved the Domain assembly through them. A consumer that did replaces `MMCA.Common.Domain.AssemblyReference.Assembly` with `typeof(MMCA.Common.Domain.Entities.BaseEntity<>).Assembly` (or any other Common.Domain type).

**Breaking (MMCA.Common.Application):** `ISoftDeletedUserMarkerWriter` (namespace `MMCA.Common.Application.Auth.SoftDeletedUsers`) gains `Task ClearMarkerAsync(UserIdentifierType userId, CancellationToken cancellationToken)`, which removes the marker on an unlock. An implementation of the interface outside the framework no longer compiles until it adds the member; implement it as `SoftDeletedUserCache.ClearMarkerAsync(cache, userId, cancellationToken)` over the cache the marker is written to. The shipped `SoftDeletedUserMarkerWriter`, which `AddApplication` registers, implements it, and no first-party consumer implements the interface, so a host that only resolves it changes nothing.

## [1.307.0] - 2026-11-19

**Breaking (Aspire 17; MMCA.Common.Aspire.Hosting, MMCA.Common.Testing.Aspire, MMCA.Common.Testing):** every Aspire package moves from 13.6.5 to 17.0.0. Aspire 17 obsoletes every `AddProject` overload (CS0618) and the `Aspire.AppHost.Sdk` project SDK (ASPIRE012): an AppHost is now a `Microsoft.NET.Sdk` project referencing `Aspire.Hosting.AppHost` and `Aspire.Hosting.Dotnet`, it declares each service with `builder.AddDotnetProject("name", "<path to .csproj>")`, which returns `IResourceBuilder<DotnetProjectResource>` (namespace `Aspire.Hosting.Dotnet`; it derives from `ExecutableResource`, not `ProjectResource`), and building it needs the Aspire CLI 17.0.0 bundle (ASPIRE013, unsuppressible). Every MMCA.Common.Aspire.Hosting extension that took or returned `IResourceBuilder<ProjectResource>` now takes and returns `IResourceBuilder<DotnetProjectResource>`, with the same name, parameters and behavior; there is no `ProjectResource` overload. `AppHostFixtureBase` (MMCA.Common.Testing.Aspire) awaits every `DotnetProjectResource` when `ResourcesToAwait` is null, and now fails startup when the AppHost declares none instead of waiting for nothing. `AppHostBicepParityTestsBase` (MMCA.Common.Testing) reads `var x = builder.AddDotnetProject("name", ...)` declarations only; an `AddProject<...>` declaration is no longer a resource to it.

| Old | New |
|---|---|
| `<Project Sdk="Aspire.AppHost.Sdk/13.6.5">` | `<Project Sdk="Microsoft.NET.Sdk">` plus `<PackageReference Include="Aspire.Hosting.AppHost" />` and `<PackageReference Include="Aspire.Hosting.Dotnet" />` (both 17.0.0 in `Directory.Packages.props`) |
| a resource `<ProjectReference Include="..\Svc\Svc.csproj" />` in the AppHost | delete it; the service is declared by path in `Program.cs` |
| `builder.AddProject<Projects.Svc>("svc")` | `builder.AddDotnetProject("svc", "../Svc/Svc.csproj")` (path relative to the AppHost project directory) |
| `builder.AddProject<Projects.Svc>("svc", launchProfileName: "https")` | `builder.AddDotnetProject("svc", "../Svc/Svc.csproj", options => options.LaunchProfileName = "https")` |
| `IResourceBuilder<ProjectResource>` (a local, field, helper parameter or `Func<,>` such as the `WithMmcaServiceInfrastructure` broker attach delegate) | `IResourceBuilder<DotnetProjectResource>` plus `using Aspire.Hosting.Dotnet;` |
| `model.Resources.OfType<ProjectResource>()` / `builder.Resources.OfType<ProjectResource>()` in an AppHost test fixture | `OfType<DotnetProjectResource>()` |
| `IsAspireProjectResource="false"` on a library reference | optional: a `Microsoft.NET.Sdk` AppHost treats no reference as a resource unless it sets `IsAspireProjectResource="true"` |
| an AppHost build or AppHost test job in CI with no Aspire CLI | install Aspire CLI 17.0.0 and put it on `PATH` before the build |


### Consumer migration recipe (Aspire 17)

1. `Directory.Packages.props`: move every `Aspire.*` `PackageVersion` to 17.0.0 and add `Aspire.Hosting.AppHost` and `Aspire.Hosting.Dotnet` at 17.0.0 (they sit outside the `MMCA.Common.*` lockstep, so they are the consumer's own pins). Bump the `MMCA.Common.*` entries to the release that carries this change in the same PR.

2. AppHost project file, before:

   ```xml
   <Project Sdk="Aspire.AppHost.Sdk/13.6.5">
     <PropertyGroup>
       <OutputType>Exe</OutputType>
       <IsAspireHost>true</IsAspireHost>
       <NoWarn>$(NoWarn);ASPIRE010</NoWarn>
     </PropertyGroup>
     <ItemGroup>
       <PackageReference Include="Aspire.Hosting.SqlServer" />
       <ProjectReference Include="..\..\Services\MyApp.Sales.Service\MyApp.Sales.Service.csproj" />
       <PackageReference Include="MMCA.Common.Aspire.Hosting" IsAspireProjectResource="false" />
     </ItemGroup>
   </Project>
   ```

   After:

   ```xml
   <Project Sdk="Microsoft.NET.Sdk">
     <PropertyGroup>
       <OutputType>Exe</OutputType>
       <IsAspireHost>true</IsAspireHost>
     </PropertyGroup>
     <ItemGroup>
       <PackageReference Include="Aspire.Hosting.AppHost" />
       <PackageReference Include="Aspire.Hosting.Dotnet" />
       <PackageReference Include="Aspire.Hosting.SqlServer" />
       <PackageReference Include="MMCA.Common.Aspire.Hosting" />
     </ItemGroup>
   </Project>
   ```

   Keep `UserSecretsId` and any other property the AppHost already sets. Drop the `ASPIRE010` suppression (the diagnostic does not apply to a C# AppHost) and never set `AspireUseCliBundle` (ASPIRE013 refuses it). A `ProjectReference` that is a real code dependency of the AppHost stays.

3. AppHost `Program.cs`, before:

   ```csharp
   var salesService = builder.AddProject<Projects.MyApp_Sales_Service>(
           "sales",
           launchProfileName: "https")
       .WithMmcaServiceInfrastructure(salesDb, "Sales", redis, mailDev, withBroker, ServiceEndpointProfile.Http2Only);
   ```

   After:

   ```csharp
   var salesService = builder.AddDotnetProject(
           "sales",
           "../../Services/MyApp.Sales.Service/MyApp.Sales.Service.csproj",
           options => options.LaunchProfileName = "https")
       .WithMmcaServiceInfrastructure(salesDb, "Sales", redis, mailDev, withBroker, ServiceEndpointProfile.Http2Only);
   ```

   The path is the old `ProjectReference` path with forward slashes, relative to the AppHost project directory. Keep the resource name and every chained call. Keep the `var x = builder.AddDotnetProject("name", ...)` shape for each service: `AppHostBicepParityTestsBase` reads exactly that declaration. Any local helper typed `IResourceBuilder<ProjectResource>` becomes `IResourceBuilder<DotnetProjectResource>` with `using Aspire.Hosting.Dotnet;`.

4. AppHost tests: `AppHostFixtureBase<Projects.MyApp_AppHost>` is unchanged (the host marker type is still generated into the AppHost assembly). A fixture subclass that reads `OfType<ProjectResource>()` or takes a `ProjectResource` parameter switches to `DotnetProjectResource`.

5. CI: before any step that builds the AppHost (an E2E or AppHost-test job, or a solution build that includes it), install the CLI:

   ```yaml
   - name: Install Aspire CLI 17.0.0
     env:
       ASPIRE_CLI_VERSION: 17.0.0
     run: |
       set -euo pipefail
       curl -fsSL https://aspire.dev/install.sh | bash -s -- --version "$ASPIRE_CLI_VERSION" --install-path "$HOME/.aspire/bin" --skip-path
       echo "$HOME/.aspire/bin" >> "$GITHUB_PATH"
       "$HOME/.aspire/bin/aspire" --version
   ```

   On a developer machine, install the same CLI version (`aspire --version` must report 17.0.0); with no CLI on `PATH` the AppHost build falls back to `dnx aspire.cli@17.0.0 -- setup`.

**Breaking (MMCA.Common.UI, MMCA.Common.UI.Web):** `UseAuthenticatedNoStore(this IApplicationBuilder)` moves from `MMCA.Common.UI.Extensions.WebApplicationExtensions` (MMCA.Common.UI) to `MMCA.Common.UI.Web.Hosting.AuthenticatedNoStoreExtensions` (MMCA.Common.UI.Web), with the same name and behavior. MMCA.Common.UI no longer references `Microsoft.AspNetCore.Mvc.Core` 2.3.x, so the ASP.NET Core 2.3 server types it carried (`IApplicationBuilder`, `HttpContext`, `StatusCodes` from `Microsoft.AspNetCore.Http.Abstractions` 2.3) stop flowing to consumers through it. `UseMmcaBlazorWebPipeline` already calls the method, so a host on the composed pipeline changes nothing; no first-party consumer calls it directly.

| Old | New |
|---|---|
| `using MMCA.Common.UI.Extensions;` for `app.UseAuthenticatedNoStore()` | `using MMCA.Common.UI.Web.Hosting;` (reference MMCA.Common.UI.Web) |
| `MMCA.Common.UI.Extensions.WebApplicationExtensions.UseAuthenticatedNoStore(app)` | `MMCA.Common.UI.Web.Hosting.AuthenticatedNoStoreExtensions.UseAuthenticatedNoStore(app)` |
| a WebAssembly-safe project that compiled against `HttpContext`, `StatusCodes` or `IApplicationBuilder` through MMCA.Common.UI | move that code to a server project, or reference the package that owns the type directly |

## [1.304.0] - 2026-11-18

**Breaking (MMCA.Common.API):** `MMCA.Common.API.JsonConverters.CurrencyJsonConverter` is removed, and `AddAPI` no longer adds it to the MVC JSON options. It duplicated the converter `Currency` already declares through `[JsonConverter]` in MMCA.Common.Shared, which now serves MVC as it serves every other serializer. Reading, writing and the zero sentinel are unchanged; the only visible difference is the 400 text for an unknown code, now `Invalid currency code 'XYZ'.` (was `Invalid currency code: XYZ`). No first-party consumer names the type.

| Old | New |
|---|---|
| `using MMCA.Common.API.JsonConverters;` | delete it |
| `options.Converters.Add(new MMCA.Common.API.JsonConverters.CurrencyJsonConverter())` | delete the line; `Currency` serializes through its own attribute |
| a test asserting the text `Invalid currency code: XYZ` | assert `Invalid currency code 'XYZ'.` |

## [1.301.0] - 2026-11-17

**Breaking (MMCA.Common.UI):** the client-side read cache is removed. No consumer registered a cache-backed service.

| Old | New |
|---|---|
| `IUiReadCache`, `UiReadCache`, `UiReadCacheOptions` | delete the uses |
| the `UiReadCache` configuration section | delete it (it no longer binds) |
| the `IUiReadCache? readCache` argument of the `EntityServiceBase`, `AuthUIService` and `JwtAuthenticationStateProvider` constructors | drop it; `JwtAuthenticationStateProvider` has one constructor, `(ITokenStorageService, ListPageStateService? listPageState = null)` |
| `EntityServiceBase.ReadCache` | delete the uses |
| `EntityServiceBase.GetCachedAsync<T>(url, cancellationToken, bypassCache)` | `SendGetAsync<T>(url, cancellationToken)` |

**Breaking (MMCA.Common.UI):** two layout switches are removed, and what they turned on is now unconditional.

| Old | New |
|---|---|
| `LayoutSettings.HideNotificationPagesWhenUnregistered`, `Layout:HideNotificationPagesWhenUnregistered` | delete both; without `AddNotificationUI()` the notification pages answer 404 |
| `LayoutSettings.ClearToastsOnNavigation`, `Layout:ClearToastsOnNavigation` | delete both; a toast shown before a navigation does not follow the user |

**Breaking (MMCA.Common.UI):** `UIModuleConfiguration.IsModuleEnabled(configuration, name)` is true only when
`Modules:{name}` exists and its `Enabled` is not false. A UI head that gates registration on it lists every module it
registers under `Modules`; a missing one used to be enabled.

**Breaking (MMCA.Common.UI):** the confirmation dialogs.

| Old | New |
|---|---|
| a hand-written `IAppDialogService` | also implement `ConfirmAsync(string title, string message, string confirmText, string cancelText, bool destructive)` |
| a test that sets up the four-argument `ConfirmAsync` for a framework component that ends or removes something | set up the five-argument one |
| `DeleteConfirmationDialog` | `ConfirmationDialog` (`Title`, `Message`, `ConfirmText`, `CancelText`, `Destructive`, `ConfirmTestId`); callers of `DeleteConfirmation` change nothing |

**Breaking (MMCA.Common.Testing.Architecture):** `PageE2ECoverageTestsBase` gains `AllowList_HasNoStaleEntries`. Delete
each `AllowedUntestedRoutes` entry the failure lists: its route is gone, or an E2E test now reaches it.

## [1.300.0] - 2026-11-17

**Breaking (MMCA.Common.API):** `MapCommonScalarUi()` is removed, and with it the `Scalar.AspNetCore` dependency of MMCA.Common.API (no host called it). The rate-limit policies "FixedPolicy" and "UserPolicy" are removed (no endpoint named them), together with the settings only they read (`RateLimitingSettings.PermitLimit`, `QueueLimit`, `PerUserPermitLimit`) and the matching parameters of the permit-count `AddCommonRateLimiting` overload, which is now `AddCommonRateLimiting(int globalPermitLimit = 300, int authIpPermitLimit = 30)`. A call with no arguments is unchanged.

| Old | New |
|---|---|
| `app.MapCommonScalarUi()` | delete the call; reference `Scalar.AspNetCore` in the host and call `app.MapScalarApiReference()` if the UI is wanted |
| `[EnableRateLimiting("FixedPolicy")]` or `[EnableRateLimiting("UserPolicy")]` | delete the attribute (the global per-user limiter still applies) or name a policy the host registers |
| `RateLimiting:PermitLimit`, `RateLimiting:QueueLimit`, `RateLimiting:PerUserPermitLimit` in configuration | delete the keys (they no longer bind) |
| `AddCommonRateLimiting(permitLimit: ..., queueLimit: ..., perUserPermitLimit: ...)` | drop those three arguments |
| a lock file listing `Scalar.AspNetCore` | regenerate it (`dotnet restore --force-evaluate`) |

**Breaking (MMCA.Common.Infrastructure):** `IdentityModuleDbSeederBase<TUser>.ShouldSeed` is removed (no app overrode it). The seeder seeds every account it is given; whether sample accounts are seeded is the caller's decision, made in the app's `IModuleSeeder` (for example on `Seeding:IncludeSampleUsers`). A `<see cref>` to `ShouldSeed` in an app's XML docs must go.

| Old | New |
|---|---|
| `protected override bool ShouldSeed => ...;` | move the condition into the app's `IModuleSeeder` and skip constructing or running the seeder when it is false |
| `<see cref="IdentityModuleDbSeederBase{TUser}.ShouldSeed"/>` in a doc comment | delete it or reword it to name the app's `IModuleSeeder` gate |
| a private copy of the concurrent-seed save in an app seeder | delete it and call `SaveToleratingConcurrentSeedAsync(unitOfWork, cancellationToken)` from `DbSeeder` |

**Breaking (MMCA.Common.Testing.Architecture):** `ControllerConventionTestsBase.ControllersExemptFromApiControllerBase` (rule `ArchitectureRules.ControllersInheritApiControllerBase`) now fails on a stale entry: one that names no module controller, or one that names a controller already on `ApiControllerBase` or `EntityControllerBase`.

| Failure line | Fix |
|---|---|
| `every ControllersExemptFromApiControllerBase entry must name a module controller that bypasses ...` followed by the entries | delete each listed entry |

## [1.299.0] - 2026-11-17

**Breaking:** `IPushDeviceRegistrar` (MMCA.Common.Application, `MMCA.Common.Application.Interfaces.Infrastructure.Notifications`) gains `Task<Result> DeleteAllForUserAsync(UserIdentifierType userId, CancellationToken cancellationToken = default)`, the owner-scoped delete of every native-push installation a user owns. `NullPushDeviceRegistrar`, `AzureNotificationHubDeviceRegistrar`, `SnsPushDeviceRegistrar` and `FcmPushDeviceRegistrar` implement it. Only a consumer with its own `IPushDeviceRegistrar` implementation or hand-written test double is affected (none of ADC, Store or Helpdesk has one; Moq mocks are unaffected): add the member.

| Old | New |
|---|---|
| `IPushDeviceRegistrar` with `UpsertAsync` and `DeleteAsync` | adds `Task<Result> DeleteAllForUserAsync(UserIdentifierType userId, CancellationToken cancellationToken = default)` |
| a custom registrar | implement it: find the user's installations by the owner stamp, delete each only while it still carries that stamp, return a failure on a provider fault so the erasure's internal command retries |
| a hand-written test double | `public Task<Result> DeleteAllForUserAsync(UserIdentifierType userId, CancellationToken cancellationToken = default) => Task.FromResult(Result.Success());` |

**Breaking (binary only):** `DeleteUserHandlerBase<TUser, TCommand>` takes one more optional trailing constructor argument, `IInternalCommandScheduler? internalCommandScheduler = null`. Source compatible: every existing subclass compiles unchanged, so a recompile is the whole fix.

**Not breaking, but adopt it:** forward the scheduler so erasure deletes the account's native-push installations, on the host that registers the push adapter: inject `IInternalCommandScheduler internalCommandScheduler` into the app's `DeleteUserHandler` and pass `internalCommandScheduler: internalCommandScheduler` to the base. The handler for the scheduled command is registered by `AddApplication()`.

**Breaking (MMCA.Common.Testing.Architecture):** `CommandValidatorCoverageTestsBase` and `RawQueryableConventionTestsBase` now fail on a stale allowlist entry, and the command-validator rule now sees the framework's own request validators and exempts the generic delete command by itself. A consumer subclass whose `AllowedUnvalidatedCommands` names `MMCA.Common.Application.UseCases.Crud.DeleteEntityCommand`, or a command bridged (`ICommandWithRequest<T>`) to a request validator shipped in MMCA.Common.Application (forgot and reset password, send and confirm email confirmation, send and redeem sign-in link), or a command that has its own validator, or a name that matches no handled command, is red until the entry is deleted. The same holds for an `AllowedFiles` entry of `RawQueryableConventionTestsBase` that names no scanned file or a file with no raw `IQueryable` use left. Fix: delete each entry the failure message lists as stale.

| Failure line | Fix |
|---|---|
| `<entry> is allowlisted but names no handled command (stale: remove it)` | delete the entry (the command was renamed, moved or deleted) |
| `<entry> is allowlisted but every command it names is validated or exempt (stale: remove it)` | delete the entry (the command has a validator, bridges to a framework request validator, or is the generic delete) |
| `<file> is in AllowedFiles but no scanned file of that name uses a raw IQueryable surface (stale: remove it)` | delete the entry |

## [1.291.0] - 2026-11-14

**Breaking:** `IExternalAuthBroker.SignInAsync` (MMCA.Common.UI, `MMCA.Common.UI.Services.Capabilities.Auth`) returns `Task<ExternalSignInResult>` instead of `Task<bool>`, so a provider sign-in the server refused carries the server's error code to the Login page. `UnavailableExternalAuthBroker` and `MauiExternalAuthBroker` change with it. Only a consumer that implements or calls the broker is affected (none of ADC, Store or Helpdesk does): return `ExternalSignInResult.Success` or `ExternalSignInResult.Failed(errorCode)`, and read `Succeeded` where the `bool` was read.

| Old | New |
|---|---|
| `Task<bool> SignInAsync(string provider, CancellationToken)` | `Task<ExternalSignInResult> SignInAsync(string provider, CancellationToken)` |
| `return true;` (signed in) | `return ExternalSignInResult.Success;` |
| `return false;` (not signed in) | `return ExternalSignInResult.Failed(serverErrorCodeOrNull);` |
| `if (await broker.SignInAsync(p))` | `if ((await broker.SignInAsync(p)).Succeeded)` |

**Not breaking, but adopt it:** to keep `/Error` static after the interactive router takes over, render `Routes` and `HeadOutlet` in `App.razor` with `E2eRenderMode.Resolve(Configuration, HttpContext)` (a `[CascadingParameter] HttpContext`) instead of `E2eRenderMode.Resolve(Configuration)`.

## [1.289.0] - 2026-11-12

**Breaking (MMCA.Common.Aspire.Hosting):** `WithE2eForceServer(bool unlessAlso)`, `WithE2eRegistrationThrottleLift(bool alsoLiftWhen)` and `WithE2eGatewayRateLimitLift(bool alsoLiftWhen)` lose their parameter; the helpers read `E2E_FORCE_WASM` themselves. Fix: delete the argument; replace an inline `E2E_FORCE_WASM` parse with `ui.WithE2eForceWebAssembly()`; make App.razor use `E2eRenderMode.Resolve(Configuration)`.

| Before | After |
|---|---|
| `ui.WithE2eForceServer(unlessAlso: forceWasm)` | `ui.WithE2eForceServer()` |
| `identity.WithE2eRegistrationThrottleLift(alsoLiftWhen: forceWasm)` | `identity.WithE2eRegistrationThrottleLift()` |
| `gateway.WithE2eGatewayRateLimitLift(alsoLiftWhen: forceWasm)` | `gateway.WithE2eGatewayRateLimitLift()` |
| `if (forceWasm) { ui.WithEnvironment("E2E__ForceWebAssembly", "true"); }` | `ui.WithE2eForceWebAssembly();` |
| App.razor render-mode property reading `E2E:ForceWebAssembly` / `E2E:ForceServer` | `E2eRenderMode.Resolve(Configuration)` (` MMCA.Common.UI.Web.Hosting`) |

Each helper now reads `E2E_FORCE_WASM` from the AppHost's environment: the two lifts also fire on it, and the forced-Server switch is not written while it reads `true`. All four are safe to call unconditionally.

**Breaking: two unused components are removed (MMCA.Common.UI).** No namespace or configuration key
moved, and `ClickableCard` is unchanged. MMCA.ADC, MMCA.Store and MMCA.Helpdesk use neither.

| Removed | Replacement |
|---|---|
| `PageStateScope` (`MMCA.Common.UI.Components.PageState`), with its `OnRestore` parameter and `OnPageRestoredAsync` callback | none |
| `registerBfcacheHandler` and `unregisterBfcacheHandler` in `_content/MMCA.Common.UI/nav-interop.js` | none |
| `MobileCardList<TItem>` (`MMCA.Common.UI.Components.Lists`) | `MobileInfiniteScrollList<TItem>` |

The mechanical fix for `PageStateScope`: delete the `<PageStateScope>` element. If a page needs a
refresh after back navigation, reload in `OnParametersSetAsync`.

The mechanical fix for `MobileCardList<TItem>`: rename the element to `MobileInfiniteScrollList`.
`CardTemplate`, `OnCardClick`, `EmptyMessage`, `EmptyIcon` and `PageSize` keep their names. Drop
`Items`, `TotalItems`, `CurrentPage`, `OnPageChanged` and `IsLoading`, and pass `FetchPageResult`
instead: a `Func<int, int, CancellationToken, Task<Result<(IReadOnlyList<TItem> Items, int
TotalItems)>>>` that takes the 1-based page number and the page size and returns that page with the
total count. The list fetches, pages and shows its own loading and load-failure states.

**Breaking: the audit-trail DTO moves to Shared and is renamed (MMCA.Common.Application to
MMCA.Common.Shared).** Members and the `required` set are unchanged. No consumer references the old
type.

| Old | New |
|---|---|
| `MMCA.Common.Application.Auditing.AuditTrailEntryDTO` | `MMCA.Common.Shared.Auditing.AuditHistoryEntryDTO` |
| `IAuditTrailReader.GetForEntityAsync(...)` returning `Task<IReadOnlyList<AuditTrailEntryDTO>>` | the same method returning `Task<IReadOnlyList<AuditHistoryEntryDTO>>` |

The mechanical fix: replace the using. `using MMCA.Common.Application.Auditing;` becomes
`using MMCA.Common.Shared.Auditing;`, and every `AuditTrailEntryDTO` becomes `AuditHistoryEntryDTO`.

**Breaking (binary only): `SetConcurrencyETag` moves to `ApiControllerBase` (MMCA.Common.API).** It
was a protected member of `EntityControllerBase<TEntity, TEntityDTO, TIdentifierType>`; it is now a
protected member of `ApiControllerBase`, which every entity controller derives from, so every call
compiles unchanged. Recompile against the new version; nothing else changes. The same release adds
two narrow-update helpers beside it, which replace the hand-written conditional-write body:

```csharp
// Before
[HttpPut("{id}/name")]
[SupportsIfMatch]
public async Task<IActionResult> RenameAsync(int id, [FromBody] CategoryRenameRequest request, CancellationToken cancellationToken)
{
    var rowVersion = SupportsIfMatchAttribute.RequiredToken(HttpContext);
    var result = await renameHandler.HandleAsync(
        new UpdateEntityCommand<Category, CategoryRenameRequest, CategoryIdentifierType>(id, request, rowVersion),
        cancellationToken);
    return result.IsFailure ? HandleFailure(result.Errors) : NoContent();
}

// After (204; HandleConditionalCommandWithResponseAsync answers 200 with the value and its ETag)
[HttpPut("{id}/name")]
[SupportsIfMatch]
public async Task<IActionResult> RenameAsync(int id, [FromBody] CategoryRenameRequest request, CancellationToken cancellationToken) =>
    await HandleConditionalCommandAsync(
        renameHandler,
        token => new UpdateEntityCommand<Category, CategoryRenameRequest, CategoryIdentifierType>(id, request, token),
        cancellationToken: cancellationToken);
```

**Breaking: create forms move to `CreatePageBase` (MMCA.Common.Testing.Architecture).**
`FormsConventionTestsBase.RequiredMarkers` now expects the `CreatePageBase` member names, and the new
fact `AdminCreateForms_InheritCreatePageBase` requires every `*Create.razor` to derive from
`CreatePageBase` (an `@inherits CreatePageBase` line in the markup, or `: CreatePageBase` in the
code-behind class declaration). A consumer subclass is red until its create forms move.

| Old (private member of the page) | New (inherited from `CreatePageBase`) |
|---|---|
| `_isDirty` (and `IsDirtyAccessor="() => _isDirty"`) | `IsDirty` (`IsDirtyAccessor="() => IsDirty"`) |
| `_form` (`@ref="_form"`, `Messages="_form?.Errors"`) | `Form` (`@ref="Form"`, `Messages="Form?.Errors"`) |
| `_saveResult` (`Result="_saveResult"`) | `SaveResult` (`Result="SaveResult"`) |
| `_cts.LifetimeToken()` | `PageToken` |

The mechanical fix, per create page: derive from `CreatePageBase` (drop `IDisposable`), delete `_cts`,
`IsSaving`, `_isDirty`, `MarkDirty`, `_saveResult`, `_form`, the `[Inject] IToastService Toast`
property (it would hide the base member) and the `Dispose` methods, rename the members in the markup
as the table says, and replace the hand-written submit body with one `SubmitAsync` call:

```csharp
// After
private Task CreateRoomAsync() => SubmitAsync(
    ct => RoomService.AddAsync(_model.ToNew(_eventId!.Value), ct),
    created => { Toast.Success(L["Snackbar.Created"]); NavigationManager.NavigateTo(ConferenceRoutePaths.RoomDetails(created.Id)); },
    new CreateSubmitOptions { Localizer = L, PreCheck = () => _eventId is null ? L["Validation.EventRequired"] : null });
```

There is no interim setting: overriding `RequiredMarkers` with the previous list does not satisfy
`AdminCreateForms_InheritCreatePageBase`, so move every create form in the same change as the upgrade.

**Replace attribute-only read overrides with `[PublicCachedReads]` (MMCA.Common.API).** Not breaking
on its own, but the new `ControllerConventionTestsBase.ReadOverrides_ShouldNotRedeclare_PublicCaching`
fact fails a module controller that overrides a base read only to add `[AllowAnonymous]` or
`[OutputCache]`. Put the attribute on the class and delete those overrides; keep an override that has
a real body and drop its two markers. The by-id route name defaults to `Get{EntityName}ById`, the name
those overrides already used; pass `ByIdRouteName` when it differs. Allow-lists of
`AnonymousEndpointTestsBase` stay as they are.

```csharp
// Before
[HasPermission(ConferencePermissions.ManageRooms)]
public sealed class RoomsController(...) : CrudEntityControllerBase<...>(...)
{
    [AllowAnonymous]
    [OutputCache(PolicyName = "RoomsCache")]
    public override Task<ActionResult<RoomDTO>> GetByIdAsync(...) => base.GetByIdAsync(...);

    // ... the same for GetAllAsync (both overloads) and GetAllForLookupAsync
}

// After
[HasPermission(ConferencePermissions.ManageRooms)]
[PublicCachedReads("RoomsCache")]
public sealed class RoomsController(...) : CrudEntityControllerBase<...>(...)
{
}
```

**Delete hand-written 412/428 response attributes (MMCA.Common.API).** `[SupportsIfMatch]` now
documents both, typed as Problem Details, after the action's own response types, and the new
`ControllerConventionTestsBase.ConditionalActions_ShouldNotRedeclare_PreconditionResponses` fact fails
a module action that still declares either by hand. Delete the two lines; when they were the last two
declared, the OpenAPI document is identical.

```csharp
// Before
[HttpPut("{id}/name")]
[SupportsIfMatch]
[ProducesResponseType(StatusCodes.Status204NoContent)]
[ProducesResponseType(StatusCodes.Status400BadRequest, Type = typeof(ProblemDetails))]
[ProducesResponseType(StatusCodes.Status412PreconditionFailed)]
[ProducesResponseType(StatusCodes.Status428PreconditionRequired)]

// After
[HttpPut("{id}/name")]
[SupportsIfMatch]
[ProducesResponseType(StatusCodes.Status204NoContent)]
[ProducesResponseType(StatusCodes.Status400BadRequest, Type = typeof(ProblemDetails))]
```

**Optional: outbound webhooks (MMCA.Common.Application, MMCA.Common.Infrastructure, MMCA.Common.API).**
Not breaking: a host that adopts none of it builds the same model and serves the same routes. To
publish integration events to third-party receivers as signed Standard Webhooks POSTs:

1. `services.AddWebhooks(builder.Configuration)` (outside the pipeline, `using MMCA.Common.Infrastructure.Webhooks;`),
   `pipeline.AddWebhookDelivery()` inside `AddMmcaApplicationPipeline(...)`, and one
   `services.AddWebhookEvent<TEvent>("ticket.opened")` per published event, typically in the module's
   Application DI. Register the TERMINAL contract type of each event.
2. **The WHOLE integration event is the published payload.** Every public property of the registered
   contract is serialized (web defaults) into the delivery's `data` member and sent to whoever
   subscribed, so register only contracts you are willing to send to a third party; publish a
   dedicated contract when an existing one carries anything internal.
3. Set `"Webhooks": { "Enabled": true }`. `Webhooks:DataSourceName` (default `Default`) names the
   database that holds the `WebhookSubscriptions` table; set `DesignTimeDbContextOptions.EnableWebhooks = true`
   in that database's migrations factory and add a migration (no connection needed). The table is in
   the model only while `Webhooks:Enabled` is true on that source, so the flag and the migration move
   together.
4. Derive `WebhookSubscriptionsControllerBase` with a route and an API version only, and grant
   `AdministrationPermissions.ManageWebhooks` (`webhooks:manage`) to the operators who manage
   subscriptions. Every action answers 404 while webhooks are off.
5. Under broker messaging the fan-out runs only in a host that consumes the event, so a delivering host
   also calls `x.RegisterIntegrationEventConsumer<TEvent>()` for each webhook event; in-process mode needs
   nothing extra.

Deliveries are internal-command rows (`MMCA.Webhooks.Deliver.v1`), retried with the host-wide
`InternalCommands:MaxAttempts` budget and requeued through `IInternalCommandAdministration` once
dead-lettered. Signing secrets are protected with the data-protection key ring, so a multi-replica host
needs the shared key ring (ADR-069). `Webhooks:AllowInsecureTargetsInDevelopment` lets a Development
host target `http://localhost` and private addresses; any other environment ignores it with one startup
warning.

Deliveries run in a dedicated lane on every replica, so a slow or failing receiver never delays the
other internal commands; the lane sends up to `Webhooks:DeliveryConcurrency` (1 to 16, default 4)
deliveries at once per replica, never two to one subscription at once, and no lane batch starts a
delivery after `Webhooks:TimeoutSeconds` (1 to 30, default 10), so keep the timeout low. A subscription
whose attempt failed is cooled down for `Webhooks:ReceiverCooldownSeconds` (5 to 120, default 60); its
deliveries due meanwhile are not sent and each spends one attempt, with `LastError` 'Receiver cooling
down after a failed delivery.' The cooldown is clamped to leave room for one attempt of
`Webhooks:TimeoutSeconds` inside the shortest `InternalCommands` retry span, with a start-up warning
when it is. Set
`Webhooks:Enabled` the same on every replica. Delivery backlog moves from
`internal_commands.pending.depth` to `internal_commands.lane.pending.depth`. Many failing subscriptions
of one tenant can still slow other tenants' deliveries.
The `MMCA.Webhooks` client runs its own handler and nothing
else: host-wide client defaults (the standard resilience handler, service discovery, any delegating
handler) are cleared from it, its loggers are removed, and it sends no `traceparent`, `tracestate` or
`baggage` header. The HTTP client trace still records the URL path, so a host that exports traces to a
shared backend filters the `MMCA.Webhooks` spans itself. A refused delivery records only
`Target refused: not a public address.` or `Target refused: not an https address.` on the
subscription; the resolved address stays in the server-side Warning. `Webhooks:MaxSubscriptionsPerTenant`
is a soft limit: concurrent creates can exceed it by the number of in-flight requests.

**Optional: process managers (MMCA.Common.Domain, MMCA.Common.Application, MMCA.Common.Testing.Architecture).**
Not breaking: no table, no migration and no configuration key. For a long-running flow whose state is
one aggregate's own columns:

1. Derive the aggregate from `ProcessManagerAggregateRoot<TId>` in place of
   `AuditableAggregateRootEntity<TId>`. The base declares no property or field, so the EF model and the
   migration snapshot do not change. Override `DecideTimeout(timeout, utcNow)`: match the timeout by
   name, check the stored state, answer `NotYetDue(timeout.DueAfter(GetLastTransitionOn()))` while it is
   early, and otherwise apply the transition (`Applied()`, or `Rejected(errors)`).
2. Keep each timeout command consumer-owned with a stable `[InternalCommandName]`, implementing
   `IProcessTimeoutCommand<TId>` (an explicit `ProcessId` implementation keeps the stored payload
   unchanged), and handle it with one sealed subclass of `ProcessTimeoutHandlerBase<TCommand, TProcess, TId>`.
   Drive event steps with a subclass of `ProcessDomainEventHandlerBase<TEvent, TProcess, TId>`; the step
   owns its saves.
3. Call `services.AddProcessManagers()` in the module's Application DI to register the scoped
   `IProcessTimeoutScheduler`, and arm a timeout with `ArmAsync(command, after, ct)`. A `NotYetDue`
   decision completes the row without scheduling another, so every step that moves the process and
   still wants the timeout schedules it again, and a host keeps a reconciliation sweep for the cases no
   step covers.
4. Subclass `ProcessTimeoutConventionTestsBase` with the repo's architecture map, so a nameless timeout
   command, or one with no handler or two, fails the build. Its `ProcessTimeoutCommands_AreDiscovered`
   fact fails when the scan finds fewer than `MinimumTimeoutCommands` (default 1), so subclass it only in
   a repo that uses the primitive, and raise the minimum to the repo's known count.

## [1.284.0] - 2026-11-09

**Breaking: one static method removed.** No namespace, type or configuration key moved.

- `ListPageActions.ReloadActiveLayoutAsync(isMobile, mobileList, dataGrid)` is removed (MMCA.Common.UI). In a page derived from `DataGridListPageBase<TDto>`, replace `ListPageActions.ReloadActiveLayoutAsync(IsMobile, _infiniteList, _dataGrid)` with `ReloadActiveLayoutAsync(_infiniteList)`. The base reloads `GridRef` on a desktop, so the page must override `GridRef` to return the grid it passed before. On a phone the call now saves the filters before the card list reloads. A component that is not a list page and holds the card list for one (a child view) exposes the list to its page, as it already exposes the grid, and the page calls the base method with it.

## [1.283.0] - 2026-11-09

**Breaking: one new interface member and one new constructor argument.** No namespace, type or
configuration key moved.

- `IBarcodeScannerService` gains `Task<bool> EnsureCameraAccessAsync(CancellationToken)` (MMCA.Common.UI). A custom implementation adds it and returns whether the camera may be used; a test double that stubs a successful scan also stubs this as true, because `MauiBarcodeScannerService.ScanAsync` now checks it first.
- `MauiExternalAuthBroker` takes `ILogger<MauiExternalAuthBroker>` as a new last constructor argument (MMCA.Common.UI.Maui). DI supplies it; only code that constructs the broker by hand changes.

## [1.282.0] - 2026-11-08

**Breaking: one replaced constructor parameter on `DeleteUserHandlerBase<TUser, TCommand>`.** No
namespace, type or configuration key moved.

The soft-deleted user marker has to outlive every access token issued before the erasure, so the
shared erasure workflow now writes it through `ISoftDeletedUserMarkerWriter`, which reads the
access-token lifetime (ADR-047). That replaces the base's cache parameter, so a subclass gains no
constructor dependency, and a host that raises the lifetime cannot silently keep a 20-minute marker:

```diff
-DeleteUserHandlerBase(IUnitOfWork unitOfWork, ICacheService cacheService, ILogger logger, IRefreshSessionStore? refreshSessions = null, TimeProvider? timeProvider = null, IViewAsGrantStore? viewAsGrants = null)
+DeleteUserHandlerBase(IUnitOfWork unitOfWork, ISoftDeletedUserMarkerWriter markerWriter, ILogger logger, IRefreshSessionStore? refreshSessions = null, TimeProvider? timeProvider = null, IViewAsGrantStore? viewAsGrants = null)
```

The mechanical fix, in each app's `DeleteUserHandler`: swap the handler's own `ICacheService
cacheService` parameter for `ISoftDeletedUserMarkerWriter markerWriter` and pass it to the base as the
**second** argument. Keep the cache parameter as well only if the handler uses it for something else.
`ISoftDeletedUserMarkerWriter` lives in `MMCA.Common.Application.Auth.SoftDeletedUsers`. `AddApplication`
registers it, and `AddInfrastructure` already registers the `ITokenService` it reads, so no DI change is
needed.

## [1.281.0] - 2026-11-08

Nothing breaks. Three opt-ins need a migration:

**Machine clients: one migration on the Identity database, and a provisioner.** A host that does not
call `AddMachineClients` changes nothing and maps no table.

1. Implement `IServiceAccountProvisioner` over your user store: `CreateAsync(name, role)` creates a
   user with that role, no password and `IsServiceAccount` true, and returns its id; `FindAsync`
   loads one as a `ServiceAccount`. Have your user type answer `IAuthUser.IsServiceAccount`, and your
   `IViewAsSubjectResolver` set `ViewAsSubject.IsServiceAccount`, so such accounts never sign in
   interactively or become a view-as target.
2. Call `services.AddMachineClients(configuration)` and set `MachineClients:Enabled`.
3. In the Identity migrations project, set `DesignTimeDbContextOptions.EnableMachineClients = true`,
   add a migration (for example `AddMachineClients`) and apply it.
4. Route a controller derived from `MachineTokenControllerBase` at `auth/token` and one derived from
   `MachineClientsControllerBase` behind `clients:manage`, and grant `clients:manage` to an operator
   role that no client can hold.

**Passkeys: one migration on the Identity database.** A host that does not call `AddPasskeys` changes
nothing and maps no table.

1. Reference `MMCA.Common.Passkeys` from the Identity service and call
   `services.AddPasskeys(configuration)`. Set `Passkeys:Enabled`, `Passkeys:RelyingPartyId` (the
   registrable domain the browser shows; every passkey is bound to it, so a later domain change
   orphans them), `Passkeys:RelyingPartyName` (required too) and `Passkeys:Origins` (each web origin
   that signs in).
2. In the Identity migrations project, set `DesignTimeDbContextOptions.EnablePasskeys = true`, add a
   migration (for example `AddPasskeyCredentials`) and apply it.
3. Derive a routed controller from `PasskeysControllerBase`, set `SignIn:OfferPasskeys` in the web
   head, place `PasskeysPanel` on the profile page, and override
   `AuthenticationServiceBase.HasExternalLoginAsync` if your users can sign in through an external
   provider (otherwise the last-passkey rule ignores it).

```bash
dotnet ef migrations add AddPasskeyCredentials -- --datasource Identity
```

**Reloadable feature flags: one migration on each database that owns overrides.** A host that does
not call `AddReloadableFeatureFlags` changes nothing and maps no table.

1. Call `services.AddReloadableFeatureFlags(configuration, typeof(MyModuleFeatures).Assembly)` after
   `AddAPI()` in each service whose flags should be overridable (it throws when called before).
2. In that service's migrations project, set `DesignTimeDbContextOptions.EnableFeatureFlagOverrides = true`
   in the design-time factory, add a migration (for example `AddFeatureFlagOverrides`) and apply it.
   It creates `FeatureFlagOverrides` (the flag name as the key, mode, percentage, targeted users and
   groups, a required reason, and the audit and soft-delete columns).
3. Grant `features:manage` (`AdministrationPermissions.ManageFeatures`) to the operator role, derive a
   routed controller from `FeatureFlagsControllerBase`, and give the `FeatureFlagAdmin` page a route
   behind the same permission (`services.AddFeatureFlagAdministrationUI("<api prefix>", ...)` lists
   each service's flags in one table).

```bash
dotnet ef migrations add AddFeatureFlagOverrides -- --datasource <Service>
```

## [1.280.0] - 2026-11-07

**`INativePushSender.SendToUsersAsync` returns `Task<NativePushOutcome>` (breaking, MMCA.Common.Application
and the push adapters; ADR-044).** The framework's own senders (`NullNativePushSender`,
`AzureNotificationHubNativePushSender` and the internal SNS and FCM senders) move with it, so a host
that only calls an adapter registration changes nothing in code.

| Before | After |
|---|---|
| `Task SendToUsersAsync(userIds, title, body, metadata, cancellationToken)` | `Task<NativePushOutcome> SendToUsersAsync(userIds, title, body, metadata, cancellationToken)` |
| a failed send is thrown | a failed send is counted and returned in `NativePushOutcome.FirstFailure`; only the caller's own cancellation propagates |

The mechanical fix for a class of your own that implements `INativePushSender`:

```csharp
// Before
public async Task SendToUsersAsync(IEnumerable<int> userIds, string title, string body,
    Dictionary<string, string>? metadata = null, CancellationToken cancellationToken = default)
{
    await SendAsync(...);
}

// After: change the return type and return an outcome. NativePushOutcome.None when you count
// nothing; NativePushOutcome.From(unit, androidSent, androidFailed, appleSent, appleFailed,
// firstFailure) when you do. Catch a failed send and pass it as firstFailure instead of throwing.
public async Task<NativePushOutcome> SendToUsersAsync(IEnumerable<int> userIds, string title, string body,
    Dictionary<string, string>? metadata = null, CancellationToken cancellationToken = default)
{
    await SendAsync(...);
    return NativePushOutcome.None;
}
```

A test that mocks the interface returns an outcome too
(`.ReturnsAsync(NativePushOutcome.None)`); a loose Moq mock otherwise returns null.

**One migration on the Notification database** of every host that maps `PushNotification` (the
`Notification` data source, or the default database when the host configures none): five nullable
columns on `Notification.PushNotification`: four `int` columns, `AndroidSent`, `AndroidFailed`,
`AppleSent` and `AppleFailed`, and `NativeDeliveryUnit` (a string of at most 20 characters), with no
default and no backfill (null reads as "not recorded", shown as "-").

```bash
dotnet ef migrations add AddPushNotificationNativeOutcome -- --datasource Notification
```

**Support access log: one migration on the grant-store database, a controller to subclass, and
the erasure store to forward.** A host that does not enable `ViewAs` changes nothing.

1. **Migration (the service that holds the grant store only).** `ViewAsGrants` gains two nullable
   columns, `StaffDisplay` and `TargetDisplay`, each a string of at most 256 characters
   (`nvarchar(256) NULL` on SQL Server). In the migrations project that already sets
   `DesignTimeDbContextOptions.EnableViewAsGrants = true`, add a migration (for example
   `AddViewAsGrantDisplays`) and apply it. Existing rows keep both columns `NULL` and show
   "Email not on record" in the log until they age out. A service with `ViewAs:HostsGrantStore` false maps
   no grant table and needs no migration.
2. **Controller.** Subclass `ViewAsGrantsAdminControllerBase` with the route the UI client calls,
   on the service that holds the grant store:

   ```csharp
   [ApiController]
   [Route("Admin/ViewAsGrants")]
   [ApiVersion("1.0")]
   public sealed class AdminViewAsGrantsController : ViewAsGrantsAdminControllerBase;
   ```

   It requires `users:manage`, so whoever can manage users can read the log.
3. **Erasure.** A `DeleteUserHandlerBase` subclass injects `IViewAsGrantStore? viewAsGrants = null`
   and forwards it as the base constructor's new trailing argument (name it when the subclass skips
   `timeProvider`: `viewAsGrants: viewAsGrants`). Without it the erased account's email stays on its
   grants until the retention sweep.
4. **UI (optional).** Call `services.AddSupportAccessLogUI()` after `AddUIShared`, add a page that
   renders `<SupportAccessLog />` behind your `users:manage` gate, and a navigation entry for it.

## [1.279.0] - 2026-11-07

**Read-only view-as in a multi-service host: set `ViewAs:HostsGrantStore` per service.** A single
host changes nothing (`HostsGrantStore` defaults to `true`). A host that runs its modules as separate
services behind a gateway (Identity plus others) and turns view-as on configures each service:

| Service | `ViewAs:Enabled` | `ViewAs:HostsGrantStore` | Migrations project |
|---|---|---|---|
| Identity (holds the `ViewAsGrants` table) | `true` | `true` (the default; leave it out) | `DesignTimeDbContextOptions.EnableViewAsGrants = true` and the `AddViewAsGrants` migration, as in 1.278.0 |
| Every other service that serves the web UI's API calls | `true` | `false` | nothing; `EnableViewAsGrants` stays `false`, so no grant table and no migration |

`ViewAs:DataSourceName` matters only on the Identity service. A service left with `ViewAs:Enabled`
false keeps refusing every view-as token with 401, so a call to it ends the view; turn it on wherever
the viewed user's pages call.

**All services must share one distributed cache** (the same Redis, or another shared `ICacheService`
backend). The Identity service's `POST auth/view-as/end` writes a grant-ended marker to it, and the
other services read that marker from the shared store; with a process-local cache per service an
ended view would stay usable on the other services until the token expires (at most 15 minutes).
The check fails closed: a service whose cache read fails, or that registers no `ICacheService`,
refuses view-as requests. Nothing else changes: no endpoint, proxy setting or cross-service call is
added, and the `IViewAsSubjectResolver` and `users:view-as` grant stay on the Identity service only.

## [1.278.0] - 2026-11-07

**`INativePushSender.BroadcastAsync` is removed (breaking, MMCA.Common.Application and the push
adapters).** The interface keeps `SendToUsersAsync` only, and the method is gone from
`NullNativePushSender` (MMCA.Common.Infrastructure), `AzureNotificationHubNativePushSender`
(MMCA.Common.Azure) and the internal SNS (MMCA.Common.Aws) and FCM (MMCA.Common.Gcp) senders.

| Removed | Replacement |
|---|---|
| `INativePushSender.BroadcastAsync(title, body, metadata, cancellationToken)` | none; send to the target users with `SendToUsersAsync` |
| `NullNativePushSender.BroadcastAsync`, `AzureNotificationHubNativePushSender.BroadcastAsync` | none |

The mechanical fix: a class of your own that implements `INativePushSender` (a test fake included)
deletes its `BroadcastAsync` method, and a call to it is removed or replaced by `SendToUsersAsync`
over the intended recipients. MMCA.ADC, MMCA.Store and MMCA.Helpdesk do not call it.

**The broadcast topic settings are removed (breaking for configuration, MMCA.Common.Aws and
MMCA.Common.Gcp).** With no broadcast, the push adapters no longer subscribe devices to a topic.

| Removed configuration key | Action |
|---|---|
| `NativePush:Sns:BroadcastTopicArn` | delete the key; the SNS topic and its subscriptions can be deleted |
| `NativePush:Fcm:BroadcastTopic` | delete the key; tokens left subscribed to the FCM topic receive nothing from it |

A leftover key is ignored, so nothing fails if it stays, but it no longer counts toward a complete
section: the SNS adapter now needs only `InstallationsTable` and a platform application, and the FCM
adapter only `ProjectId` and `InstallationsCollection`. The SNS identity can drop `sns:Subscribe`,
`sns:Unsubscribe` and `sns:Publish` on the topic. Existing DynamoDB rows keep a `SubscriptionArn`
attribute the adapter now ignores; no migration is needed.

**Sign-in history adds one column to `RefreshSessions`, so the database that holds it needs a
migration.** `ApplyRefreshSessionConfiguration` (and so `ApplicationDbContext` with
`RefreshSessions:Enabled`) maps a nullable `SignInId` (`uniqueidentifier NULL` on SQL Server, `uuid`
on PostgreSQL, `TEXT` on SQLite; Cosmos DB never maps the table) and a non-unique index
`IX_RefreshSessions_UserId_SignInId` over `(UserId, SignInId, CreatedAt)`, which answers the history's
per-sign-in aggregate from the index.

The fix:

1. **Generate one migration for the Identity database** (the source `RefreshSessions:DataSourceName`
   names), for example `dotnet ef migrations add AddRefreshSessionSignInId -- --datasource <Name>`.
   It holds exactly one `AddColumn<Guid>` (`SignInId`, nullable) and one `CreateIndex`
   (`IX_RefreshSessions_UserId_SignInId`). Anything else in the diff is unrelated model drift:
   investigate it before committing.
2. **Deploy it as usual.** The change is expand-only, with no data rewrite: rows written before it
   hold null and each one that was not rotated away shows as its own sign-in until the retention
   sweep (`RefreshSessions:RetentionDays`) removes it, and a successor minted from such a row opens a
   new sign-in. An older instance in a rolling deploy ignores the column.

A hand-written `IAuthUIService`, `IUserAdminUIService<TUserDto>`, `IAuthSessionIssuer`,
`IAuthenticationService` or `IUserSessionsAdministrationService` (a test fake) implements the new
`GetSignInsAsync` / `ListSignInsAsync` member, and a hand-written `IRefreshSessionStore` implements
`GetRecentSignInsAsync` (aggregate in the store, bounded by `maxSignIns`, never by row count); a Moq mock of `IAuthUIService` behind the signed-in
devices page sets up `GetSignInsAsync`, which that page now calls.

**Read-only view-as (ADR-137) is off by default; a host that turns it on needs one more migration
and four wiring steps.** With `ViewAs:Enabled` false (the default) there is no table, the grant and
end endpoints answer 404, and the always-present `ViewAsGuard` step refuses any view-as token (an
ordinary request pays one claim lookup). To enable it:

1. **Configuration.** `"ViewAs": { "Enabled": true }` on the Identity host (`RetentionDays` defaults
   to 90, `DataSourceName` to `Default`; point it at the source `RefreshSessions:DataSourceName`
   names).
2. **Migration.** With `ViewAs:Enabled` true the Identity context maps `ViewAsGrants` (`Id` Guid key,
   `StaffUserId`, `TargetUserId`, `Reason` nvarchar(500), `GrantedAt`, `ExpiresAt`, `EndedAt` NULL,
   indexes `IX_ViewAsGrants_TargetUserId_GrantedAt` and `IX_ViewAsGrants_GrantedAt`). Set
   `DesignTimeDbContextOptions.EnableViewAsGrants = true` in that database's migrations project and
   run `dotnet ef migrations add AddViewAsGrants -- --datasource <Name>`; the diff is one
   `CreateTable` and two `CreateIndex`. Expand-only.
3. **Code.** Register an `IViewAsSubjectResolver` over the app's `User` (email, role, display name,
   soft-deleted flag; read deleted rows too), and grant `AdministrationPermissions.ViewAsUsers`
   (`users:view-as`) to the staff role that also holds `users:manage`. An account holding
   `users:view-as` can never be viewed.
4. **Web UI.** Place `<ViewAsButton UserId="..." />` on the admin user page (set `UsersRoute` when the
   admin controller is not routed at `Admin/Users`). `MainLayout` already renders `ViewAsBanner`. The
   button and the banner need the same-origin API proxy (`AddCommonSameOriginApiProxy`); nothing in the
   proxy configuration changes (`SameOriginApiProxy:ViewAsEndPath` defaults to `auth/view-as/end`).
   MAUI does not offer view-as.

Also: `AuthSessionIssuer` and `UserSessionsAdministrationService` take an optional trailing
`IViewAsGrantStore` (code that constructs them by hand still compiles), and `MiddlewarePipelineStepNames`
gains `ViewAsGuard` after `SoftDeletedUserFilter`.

## [1.277.0] - 2026-11-04

**A Redis-backed host must call `AddCommonHybridCache` (breaking, MMCA.Common.Infrastructure).** The
distributed-only cache service is removed. `AddCaching` (and so `AddInfrastructure`) registers the
in-process `MemoryCacheService`; when a non-memory `IDistributedCache` is registered and nothing
replaced that registration, resolving `ICacheService` throws `InvalidOperationException` naming the
call. The fix is one line next to `builder.AddRedisCaching()`:

```csharp
builder.AddRedisCaching();
builder.Services.AddCommonHybridCacheWhenRedisConfigured(builder.Configuration);
```

MMCA.ADC and MMCA.Store already do this in every service host; MMCA.Helpdesk registers no Redis.

**`ICacheService.RemoveByPrefixAsync` requires a `:` boundary (breaking, every shipped store).** The
prefix must be empty (every entry) or end with `:`; anything else throws `ArgumentException`. Every
`ICacheInvalidating.CachePrefix` the framework produces (`{typeof(TEntity).FullName}:`, tenant-scoped
as `t:{tenantId}:{...}:`) already qualifies. A command of your own whose `CachePrefix` stops
mid-segment (`"product"`) appends the `:` (`"product:"`), which is also what its query keys must
start with. A hand-written `ICacheService` (a test fake) is unaffected: the interface signature did
not change.

**Rolling deploy.** While replicas on the previous release (SCAN-based invalidation) and this release run side by side, neither sees the others invalidations: an old replica does not read generation tokens and a new replicas entries are not under the keys an old replica scans, so an entry can stay stale on an old replica until its TTL for the length of the rollout.

**`Cache:LocalCacheDuration` must be at least one second when set.** A smaller value now fails options validation at startup.

**`PermissionGrants:CacheSeconds` defaults to 30 (was 300).** A host that wants the old interval sets
`Authentication:PermissionGrants:CacheSeconds` to `300`. Nothing else changes.

## [1.273.0] - 2026-11-01

**`MauiTokenStorageService` is removed (breaking, MMCA.Common.UI.Maui).** `AddCommonMauiTokenStorage()`
now registers `SecureStoreTokenStorageService` (MMCA.Common.UI, `MMCA.Common.UI.Services.Auth.Tokens`),
which also ends a session the server refused instead of retrying it. A head that only calls
`AddCommonMauiTokenStorage()` needs no change; one that named `MauiTokenStorageService` directly
registers through that call instead.

**Duplicate-email registration goes to sign-in (breaking for E2E subclasses, MMCA.Common.Testing.E2E).**

| Removed or renamed | Replacement |
|---|---|
| `RegisterPage.EmailAlreadyRegisteredAlert` | `LoginPage.ExistingAccountNotice` (and `LoginPage.ResetPasswordButton`) |
| `UserRegistrationTestsBase.Register_WithDuplicateEmail_ShouldShowError` | `Register_WithDuplicateEmail_ShouldGoToSignInWithTheAddressPrefilled` |
| resource keys `Auth.Register.EmailAlreadyRegistered`, `Auth.Register.ResetPassword` | `Auth.Login.ExistingAccount`, `Auth.Login.ResetPassword` |

A subclass that inherits the base facts needs no change. A test of your own that asserted the old
`email-already-registered` alert on `/register` now asserts the `/login` URL and
`login-existing-account` instead.

**`AuthSessionIssuer` gains an optional `ILogger` constructor parameter.** Source-compatible: code
that constructs it directly recompiles unchanged.

## [1.261.0] - 2026-10-25

**A refresh token already swept by reuse detection fails alone (behaviour change, no code
change).** `AuthSessionIssuer` now answers a refresh token whose session row was revoked with
`RefreshSession.ReasonReuseDetected` exactly like a signed-out or cap-evicted one: that request
fails with `Auth.InvalidRefreshToken` and nothing else is revoked. Before, presenting such a token
revoked every live session the user had re-established since the reuse event. A rotated token
presented past the reuse grace still revokes the whole family (BR-206). A consumer that asserts
the old cascade in its own tests (a ReuseDetected row revoking the user's other sessions) inverts
that assertion; nothing else changes.

## [1.259.0] - 2026-10-25

**Image normalization leaves the framework (breaking).** MMCA.Common.Infrastructure no longer
depends on SkiaSharp, whose native libraries were copied into every consuming project.

| Removed | Replacement |
|---|---|
| `MMCA.Common.Application.Interfaces.Infrastructure.Storage.IImageProcessor` | your application's own interface |
| `MMCA.Common.Infrastructure.Storage.SkiaSharpImageProcessor` | your application's own implementation |
| the `IImageProcessor` registration in `AddInfrastructure` | your application's own registration |

The mechanical fix, only for an application that resolves `IImageProcessor`:

1. Declare the interface in the application layer of the module that normalizes images, and copy
   the 1.258.0 `SkiaSharpImageProcessor` (and its tests) into that module's infrastructure layer.
2. Reference `SkiaSharp` there with `ExcludeAssets="native"`, and reference the native packages
   (`SkiaSharp.NativeAssets.Linux.NoDependencies`, plus `SkiaSharp.NativeAssets.Win32` for local
   Windows runs) only from the host that processes images and from the processor's own tests. A
   ReadyToRun or RID-specific publish then ships a single platform's native library.
3. Register the implementation in that module's dependency injection.

`ImageContentSniffer` is unchanged. An application that never resolved `IImageProcessor` needs
no change.

## [1.258.0] - 2026-10-25

**Image normalization runs on SkiaSharp (breaking).** MMCA.Common.Infrastructure drops
SixLabors.ImageSharp for SkiaSharp (MIT).

| Removed | Replacement |
|---|---|
| `MMCA.Common.Infrastructure.Storage.ImageSharpImageProcessor` | `MMCA.Common.Infrastructure.Storage.SkiaSharpImageProcessor` (same constants, same `IImageProcessor` behavior) |
| `DependencyVersionTestsBase.ImageSharpPackageIds` | none (the ImageSharp pin is gone) |
| `DependencyVersionTestsBase.ImageSharp_MustNotExceed_MajorVersion3()` | none |

The mechanical fix:

1. Code that resolves `IImageProcessor` from DI needs no change. Code that names
   `ImageSharpImageProcessor` directly renames it to `SkiaSharpImageProcessor`.
2. A `DependencyVersionTestsBase` subclass that overrides `ImageSharpPackageIds` deletes the override.
3. Delete the five ImageSharp `NuGetAuditSuppress` entries (GHSA-j9gm-c75j-xc9q, GHSA-jjfr-hcj7-qf5w,
   GHSA-wmxv-xphr-5c9g, GHSA-j3p4-wp97-rph4, GHSA-gwg2-r3hj-4w44) from `Directory.Build.props`.
4. Linux hosts need no extra package: `SkiaSharp.NativeAssets.Linux.NoDependencies` arrives
   transitively with MMCA.Common.Infrastructure. Regenerate `packages.lock.json` files.

## [1.256.0] - 2026-10-24

No consumer change. The `FileStorage` row of the 1.255.0 startup-tripwire table no longer applies:
a non-blank `FileStorage` section without a storage adapter call now starts normally, and an upload
on such a host fails with `FileStorage.NotConfigured` as it did before 1.255.0. A host that removed or
blanked a shared `FileStorage` section only to get past the 1.255.0 check can restore it.

## [1.255.0] - 2026-10-24

**The core packages are cloud-neutral (breaking).** Every Azure dependency moves out of
MMCA.Common.Infrastructure, MMCA.Common.Aspire, MMCA.Common.API and MMCA.Common.Testing into two new
packages, `MMCA.Common.Azure` and `MMCA.Common.Testing.Azure`; the new `MMCA.Common.Aws` is the AWS
counterpart. No shim or `[Obsolete]` alias is left behind. Configuration sections and keys are
unchanged.

| Old | New |
|-----|-----|
| `builder.AddCommonKeyVaultConfiguration()` (MMCA.Common.Aspire, `KeyVaultConfigurationExtensions`) | `builder.AddAzureKeyVaultConfiguration()` (MMCA.Common.Azure, `AzureKeyVaultConfigurationExtensions`) |
| `builder.AddCommonDataProtection()` (MMCA.Common.Aspire, `DataProtectionExtensions`) | `builder.AddAzureDataProtection()` (MMCA.Common.Azure, `AzureDataProtectionExtensions`) |
| Azure Monitor wired by `AddServiceDefaults()` when `APPLICATIONINSIGHTS_CONNECTION_STRING` is set | `builder.AddAzureMonitorExporter()` (MMCA.Common.Azure), AFTER `builder.AddServiceDefaults()` |
| `services.AddNativePushNotifications(configuration)` (MMCA.Common.Infrastructure) | `services.AddAzureNotificationHubsPush(configuration)` (MMCA.Common.Azure) |
| `services.AddAzureBlobFileStorage(configuration)` (MMCA.Common.Infrastructure) | Same call, now `MMCA.Common.Azure.AzureServiceCollectionExtensions` |
| Azure Service Bus built into `AddBrokerMessaging` | `services.AddAzureServiceBusTransport()` (MMCA.Common.Azure), BEFORE `AddBrokerMessaging` |
| `MMCA.Common.Infrastructure.Storage.FileStorageSettings` | `MMCA.Common.Azure.Storage.AzureBlobFileStorageSettings` |
| `MMCA.Common.Infrastructure.Storage.AzureBlobFileStorageService` | `MMCA.Common.Azure.Storage.AzureBlobFileStorageService` |
| `MMCA.Common.Infrastructure.Notifications.Push.NativePushSettings` | `MMCA.Common.Azure.Notifications.AzureNotificationHubSettings` |
| `MMCA.Common.Infrastructure.Notifications.Push.AzureNotificationHubNativePushSender` | `MMCA.Common.Azure.Notifications.AzureNotificationHubNativePushSender` |
| `MMCA.Common.Infrastructure.Notifications.Push.AzureNotificationHubDeviceRegistrar` | `MMCA.Common.Azure.Notifications.AzureNotificationHubDeviceRegistrar` |
| `MMCA.Common.Testing.Fixtures.ServiceBusEmulatorFixtureBase` | `MMCA.Common.Testing.Azure.Fixtures.ServiceBusEmulatorFixtureBase` (package MMCA.Common.Testing.Azure) |
| `MessageBusProvider` enum, `MessageBusSettings.Provider` of that type | `string` `MessageBusSettings.Provider`; constants `MessageBusProviders.InProcess` / `RabbitMq` (`MMCA.Common.Infrastructure.Messaging.Transports`) |
| `MessageBusSettings.RedeliveryIntervalsSeconds` defaulting to `[60, 600, 3600]` | `IReadOnlyList<int>?`, `null` when unconfigured; default in `MessageBusSettings.DefaultRedeliveryIntervalsSeconds`; effective list from `BrokerTransportPolicies.BuildRedeliveryIntervals(settings)` |
| `Microsoft.Data.SqlClient.Extensions.Azure` through MMCA.Common.Infrastructure | Through MMCA.Common.Azure only |

The `MessageBus:Provider` values are unchanged (`InProcess`, `RabbitMq`, `AzureServiceBus`, and the new
`AmazonSqs`), compared case-insensitively; a blank value means `InProcess` and a numeric value such as
`"2"` is no longer accepted. An unknown name now fails at `AddBrokerMessaging`, not when
`AddInfrastructure` binds the section.

**Configured redelivery intervals replace the default (behavior change).** The configuration binder
appended a configured `MessageBus:RedeliveryIntervalsSeconds` to the property's `[60, 600, 3600]`
initializer, so `[60, 300, 900]` bound as `{60, 600, 3600, 60, 300, 900}` and `[0]` never turned
redelivery off. A host that sets the key now gets exactly that list. On Amazon SQS an unconfigured
list defaults to `[60, 300, 900]`, and a configured interval over 900 seconds fails `AddBrokerMessaging`.

**Configuration that asks for a missing adapter now fails at startup, naming the call.**

| Configuration | Required call |
|---------------|---------------|
| `APPLICATIONINSIGHTS_CONNECTION_STRING` set | `builder.AddAzureMonitorExporter()` |
| `KeyVault:Uri` set | `builder.AddAzureKeyVaultConfiguration()` |
| `DataProtection:BlobStorageUri` set | `builder.AddAzureDataProtection()` |
| Any non-blank value under `FileStorage` | `services.AddAzureBlobFileStorage(configuration)` or `services.AddS3FileStorage(configuration)`, with a complete section |
| `NativePush:Enabled=true` | `services.AddAzureNotificationHubsPush(configuration)`, with a complete section |
| `MessageBus:Provider=AzureServiceBus` | `services.AddAzureServiceBusTransport()` before `AddBrokerMessaging` (fails at registration) |
| `MessageBus:Provider=AmazonSqs` | `services.AddAmazonSqsTransport()` before `AddBrokerMessaging` (fails at registration) |

The first five run as `ValidateOnStart` validators (the first three registered by `AddServiceDefaults()`,
the other two by `AddInfrastructure`). A section holding only blank placeholders (an appsettings.json
with `"ContainerName": ""`) stays silent.

The fix, per host:

1. **Package reference.** Every host that runs on Azure, and every process that connects to SQL
   Server with `Authentication=Active Directory ...` (services, migration bundles, tools), references
   `MMCA.Common.Azure`. A broker-parity test project that uses the Service Bus emulator fixture
   references `MMCA.Common.Testing.Azure`; MMCA.Common.Testing no longer brings Testcontainers.ServiceBus,
   Azure.Messaging.ServiceBus or MassTransit.Azure.ServiceBus.Core.
2. **Usings.** Add `using MMCA.Common.Azure;` where the registration calls are made, and re-qualify the
   moved types per the table (`MMCA.Common.Azure.Storage`, `MMCA.Common.Azure.Notifications`,
   `MMCA.Common.Testing.Azure.Fixtures`, `MMCA.Common.Infrastructure.Messaging.Transports`).
3. **Renamed calls.** `AddCommonKeyVaultConfiguration()` -> `AddAzureKeyVaultConfiguration()`,
   `AddCommonDataProtection()` -> `AddAzureDataProtection()`,
   `AddNativePushNotifications(configuration)` -> `AddAzureNotificationHubsPush(configuration)`.
4. **Two new calls.** `builder.AddAzureMonitorExporter();` directly after `builder.AddServiceDefaults();`
   in every host that receives `APPLICATIONINSIGHTS_CONNECTION_STRING` (called before
   `AddServiceDefaults()` it throws), and `services.AddAzureServiceBusTransport();` before
   `services.AddBrokerMessaging(...)` in every host whose `MessageBus:Provider` can be `AzureServiceBus`
   (production, and a development stack whose AppHost selects the emulator).
5. **Provider comparisons.** Replace `settings.Provider == MessageBusProvider.X` with a
   case-insensitive string comparison or `MessageBusProviders.*`.
6. **Redelivery intervals.** A host that configured `MessageBus:RedeliveryIntervalsSeconds` checks the
   list is the complete one it wants; code that read the property for the effective intervals calls
   `BrokerTransportPolicies.BuildRedeliveryIntervals(settings)`.
7. **Lock files.** Regenerate `packages.lock.json` in package mode (`dotnet restore <slnx>
   --force-evaluate`, `local.props` set aside).

To run on AWS instead, reference `MMCA.Common.Aws` and call `services.AddS3FileStorage(configuration)`
(`FileStorage:Bucket` plus `Region` or `ServiceUrl`) and `services.AddAmazonSqsTransport()` with
`MessageBus:Provider=AmazonSqs` and `MessageBus:AmazonSqs:Region`.

## [1.254.0] - 2026-10-24

**Breaking (MMCA.Common.Infrastructure):** `AddTypedServiceClient` is removed. gRPC through
`AddTypedGrpcClient<TClient>` is the supported client between services.

| Old | New |
|---|---|
| `services.AddTypedServiceClient<TInterface, TImplementation>(serviceName)` | `services.AddHttpClient<TInterface, TImplementation>(...)` followed by `.AddStandardResilienceHandler()` |

## [1.252.0] - 2026-10-23

**`IWriteRepository.UpdateAsync` and `UpdateRange` are removed (breaking).** A tracked aggregate
already saves its changes on `SaveChangesAsync`, and on an untracked entity the two methods called
`DbSet.Update`, which marks every column modified and invites a lost update. No consumer called them.

| Removed | Use instead |
|---------|-------------|
| `IWriteRepository<TEntity, TIdentifierType>.UpdateAsync(TEntity, CancellationToken)` | Load the aggregate tracked, change it through its own methods, then `SaveChangesAsync` |
| `IWriteRepository<TEntity, TIdentifierType>.UpdateRange(IEnumerable<TEntity>)` | The same, per aggregate |

The fix: none for production code. A hand-written test fake that implemented the two members keeps
compiling (they become ordinary public methods); delete them.

**The one-argument `ResultUiExtensions.TryGetValue` is removed (breaking).** `Result<T>.TryGetValue`
is now an instance method, and C# binds an instance method ahead of an extension, so every existing
`result.TryGetValue(out var value)` call already resolves to it and no call site changes. Two
differences to know:

1. A SUCCESS carrying a null value returns `true` with a null `value` (the extension returned
   `false`). The framework's own client services never produce that shape: a 2xx with no body fails
   with `Http.EmptyResponse`.
2. On a `Result<T?>` the value stays nullable in the success branch, so the compiler may now ask for
   a null check (CS8602 and friends under `TreatWarningsAsErrors`). Add the check; do not suppress it
   with `!`, since that null is real.

The three-argument overload, `TryGetValue(out value, out errors)`, is unchanged.

**`GrpcResilienceDefaults` is removed (breaking); its values live in `HttpResilienceDefaults`.** Every
resilience number is now in one class, with the east-west gRPC path's own values `Grpc`-prefixed.

| Removed | Use instead |
|---------|-------------|
| `GrpcResilienceDefaults.AttemptTimeout` | `HttpResilienceDefaults.GrpcAttemptTimeout` |
| `GrpcResilienceDefaults.TotalRequestTimeout` | `HttpResilienceDefaults.GrpcTotalRequestTimeout` |
| `GrpcResilienceDefaults.FailureRatio` | `HttpResilienceDefaults.GrpcCircuitBreakerFailureRatio` |
| `GrpcResilienceDefaults.MinimumThroughput` | `HttpResilienceDefaults.GrpcCircuitBreakerMinimumThroughput` |
| `GrpcResilienceDefaults.BreakDuration` | `HttpResilienceDefaults.GrpcCircuitBreakerBreakDuration` |
| `GrpcResilienceDefaults.SamplingDuration` | `HttpResilienceDefaults.CircuitBreakerSamplingDuration` |
| `GrpcResilienceDefaults.MaxRetryAttempts` | `HttpResilienceDefaults.MaxRetryAttempts` |

The fix: replace the type and member names per the table. `AddTypedGrpcClient<TClient>(serviceName)`
keeps compiling unchanged; its new optional `configureResilience` callback runs after the framework
defaults, so to give one slow edge a longer budget pass only what differs, for example
`options => options.AttemptTimeout.Timeout = TimeSpan.FromSeconds(15)` (keep
`CircuitBreaker.SamplingDuration` at least twice the attempt timeout; the library validates it).

**Password hashes carry their own work factor (no action needed to keep signing in).** New hashes
are 69 bytes (version byte, iteration count, digest) at 210,000 iterations; existing 64-byte hashes
keep verifying at 600,000. To upgrade stored hashes as users sign in, implement
`IPasswordRehashableUser` on the Identity `User` aggregate: a `RehashPassword(hash, salt)` that
replaces the two fields with the same invariants as `ChangePassword` but raises NO domain event.
Without it, legacy hashes simply stay legacy. A column sized for exactly 64 bytes would truncate the
new hash, so confirm the `PasswordHash` column has no fixed length of 64.

## [1.251.0] - 2026-10-23

**`ViewerTimeZone.Format` renders an empty string until the browser zone is read.** Before, it
painted UTC during prerender and the first interactive render. A page that calls
`EnsureResolvedAsync` from `OnAfterRenderAsync(firstRender)` and re-renders on `true` needs no
change: the call now answers `true` on the first resolution even when the zone stays UTC. A bUnit
test that asserts a formatted time must let that first-render call run (loose JSInterop, or a
`getTimeZone` setup on `./_content/MMCA.Common.UI/time-zone.js`). It must not read the markup of a
render the call has not reached yet.

**Adopting `EmptyConfirmed` on a `DataGridListPageBase` page** (U-35): pass the base's
`EmptyConfirmed` to `ListNoRecordsContent`, and AND in any scope the page itself still waits on.

```razor
<ListNoRecordsContent LoadFailed="LoadFailed" EmptyConfirmed="EmptyConfirmed" EmptyMessage="..." OnRetry="..." />
```

A presentational child that receives the page's flags as parameters takes it as one more
`[Parameter] public bool EmptyConfirmed`, replacing a gate computed from `!Loading && !LoadFailed`.

**`DeepLinkDispatcher` delivers each route to one listener** (A-27): the most recently subscribed
one still attached, not every subscriber, and the same route published again within 2 seconds is
dropped. No call site changes. A test
that subscribed two handlers and expected both to fire now sees only the newer one; a test that
publishes the same route twice must advance a `FakeTimeProvider` passed to the new
`DeepLinkDispatcher(TimeProvider)` constructor past `2 s` between the calls.

## [1.250.0] - 2026-10-21

**The role administration controls are named so that the name contains the visible text (WCAG
2.5.3 Label in Name).** A test or page object that located them by the old accessible name finds
nothing.

| Control | Old accessible name | New accessible name |
|---------|---------------------|---------------------|
| `RoleAdminList` edit link (`data-testid="edit-role"`) | `Edit the stored permissions of {role}` | `Edit permissions for {role}` |
| `RoleAdminEdit` save button (`data-testid="save-permissions"`) | `Save the stored permissions of {role}` | `Save permissions` (the visible text) |

The Spanish names follow the same shape: Editar permisos de {role} for the edit link, Guardar
permisos for the save button, and the Sessions page's per-device sign-out button now reads
Cerrar sesi&oacute;n en {device} (it inserted an article into the visible phrase before). The English
per-device sign-out name (`Sign out of {device}`) is unchanged.

The fix:

1. **A consumer test or page object** that selects these controls by accessible name switches to the
   new name, or better, to the unchanged `data-testid`. `MMCA.Common.Testing.E2E`'s `RoleAdminPage`
   already selects by `data-testid`, so anything going through it needs no change.
2. **A consumer that passes its own `Localizer` to `RoleAdminEdit` carrying `Aria.Save`** deletes
   that key; nothing reads it any more. One that overrides `RoleAdminList`'s `Aria.Edit` keeps the
   override only if its value still contains its `Action.Edit` text, or axe fails the page again.

**`ClickableCard.AriaLabel` is removed (breaking).** An interactive `ClickableCard` (the card body of
`MobileCardList` and `MobileInfiniteScrollList`) is always named by its own content, because an
`aria-label` that replaced the visible text fails WCAG 2.5.3 Label in Name (axe
`label-content-name-mismatch`). The fix: delete any `AriaLabel="..."` argument on a `ClickableCard` and
make the card content lead with the row title, which is then the accessible name.

## [1.249.0] - 2026-10-21

**Five shared buttons are named by their visible text (WCAG 2.5.3 Label in Name).** Their
`aria-label` no longer differs from what they show, so a test or page object that located them by the
old accessible name finds nothing.

| Old accessible name | New accessible name (visible text) |
|---------------------|------------------------------------|
| `Sign out of your account` | `Logout` |
| `Create your account` | `Create Account` |
| `Send a password reset link` | `Send Reset Link` |
| `Reset your password` | `Reset Password` |
| `Sign out of every device, including this one` | `Sign out everywhere` |

The fix:

1. **A consumer test or page object** that calls `GetByRole(AriaRole.Button, new() { Name = "<old>" })`
   (or a CSS `aria-label` selector) switches to the new name. `MMCA.Common.Testing.E2E` is already
   updated, so anything going through its `E2ETestBase` helpers and Identity page objects needs no change.
2. **A consumer that overrode one of the removed resource keys** (`Common.Button.Logout.Aria`,
   `Auth.Register.CreateAccount.Aria`, `Auth.Forgot.Submit.Aria`, `Auth.Reset.Submit.Aria`,
   `Auth.Sessions.RevokeAll.Aria`) deletes the override; nothing reads it any more.

**A success toast before a forced reload.** A page that calls `Toast.Success(...)` and then
`NavigationManager.NavigateTo(url, forceLoad: true)` loses the toast with the page. Inject
`IPendingToastService` and call `await PendingToasts.QueueAsync(ToastSeverity.Success, message)`
before navigating instead; the shared `MainLayout` already renders `PendingToastHost`, so nothing else
changes. A host with its own layout places `<PendingToastHost />` in it. Pass no token (or
`CancellationToken.None`) when the same action signs the user out of an `[Authorize]` page: the
sign-out disposes the page, which cancels its lifetime token and silently drops the queued toast.

**Lists with an async scope lookup.** A list page whose data source resolves after the grid first
renders (an async scope or tenant lookup) can pass `EmptyConfirmed="false"` to `ListNoRecordsContent`
until the lookup completes, so the grid does not flash its "No ... found." text. Callers that do not
set it keep today's behaviour.

## [1.248.0] - 2026-10-20

**MAUI heads get the Android status bar height before the first paint.** `MainPageBase` appends it to
the web view user agent on Android (`MmcaStatusBar/<css px>`), and `theme-prepaint.js` exposes it as
`--mmca-status-bar-fallback`, because the Android WebView reports `env(safe-area-inset-top)` as 0 on a
cold launch and an edge-to-edge head then draws its app bar under the status bar. Nothing breaks for a
head that ignores it; nothing changes off Android.

| Old (per head) | New |
|-----------------|-----|
| a head-local `BlazorWebViewInitialized` hook appending `MmcaStatusBar/<px>` to the user agent | `MainPageBase` does it on Android |
| an inline `index.html` script setting `--mmca-status-bar-fallback` from that token | `theme-prepaint.js`, which the head already loads |

The fix:

1. **A head whose page derives from `MainPageBase` and loads `theme-prepaint.js`** sizes its status bar
   spacer with `height: max(env(safe-area-inset-top, 0px), var(--mmca-status-bar-fallback, 0px));`.
2. **A head that carried its own hook** (MMCA.Store did) deletes it and its inline `index.html`
   script, or the user agent carries the token twice (harmless, but dead code).

## [1.247.0] - 2026-10-20

**Deferred work carries the raising user's permission claims, so every module database needs a
migration.** `ApplicationDbContext` maps a new `UserPermissions` column (`nvarchar(max) NULL` on SQL
Server: a JSON array of strings, unbounded and never truncated) on both `dbo.OutboxMessages` and
`dbo.InternalCommands`. The broker hop carries the same value as the header
`MessageHeaders.UserPermissions` (`MMCA-User-Permissions`), absent when the user holds no permission
claim. The outbox processor, the internal-command processor and the broker consumer restore it as
`permission` claims, so a command or event authorized by a claim-only grant passes the gate deferred
exactly as it did inline. The `mfa` claim is deliberately not carried: deferred work never satisfies
an `IRequiresMfa` gate.

The fix:

1. **Generate one migration per module database** that persists the outbox and internal-command
   tables (every relational source with a migrations assembly), for example
   `dotnet ef migrations add AddOriginUserPermissions -- --datasource <Name>`. Each holds exactly two
   `AddColumn<string>` calls, `UserPermissions` on `OutboxMessages` and on `InternalCommands`,
   nullable with no length. Anything else in the diff is unrelated model drift: investigate it before
   committing.
2. **Deploy it as usual.** The change is expand-only: old rows and old messages read as "no
   permissions" (the previous behavior), and an older instance in a rolling deploy ignores the new
   column and header.

**Address columns keep the provider's Unicode default.** `OwnsAddress` no longer calls
`IsUnicode(false)` on the columns of the six address properties (`AddressLine1`, `AddressLine2`, `City`,
`State`, `ZipCode`, `Country`), so they map to `nvarchar` on SQL Server with the same lengths and
required-ness.

The fix:

1. **A consumer that hand-overrode the columns to Unicode** after `OwnsAddress` deletes the override
   block. Generate a migration to confirm: the model snapshot must not change for the address columns,
   and nothing is committed.
2. **A consumer on the old `varchar` default** generates a migration that alters the six columns to
   `nvarchar` of the same length. It widens the type only, so existing values convert without loss.

**Eight public signatures change or disappear.**

Old-to-new map:

| Old | New |
|-----|-----|
| `ConfirmTwoFactorEnrollmentHandlerBase(ITwoFactorService twoFactorService, ITwoFactorStore store, ILogger logger)` | `ConfirmTwoFactorEnrollmentHandlerBase(ITwoFactorService twoFactorService, ITwoFactorAuthenticator authenticator, ITwoFactorStore store, ILoginProtectionService loginProtection, ILogger logger)` |
| `DisableTwoFactorHandlerBase(ITwoFactorAuthenticator authenticator, ITwoFactorStore store, ILogger logger)` | `DisableTwoFactorHandlerBase(ITwoFactorAuthenticator authenticator, ITwoFactorStore store, ILoginProtectionService loginProtection, ILogger logger)` |
| `RegenerateRecoveryCodesHandlerBase(ITwoFactorAuthenticator authenticator, ITwoFactorService twoFactorService, ITwoFactorStore store, ILogger logger)` | `RegenerateRecoveryCodesHandlerBase(ITwoFactorAuthenticator authenticator, ITwoFactorService twoFactorService, ITwoFactorStore store, ILoginProtectionService loginProtection, ILogger logger)` |
| `ITwoFactorAuthenticator` without an enrollment check | adds `Task<bool> VerifyEnrollmentCodeAsync(UserIdentifierType userId, string secret, string? code, CancellationToken cancellationToken = default)` |
| `EfInboxStore(IDbContextFactory dbContextFactory, IDataSourceResolver dataSourceResolver, IOptions<OutboxSettings> outboxOptions, ILogger<EfInboxStore> logger, TimeProvider timeProvider)` | `EfInboxStore(IDbContextFactory dbContextFactory, IDataSourceResolver dataSourceResolver, IOptions<OutboxSettings> outboxOptions, ICurrentUserService currentUserService, ILogger<EfInboxStore> logger, TimeProvider timeProvider)` |
| `StronglyTypedIdMappings<TSelf, TValue>.ToNullableValue(TSelf? identifier)` | removed; Mapperly lifts `Nullable<TSelf>` through `ToValue` |
| `StronglyTypedIdMappings<TSelf, TValue>.ToNullableIdentifier(TValue? value)` | removed; Mapperly lifts `Nullable<TValue>` through `ToIdentifier` |
| `override Login.OnAfterRenderAsync(bool firstRender)` (MMCA.Common.UI) | removed; the OAuth attempt is minted at the provider click |

The fix:

1. **Each app's 2FA handler subclass** adds `ILoginProtectionService loginProtection` (namespace
   `MMCA.Common.Application.Auth`, registered by `AddInfrastructure`) to its constructor and passes it
   to the base before the logger; the confirm handler also adds `ITwoFactorAuthenticator
   authenticator` (namespace `MMCA.Common.Application.Auth.TwoFactor`) after the two-factor service.
   A unit test that builds the handler passes a mock of each.
2. **A custom `ITwoFactorAuthenticator`** implements `VerifyEnrollmentCodeAsync`: verify `code`
   against the pending `secret` and accept each time step at most once per account, sharing the
   replay record `ChallengeAsync` uses, with no recovery-code fallback. The shipped
   `TwoFactorAuthenticator` already does. A Moq mock needs no change unless it is strict.
3. **Code that constructs `EfInboxStore` by hand** passes an `ICurrentUserService` (namespace
   `MMCA.Common.Application.Interfaces.Infrastructure.Auth`) as the fourth argument. A host that
   resolves it from DI needs nothing.
4. **A Mapperly mapper that referenced `ToNullableValue` or `ToNullableIdentifier`** through
   `[UseStaticMapper]` or `[MapProperty(Use = ...)]` deletes the reference; the non-nullable
   `ToValue` / `ToIdentifier` pair covers the nullable members.
5. **A `Login` subclass that overrode `OnAfterRenderAsync` and called the base** still compiles; one
   that relied on the attempt being minted at render reads it at the click instead.

**Behavior an app will notice.** No signature changes for these, but a test, a client or an
operator can see the difference.

1. **`fields=` is validated against the DTO.** Each name must resolve through the controller's
   DTO-to-entity map, its field contract or a DTO property, as sort and filter keys do. An entity-only
   name that the DTO does not expose now fails validation (400) instead of returning empty objects; a
   DTO-only computed member is accepted on a projected read. A non-projected or by-id read still also
   requires a writable entity property. Fix a client that sent entity names to send the DTO's.
2. **Second-factor codes have a lockout.** Confirm, disable and regenerate count a wrong code against
   `two-factor:{userId}`, separate from the sign-in counter (keyed by email) and from
   `password-change:{userId}`, so a lockout there never blocks signing in. Confirm answers 409
   `Authentication.TwoFactorAlreadyEnabled` for an account whose factor is already active (disable it
   first), and the code that confirmed enrollment cannot be replayed at the first sign-in challenge. A
   test that confirms twice, or reuses one TOTP code across confirm and sign-in, changes.
3. **Password reset revokes sessions before it applies the password.** `ResetPasswordHandlerBase`
   revokes every live refresh session as soon as the reset token is redeemed, and the revocation
   stands even when the aggregate then rejects the new password. A revoke failure throws: the
   password and the lockout are unchanged, the link is already spent, and the user requests a new one.
   `ChangePasswordHandlerBase` saves the revocation before the explicit password save; that save
   carries the already-mutated user too, so the two are atomic only when users and refresh sessions
   share one data source (see its remarks). Run the app's `ResetPasswordHandlerTests` and
   `ChangePasswordHandlerTests` (or their equivalents): an assertion on call order or save count may change.
4. **`POST /auth/session-cookie` answers 400 for a missing or blank token.** The body is a
   `ValidationProblem` keyed `accessToken` and `refreshToken`, where it used to be a 500; a
   claims-only host still answers 204.
5. **Retries are narrower.** The typed gRPC client retries an `HttpRequestException` only for
   `NameResolutionError`, `ConnectionError` or `SecureConnectionError`. The UI API client resends a
   POST or PATCH without an `Idempotency-Key` only after one of those pre-send failures; GET, PUT,
   DELETE and keyed writes keep the previous retry. A caller that relied on a post-send failure being
   resent sends an `Idempotency-Key` or handles the error.
6. **`PUT /Notifications/Devices` can answer 409 `PushDevice.InstallationConflict`.** An installation
   id tagged to another user is handed over only when the request presents that installation's
   current push channel (the same device changing hands); otherwise the upsert does not overwrite.
   `MauiPushRegistrationService` mints and persists a new installation id on that 409 and retries
   once. A custom client does the same; an app's OpenAPI baseline gains the 409 response.
7. **The Login page's web provider buttons are `<button>`s.** Apple, Google and GitHub no longer
   render `<a href>`; the OAuth attempt is minted at the click (its lifetime starts there, and the
   latest click wins across tabs) and the page navigates with a forced load. The MAUI broker buttons
   are unchanged. An E2E test that selected the anchors or read their `href` selects the button by
   its text.
8. **Notification history is server-paged.** `NotificationList` reads 20 notifications per page
   through `MudPagination` instead of one 50-row read, and a failed load shows an inline error with
   Retry instead of the empty state (the inbox does too).
9. **`DataGridListPageBase.OnRestoredStateAppliedAsync(bool needsReload)` is the restore hook.** A
   list page without a `GridRef` (a card list, say) overrides it and reloads its own data when
   `needsReload` is true, since a state restored late from `sessionStorage` arrives after the first
   load ran with defaults.
10. **The Redis user needs script permission.** `RedisFixedWindowRateLimiter` runs one Lua script
    (`EVAL`/`EVALSHA`); an ACL user without `+@scripting` fails every rate-limited request. Grant it
    before deploying.
11. **The gateway validates its nested settings at startup.** `AddMmcaGateway` (both overloads)
    throws a `ValidationException` at registration for a blank `TraceHeaders.RouteHeaderName` or
    `ClusterHeaderName`, or a blank passive or active `HealthCheckDefaults` policy or active path, and
    the configuration overload re-checks on start through `GatewaySettingsValidator`. A blank value in
    configuration now stops the host instead of failing each proxied request.
12. **`JwtSettings` lifetimes must be at least 1.** A zero or negative
    `AccessTokenExpirationMinutes` or `RefreshTokenExpirationDays` fails startup.
13. **A streamed AI call abandoned early records `canceled`.** `mmca.ai.call.duration` tags a stream
    whose consumer stopped enumerating before its end with outcome `canceled` (it was `success`);
    the usage delivered so far is still counted. A dashboard or alert that keys on the outcome
    tag picks up the new value.
14. **`RedactionPlaceholder` is literal text.** `ContentPolicyGuardrail` inserts
    `ContentPolicySettings.RedactionPlaceholder` verbatim, so a `$1` or `$&` in it is no longer a regex
    substitution.
15. **Key rotation needs `EncryptedStringConverter.MarkForReEncryption`.** Loading an entity and
    saving it does not rewrite an unchanged encrypted column, so its old version byte stays. The
    background re-encryption loads each entity, calls `MarkForReEncryption(context.Entry(entity))`
    (and on each owned entry that holds an encrypted property), then saves.

**The fitness and test bases are stricter.** A consumer subclassing them can see a new failure on
code that passed before (each is a gap the base used to miss); two of them also stop a false report.

1. **`FormsConventionTestsBase`** strips `@* *@` and `<!-- -->` comments before checking the create-form
   and inline password-form markers, so a marker that only appears in a comment fails. Restore the
   real marker.
2. **`KeyboardOperabilityTestsBase`** counts a `box-shadow` as a focus indicator only when it
   differs from the same element's blurred `box-shadow` (the check blurs and refocuses each Tab stop).
   An element whose only indicator was a resting elevation shadow needs a visible focus style.
3. **`MarkupSnapshot`** with `UPDATE_SNAPSHOTS=1` rewrites the baseline and reports a non-match.
   Review and commit the refreshed baseline, then re-run without the variable; a CI job that sets it
   now fails.
4. **`StateManagementConventionTestsBase`** reports only what `AddSingleton` itself registers (a
   scoped call chained after it is no longer reported) and skips only folders with `Testing` as a whole
   dot-separated part, so a folder such as `TestingHelpers` is now scanned.
5. **The inline-style rule** flags `style='...'` and `Style=@expr` as well as `style="..."`, and skips
   `@code` and `@functions` blocks. Move the flagged styles to CSS classes.
6. **`RouteAuthorizationTestsBase`** reads every `AuthorizeAttribute` on a page, own and inherited,
   and passes when any of them names the role. A page that failed only because a policy-only sibling
   attribute came first now passes.
7. **The error catalog** reads codes built through `Error.TooManyRequests`, so they are held to the
   uniqueness and prefix gates. Rename a duplicated or unprefixed code.
8. **`ObservabilityConventionTestsBase`** pairs an alert key with a runbook heading only as a whole
   token: `-alert-{key}`, an optional `-v{digits}` suffix, then the end of the heading, whitespace,
   `(` or a backtick. A key that was satisfied only as a prefix of another alert's heading now reports
   a missing runbook section. The match is `protected static bool HeadingNamesAlert(string heading,
   string key)` for a subclass that pairs its own way.

## [1.246.0] - 2026-10-19

**`PiiConventionTestsBase` checks erasure in both directions.** Two facts and one overridable member
are added to the base.

Old-to-new map:

| Old | New |
|-----|-----|
| an app-local `EveryAnonymizableDomainEntity_IsCoveredBySample` / `PropertiesOverwrittenByAnonymize_MustCarryPii` | inherited from `PiiConventionTestsBase`; the local copies must be deleted (same names, CS0108) |
| an app-local sample table (`Type` to `Func<IAnonymizable>`) | `protected override IReadOnlyDictionary<Type, Func<object>> AnonymizableSamples` |

The fix:

1. **A subclass with its own copies of the two facts** deletes them and their helpers, retypes its
   sample table to `Func<object>`, and exposes it as the `AnonymizableSamples` override. The
   factories keep working unchanged (`static () => X.Create(...).Value!`).
2. **A subclass with no copies** compiles as is. If its module Domain assemblies hold an
   `IAnonymizable` entity, the coverage fact fails until the override has a sample for it. Build the
   sample through the entity's own factory and populate every field `Anonymize()` erases, or the
   reverse fact has nothing to compare.
3. **Then read what the reverse fact reports.** Each `Type.Property` it lists is overwritten by
   `Anonymize()` without `[Pii]`: mark it, add it to the PII inventory, and redact its existing
   audit-trail values with a data-only migration, since the rows written before the marker hold it in
   clear.

## [1.245.0] - 2026-10-19

**Account erasure erases the account's refresh sessions.** `DeleteUserHandlerBase` gains two
optional constructor parameters, and `IRefreshSessionStore` gains one member.

Old-to-new map:

| Old | New |
|-----|-----|
| `DeleteUserHandlerBase(IUnitOfWork unitOfWork, ICacheService cacheService, ILogger logger)` | `DeleteUserHandlerBase(IUnitOfWork unitOfWork, ICacheService cacheService, ILogger logger, IRefreshSessionStore? refreshSessions = null, TimeProvider? timeProvider = null)`; source-compatible, binary-breaking for a compiled subclass |
| `IRefreshSessionStore` with no way to read a user's revoked rows | adds `GetAllByUserAsync(UserIdentifierType userId, CancellationToken cancellationToken = default)`: every row of the user, revoked and expired included, tracked |

The fix:

1. **Each app's `DeleteUserHandler`.** Add `IRefreshSessionStore? refreshSessions = null` (namespace
   `MMCA.Common.Application.Auth`) to the handler's own constructor and pass it to the base as the
   fourth argument; pass the handler's `TimeProvider` as the fifth if it already injects one. The
   default value keeps the handler resolvable on a host that registered no store. A handler that
   forwards nothing still compiles and still deletes, but leaves the session rows un-revoked and
   un-anonymized.
2. **Custom `IRefreshSessionStore` implementations** add `GetAllByUserAsync`: the user's rows, oldest
   first, as tracked instances, so the caller's anonymization is saved. The shipped
   `EFRefreshSessionStore` and `InMemoryRefreshSessionStore` already implement it. A Moq mock needs no
   change unless it is strict.

**The OpenAPI baseline gate also compares parameters and request bodies.** No signature changed, but
`OpenApiContractTestsBase.OpenApiDocument_HasNoBreakingChangesAgainstTheBaseline` (only for a host
that overrides `BaselineDocumentPath`) can now fail on a change the earlier detector let through: a
removed parameter, an optional parameter now required, a new required parameter, a changed parameter
type, a removed request body, a new required request body, or a removed request media type.

The fix: read each new finding. A real break is fixed in the API. A deliberate one is accepted by
regenerating the committed baseline with `MMCA_UPDATE_OPENAPI_BASELINE=1` and committing the result.
Code that switches over `OpenApiBreakingChangeKind` handles the seven new values.

## [1.244.0] - 2026-10-18

**Service tokens are opt-in per gRPC client.** `AddServiceTokenClient` no longer makes every typed
client send the service token; each client that should send it chains `WithServiceToken()`.

Old-to-new map:

| Old | New |
|-----|-----|
| `AddServiceTokenClient(configuration)` attaches the service token on every typed client | registers `IServiceTokenProvider` only; chain `.WithServiceToken()` onto each `AddTypedGrpcClient<TClient>(serviceName)` whose server calls `AddServiceTokenAuthentication` |
| `JwtForwardingClientInterceptor(IHttpContextAccessor, IServiceTokenProvider? serviceTokenProvider = null)` | `JwtForwardingClientInterceptor(IHttpContextAccessor)`; the service token moved to `ServiceTokenClientInterceptor` |

The fix:

1. **Clients.** For each typed gRPC client whose server validates service tokens, chain the opt-in:
   `services.AddTypedGrpcClient<CustomerService.CustomerServiceClient>(serviceName).WithServiceToken();`
   (add `using MMCA.Common.Grpc.Authentication;`). Leave it off every other client. A host that
   calls `WithServiceToken()` must also call `AddServiceTokenClient`, or the client fails on first use.
2. **Interceptor.** Code that constructs `JwtForwardingClientInterceptor` itself passes only the
   `IHttpContextAccessor`. Nothing changes where `AddTypedGrpcClient` registers it.

A host that never called `AddServiceTokenClient` needs no change.

## [1.243.0] - 2026-10-18

**Tenant resolution reads only the claim unless the host opts into the header.** Three
smaller changes ride along:
- A constructor change on `JwtForwardingClientInterceptor`.
- The observability base requires a workbook by default.
- An `[EventName]` fact applies to every integration event.

Old-to-new map:

| Old | New |
|-----|-----|
| `TenancySettings` default `EffectiveResolutionOrder` = `[Claim, Header]` | `[Claim]`; an `X-Tenant-Id` header is ignored unless `Tenancy:ResolutionOrder` lists `Header` |
| `JwtForwardingClientInterceptor(IHttpContextAccessor)` | `JwtForwardingClientInterceptor(IHttpContextAccessor, IServiceTokenProvider? serviceTokenProvider = null)`; source-compatible, binary-breaking for a direct constructor call |
| `ObservabilityConventionTestsBase.RequireWorkbook` default `false` | default `true` |
| `EventConventionTestsBase` with no `[EventName]` fact | adds `IntegrationEvents_ShouldDeclare_EventName` |

The fix:

1. **Tenancy.** Does a host with `Tenancy:Enabled=true` resolve the tenant from the `X-Tenant-Id`
   header? If so, set the order explicitly, for example `"Tenancy": { "ResolutionOrder": [ "Claim", "Header" ] }`.
   Without it, a header-only request is answered 400 "Tenant not resolved". Then subclass
   `TenantResolutionTestsBase` and override `AllowsHeaderResolution => true`, so the opt-in is
   stated in a test. A host that resolves from the claim needs no change.
2. **Interceptor.** Code that constructs `JwtForwardingClientInterceptor` itself must recompile.
   Nothing changes where `AddTypedGrpcClient` registers it.
3. **Workbook.** Does a subclass of `ObservabilityConventionTestsBase` deploy no
   `Microsoft.Insights/workbooks` resource? Then either add the workbook or override
   `RequireWorkbook => false` with a comment that states the reason.
4. **Event names.** Add `[EventName("...")]` to each integration event the new fact reports. The
   attribute is not inherited, so it goes on each concrete event type.

## [1.236.0] - 2026-10-10

**The user-administration roster moves onto the generic paged entity path.** The search-and-role
list path is removed end to end, `IUserAdminDTO` takes its identifier from `IBaseDTO`,
`UserAdminList.FetchPage` becomes required, and `IRefreshSessionStore` gains two members. The
single-account actions (`GET Admin/Users/{userId}`, `{userId}/sessions`, lock, unlock, roles) are
unchanged.

Old-to-new map:

| Old | New |
|-----|-----|
| `UserAdministrationQuery` (MMCA.Common.Application) | removed; the roster is the app's generic paged entity endpoint |
| `IUserAdministrationService<TUserDto>.ListAsync(query)` | removed; delete the implementation (an `EntityQueryService<User, TUserDto>` serves the page) |
| `UsersAdminControllerBase<TUserDto>.GetPagedAsync` (`GET Admin/Users/paged`) and `MaxPageSize` | removed; an `EntityControllerBase` paged action over the user DTO, capped by `ApplicationSettings.MaxPageSize` |
| `IUserAdminUIService<TUserDto>.GetPagedAsync` / `UserAdminService<TUserDto>.GetPagedAsync` | removed; an `IEntityService`-style client's `GetPagedAsync` |
| `IUserAdminDTO.UserId` | `IUserAdminDTO.Id`, inherited from `IBaseDTO<UserIdentifierType>` |
| `UserAdminList<TUser>.FetchPage` optional (null = default path) | `[EditorRequired]`, non-nullable; rendering without it throws `InvalidOperationException` naming `FetchPage` |
| `UserAdminList<TUser>.SearchFilterKey` (`"Search"`) | removed; the search box arrives as `filters["Email"] = ("contains", term)`, or under `Email~search` (`QueryFilterKeys.Alias("Email", QueryFilterKeys.SearchTag)`) when the Email column is also filtered |
| `IRefreshSessionStore` with no roster queries | adds abstract `GetUserIdsWithLiveSessionsAsync(now)` and `CountLiveSessionsByUserAsync(userIds, now)` |

The fix:

1. **Serve the roster generically.** Register an `EntityQueryService<User, TUserDto>` for the user
   DTO and expose its paged endpoint through an `EntityControllerBase` controller gated on the same
   users-management permission as the administration controller. Filtering and sorting then work
   on the DTO's property names with every operator the grid offers.
2. **Make the DTO an `IBaseDTO`.** Rename the DTO's account identifier to `Id` (or add `Id` and map
   it), and drop any explicit `IUserAdminDTO.UserId` implementation. Every `user.UserId` read
   through the interface becomes `user.Id`.
3. **Delete the old list path.** Remove the `ListAsync` implementation from the app's
   `IUserAdministrationService<TUserDto>`, every `UserAdministrationQuery` reference, any
   `GetPagedAsync` override on the `UsersAdminControllerBase` subclass and any reference to its
   `MaxPageSize`.
4. **Pass `FetchPage`.** Every `<UserAdminList>` passes
   `FetchPage="UsersService.GetPagedAsync"` (or a lambda over it) from an `IEntityService`-style
   client of the new endpoint. A delegate that read `filters["Search"]` reads `filters["Email"]`
   and `filters["Email~search"]` instead, or simply forwards the bag unchanged to the generic
   endpoint.
5. **Custom refresh-session stores.** An app with its own `IRefreshSessionStore` implements the two
   new members: live means `RevokedAt` is null and `ExpiresAt` is strictly after `now`; a user
   with no live session is absent from the count dictionary, and duplicate ids count once. The
   framework's EF store and `InMemoryRefreshSessionStore` already implement them.

## [1.232.0] - 2026-10-06

**Behavior changes from the ninth bug-hunt wave.** No public signature is removed or renamed; the
items below either need one mechanical step in a consumer or change what a consumer observes.

1. **`OwnsMoney` precision (L125).** The amount column is now configured `HasPrecision(18, 2)`. A
   consumer that maps `OwnsMoney` gets a model-snapshot change with no schema change on SQL Server
   (the column was already `decimal(18,2)`). Add one migration per affected context and confirm its
   `Up()`/`Down()` are empty, for example
   `dotnet ef migrations add OwnsMoneyPrecision -- --datasource Catalog`; the EF model-drift gate
   fails the version bump until it exists. MMCA.Store needs one for Catalog and one for Sales.
2. **Owned value objects stamp their owner (M181).** Editing only an owned value (an address, a
   money amount) now moves the owner's `LastModifiedOn/By`, re-stamps its `RowVersion` on PostgreSQL
   and SQLite, and writes trail rows named `Navigation.Property` for an `IAuditedEntity` owner. A
   client holding the owner's old concurrency token after such an edit now gets a conflict, as for
   any other update. No code change.
3. **Scoped integration event handlers see the restored origin (M184).** A handler built on
   `ScopedIntegrationEventHandlerBase` now resolves the delivery's tenant, principal and correlation
   id in its own scope: audit stamps name the original user instead of the system sentinel, and on a
   tenancy host its unit of work routes to the original tenant. A handler that relied on running as
   the system user must be reviewed. A scope created inside the delivery with
   `CreateTenantScope(target)` keeps the target's tenant (or the shared source for a tenantless
   target), as before; only a plain `CreateScope()` inherits the delivery's tenant. No code change
   otherwise.
4. **Typed REST clients no longer retry POST or PATCH (M185).** A POST or PATCH through
   `AddTypedServiceClient` that times out or gets a 5xx, 408 or 429 now fails on the first attempt
   instead of being replayed once. Make the endpoint idempotent (`[Idempotent]` plus an
   `Idempotency-Key`) and retry explicitly where a replay is wanted.
5. **Shaped query specifications no longer compose (M179).** `And`/`Or`/`Not` throw
   `ArgumentException` for a `QuerySpecification` that called `AddInclude`, `AddOrderBy`,
   `ApplyPaging`, `WithTracking` or `WithSoftDeleted`. Move the extra predicate into that
   specification's own `Criteria` (or compose plain `Specification` types and pass the shaped one
   alone). No first-party consumer composes one.
6. **Concurrent duplicate push sends (M180).** The losing request of two concurrent sends with the
   same dedup key now gets 409 instead of 200 with the winner's DTO; a retry gets the winner. A
   client that treats 409 as final should retry once on a dedup-keyed send.
7. **Sort column (L120).** A comma-separated `sortColumn` is now 400. Send one column.
8. **Session cookie lifetime (L126).** The cookies now follow `Jwt:RefreshTokenExpirationDays` when
   the host binds `Jwt`. A UI host that does not bind `Jwt` and runs a non-default refresh lifetime
   sets `SessionCookieSettings.Lifetime` (for example in the same `Configure<SessionCookieSettings>`
   call the same-origin proxy uses).
9. **Distributed rate-limit keys (L127).** Only for `RateLimiting:Distributed=true`: the Redis key
   format becomes `rl:{namespace}:{scope}:{partition}:{window}`. The first deploy abandons the
   in-flight counters, so every partition gets one fresh one-minute allowance; the old keys expire on
   their own TTL. Nothing to migrate.
10. **Zero `Money` on the wire (L144).** `{"amount":0,"currency":""}` now deserializes to
    `Money.Zero()` instead of throwing. Only a zero amount may carry the empty code: a non-zero
    amount with an empty currency (`{"amount":5,"currency":""}`) is still a `JsonException`, so a
    400 on the MVC path, as before.
11. **Token storage anonymous grace (L132).** `WasmTokenStorageService` and
    `ServerTokenStorageService` gain a constructor overload with a trailing `TimeProvider?`; the
    existing constructors stay, so nothing breaks at compile or bind time. A definitive "no session"
    (the token endpoint's 401) is remembered for 15 seconds, so a session created in another tab
    shows up within that window; a transient failure is not remembered. A custom `ITokenRefresher`
    on a browser host keeps working (its null is read as "no session"); implement
    `ISessionAwareTokenRefresher` to report transient failures as `TokenAcquisition.Unavailable`.
    The `mmcaAuthSession.getToken` / `mmcaAuthHandoff.getToken` scripts now throw for any failure
    other than a 401, so a host script calling them directly must catch.
12. **User-admin search placeholder (L154).** The placeholder text is now "Search by exact email
    address..." (and the matching Spanish text). An E2E page object that locates the box by its
    placeholder (MMCA.ADC `PageObjects/Identity/UserListPage.cs`) must use the new text.
13. **Proxied traffic and the UI edge limiter (M190).** A proxied request whose last segment has a
    file extension (`/api/report.csv`) now counts against the per-IP window and the concurrency
    ceiling. Proxied hub traffic stays exempt at whatever `SameOriginApiProxy:PathPrefix` the host
    configures.
14. **Path-prefix settings fail fast (M193).** A `GatewayRateLimiting:BypassPathPrefixes` or
    `SecurityHeaders:CredentialPathPrefixes` entry without a leading `/` now fails startup with a
    validation error naming the entry. Add the slash. No first-party consumer sets either list.
15. **Explicit authorization decisions are on by default (L143).**
    `AnonymousEndpointTestsBase.RequireExplicitAuthorizationDecision` now defaults to `true`. A
    subclass that never overrode it gets `Endpoints_DeclareAnAuthorizationDecision` failures naming
    each undecorated controller or routable page: give each an authorization attribute, list it in
    `EndpointsWithoutAuthorizationAttribute`, or override the property to `false` to opt out
    knowingly. The first-party consumers already opt in, so they change nothing.
16. **Module isolation covers Shared and UI as sources (M194).** A module's Shared or UI project
    that references another module's Domain, Application, Infrastructure or Api now fails
    `ModuleInternalLayers_ShouldNotReach_OtherModuleInternalLayers`. Reach the other module through
    its Shared contracts (or its UI for composition) instead.

## [1.231.0] - 2026-10-06

**`ConstructorDependencyCountTestsBase` also fails when a ceiling is loose, `FormsConventionTestsBase`
changes its `RequiredMarkers` default and gains two facts, and an AppHost that keeps a local
`WithSelectedBroker` extension no longer compiles.** No runtime API changes; every item is a test base
or an AppHost helper, and each fix is mechanical.

Old-to-new map:

| Old | New |
|-----|-----|
| `ConstructorDependencyCountTestsBase` fails only above a ceiling | also fails when the widest class of a population sits below its ceiling (`*_ConstructorDependencyCeilingIsTight`) |
| `FormsConventionTestsBase.RequiredMarkers` default: guard markers + `Required="true"` + `RequiredError` | guard markers + `Model="_model"`, `Validation="@_validate"`, `<ErrorSummary`, `Result="_saveResult"`, `Messages="_form?.Errors"`, `Validation.CorrectFollowing` |
| subclass-authored `AdminCreateForms_ReadRequirednessOffTheirModel` and `ProfileForm_KeepsErrorSummaryAndPasswordValidation` | inherited from `FormsConventionTestsBase` (same names; a local copy now hides the base member, CS0108) |
| app-local `BrokerSelection.WithSelectedBroker(attach)` in the AppHost | `MMCA.Common.Aspire.Hosting.BrokerSelection.WithSelectedBroker(attach)` (both imported is an ambiguous call, CS0121) |
| app-local `JwtAudience` (MMCA.ADC: `MMCA.ADC.Identity.Shared.Authorization.JwtAudience`) | `MMCA.Common.API.Startup.Auth.JwtAudience`, same members (a host importing both namespaces gets CS0104) |

The fix:

1. **Constructor-dependency ceilings.** Run the subclass's `*ConstructorDependencyCountTests*`; each
   `*_ConstructorDependencyCeilingIsTight` failure names the ceiling property, its value and the
   observed maximum. Lower the ceiling to that number (MMCA.ADC's service ceiling 10 to 8 and
   MMCA.Store's 9 to 6 at the time of this release; re-check the controller and handler marks the
   same way). Never raise a ceiling to make the fact pass.
2. **Forms convention.** Delete the subclass's `RequiredMarkers` override when it equals the new
   default, and delete its local `AdminCreateForms_ReadRequirednessOffTheirModel`,
   `ProfileForm_KeepsErrorSummaryAndPasswordValidation` and `CountOccurrences`, leaving `Map` and
   `MinimumCreateForms`. A Profile page outside
   `Source/Modules/Identity/{RepoToken}.Identity.UI/Pages/Users/Profile/Profile.razor` overrides
   `ProfileFormPath`. A subclass that relied on the old `Required="true"` default overrides
   `RequiredMarkers` with it explicitly.
3. **Broker selection.** Delete the AppHost's local `BrokerSelection.cs`. Optionally replace the
   hand-written `withBroker` switch with
   `var withBroker = builder.AddSelectedBroker("MYAPP_BROKER", sqlServer);`; the
   `.WithSelectedBroker(withBroker)` calls stay as they are.
4. **JWT audience.** Delete the app-local `JwtAudience` class and its `using`; the hosts already import
   `MMCA.Common.API.Startup.Auth` for `GetRequiredJwtAuthority`, so
   `JwtAudience.RequireConfigured(builder.Configuration[JwtAudience.ConfigKey])` compiles unchanged.
   Keep the old `using` where the file still needs other types from that namespace.

The new bases (`CostTagConventionTestsBase`, `MessageBusBackpressureTestsBase`,
`ForwardedJwtAudienceTestsBase`, `InlineStyleTestsBase`, `LifetimeTokenConventionTestsBase`) change
nothing until a repo subclasses them. `LifetimeTokenConventionTestsBase` fails on every raw
`_cts.Token` read, so migrate those reads to `_cts.LifetimeToken()` (`MMCA.Common.UI.Common`) before
adopting it.

## [1.218.0] - 2026-10-01

**Constructor changes on `AuthenticationServiceBase<TUser>` and six infrastructure services, a
renamed unit-of-work member, a conditional `IRawSqlQueryExecutor` registration, a SQLite
index-filter change, a fail-closed CSV export, `RefreshSession` setters, the bundled Bootstrap CSS
removed, two `[EditorRequired]` parameters and two new `ICookieSessionRefresher` members.** A host that
resolves the framework services from DI changes nothing for the six infrastructure constructors;
every other item is listed with its own fix. The same-origin API proxy is new and opt-in; its wiring
closes this section.

Old-to-new map:

| Old | New |
|-----|-----|
| `AuthenticationServiceBase<TUser>(unitOfWork, tokenService, passwordHasher, loginProtection, timeProvider, validators, refreshSessions, refreshSessionSettings, twoFactor = null, emailConfirmationSettings = null)` | `AuthenticationServiceBase<TUser>(unitOfWork, passwordHasher, loginProtection, validators, IAuthSessionIssuer sessionIssuer, twoFactor = null, emailConfirmationSettings = null)` |
| protected `TimeProvider`, `RefreshSessions`, `AccessTokenLifetime`, `RefreshTokenLifetime`, `MaxActiveSessionsPerUser` | removed (internal to `AuthSessionIssuer`); `TokenService`, `UnitOfWork`, `Repository` stay |
| `IUnitOfWork.RequestIdentityInsert()` (also `IDbContextFactory`, `DbContextFactory`) | `RequestExplicitKeyInsert()` |
| `IRawSqlQueryExecutor` always registered; throws `NotSupportedException` on a Cosmos default | registered only when the default data source is relational |
| SQLite filtered-index predicates on `OutboxMessages` (`ProcessedOn`, `OrderingKey`), `InternalCommands` (`ProcessedOn`, `DeadLetteredOn`) and push notifications (`DedupKey`) quote `[Column]` | quote `"Column"`, for example `"DedupKey" IS NOT NULL` |
| `OutboxProcessor`, `InternalCommandProcessor`, `OutboxCleanupService`, `InternalCommandCleanupService`, `OutboxAdministration`, `InternalCommandAdministration` take `IEntityDataSourceRegistry`, `IDataSourceResolver`, `IOptions<TenancySettings>? = null` | take one `FrameworkTableTargets tableTargets` in their place |
| `ExportAsync` with a null read specification streams the whole table | 403 `Export.RowScopeRequired` unless `AllowUnscopedExport` is overridden to `true` |
| `RefreshSession.IpAddress { get; init; }`, `UserAgent { get; init; }` | `{ get; private set; }` |
| `_content/MMCA.Common.UI/lib/bootstrap/dist/css/bootstrap.min.css` | removed |
| `.navbar-toggler` | `.nav-toggler` |
| `PageHeader.Title`, `MobileCardList.Items` optional | `[EditorRequired]` |
| `ICookieSessionRefresher { GetOrRefreshAsync }` | `+ Task<SessionRefreshOutcome> ValidateOrRefreshAsync(HttpContext context, CancellationToken cancellationToken = default)`, `+ Task<SessionRefreshOutcome> RefreshAsync(HttpContext context, CancellationToken cancellationToken = default)` |

The mechanical fix:

1. **`AuthenticationServiceBase<TUser>` subclasses.** Change the primary constructor to take
   `IAuthSessionIssuer sessionIssuer` (`using MMCA.Common.Application.Auth.Sessions;`) in place of
   `ITokenService`, `TimeProvider`, `IRefreshSessionStore` and `IOptions<RefreshSessionSettings>`, and
   pass `(unitOfWork, passwordHasher, loginProtection, validators, sessionIssuer, twoFactor,
   emailConfirmationSettings)` to the base. `AddInfrastructure` registers `IAuthSessionIssuer`
   scoped, so a DI-resolved subclass needs nothing else. A subclass that read the removed members
   injects what it needs itself (`TimeProvider`, `IRefreshSessionStore`) or calls the issuer
   (`ListActiveAsync`, `RevokeSessionAsync`, `SignOutAsync`, `SignOutEverywhereAsync`). An override of
   the token lifetimes or the session cap becomes configuration: `Jwt:AccessTokenExpirationMinutes`,
   `Jwt:RefreshTokenExpirationDays`, `RefreshSessions:MaxActiveSessionsPerUser`. A hand-built
   subclass (tests) constructs `new AuthSessionIssuer(tokenService, refreshSessions,
   refreshSessionSettings, timeProvider)` and passes it.
2. **`RequestIdentityInsert()`.** Replace every call with `RequestExplicitKeyInsert()`; behavior is
   unchanged (SET IDENTITY_INSERT on SQL Server, a no-op on the engines that need none).
3. **`IRawSqlQueryExecutor` on a Cosmos default.** A host whose default source is Cosmos and that
   injects `IRawSqlQueryExecutor` now fails at container validation. Remove the dependency, or
   resolve it optionally (`serviceProvider.GetService<IRawSqlQueryExecutor>()`) where a relational
   source may be absent. Relational hosts change nothing.
4. **SQLite consumers with migrations.** The filtered outbox, internal-command and
   push-notification `DedupKey` index predicates now quote with double quotes. Add a migration per
   SQLite source (`dotnet ef migrations add QuoteSqliteIndexFilters -- --datasource <Name>`) and
   apply it, or regenerate the model snapshot where the source is not migrated. The index columns
   and semantics are unchanged.
   SQL Server, PostgreSQL and Cosmos sources change nothing.
5. **Hand-built outbox and internal-command services (tests, custom composition).** Replace the
   three arguments `entityDataSourceRegistry, dataSourceResolver, tenancyOptions` with
   `new FrameworkTableTargets(entityDataSourceRegistry, dataSourceResolver, tenancyOptions)`
   (`using MMCA.Common.Infrastructure.Persistence.DataSources;`), in the parameter position the map
   above shows. `AddInfrastructure` registers it singleton.
6. **CSV export (fail-closed).** A controller whose `GetReadSpecificationAsync` returns null and that
   intends a whole-table export adds `protected override bool AllowUnscopedExport => true;` (read per
   request, so it may depend on the principal). Every other controller either returns a scoping
   specification or accepts the 403 `Export.RowScopeRequired`; a client calling the export should
   handle that 403.
7. **`RefreshSession.IpAddress` / `UserAgent`.** Code that set them in an object initializer passes
   them to `RefreshSession.Create(...)` instead; clearing them is `Anonymize()`.
8. **Bootstrap CSS.** Delete the `<link>` to `_content/MMCA.Common.UI/lib/bootstrap/dist/css/bootstrap.min.css`
   from the Blazor Web `App.razor` and from the MAUI and WebAssembly `index.html`. Rename any CSS
   override, script or E2E selector targeting `.navbar-toggler` to `.nav-toggler`. A consumer page
   that still uses Bootstrap utility or component classes either restyles with MudBlazor or ships
   its own Bootstrap copy.
9. **`[EditorRequired]` parameters.** Pass `Title` on every `<PageHeader>` and `Items` on every
   `<MobileCardList>`; an omission is RZ2012, an error under `TreatWarningsAsErrors`. Every
   first-party usage already passes both.
10. **`ICookieSessionRefresher` implementations** (test fakes): add `ValidateOrRefreshAsync` (the
    validate-or-refresh step) and `RefreshAsync` (a forced refresh that ignores the current access
    token's expiry). Both return a `SessionRefreshOutcome`: `SessionRefreshOutcome.Refreshed(token)`,
    `Rejected()` when there is no refresh cookie or the identity endpoint refused it, and
    `Unavailable(retryAfter)` when the refresh could not be decided right now.
11. **Password rule (behavior change, no code change).** The server and the client form evaluate the
    same Unicode-aware `PasswordComplexity`: a new password whose only special character is a
    non-ASCII letter is now rejected. Update any help text or seeded test password that relied on
    it. Existing hashes are unaffected.

**Opting in to the same-origin API proxy (optional, Blazor Web hosts).** In the UI host's
`Program.cs`:

1. Register `AddCommonSameOriginApiProxy(builder.Configuration)` (`using
   MMCA.Common.UI.Web.SameOriginProxy;`) AFTER `AddServerAuthSessionCookie(...)`,
   `AddClientAuthSessionCookieSync()`, `AddCommonServerTokenStorage()` and any host
   `ITokenRefresher` registration: it replaces the Server circuit's `ITokenRefresher` and
   `ISessionCookieSync`, and `MapCommonSameOriginApiProxy()` fails the boot naming the registration
   that displaced them.
2. Map `app.MapCommonSameOriginApiProxy();` next to `app.MapSessionCookieEndpoints();`, after
   `UseAuthorization`.
3. Configure the `SameOriginApiProxy` section only where a default does not fit: `PathPrefix`
   (`/api`), `GatewayAddress` (defaults to `Api:ApiEndpoint`, service-discovery names included),
   `SessionCookieSameSite` (`Strict`), `AdditionalTokenIssuingPaths` (for example `auth/2fa/verify`),
   `RefreshPath` (`auth/refresh`), `RevokePath` (`auth/revoke`).
4. Expect the session cookies to become `SameSite=Strict` and claims-only toward script:
   `/auth/session/token` returns an unsigned claims copy, `POST /auth/session-cookie` (removed in
   1.325.0) ignores script-supplied tokens, and `/client-config` adds `api.sameOriginApiEndpoint`, which switches the
   WebAssembly `APIClient`, the notification hub and `ApiFileDownloadButton` to the proxy. Client
   code that sends its own requests to the proxy adds `X-CSRF: 1` on every unsafe method
   (`SameOriginProxyHeaders`); the `APIClient` does it already. The proxy refuses (403) any request
   whose `Origin` or `Sec-Fetch-Site` names another origin, including a sibling subdomain, and every
   WebSocket upgrade without the host's own `Origin`; it compares against the request's scheme, host
   and port as the app sees them, so a host behind a TLS-terminating proxy or ingress must call
   `app.UseCommonUiForwardedHeaders()` first, or every browser POST is refused. `OPTIONS` is answered
   locally and never reaches the gateway. Client code that decoded the
   browser-held access token keeps working for claims but can no longer present it to the gateway.
5. Optionally gate the WebAssembly download size in CI with the composite action
   `uses: ivanball/MMCA.Common/.github/actions/wasm-payload-budget@main` (inputs `project`, `budget-kb`,
   optional `configuration`, `output-dir`).

A host that does not call `AddCommonSameOriginApiProxy` is unchanged.

## [1.217.0] - 2026-10-01

**`AddCommonOpenApi()` no longer registers an OpenAPI document; the host registers it with its own
`services.AddOpenApi()`.** The host call has to live in the host project: the OpenAPI XML-comment
source generator attaches the host's controller summaries by intercepting the `AddOpenApi` call
sites of the project being compiled. With no strongly typed identifiers the document is exactly the
one plain `AddOpenApi()` produces.

Old-to-new map:

| Old | New |
|-----|-----|
| `AddCommonOpenApi()` registers one document per API version (`AddApiVersioning().AddOpenApi()`) | registers no document; configures every document the host registers (strongly-typed-identifier transformers, backfill guard) |
| Host calls `AddCommonOpenApi()` alone | Host calls `services.AddOpenApi();` then `services.AddCommonOpenApi();` |
| `MapCommonOpenApi()` maps `MapOpenApi().WithDocumentPerVersion().AllowAnonymous()` | maps `MapOpenApi().AllowAnonymous()`; outside Production throws `InvalidOperationException` when no `v1` document is registered |
| `info.title` `<entry assembly> \| v1`, `info.version` `1.0`, `enum: ["1.0"]` on `api-version`, `deprecated` from API-version deprecation, `<host>_v2.json` per extra version | the plain `AddOpenApi()` values: `<application name> \| v1`, `1.0.0`, no `enum`, no versioning-derived `deprecated`, one `v1` document |

The mechanical fix:

1. **Hosts calling `AddCommonOpenApi()`.** Add `services.AddOpenApi();` in the host's own
   `Program.cs` (either order relative to `AddCommonOpenApi()`). Without it, `MapCommonOpenApi()`
   throws at startup outside Production, naming the missing call.
2. **Hosts with a hand-written registration** (`services.AddOpenApi();` plus
   `app.MapOpenApi().AllowAnonymous()` outside Production) may adopt the framework pair: keep
   `services.AddOpenApi();`, add `services.AddCommonOpenApi();`, and replace the hand-written mapping
   with `app.MapCommonOpenApi();` (`using MMCA.Common.API.Startup.Endpoints;`). The committed
   build-time documents do not change.
3. **A host that wants the document behind a token** outside Production maps it itself:
   `app.MapOpenApi().RequireAuthorization();`.
4. **A host that relied on per-version documents** (`/openapi/v2.json`) registers each one itself
   with `services.AddOpenApi("v2")` (no first-party host uses more than v1.0).

## [1.216.0] - 2026-09-30

**Required constructor arguments on four DI-resolved types, one security-relevant default, the
contract-snapshot format and an analyzer severity.** A host that resolves the framework types from DI changes nothing
for the first item; the other items are listed with their own fix.

Old-to-new map:

| Old | New |
|-----|-----|
| `TokenService(jwtOptions, permissionRegistry, timeProvider, jwksSettings = null)` | `TokenService(jwtOptions, permissionRegistry, timeProvider, ILogger<TokenService> logger, jwksSettings = null)` |
| `PasswordResetTokenService(cacheService, settings, distributedLock)` | `PasswordResetTokenService(cacheService, settings, distributedLock, TimeProvider timeProvider)` |
| `EmailConfirmationTokenService(cacheService, settings)` | `EmailConfirmationTokenService(cacheService, settings, TimeProvider timeProvider)` |
| `EfInboxStore(dbContextFactory, dataSourceResolver, outboxOptions, logger)` | `EfInboxStore(dbContextFactory, dataSourceResolver, outboxOptions, logger, TimeProvider timeProvider)` |
| `CookieSessionRefresher` (internal) | takes a `TimeProvider` (no consumer impact) |
| `MapCommonOpenApi()` outside Production: `/openapi/*` under the fallback authorization policy | mapped `AllowAnonymous()` outside Production; Production still maps nothing |
| Contract line `Full.Type.Name { Member:String, ... }` | `EventNameValue { Member:String?, ... }` (keyed on `[EventName]` when declared; `?` on a nullable reference annotation, including generic arguments) |
| RS0026/RS0027 off in this repository | RS0026/RS0027 at error in this repository (contributors only) |

The mechanical fix:

1. **Hand-built auth and inbox services (tests, custom composition).** Pass the new argument:
   `NullLogger<TokenService>.Instance` or a mock logger for `TokenService`, and `TimeProvider.System`
   (or a `FakeTimeProvider` in a test) for the other three. DI-resolved hosts change nothing:
   `AddInfrastructure` registers `TimeProvider` and logging.
2. **`MapCommonOpenApi()` (security-relevant default).** Nothing to do if your host already marked
   the document anonymous (every first-party host did). A host that wants the document behind a
   token in a non-Production environment stops calling `MapCommonOpenApi()` there and maps it
   itself: `app.MapOpenApi().WithDocumentPerVersion().RequireAuthorization();`.
3. **Committed integration-event contracts (`IntegrationEventContractTestsBase` subclasses).** The
   contract fact fails until the snapshot is regenerated. Set `MMCA_CONTRACT_SNAPSHOT_OUT` to a file
   path and run the contract test once, for example
   `MMCA_CONTRACT_SNAPSHOT_OUT=contract.txt dotnet test --project Tests/Architecture/<Repo>.Architecture.Tests -- --filter-class "*IntegrationEventContractTests"`
   (or run the test project's `.exe` with `-class "*IntegrationEventContractTests"` where
   `dotnet test` discovers nothing). The run still fails, and the file holds one ready-to-paste
   literal per event; replace the body of `ExpectedContract` with it, keep any explanatory comments,
   re-run, and review the diff: a `?` that appears is a member that may now be null on the wire.
4. **RS0026/RS0027 (contributors to MMCA.Common only).** A new public overload pair with optional
   parameters fails the build. Give the new overload no optional parameters, or put the new
   parameter on a new member name; an overload already released keeps its targeted
   `SuppressMessage` at the declaration.

## [1.215.0] - 2026-09-30

**Behavior change: a transactional unit no longer commits while changes are left unsaved.** At the
end of an `ITransactional` command or an explicit `IUnitOfWork.ExecuteInTransactionAsync`, the
pipeline now inspects what is still tracked before committing:

- An internal-command row scheduled after the handler's last save is saved there, inside the
  transaction, so it commits with the aggregate change. Before, it was silently discarded.
- Any OTHER tracked change still unsaved throws `InvalidOperationException` and rolls the whole unit
  back. Before, the commit silently discarded it while the command reported success.

Mechanical fix for a handler that now throws: save before returning (`await
unitOfWork.SaveChangesAsync(ct)` after the last mutation). A save you added only to flush a
scheduled internal command (the workaround for the dropped row) is no longer needed and can be
removed.

## [1.213.0] - 2026-09-30

**Bug-hunt 2026-09-30 remediation: new required constructor parameters, three interface members and
test-surface tightenings.** Hosts that resolve these types from DI change nothing; code that
constructs them by hand, implements the interfaces, or subclasses the test bases does.

Old-to-new map:

| Old | New |
|-----|-----|
| `ChangePasswordHandlerBase(unitOfWork, passwordHasher, logger, refreshSessions, timeProvider)` | `ChangePasswordHandlerBase(unitOfWork, passwordHasher, logger, refreshSessions, ILoginProtectionService loginProtection, timeProvider)` (M108) |
| `ITwoFactorService` (six members) | adds `bool VerifyCode(string secret, string? code, out long matchedStep)` (L56) |
| `PasswordResetTokenService(cacheService, settings)` | `PasswordResetTokenService(cacheService, settings, IDistributedLock distributedLock)` (L91) |
| `ICacheService` (seven members) | adds `Task<(bool Found, T? Value)> TryGetAsync<T>(string key, CancellationToken)` with a default body (L47) |
| `MarkAllNotificationsReadHandler(unitOfWork, queryableExecutor, timeProvider)` | `MarkAllNotificationsReadHandler(unitOfWork, timeProvider)` (L49) |
| `ISessionCookieSync.SyncAsync(string, string)` / `ClearAsync()` return `Task` | return `Task<bool>` (M129) |
| `IExternalLinkService.OpenAsync(Uri, CancellationToken)` returns `Task` | returns `Task<bool>` (L70) |
| `IAuthUIService` | adds `RevokeAllSessionsAsync(CancellationToken)` (M131) |
| `CapturingHttpMessageHandler.Requests` (live list) | a snapshot taken at the time of the call (L84) |

The mechanical fix:

1. **`ChangePasswordHandlerBase` subclasses.** Add an `ILoginProtectionService loginProtection`
   constructor parameter and pass it to the base before `timeProvider` (it is registered by
   `AddInfrastructure`). A test that builds the subclass passes a mock whose `CheckLockoutAsync`
   returns `Result.Success()`.
2. **`ITwoFactorService` implementations and fakes.** Implement the new overload; a fake that has
   no time steps sets `matchedStep = 0` and delegates to the two-argument member. The shipped
   `TotpTwoFactorService` needs nothing.
3. **`PasswordResetTokenService` constructed by hand.** Pass an `IDistributedLock` (registered by
   `AddCaching`). Hosts resolving `IPasswordResetTokenService` from DI change nothing.
4. **`ICacheService` implementations.** Nothing is required: the default body infers presence
   from a non-null `GetAsync`. A store that can cache a value-type `default(T)` should override
   `TryGetAsync` with a real presence check, or `GetOrCreateAsync` re-runs the factory for it.
5. **`MarkAllNotificationsReadHandler` constructed by hand.** Drop the `IQueryableExecutor`
   argument. A test that verified `SaveChangesAsync` or inspected mutated rows asserts on the
   predicate and assignments passed to `IRepository.ExecuteUpdateAsync` instead.
6. **`ISessionCookieSync` and `IExternalLinkService` implementations.** Return `true` when the
   cookie was written or cleared (M129), or when the URL was opened (L70), `false` otherwise.
   Callers that only awaited the call keep compiling.
7. **`IAuthUIService` implementations** (none known in consumers). Add `RevokeAllSessionsAsync`
   (M131).
8. **Integration-event contract snapshots.** Regenerate the `ExpectedContract` lines whose members
   are constructed generics or come from an intermediate base (ADC `AttendeeCheckedIn`:
   `SessionId:Nullable<Int32>, SponsorId:Nullable<Int32>`; Store `OrderFulfilled`:
   `Lines:IReadOnlyList<FulfilledLine>`). Run the consumer's `IntegrationEventContractTests` and
   paste the reported live line (M133).
9. **bUnit tests.** `BunitComponentTestBase` no longer authorizes every authenticated principal. A
   test that renders `Roles="..."` content uses a principal in that role (`TestPrincipal.InRole`),
   and an `AuthorizeView Policy="X"` needs the policy registered
   (`Services.AddAuthorizationCore(o => o.AddPolicy("X", ...))`) or it throws naming the policy (L81).
10. **`CapturingHttpMessageHandler.Requests`.** Re-read the property after sending instead of
   holding the list (L84).
11. **`Ai:Timeout`.** At most `01:00:00`, written as a TimeSpan (`00:00:30`), since a bare number
   binds as days (L90).
12. **AI tools.** A tool whose `mmca.tool.consequential` value is present but not a definite false
   is now withheld until the request confirms it (M135).
13. **Profile E2E subclasses.** When the app's snackbar texts differ from "Name updated
   successfully." / "Address updated successfully." / "Email updated successfully.", override
   `NameSavedMessage` / `AddressSavedMessage` / `EmailSavedMessage` (M132).

## [1.210.0] - 2026-09-23

**Removals, tightenings and one namespace move in shipped signatures.** Hosts that resolve these types from DI
change nothing; code that constructs them by hand, mocks the removed members or reads the renamed
properties does. Configuration keys are unchanged.

Old-to-new map:

| Old | New |
|-----|-----|
| `IUnitOfWork.Save()` | removed; `await unitOfWork.SaveChangesAsync(cancellationToken)` |
| `IUnitOfWork.BeginTransaction()` / `CommitTransaction()` / `RollbackTransaction()` | removed; `await unitOfWork.ExecuteInTransactionAsync(ct => ..., cancellationToken)` (`IDbContextFactory` keeps its synchronous members) |
| `ChangePasswordHandlerBase(..., IRefreshSessionStore? refreshSessions = null, TimeProvider? timeProvider = null)` | `ChangePasswordHandlerBase(..., IRefreshSessionStore refreshSessions, TimeProvider? timeProvider = null)` |
| `ResetPasswordHandlerBase(..., IRefreshSessionStore? refreshSessions = null, TimeProvider? timeProvider = null)` | `ResetPasswordHandlerBase(..., IRefreshSessionStore refreshSessions, TimeProvider? timeProvider = null)` |
| `TimeProvider? timeProvider = null` on `TokenService`, `InProcessEventBus`, `DomainEventSaveChangesInterceptor`, `OutboxProcessor`, `OutboxCleanupService`, `InternalCommandProcessor`, `InternalCommandCleanupService`, `InternalCommandAdministration`, `RefreshSessionCleanupService` | `TimeProvider timeProvider`, required, same position |
| `IFileStorageService.UploadAsync(..., FileUploadOptions options, ...)` default interface member | abstract; every implementation provides it |
| `PhysicalDataSource(Key, ConnectionString, SqlServerMigrationsAssembly, CosmosDatabaseName)` plus `SqliteMigrationsAssembly` / `PostgreSQLMigrationsAssembly` init properties | `PhysicalDataSource(Key, ConnectionString, MigrationsAssembly, CosmosDatabaseName)`, one slot for the source's own engine |
| `MMCA.Common.Infrastructure.Scheduling.PeriodicBackgroundService` | `MMCA.Common.Infrastructure.Hosting.Background.PeriodicBackgroundService` (namespace move only; the type is unchanged) |

The mechanical fix:

1. **`IUnitOfWork` sync members.** Replace a call with the async member in the table. In a test,
   delete a `Setup` or `Verify(..., Times.Never)` on one of the four removed members: the property
   it asserted now holds by construction, because the member no longer exists.
2. **Password handler subclasses.** Pass the injected `IRefreshSessionStore` through to the base (an
   app with refresh sessions already does). A test that built the subclass without one passes an
   `IRefreshSessionStore` fake (`InMemoryRefreshSessionStore` from `MMCA.Common.Testing`) or a mock.
3. **Required `TimeProvider`.** Where a type in the list is constructed by hand (usually a test),
   add `timeProvider: TimeProvider.System`, or a `FakeTimeProvider` when the test drives time. A
   call that passed `timeProvider: null` passes `TimeProvider.System`.
4. **`IFileStorageService` implementations.** Implement the options overload and honor the
   headers; a store that has none to set forwards to the three-argument overload.
5. **`PhysicalDataSource`.** Positional construction compiles unchanged. Rename a named argument
   `SqlServerMigrationsAssembly:` to `MigrationsAssembly:`; move an initializer
   `{ SqliteMigrationsAssembly = x }` or `{ PostgreSQLMigrationsAssembly = x }` into the third
   positional argument; read `.MigrationsAssembly` where the code read any of the three old
   properties.
6. **`PeriodicBackgroundService` namespace.** In a file that derives from it, add
   `using MMCA.Common.Infrastructure.Hosting.Background;`, and remove
   `using MMCA.Common.Infrastructure.Scheduling;` when the file uses nothing else from it (the build
   reports it as IDE0005). Re-qualify any fully qualified
   `MMCA.Common.Infrastructure.Scheduling.PeriodicBackgroundService` reference. This is the
   namespace-move fix at the top of this file, applied to one type.

## [1.207.0] - 2026-09-21

**`MMCA.Common.AI` names no vendor: the provider is an adapter package selected by name.** The
`Anthropic` package reference leaves the governed package, `AiProvider` (the enum) is gone, and
`Ai:Provider` is a string matched case-insensitively against the `IAiProviderFactory` instances the
host registered. Two adapters ship: `MMCA.Common.AI.Anthropic` (`AddAnthropicAiProvider()`, name
`Anthropic`) and `MMCA.Common.AI.OpenAI` (`AddOpenAiProvider()`, name `OpenAI`). A host that names
a provider it never registered fails at startup with the registered names in the message.

The mechanical fix for a host on the Anthropic provider:

1. Reference `MMCA.Common.AI.Anthropic` beside `MMCA.Common.AI` (the host project that calls
   `AddMmcaChatClient`; the adapter is an Infrastructure-tier reference like the governed package).
2. Call `builder.Services.AddAnthropicAiProvider();` before `AddMmcaChatClient(configuration)`.
3. Keep `"Provider": "Anthropic"` in the `Ai` section (it now binds as a string; `Ai:Provider` is
   required whenever `Ai:Enabled` is true). Optional new key `Ai:Endpoint` (absolute URI) routes the
   adapter through a gateway or compatible endpoint.
4. Delete any code that constructed `AnthropicClient` for the governed pipeline itself; a test tier
   that built one directly builds its client through `AddMmcaChatClient` with the same section, or
   through the factory overload.

Old-to-new map for the public surface:

| Old | New |
|-----|-----|
| `MMCA.Common.AI.AiProvider` (enum) | removed; `AiSettings.Provider` is `string?` |
| `UsageRecordingChatClient(inner, meter, AiProvider)` | `UsageRecordingChatClient(inner, meter, string? configuredProvider)`; the `provider` tag now comes from the inner client's `ChatClientMetadata.ProviderName` (`anthropic`, `openai`, lower-case) and the configured name is only the fallback |
| `AiUsageMeter.Record(..., AiProvider)` / `RecordDuration(..., AiProvider, outcome)` | same members with `string? provider` |
| provider constructed inside `AddMmcaChatClient` | `IAiProviderFactory` (`MMCA.Common.AI.Providers`), one per adapter package |

**Dashboards and alerts:** the `provider` dimension on `mmca.ai.input_tokens`, `mmca.ai.output_tokens`
and `mmca.ai.call.duration` changes value from `Anthropic` to `anthropic`. A query filtering on the
old casing must be updated in the same release.

**Three new bounds are on by default and can refuse a host at startup or a request at the call:**

- `Ai:RequireGuardrail` (default `true`): `AddMmcaChatClient` throws at registration when
  `Ai:Enabled` is true and no `IChatGuardrail` or `IChatRequestRedactor` is registered. Register
  one (`AddPiiRedactionGuardrail()` is the framework's own) or set the key to `false` deliberately.
- `Ai:AllowTools` now needs an `IChatToolPolicy`: with `AllowTools` true and no policy registered,
  registration throws; with policies, a tool is offered only when every policy allows it, and a
  tool marked `mmca.tool.consequential` also needs its name in the request's
  `mmca.tool.confirmed` property.
- The model is pinned: a request whose `ChatOptions.ModelId` differs from `Ai:Model` is refused
  before the provider is called. A `PromptContract` whose `Model` is not the configured model now
  fails at the call rather than silently routing (Anthropic) or silently hashing (OpenAI).

**`IChatGuardrail` gained a default member** (`InspectStreamedUpdateAsync`); existing
implementations compile unchanged and inspect nothing on the streamed path until they override it.

## [1.206.0] - 2026-09-20

**`ConstructorDependencyCountTestsBase` subclasses must declare two more ceilings.** The base now
carries `MaxControllerConstructorDependencies` and `MaxHandlerConstructorDependencies` as abstract
properties beside the existing `MaxConstructorDependencies`, with a fact for each. A subclass that
does not override them fails to compile.

The mechanical fix: add both properties, each set to the repo's current high-water mark so the
adopting build is green, then lower them in the same PR as the reduction they gate. Find the marks
by setting each to `0`, running the architecture test project, and reading the offender list in the
failure message (`FullName (N ctor dependencies)`).

```csharp
public sealed class ConstructorDependencyCountTests : ConstructorDependencyCountTestsBase
{
    protected override IArchitectureMap Map { get; } = new StoreArchitectureMap();

    protected override int MaxConstructorDependencies => 8;

    protected override int MaxControllerConstructorDependencies => 8;

    protected override int MaxHandlerConstructorDependencies => 8;
}
```

The controller fact scans `Map.Api()`, which includes the framework API assembly, so a framework
controller above the ceiling is reported alongside the repo's own.

## [1.201.0] - 2026-09-13

**The framework stops owning application role vocabulary.** `MMCA.Common` named five roles and used
three of them in code. It names none now: a role is the app's word, and the framework talks about
permissions instead. Four things move.

### 1. `RoleNames` is removed: declare your own

`MMCA.Common.Shared.Auth.RoleNames` is gone. Add the same constants to your own Identity Shared
project and swap the `using`.

| Removed | Replacement |
| --- | --- |
| `MMCA.Common.Shared.Auth.RoleNames` | `<YourApp>.Identity.Shared.Auth.RoleNames` (yours to declare) |
| `RoleNames.Organizer` = `"Organizer"` | your own constant, same value |
| `RoleNames.Attendee` = `"Attendee"` | your own constant, same value |
| `RoleNames.ContentEditor` = `"ContentEditor"` | your own constant, same value |
| `RoleNames.Admin` = `"Admin"` | your own constant, same value |
| `RoleNames.Customer` = `"Customer"` | your own constant, same value |

The values do not change, so no token, database row, or claim is affected. Declare the class with
only the roles your app actually has:

```csharp
namespace YourApp.Identity.Shared.Auth;

public static class RoleNames
{
    public const string Admin = "Admin";
    public const string Customer = "Customer";
}
```

Then, from a POSIX shell at the consumer's root:

```sh
grep -rl --include='*.cs' --include='*.razor' 'MMCA.Common.Shared.Auth' . \
  | xargs grep -l 'RoleNames' \
  | xargs sed -i 's/^\(\s*\)\(global \)\?@\?using MMCA.Common.Shared.Auth;/\1\2using MMCA.Common.Shared.Auth;\n\1\2using YourApp.Identity.Shared.Auth;/'
```

Rebuild; every remaining error is a file that reached `RoleNames` through some other `using`. Note
that `MMCA.Common.Shared.Auth` still exists and still holds `AuthClaimTypes`, `RoleValue` and
`ClaimsPrincipalExtensions`, so do not delete that line, add yours beside it.

### 2. `TestPrincipal.Organizer()` becomes `TestPrincipal.InRole(role)`

| Old | New |
| --- | --- |
| `TestPrincipal.Organizer()` | `TestPrincipal.InRole(RoleNames.Organizer)` |
| `TestPrincipal.Organizer("7")` | `TestPrincipal.InRole(RoleNames.Organizer, "7")` |

The identity's display name is `"Test User"` rather than `"Organizer User"`; assert on the role, not
on that name. `TestPrincipal.AuthenticatedUser(...)` is unchanged.

### 3. `OwnerOrAdminFilterOptions.BypassRole` must be configured

`BypassRole` lost its `"Admin"` default and is `[Required]`. `AddAPI` registers the options with
`ValidateDataAnnotations()` and deliberately NOT `ValidateOnStart()`, so a host that never applies
`OwnerOrAdminFilter` needs no configuration at all, while a host that applies it without naming the
role fails on the first resolve with the data-annotation message. If you use the filter, add:

```csharp
services.Configure<OwnerOrAdminFilterOptions>(options => options.BypassRole = RoleNames.Admin);
```

`OwnershipHelper` lost the matching parameter defaults, so every call passes the role:

| Old | New |
| --- | --- |
| `OwnershipHelper.IsAdmin(currentUser)` | `OwnershipHelper.IsAdmin(currentUser, RoleNames.Admin)` |
| `GetOwnershipSpecification<TSpec, TId>(u, claimType, factory)` | `GetOwnershipSpecification<TSpec, TId>(u, claimType, factory, RoleNames.Admin)` |
| `GetOwnershipSpecification<TSpec>(u, factory)` | `GetOwnershipSpecification<TSpec>(u, factory, RoleNames.Admin)` |

Prefer reading the value from `IOptions<OwnerOrAdminFilterOptions>` where one is available, so the
role is stated once.

### 4. `TokenService` takes the permission registry

`TokenService`'s constructor gained a required `IPermissionRegistry` parameter (second position,
before the optional `TimeProvider` and `IOptions<JwksSettings>`). Resolving `ITokenService` from DI
needs no change: `IPermissionRegistry` always has a registration. Only code that constructs the
service by hand is affected:

| Old | New |
| --- | --- |
| `new TokenService(jwtOptions)` | `new TokenService(jwtOptions, permissionRegistry)` |
| `new TokenService(jwtOptions, timeProvider, jwksOptions)` | `new TokenService(jwtOptions, permissionRegistry, timeProvider, jwksOptions)` |

In a test, `new PermissionRegistryBuilder().Build()` is the grant-nothing registry.

Every access token now carries one `permission` claim per permission the registry grants the token's
role. That is additive: no existing claim changes, and a host that declared no grants mints exactly
the token it minted before. It is what lets a navigation entry gate on
`NavItem.RequiredPermission` instead of a role name, and the framework's own push-notification entry
now does (`notifications:manage`). Grant that permission to whichever role used to see the entry:

```csharp
services.AddPermissions(permissions => permissions
    .Grant(RoleNames.Organizer, NotificationPermissions.Manage));
```

## [1.195.0] - 2026-09-11

**The outbox table gains four nullable columns: add one migration per relational outbox source.**
`OutboxMessage` now carries the ambient context of the request that raised the event, so the
delivery can restore it. The columns are:

| Column | Type | Nullable |
| --- | --- | --- |
| `TenantId` | `varchar(64)` (the tenant column width the framework uses everywhere) | yes |
| `UserId` | the identifier type your host uses for users (`int` by default) | yes |
| `UserRoles` | `varchar(512)` | yes |
| `CorrelationId` | `varchar(64)` | yes |

This is expand-only (ADR-057): every column is nullable, nothing is renamed or dropped, and rows
written before the upgrade read back as "nothing was captured", which is exactly what they are. A
host can therefore deploy the migration and the new package in either order.

Generate the migration the way you generate every other per-source migration:

```sh
dotnet ef migrations add AddOutboxOriginColumns \
  --project <YourMigrationsProject> --startup-project <YourApiProject> \
  -- --datasource <Name>
```

Repeat it for each relational data source that owns an `OutboxMessages` table (every source in use,
under database-per-service). Cosmos sources need nothing: `CosmosDbContext` does not map the outbox.
A host with no `DataSources` section has exactly one source and therefore one migration.

Nothing else is required. `OutboxMessage.FromDomainEvent(domainEvent)` still compiles and still
stores nulls; the framework's own three call sites pass the captured origin for you.

**Three shipped signatures gained an optional parameter: recompile, change nothing.** Every existing
call site still compiles and still behaves as it did, because each added parameter is optional and
its default reproduces the old behaviour. What changed is the binary signature, so an assembly
compiled against 1.194.0 must be rebuilt rather than dropped in beside the new packages.

| Old | New | Effect of omitting the new argument |
| --- | --- | --- |
| `BrokerMessageBus(publishEndpoint)` | `BrokerMessageBus(publishEndpoint, currentUserService = null, tenantContext = null, correlationContext = null)` | No `MMCA-*` headers are stamped |
| `IntegrationEventConsumer<TEvent>(handlers, inbox, logger)` | `IntegrationEventConsumer<TEvent>(handlers, inbox, logger, serviceProvider = null)` | No publisher context is restored on the consumer scope |
| `OutboxMessage.FromDomainEvent(domainEvent)` | `OutboxMessage.FromDomainEvent(domainEvent, origin = default)` | The four context columns are stored as nulls |

The container resolves all three, so a host that registers them the normal way
(`AddInfrastructure`, the MassTransit consumer registration, the framework's own outbox write sites)
gets the new arguments filled in and needs no edit at all.

**Feature-flag lifecycle: a two-step opt-in, and nothing breaks if you skip it.** The new
`[FeatureFlag]` attribute and the `FeatureFlagLifecycleTestsBase` fitness pair are additive: a
consumer that changes nothing keeps building exactly as before. To adopt the gate (ADR-031):

1. Subclass the base in your architecture-test project, beside the other governance subclasses:

   ```csharp
   public sealed class FeatureFlagLifecycleTests : FeatureFlagLifecycleTestsBase
   {
       protected override IArchitectureMap Map { get; } = new StoreArchitectureMap();
   }
   ```

   Override `protected virtual DateOnly Today` if you would rather pin the judgement date than let
   the build's clock decide when a toggle goes red.

2. Annotate every `public const string` on every `*Features` class the map's Shared assemblies carry
   (`CatalogFeatures`, `SalesFeatures`, `ConferenceFeatures`, `EngagementFeatures`, ...). A flag that
   is a capability switch is `Permanent` and must NOT set `RemoveBy`; a flag that covers a rollout is
   `Temporary` and MUST set a parseable ISO `yyyy-MM-dd` one:

   ```csharp
   [FeatureFlag(FeatureFlagLifetime.Permanent, Owner = "Catalog")]
   public const string Recommendations = "Catalog.Recommendations";

   [FeatureFlag(FeatureFlagLifetime.Temporary, RemoveBy = "2026-12-31", Owner = "Catalog")]
   public const string NewPricingEngine = "Catalog.NewPricingEngine";
   ```

   Do step 2 first if you want a green build at every commit: subclassing the base before the
   constants are annotated is a deliberate red that names each unannotated flag.

A temporary flag going past its date fails the build on purpose. The fix is to delete the flag and
the branch it no longer chooses between, not to push the date out.

## [1.194.0] - 2026-09-11

**`MudToastService` no longer takes an `IAccessibilityAnnouncer`: nothing to do unless you construct
it yourself.** The optional second constructor parameter added in 1.193.0 is removed together with
the toast-text mirroring it drove. Toasts are now announced because `MmcaThemeProviders` hosts
`MudSnackbarProvider` inside a `role="status" aria-live="polite"` element, so the rendered toast is
the live-region content and a second copy of the text is neither needed nor wanted (it announced
every message twice and made `GetByText("...")` match two elements in Playwright).

The type is `internal` and is resolved through `IToastService`, so a host that registers it the
normal way (`AddUIShared`, or the `AddCommonUiFacades` bUnit base) is unaffected. Only code that
newed it up explicitly, inside this framework's own test assemblies or through `InternalsVisibleTo`,
sees a compile error, and the fix is one argument:

| Old | New |
| --- | --- |
| `new MudToastService(snackbar, announcer)` | `new MudToastService(snackbar)` |

`IAccessibilityAnnouncer` itself is unchanged and stays registered (`NullAccessibilityAnnouncer` by
default, `BrowserAccessibilityAnnouncer` once the device capabilities are added,
`MauiAccessibilityAnnouncer` on MAUI). Inject it wherever you want to announce something of your
own; just do not use it to repeat text that is already in the DOM.

## [1.192.0] - 2026-09-11

**`MMCA.Common.AI` is a new optional package: no action unless you adopt it.** Nothing in the
framework references it, so it arrives only if you add its `PackageReference` and an `Ai`
configuration section. Adopting it means one `AddMmcaChatClient(configuration)` call and a section
whose `Enabled` defaults to `false`; leaving it out changes nothing. Note that the package count in
[FACTS.md](FACTS.md) moves, so a consumer that pins every `MMCA.Common.*` entry in lockstep simply
has one more id available, not one more to add.

Two model-level changes follow. Nothing is renamed, so no `using` moves; both are felt as migrations.

1. **Relationships restrict by default.** `RestrictDeleteByDefaultConvention` sets
   `DeleteBehavior.Restrict` on every foreign key no entity configuration configured, on every
   relational engine. What moves, per relationship:

   | Before (EF's default) | After | Why |
   |---|---|---|
   | Required relationship: `Cascade` | `Restrict` | A cascade deletes children in the database, below the aggregate's invariants, below the soft-delete filter and below the domain events the framework raises |
   | Optional relationship: `ClientSetNull` | `Restrict` | A client-side null-out blanks the column of whichever children happen to be loaded and leaves the rest untouched |
   | Configured with `OnDelete(...)` | unchanged | The convention supplies a default, it never overrides a decision |
   | Ownership (owned types) | unchanged (`Cascade`) | An owned type has no identity apart from its owner; EF requires the cascade |

   The mechanical fix, per consumer:

   1. Build, then scaffold one migration per relational database (`dotnet ef migrations add
      RestrictDeletesByDefault -- --datasource <Name>`). Expect a `DropForeignKey`/`AddForeignKey`
      pair per changed relationship plus the new `MMCA:DeleteBehaviorSource` annotation in the model
      snapshot; no columns or data move.
   2. Read the generated pairs before applying them. Where the business really does want the children
      to go with the parent, opt back in **in the entity configuration**, with the reason beside it:
      `builder.HasOne(x => x.Parent).WithMany(p => p.Children).HasForeignKey(x => x.ParentId)
      .OnDelete(DeleteBehavior.Cascade); // order lines have no life without their order`, then
      re-scaffold. SQL Server's multiple-cascade-path limit applies only to the cascades you opt back
      into; restricting can never create a new path.
   3. Subclass `DeleteBehaviorConventionTestsBase` in the repo's architecture tests so the next
      accidental cascade fails a test instead of shipping.

   A host that deletes parents while children exist now gets a failed save where it used to get a
   silent child delete. That is the point, but it is a behavior change: check the delete paths the
   app actually exercises.

2. **The internal `ValReturn<T>` keyless entity is removed.** No code referenced it. The next
   migration a consumer scaffolds drops the four keyless entity entries
   (`ValReturn<bool|int|DateTime|string>`) from its model snapshot; that is a snapshot-only diff with
   no schema operations, because no table, view, column or index ever existed for them. Use
   `IRawSqlQueryExecutor` for raw scalar or DTO reads.

## 1.188.0

Security hardening release (the 2026-09-07 review). Nothing is removed or renamed; every change is
a default that moved to the secure side or a new check on caller-supplied input. The mechanical fix
per item:

1. **Fallback authorization policy.** `AddAuthorizationPolicies()` (also reached through
   `AddForwardedJwtBearer`) now sets `AuthorizationOptions.FallbackPolicy` to
   `RequireAuthenticatedUser`. Put `[AllowAnonymous]` on every controller action and
   `.AllowAnonymous()` on every minimal-API endpoint that is meant to be public; give every public
   YARP route `"AuthorizationPolicy": "anonymous"` in the gateway route config (a proxied route has
   no endpoint metadata of its own); add extra static roots to
   `FallbackAuthorizationOptions.ExemptPathPrefixes`. Add the framework's own anonymous surfaces
   (`OAuthControllerBase` challenge and completion actions, the `MMCA.Common.UI.Pages.*` credential
   and landing pages) to the repo's `AnonymousEndpointTests` allow-list when the test reports them,
   and consider `RequireExplicitAuthorizationDecision => true`. Opt-out for a host that cannot adopt
   yet: `AddAuthorizationPolicies(options => options.Enabled = false)`. An issuer-less host with no
   authentication handler gets a 500 rather than a 401 on the first gated endpoint; register a
   denying scheme or keep every endpoint declared.
2. **Query contract.** A `sortColumn`, filter key or lookup `nameProperty` that names a property
   only the entity carries returns 400. For each such key either add the field to the DTO, add a
   `DTOToEntityPropertyMap` entry, or override `EntityQueryService.FieldContract` /
   `LookupNameContract` for that endpoint. Navigation paths are capped at three segments and lookups
   at 1000 rows.
3. **Application namespace.** An unset `Application:Namespace` now derives a prefix from the
   application name for cache keys, lock keys, the SignalR backplane channel and broker endpoints.
   A cold cache is harmless; a broker rename is not. The broker formatter also changed (kebab-case
   with a prefix instead of MassTransit's default), so **no `MessageBus:EndpointPrefix` value
   reproduces the pre-upgrade queue names**: an existing deployment sets
   `MessageBus:PreserveDefaultEndpointNames=true` to keep its queues and subscriptions, and pins
   `Cache:KeyPrefix` explicitly if it wants a stable keyspace. A fresh deployment, or one that
   drains its queues at cutover, takes the new prefixed names.
4. **SMTP transport security.** `Smtp:EnableSsl` unset resolves to `true` outside Development. A
   relay that offers no TLS must set it to `false` explicitly (one startup warning is logged).
5. **Password change and reset revoke sessions** only when the app passes `IRefreshSessionStore`
   (and `TimeProvider`) to its `ChangePasswordHandler` / `ResetPasswordHandler` base call.
6. **Reset links** carry `#email=...&token=...` in the URL fragment; update mail templates and E2E
   assertions that expect the query-string form.
7. **Rate limiting and health.** `RateLimiting:HubPathPrefixes` (default `/hubs`) and
   `RateLimiting:AnonymousHubPermitLimit` (60 per minute) meter anonymous hub traffic;
   `PushNotifications:MaxConnectionsPerUser` defaults to 20; `HealthChecks:CacheSeconds` defaults to
   5 (0 disables); `GatewayRateLimiting:TrustedCallerSecret` and `TrustedCallerHeaderName` let a UI
   host's server-to-server calls escape the per-IP partition.
8. **MAUI heads** call `window.AttachMmcaAppLifecycle(services)` in `App.CreateWindow` for the
   biometric re-lock; custom `ILocalCacheStore` implementations override `ClearAsync()`.

## [1.185.0] - 2026-09-03

**Breaking: one added constructor parameter on `DeleteUserHandlerBase<TUser, TCommand>`.** No
namespace, type or configuration key moved.

The shared account-erasure workflow now writes the soft-deleted user marker itself (ADR-047), so it
needs the cache:

```diff
-DeleteUserHandlerBase(IUnitOfWork unitOfWork, ILogger logger)
+DeleteUserHandlerBase(IUnitOfWork unitOfWork, ICacheService cacheService, ILogger logger)
```

The mechanical fix, in each app's `DeleteUserHandler`:

1. Add `ICacheService cacheService` to the handler's own constructor (if it is not already there) and
   pass it to the base as the **second** argument, between `unitOfWork` and `logger`. `ICacheService`
   lives in `MMCA.Common.Application.Interfaces` and is already registered by `AddCaching()`, so no
   DI change is needed.
2. Delete any hand-rolled marker write the handler queued on the `afterCommit` collection from
   `OnAfterSoftDeleteAsync`, together with the `LoggerMessage` partial that logged its failure. The
   base writes the marker first, ahead of the whole `afterCommit` tail, and handles the failure the
   same way. A handler that kept its own copy would only re-stamp the same key under the same
   lifetime.
3. If deleting that write leaves `ICacheService` unused elsewhere in the handler, keep the
   constructor parameter anyway: the base needs it.

## [1.184.0] - 2026-09-03

**Breaking: namespace moves only.** No type, member, signature, configuration key, database object
or runtime behavior changed. Eight flat public namespaces that each held 17 to 23 types were split
by concern (feature by folder, rubric §5); the folder and the namespace stay equal.

| Old namespace | Types | New namespace(s) |
|---|---|---|
| `MMCA.Common.Application.Interfaces.Infrastructure` (dissolved) | `IRepository`, `IUnitOfWork`, `IQueryableExecutor`, `IUpdatePropertySetter`, `IUniqueConstraintViolationDetector`, `IEntityConfigurationAssemblyProvider`, `IDataSourceService`, `DataSourceKey`, `IOutboxAdministration` | `MMCA.Common.Application.Interfaces.Infrastructure.Persistence` |
| | `IPushNotificationSender`, `INativePushSender`, `IPushDeviceRegistrar`, `ILiveChannelPublisher`, `INotificationRecipientProvider`, `NullNotificationRecipientProvider` | `MMCA.Common.Application.Interfaces.Infrastructure.Notifications` |
| | `IFileStorageService`, `IImageProcessor`, `ImageContentSniffer` | `MMCA.Common.Application.Interfaces.Infrastructure.Storage` |
| | `ICurrentUserService`, `IPasswordHasher`, `ITokenService`, `ISoftDeletedUserValidator` | `MMCA.Common.Application.Interfaces.Infrastructure.Auth` |
| | `IEmailSender` | `MMCA.Common.Application.Interfaces.Infrastructure.Mail` |
| `MMCA.Common.Application.Interfaces` (keeps `ICacheService`, `ICorrelationContext`, `IDistributedLock`, `IScheduledJob`, `ITenantContext`, `IAuditTrailReader`) | `IEventBus`, `IEventUpcaster`, `IEventUpcasterRegistry`, `IIntegrationEventHandler`, `IDomainEventDispatcher`, `IDomainEventHandler` | `MMCA.Common.Application.Interfaces.Events` |
| | `IEntityDTOMapper`, `IEntityDTOProjector`, `IEntityQueryService`, `ICreateRequest` | `MMCA.Common.Application.Interfaces.Mapping` |
| | `INavigationMetadata`, `INavigationPopulator`, `NavigationMetadata` | `MMCA.Common.Application.Interfaces.Navigation` |
| `MMCA.Common.Application.UseCases` (keeps `CqrsContractInspector`) | `ICommand`, `IQuery`, `ICommandHandler`, `IQueryHandler`, `ICommandWithRequest` | `MMCA.Common.Application.UseCases.Contracts` |
| | `ICacheInvalidating`, `IFeatureGated`, `IHasTimeout`, `IQueryCacheable`, `IRequiresPermission`, `ITransactional` | `MMCA.Common.Application.UseCases.Markers` |
| | `CreateEntityHandler`, `CreateEntityHandlerBase`, `DeleteEntityCommand`, `DeleteEntityHandler`, `UpdateEntityCommand`, `UpdateEntityHandler`, `MutateEntityHandlerBase`, `ChildEntityHandlerBase`, `IEntityUpdateCommandApplier`, `MutationContext` | `MMCA.Common.Application.UseCases.Crud` |
| `MMCA.Common.Shared.Auth` (keeps `AuthClaimTypes`, `ClaimsPrincipalExtensions`, `RoleNames`, `RoleValue`) | `LoginRequest`, `RegisterRequest`, `RefreshTokenRequest`, `ForgotPasswordRequest`, `ResetPasswordRequest`, `ChangePasswordRequest`, `ChangePreferencesRequest`, `OAuthCodeExchangeRequest` | `MMCA.Common.Shared.Auth.Requests` |
| | `AuthenticationResponse`, `RefreshSessionSummaryResponse`, `UserPreferencesResponse` | `MMCA.Common.Shared.Auth.Responses` |
| | `IPermissionRegistry`, `PermissionRegistry`, `PermissionRegistryBuilder` | `MMCA.Common.Shared.Auth.Permissions` |
| `MMCA.Common.Shared.ValueObjects` (keeps `ValueObject`, `Enumeration`, `EnumerationJsonConverterFactory`) | `Address`, `AddressInvariants`, `Email`, `EmailInvariants`, `PhoneNumber`, `PhoneNumberInvariants` | `MMCA.Common.Shared.ValueObjects.Contact` |
| | `Money`, `Currency`, `CurrencyJsonConverter` | `MMCA.Common.Shared.ValueObjects.Financial` |
| | `DateRange`, `DateTimeRange` | `MMCA.Common.Shared.ValueObjects.Time` |
| `MMCA.Common.API.Startup` (keeps `WebApplicationBuilderExtensions`, `WebApplicationExtensions`, `ModuleHostContext`, `ModuleHostExtensions`, `DatabaseInitializationExtensions`, `MiniProfilerExtensions`, `SignalRExtensions`) | `MiddlewarePipelineBuilder`, `MiddlewarePipelineStep`, `MiddlewarePipelineStepNames` | `MMCA.Common.API.Startup.Pipeline` |
| | `AppAssociationEndpointExtensions`, `AppAssociationOptions`, `JwksEndpointExtensions`, `OidcDiscoveryEndpointExtensions`, `OpenApiEndpointExtensions` | `MMCA.Common.API.Startup.Endpoints` |
| | `JwtAuthorityExtensions`, `InsecureJwtMetadataWarningStartupFilter` | `MMCA.Common.API.Startup.Auth` |
| `MMCA.Common.Testing` (dissolved; `MMCA.Common.Testing.Builders` is unchanged) | `SqlServerIntegrationTestFixtureBase`, `ServiceBusEmulatorFixtureBase`, `CrossServiceFixtureBase`, `CrossServiceDataSource`, `IIntegrationTestFixture`, `IntegrationTestBase`, `ProductionHostApplicationFactory` | `MMCA.Common.Testing.Fixtures` |
| | `ProblemDetailsContractTestsBase`, `OpenApiContractTestsBase`, `ServiceInfoVersioningContractTestsBase`, `SecurityHeadersTestsBase`, `GracefulShutdownTestsBase`, `DecoratorPipelineOrderTestsBase`, `MiddlewarePipelineOrderTestsBase`, `MmcaGatewayHardeningTestsBase` | `MMCA.Common.Testing.Conformance` |
| | `JwtTokenGenerator`, `TestPolling`, `RecordingHttpForwarder`, `DependencyInjectionAssert`, `FeatureManagementTestExtensions`, `RateLimiterTestExtensions`, `HandlerTestBase` | `MMCA.Common.Testing.Support` |
| `MMCA.Common.Infrastructure.Persistence.Outbox` (keeps `OutboxMessage`) | `OutboxProcessor`, `OutboxFinalizer`, `OutboxCycleResult`, `OutboxSignal`, `IOutboxSignal`, `OutboxMetrics`, `EventNameResolver` | `MMCA.Common.Infrastructure.Persistence.Outbox.Processing` |
| | `OutboxAdministration`, `OutboxCleanupService`, `OutboxDisabledNoticeService`, `OutboxSettings` | `MMCA.Common.Infrastructure.Persistence.Outbox.Administration` |

Not moved, deliberately: `MMCA.Common.Application.UseCases.Decorators` (one concept, nine
cross-cutting concerns times command and query), `MMCA.Common.Domain.Interfaces` (the entity marker
interfaces) and `MMCA.Common.Testing.Architecture` (a flat namespace by design, ADR-015).

Extension methods are the one place the compiler cannot point you at the new `using`: a call such
as `app.MapJwksEndpoint()` now needs `using MMCA.Common.API.Startup.Endpoints;`, and the error is
CS1061 ("does not contain a definition") rather than a missing type.

## [1.183.0] - 2026-09-02

**Breaking: namespace moves only** (feature-by-folder reorganization of the framework packages,
rubric §5). No type, member or behavior changed.

| Old namespace | New namespace(s) |
|---|---|
| `MMCA.Common.Infrastructure.Services` and `MMCA.Common.Infrastructure.Settings` (dissolved) | `MMCA.Common.Infrastructure.Messaging` (+ `.Consumers`), `.Notifications.Push`, `.Notifications.Live`, `.Storage`, `.Auth`, `.Context`, `.Mail`, `.Scheduling`, `.Caching`, `.Persistence` (+ `.DataSources`, `.AuditTrail`, `.Outbox`, `.Tenancy`), each settings class beside the feature it configures |
| `MMCA.Common.Infrastructure.Hubs` (`NotificationHub`) | `MMCA.Common.Infrastructure.Notifications` |
| `MMCA.Common.UI.Services.Capabilities`, `.Capabilities.Browser`, `.Capabilities.Fallbacks` | `MMCA.Common.UI.Services.Capabilities.{Accessibility, Auth, DeviceStatus, DeviceStorage, Geo, Interop, Media, Navigation, Notifications}` (contract, browser implementation and null fallback together per family) |
| `MMCA.Common.UI.Maui.Capabilities` | `MMCA.Common.UI.Maui.Capabilities.{same families}` |
| `MMCA.Common.UI.Services` (root grab-bag) | `MMCA.Common.UI.Services.Api`, `.Culture`, `.Preferences`, `.Navigation`; `ThemeService` to `MMCA.Common.UI.Theme`; `MMCA.Common.UI.Services.Auth` gained `.Tokens` and `.OAuth` |
| `MMCA.Common.UI.Components` | `MMCA.Common.UI.Components.{PageState, Lists, Sharing, Forms, Auth}`; theme components to `MMCA.Common.UI.Theme`, culture components to `MMCA.Common.UI.Globalization` (consumer `_Imports.razor` files need the new `@using` lines) |

`MMCA.Common.Testing.Architecture` was reorganized folder-only (`Rules/{Topic}/`, `Bases/{Topic}/`);
its namespace did not change.

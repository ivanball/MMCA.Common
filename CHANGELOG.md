# Changelog

All notable changes to the MMCA.Common packages are documented here. The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/); versions follow [Semantic Versioning](https://semver.org/)
and are the git release tags (see [the published versioning policy](https://ivanball.github.io/docs/guides/common-VERSIONING.html)).

## [1.345.0] - 2026-12-13

### Added

- **`ISignInLinkTokenService.HasOutstandingAsync`** (MMCA.Common.Application, MMCA.Common.Infrastructure). Tells whether a token of a purpose is still outstanding for an address (issued, not redeemed, not expired, not discarded), read from the shared store so a token consumed on another replica reads as gone. A handler uses it to avoid re-issuing, and so superseding, an invitation the recipient may still hold. **Breaking** for a type that implements `ISignInLinkTokenService` itself (the framework's `SignInLinkTokenService` implements it); see UPGRADING.md.
- **A fitness rule against `{EventId}` in log templates** (MMCA.Common.Testing.Architecture). Microsoft.Extensions.Logging stamps every entry with its own `EventId` (the id and method name the `[LoggerMessage]` generator assigns), and the Serilog provider writes it under the same name, so a template's `{EventId}` is overwritten and the domain id never reaches the log store. The new `ArchitectureRules.LogTemplatesAvoidReservedPropertyNames` (with `ReservedLogTemplatePropertyNames`) fails on such a template in any assembly of the map, case-insensitive and with or without `@` or `$`. `NamingConventionTestsBase` runs it as `LogTemplates_ShouldNotUse_ReservedPropertyNames`, so every repo that subclasses the base gets it. **Behavior change:** a consumer whose `[LoggerMessage]` templates use `{EventId}` fails that test until it renames the placeholder and the parameter; see UPGRADING.md.

### Fixed

- **A multipart upload cut off before its closing boundary answers 400, not 500** (MMCA.Common.API). `OversizeFormResourceFilter` reads the form before model binding and let the `IOException` ("Unexpected end of Stream") of a body that ends before the closing boundary escape to the exception handler, which answered 500 and logged an Error. It now catches exactly that type (a subclass, such as a reset connection, still escapes), so model binding reports the form as unreadable and the action answers the 400 "Failed to read the request form" as for any other malformed form.
- **The role-change confirmation on the user list names the lock as the way to cut access now** (MMCA.Common.UI). `UserAdminList`'s `Confirm.Role.Message` now reads "... The new permissions apply when their session next refreshes, within a few minutes. Lock the account to cut access now." (Spanish to match), so the list and a consumer's user detail page can state the same rule in the same words.
- **The open notification inbox follows the badge** (MMCA.Common.UI). `NotificationInbox` loaded its list once and on real-time pushes, while `NotificationBell` polls the unread count every 30 seconds through the same scope, so an inbox left open across a scope change showed the old list beside the new count until it was left and re-opened. The page now reloads when the shared count changes from anywhere but the page itself (marking one or all read does not reload it).
- **The webhook payload-too-large warning keeps its event id** (MMCA.Common.Application). `WebhookFanOutHandler`'s warning named the webhook event `{EventId}`, which the logger's own EventId overwrote; it is now `{WebhookEventId}`.

## [1.344.0] - 2026-12-10

### Added

- **Visitor-origin forwarding on any server-side client** (MMCA.Common.UI.Web). The new `AddBrowserOriginForwarding()` extension on `IHttpClientBuilder` attaches the handler that stamps `X-Forwarded-For` (the visitor's remote IP) and `User-Agent` (the browser's user-agent) of the request behind the render onto that client's calls, so a Blazor Server host that calls its API through its own typed or named client forwards the visitor exactly as the framework's `"APIClient"` already does. Nothing is sent when no request is in scope. It is server only (never on a WebAssembly client), and it pairs with `AddTrustedCallerHeader` on this host plus `RateLimiting:TrustedCallerSecret` on the API, which together let the API count this host's anonymous calls per visitor instead of against the host's one address. `AddCommonServerTokenStorage()` now attaches the handler to `"APIClient"` through the same extension, with no change in behavior.
- **Role display names on the role administration pages** (MMCA.Common.UI). `RoleAdminList` and `RoleAdminEdit` take the optional `RoleLabel` parameter (`Func<string, string>?`) that `UserAdminList` already has: the list shows the label in the Role column and in each edit link's accessible name, the editor in its default title, while the edit route, the load and the save keep the raw role value. Not set, both render the raw name as before.

## [1.343.0] - 2026-12-10

### Added

- **A fitness rule that every command and query declares its authorization** (MMCA.Common.Application, MMCA.Common.Testing.Architecture). The authorization decorators deny only requests that implement `IRequiresPermission`, so a request with no marker runs for any caller; an HTTP endpoint adds its own policy, but a gRPC service, an integration event handler, the outbox and an internal command rely on the marker alone (STRIDE-E-001). The new `[AuthorizationNotRequired("reason")]` attribute (`MMCA.Common.Application.UseCases.Markers`) records that a request is deliberately open, and why; it changes nothing at run time. The new `RequestAuthorizationDeclarationTestsBase` fails on any concrete command or query (found by its `ICommand<TResult>` or `IQuery<TResult>` marker, or through the `ICommandHandler` or `IQueryHandler` a concrete type implements for it, so a request without the optional marker is still checked) that neither implements `IRequiresPermission` nor carries the attribute with a reason, or that declares both. It has `TargetAssemblies`, a `ReviewedUndeclaredRequests` list with stale-entry detection, a `MinimumScannedRequests` floor and an `IncludeRequest` filter, and the rule body is `ArchitectureRules.RequestsDeclareAuthorization` (with `CqrsRequestTypes` and `AuthorizationDeclarationProblem`). Opt in: nothing fails until a repo adds the subclass. Common adopts it, and its three internal commands (push page delivery, push installation cleanup, webhook delivery) now say why they are open. **Behavior change:** `SendPushNotificationCommand` and `GetNotificationHistoryQuery` now implement `IRequiresPermission` with `notifications:manage`, the permission their endpoints already require, so a dispatch from a hop other than HTTP is checked too; the four inbox requests (`GetMyNotificationsQuery`, `GetUnreadNotificationCountQuery`, `MarkNotificationReadCommand`, `MarkAllNotificationsReadCommand`) carry `[AuthorizationNotRequired]`, since each acts only on the caller's own inbox.

### Security

- **.NET December security patch** (all packages). Two High denial-of-service advisories cover the .NET 10.0.15 and 11.0.0 libraries: GHSA-jhxf-6qff-p2jg (CVE-2026-128145: the runtime, System.Text.Json, System.Formats.Cbor, Microsoft.Bcl.Cryptography) and GHSA-rqwp-67g9-2w53 (CVE-2026-136568: ASP.NET Core, Microsoft.Extensions.Validation). The framework packages move to 10.0.16 on net10.0 and 11.0.1 on net11.0 (Microsoft.Extensions.*, ASP.NET Core and EF Core alike), and the build SDK to 11.0.101. Microsoft.Bcl.Cryptography arrives transitively through Microsoft.IdentityModel.Tokens and Microsoft.Data.SqlClient, which floor vulnerable versions, so it is now pinned and referenced directly by MMCA.Common.UI, .Grpc, .Infrastructure, .Aspire and .Aspire.Hosting; consumers receive the patched version through those packages. A deployed host also needs the patched runtime (10.0.16 or 11.0.1) in its base image, since the advisories cover the shared framework too.

- **Deleting a passkey needs a recent sign-in** (MMCA.Common.API, MMCA.Common.Application). `PasskeysControllerBase.DeleteAsync` now applies the same step-up check that registering a passkey already did (`PasskeyStepUp`: the token's `auth_time` within `PasskeyStepUp.MaxSignInAge`, 10 minutes; a token with no `auth_time` is refused, and a second factor does not stand in for it). Before this, any valid access token could remove the owner's passkeys, so a stolen token could strip a way into the account. A refused delete answers 403 with the existing `Passkeys.StepUpRequired` code (new factory `PasskeyErrors.StepUpRequiredToDelete`), so a client that already handles a refused registration handles this the same way. Renaming a passkey is unchanged. **Behavior change:** a client that deletes passkeys with an older token must send the user through a fresh sign-in first (see UPGRADING.md).

- **gRPC failures no longer send an inner exception's message** (MMCA.Common.Grpc). When a `ResultFailureException` carrying no errors wraps an inner exception, `GrpcResultExceptionInterceptor` used to answer `Internal` with the detail `"<message>: <inner message>"`. The inner message is whatever a lower layer wrote (a database driver, an HTTP client, a file call) and can name hosts, paths, connection details or data. The detail is now the application's own message only, and the inner exception is logged on the server at Warning with its stack. **Behavior change:** a client that read the inner cause out of `Status.Detail` finds it in the server log instead.

- **The MCP rate limits hold through a Redis outage** (MMCA.Common.API, MMCA.Common.Mcp). With `RateLimiting:Distributed` on, the endpoint-wide `mcp` policy and the per-tool limit (`Mcp:Tools:<name>:PermitsPerMinute`) failed open on a Redis fault, so every tool call went through for as long as Redis was down. An MCP call can drive a paid model or an expensive tool, so both now count in this process for the outage, as the `auth-ip` login throttle already did. The allowance during an outage is per instance (the configured limit times the replica count), and it returns to one shared allowance when Redis recovers. The global and `wellknown` policies still fail open.

- **Passkey origins must be https, or http on loopback, and inside the relying party** (MMCA.Common.Passkeys). The startup validation behind `AddPasskeys` accepted any absolute `http` or `https` origin. A ceremony page served over plain `http` on a real host can be rewritten by anyone on the network path, who can then drive a ceremony the user did not mean. `Passkeys:Origins` now accepts `http` only on a loopback host (`localhost`, `*.localhost`, `127.0.0.1`, `[::1]`), in every environment, and each origin's host must be `Passkeys:RelyingPartyId` or a subdomain of it (the rule browsers apply to `rp.id`, so such an origin could never complete a ceremony anyway). **Breaking:** a host configured with an `http` origin on any other host, or an origin outside the relying party, now fails at startup with an `OptionsValidationException` naming the key (see UPGRADING.md).

- **MCP tool calls leave an audit trail** (MMCA.Common.Mcp, MMCA.Common.Aspire). Nothing recorded who called which MCP tool or what the governance filter refused, so a misused tool or a probing client left no trace. Every `tools/call` now writes one line under the `MMCA.Common.Mcp.ToolCalls` log category: Information for a completed call, Warning for a tool error result, an exception or a refusal (`Mcp.ToolUnavailable`, `Mcp.Forbidden`, `Mcp.RateLimited`). It also adds one to the new `mmca.mcp.tool.calls` counter on the `MMCA.Common.Mcp` meter, tagged `tool` and `outcome`, which `AddServiceDefaults` exports. The caller is recorded as the subject claim or `anonymous`, never a name, email or IP. Tool arguments are never logged. A tool name the endpoint does not serve is recorded as `(unregistered)`, so a caller cannot write free text into the log.

- **The write handlers apply the caller's row scope in their own load** (MMCA.Common.Application, MMCA.Common.Infrastructure, MMCA.Common.API). The built-in update and delete endpoints checked the read scope in the controller and then sent a command whose handler loaded the target by id alone, so any other path that sends `UpdateEntityCommand`, `DeleteEntityCommand` or a child-entity command (a custom action that skipped the check, a gRPC service, an MCP tool, an internal command) could change a record the caller cannot read, and the controller check was a separate read ahead of the write (STRIDE-E-003). A scope is now declared once, as an `IEntityScopeProvider<TEntity, TIdentifierType>` registered in DI (namespace `MMCA.Common.Application.UseCases.Crud.Scoping`). `DeleteEntityHandler`, `MutateEntityHandlerBase` (and so `UpdateEntityHandler` and `RemoveChildEntityHandlerBase`) and `AddChildEntityHandlerBase` filter the target by it in the one query that loads it, and an out-of-scope id answers "not found" exactly like a missing one. The handlers reach the provider through the unit of work they already take (the unit of work now implements `IEntityScopeSource`), so no derived handler changes its constructor. The default `GetReadSpecificationAsync` returns the same scope, so the read endpoints and the export filter by it, and with a provider registered the built-in update and delete endpoints skip their `RefuseOutOfScopeWriteAsync` pre-check read, because the handler applies the scope (a custom action that calls it still checks, as defense in depth). `EntityScope.LoadAsync` lets a handler that overrides `LoadAsync` keep the scope. With no provider registered nothing changes: no extra query, the same by-id loads, and `ScopeWritesToReadSpecification` plus the controller pre-check behave as before. `EntityReadScopeDeclarationTestsBase` accepts a concrete provider for the controller's entity as the controller's declaration, searched in the new `ScopeProviderAssemblies` (default `TargetAssemblies`), so a controller whose override moved into a provider still passes. See UPGRADING.

- **Anonymous traffic is metered per client address** (MMCA.Common.API). The global limiter gave every anonymous request outside the hub paths a no-limiter partition, so the anonymous routes no named policy covers (the OAuth challenge starts and completion, refresh and sign-out by refresh token, any `[AllowAnonymous]` route or public read a consumer adds) were unthrottled from a single source (STRIDE-D-001). They now count in one window per client address (IPv6 /64), `RateLimiting:AnonymousPermitLimit` requests a minute (default 300; null or 0 turns it off). A server-rendered UI host, whose anonymous calls all leave from its own address, is counted per visitor it forwards when it proves itself with the trusted-caller secret: the new `RateLimiting:TrustedCallerSecret` (in `RateLimiting:TrustedCallerHeaderName`, default `X-Internal-Caller-Key`, compared in constant time) takes the value the UI host has as `GatewayRateLimiting:TrustedCallerSecret`. `X-Forwarded-For` from any other sender is never read beyond the forwarded-headers step. On the shared Redis counter the window has its own scope and fails open on a fault, as the global window does; the credential endpoints keep the `auth-ip` policy, which counts locally through an outage. Health, `/.well-known` and gRPC stay bypassed, and the hub window is unchanged. **Behavior change:** a host that calls `AddCommonRateLimiting` now answers 429 to more than 300 anonymous requests a minute from one client address. Set `RateLimiting__AnonymousPermitLimit=0` on a service behind `MmcaGateway` (every request reaches it from the gateway's address, and the gateway meters per visitor at the edge), and give a directly exposed API that a Blazor Server UI host calls the trusted-caller secret. The sample deployment exposes its API directly, so it gets the default window unchanged. See UPGRADING.

- **A sign-in lockout applies only to the network the failures came from** (MMCA.Common.Application, MMCA.Common.Infrastructure). The lockout counted failures per email address alone and was checked before the password, so anyone who knew an address could keep its owner out with about a dozen requests an hour from anywhere (STRIDE-D-002). `LoginProtectionService` now counts per account AND client network (IPv4 /24, IPv6 /64, an IPv4-mapped address as its IPv4 form): a lockout tripped from one network refuses only that network, and a request with no usable address counts in one shared "unknown network" bucket per account, never in a known network's. A separate per-account ceiling, the new `LoginProtection:MaxFailedAttemptsPerAccount` (default 50 in the same window), still locks the account on every network against guessing spread across many networks. Both scopes keep the counter-store marker, so a lockout still holds through a cache outage; every key carries hashes only. `ILoginProtectionService` gains `CheckLockoutAsync`, `IncrementFailedAttemptsAsync` and `ResetFailedAttemptsAsync` overloads that take `clientIpAddress`, with default implementations that call the email-only ones, so an existing implementation keeps compiling; the email-only overloads are obsolete and, on `LoginProtectionService`, forward a null address. Password sign-in passes the client address; the signed-in password-change and two-factor checks (keyed by user id) and the email-confirmation claim (behind its emailed token) pass none, which keeps their limits exactly as they were. The `mmca.auth.lockout` counter gains a `mmca.auth.lockout.scope` tag (`network` or `account`). See UPGRADING.

- **Sign-in lockout holds through a cache outage** (MMCA.Common.Infrastructure). `LoginProtectionService` kept the lockout only in `ICacheService`, and the shipped two-level cache answers a miss and drops a write when Redis is unreachable. A lockout therefore lapsed for the outage's length while the attempt counter kept counting, and a password guesser met no backoff. A lockout is now also recorded as a counter in `ICounterStore` (key `login:lockout-mark:<hash>`, living for the lockout's length), which counts in this process on a Redis fault, and the check honors either record. Through an outage the lockout applies per replica. Only when the counter store fails too does the check fail open. **Behavior change:** a sign-in check for an account with no cached lockout costs one extra counter-store read.

- **Native OAuth completions require PKCE** (MMCA.Common.API). A completion that redirects to an allow-listed custom scheme (`OAuth:AllowedReturnUrlSchemes`, ADR-043) handed the single-use code to whatever app answered that scheme, and PKCE (S256 `code_challenge`) was optional. A custom scheme is not owned by one app, so another app registered for it could capture the code and redeem it without a verifier. `OAuthControllerBase.CompleteAsync` now refuses a native completion whose challenge carried no `code_challenge`, redirecting to the native callback with `error=code_challenge_required` before the user is signed in or any token pair is minted (RFC 8252 section 8.1). Web completions to `OAuth:UIBaseUrl` are unchanged, and the framework's own `MauiExternalAuthBroker` already sends S256 PKCE. **Breaking:** a native client that starts the provider challenge without `code_challenge` and `code_challenge_method=S256` now gets `code_challenge_required` (see UPGRADING.md).

- **View-as stays read-only on deferred hops** (MMCA.Common.Infrastructure). A view-as request (ADR-137) refuses every command, but the origin captured for an internal command, an outbox row or a broker message carried the viewed user's id, roles and permissions and not the `act_sub` marker, so the restored work ran later as the viewed user with full write rights. `AmbientOrigin` now carries `act_sub` and `vag` with the permissions and puts them back on the restored principal, so `ViewAsCommandDecorator` refuses the deferred command exactly as it refuses the inline one (STRIDE-E-005). No schema change: an ordinary caller is still written as the bare JSON array of permissions; only a view-as capture is written as an object (`{"permissions":[...],"act_sub":"...","vag":"..."}`) in the existing `UserPermissions` column and `MMCA-User-Permissions` header. **Behavior change:** a host on an earlier version that reads such a row or message restores no permissions from it (it can never gain any), so roll every host forward before relying on it.

- **Background hops verify the identity they restore** (MMCA.Common.Infrastructure, MMCA.Common.Shared, MMCA.Common.Aspire). A broker message, an outbox row and an internal-command row each carry the user id, roles, permissions and tenant of the request that produced them, and the hop that runs them restored those values as written. Anyone able to publish to the broker or write to one of those tables could therefore run a handler as any user, with any permissions, in any tenant (STRIDE-S-001, STRIDE-T-001). Each origin is now signed with HMAC-SHA256 under a key from the new `MessageBus:OriginSigning` section (`OriginSigningSettings`: `Mode` Off, Permissive or Enforce; `EnforceAfterUtc`; `CurrentKeyId`; `Keys`, at least 32 characters each). The signature covers the hop, the message or row id, the event or command type, a SHA-256 of the body and every restored value, so it cannot be moved to another message or row. A broker message carries it in the new `MMCA-Origin-Signature` header (`MessageHeaders.OriginSignature`). A row carries it as a `sig` member of the existing `UserPermissions` value, so there is no migration. Under Enforce a broker message that fails verification is dead-lettered with reason `origin-unverified` before any handler runs, and a row that fails runs with no user and no tenant. Every check is counted on the new `MMCA.Common.OriginSigning` meter (`mmca.origin.verifications`, tagged `hop`, `outcome` and `action`), which `AddServiceDefaults` exports. A broker or internal-command host with signing inactive logs one startup Warning outside Development. Key rotation keeps old keys verifying while `CurrentKeyId` signs new origins. **Behavior change:** the default (Permissive, no key) signs and checks nothing, as before. Configuring a key starts signing, and Enforce then refuses every unsigned or altered origin, so every service that shares a broker or a database must carry the same key set (see UPGRADING.md).

- **AI prompt logging is Development only** (MMCA.Common.AI). `AddMmcaChatClient` added the Microsoft.Extensions.AI logging client in every environment, and that client writes whole prompts and responses at Trace, so lowering the log level on a production host recorded user content (STRIDE-I-003, partial). The logging layer is now added only on a Development host, the same rule that already gated sensitive OpenTelemetry capture. **Behavior change:** outside Development the pipeline has no `LoggingChatClient`; usage, cost and the `gen_ai` traces are unchanged. Mandatory PII redaction (the other half of STRIDE-I-003) is not part of this change.

- **The publish jobs install the exact pinned SDK** (`release.yml`). `publish` and `publish-maui` hold the nuget.org OIDC identity but installed a floating `11.0.x` SDK, so a release could push with an SDK nothing had been built or tested with (STRIDE-T-002, partial). Both now install exactly the version `global.json` pins (11.0.101), and `SampleDeploymentObservabilityTests` fails the build when the two drift, so a `global.json` bump must update the publish jobs in the same change. The CycloneDX tool in the pack jobs is still installed by version without a hash; that half of STRIDE-T-002 is open.

- **A locked or revoked account no longer keeps a Blazor Server circuit** (MMCA.Common.UI.Web, MMCA.Common.UI). When an API refused the circuit's token, the circuit renewed it through `POST /auth/session/handoff`, which ran validate-or-refresh: the access cookie still held that unexpired token, so the handoff returned it unchanged and the session never ended. WebAssembly was not affected (its calls go through the same-origin proxy, which forces a refresh on a 401). The circuit now asks the handoff to force a refresh (`?refresh=1`), so the identity endpoint decides and a refused refresh signs the circuit out.

### Fixed

- **The session handoff no longer reads an identity outage as a sign-out** (MMCA.Common.UI.Web). A refresh the identity endpoint could not decide (5xx, 429, timeout) answered 401 `no_session`, which the circuit treats as a definitive end. It now answers 503 `session_refresh_unavailable` with `Retry-After`, as the same-origin proxy does, and the circuit keeps the session.

- **A throttled external sign-in lands on the UI login page** (MMCA.Common.Aspire.Hosting). The gateway's edge limiter redirects a throttled `/auth/oauth/*` request to `/login?error=oauth_throttled` under `OAuth:UIBaseUrl`, which the AppHost set on Identity only, so the browser landed on the gateway's own `/login`. `WithMmcaUi` now sets it on the gateway as well. Deployed hosts set `OAuth__UIBaseUrl` on their gateway in their infra.

- **Android Back closes the app at the first history entry** (MMCA.Common.UI). `nav-interop.js` `tryGoBack` read `history.length`, which counts forward entries too, so after a deep-link cold start Back returned to the landing page and then never closed the app. It now goes back and waits for the `popstate` a real traversal fires; none within 400 ms means the first entry, and the MAUI host closes the app.

- The machine-client role refusal (`MachineClients.RoleNotAllowed`, English and Spanish) and the admin page's role hint name all four refused permissions (viewing as users, managing users, managing roles, managing clients), not only the first two.

## [1.342.0] - 2026-12-08

### Added

- **`EntityReadScopeDeclarationTestsBase`** (MMCA.Common.Testing.Architecture). A fitness function that fails on any concrete controller built on `EntityControllerBase` that never says who may read its rows: it must override `GetReadSpecificationAsync` or `GetExportSpecification`, carry `[PublicCachedReads]`, or be a reviewed entry in `ReviewedUnscopedControllers` (a controller whose every admitted caller may read every row, such as an admin-only resource). The default hook scopes nothing, and since this release the built-in update and delete follow the same hook, so a forgotten override leaves reads and writes unscoped. Adopt it as a thin subclass naming `TargetAssemblies`, the reviewed entries and a `MinimumScannedControllers` floor; stale entries fail, and `IncludeController` narrows the scan.

### Security

- **The gateway removes a client-supplied tenant header** (MMCA.Common.Gateway). `AddMmcaGateway` now strips the tenant header (`Tenancy:HeaderName`, default `X-Tenant-Id`) from every proxied request. A service that sets `Tenancy:TrustTenantHeader` assumes the header came from a trusted gateway, but this gateway set none and forwarded whatever the client sent, so a caller with no tenant claim, or any caller of an anonymous endpoint, could pick another tenant. A deployment whose own trusted edge sets the header in front of the gateway opts back in with `MmcaGateway:ForwardTenantHeader` (`GatewaySettings.ForwardTenantHeader`, default false). A host that never enables header trust sees no change.
- **Startup warning for an unpersisted DataProtection key ring** (MMCA.Common.Infrastructure, MMCA.Common.API). Two-factor secrets, webhook signing secrets and session cookies are protected under the host's key ring; on the process-default ring a restart, a redeploy or a second replica leaves them unreadable (enrolled users cannot finish a two-factor sign-in, webhooks cannot be signed, a cookie written by one replica reads as absent on another). `AddTwoFactorAuthentication`, `AddWebhooks` and `AddServerAuthSessionCookie` now register one startup Warning, logged outside Development when no persistence sets `KeyManagementOptions.XmlRepository` (the vendor adapters' `AddAzureDataProtection`, `AddAwsDataProtection`, `AddGoogleCloudDataProtection`, or a host's own `PersistKeysTo...`); Azure App Service, which persists the ring itself, is skipped. It warns and does not refuse. A host's own feature that keeps protected data joins the same notice with the new `services.AddKeyRingPersistenceNotice("what it protects")`.
- **The built-in update and delete honor the read scope** (MMCA.Common.API). `CrudEntityControllerBase.UpdateAsync` and `AggregateRootEntityControllerBase.DeleteAsync` scoped nothing: a controller that limited its reads through `GetReadSpecificationAsync` (own rows, own tenant partition, published only) still let any caller who passed the endpoint's authorization change or delete an entity it could not read, by guessing its id. Both now look the entity up through the read specification first and answer the same 404 `GET {id}` answers when it is excluded, without sending the command. A `null` specification (an unscoped caller, or a controller that overrides neither hook) costs no extra read and changes nothing. **Behavior change:** a controller whose writes are deliberately broader than its reads overrides the new `ScopeWritesToReadSpecification` to return false; a custom write action that loads an entity by id calls the new `RefuseOutOfScopeWriteAsync(id, ct)` first to get the same check (see UPGRADING.md).
- **Correlation-id echo hardened** (MMCA.Common.API, MMCA.Common.Gateway). `CorrelationIdMiddleware` and `GatewayCorrelationMiddleware` keep a caller-supplied correlation id only when it is printable ASCII, now checked with an anchored `\A...\z` match so a trailing line feed cannot slip through. **Behavior change:** the gateway always writes the request header it forwards, so a correlation header sent several times reaches the service as the single value the edge echoes.
- **The theme cookie is `Secure` over HTTPS** (MMCA.Common.UI). `theme.js` sets the attribute when the page is served over `https:`; plain-HTTP development and the MAUI iOS WebView (`app://`) keep it off, since they would drop a Secure cookie.
- `EntityControllerBase` strips line breaks from the logged error code, as it already did for the message (log forging). Snyk Code analysis now excludes the unshipped `Tests/` tree (`.snyk`), and private helper parameters it misread as credentials are renamed; no public API changes.

## [1.341.0] - 2026-12-08

### Changed

- **Dependency refresh (2026-12-08 NuGet audit, no API change).** The Aspire family moves to 17.0.1 (all twelve pins, including `Aspire.Hosting.AppHost` and `Aspire.Hosting.Dotnet`); xunit.v3 and xunit.v3.extensibility.core to 4.0.4, which resolves Microsoft.Testing.Platform 2.5.3 (matching the pinned Microsoft.Testing.Extensions.Retry 2.5.3 and replacing the Legacy-deprecated 2.5.2); Serilog.Sinks.File to 8.0.0 (flushes on Fatal events, fixes a disposal race in periodic flushing; no API change), Serilog.Sinks.Console to 6.1.2 and, on the net11.0 line, Serilog.AspNetCore to 11.0.1; StackExchange.Redis to 3.5.0; Anthropic to 13.18.0; ModelContextProtocol.AspNetCore to 2.4.1; AWSSDK.S3 to 4.1.4 and AWSSDK.RDS to 4.1.3; Google.Cloud.Storage.V1 to 5.1.0, Google.Cloud.SecretManager.V1 to 3.1.0 and Google.Apis.Auth to 1.79.0; AngleSharp to 1.11.1; SonarAnalyzer.CSharp to 10.38.0.16364.
- SonarAnalyzer 10.38 adds S2365 (a property that copies a collection) and S4790 on HMAC-SHA1. Consumers building with TreatWarningsAsErrors will see S2365 on any property that returns a new collection on each read: turn it into a method, or suppress it with a justification where the property is public API. The framework's own hits are fixed the same way (`MiddlewarePipelineBuilder.StepNames` keeps its shape), and the RFC 6238 TOTP hash keeps HMAC-SHA1 under a documented suppression.

## [1.340.0] - 2026-12-07

### Added

- **Source-file length cap** (MMCA.Common.Testing.Architecture). `SourceFileLengthTestsBase` (rule `ArchitectureRules.SourceFilesStayShort`) fails the build for any hand-written `.cs` file under `Source/` over 400 lines (`MaxLines`), skipping build output, `Migrations` and generated files; tests are not capped. A repo lists today's offenders in a baseline file (`BaselinePath`, read by `ArchitectureRules.ReadSourceFileLengthBaseline`: one `<lines> <repo-relative path>` per line) that only shrinks: a listed file may not grow past its number, an entry for a file now within the cap or gone fails until removed, and a new file over the cap always fails. Common adopts it with a 51-entry baseline. Consumers opt in with a thin subclass; `Tools/Scripts/source-file-length-baseline.ps1` in the workspace writes a first baseline.

### Changed

- `FolderWidthTestsBase` counts a partial file `Type.Part.cs` with the `Type.cs` beside it as one unit, as it already counted a `.razor` component with its code-behind, so splitting a long type into partial files never widens its folder. The rule only counts fewer files than before, so no folder that passed starts failing. The two layout rules (folder width and source-file length) now sit under `Bases/Governance/Layout` and `Rules/Governance/Layout`; their namespace is unchanged.
- The four longest framework types are split into partial files by concern, each file now under the cap: `DataGridListPageBase<TDto>` (MMCA.Common.UI, 10 files), `OutboxProcessor` (7), `ApplicationDbContext` (5) and `AuthenticationServiceBase<TUser>` (6). `ApplicationDbContext` and `AuthenticationServiceBase<TUser>` are now declared `partial`; members, signatures and behavior are unchanged (a moves-only split), so a subclass needs no change.

## [1.339.0] - 2026-12-07

### Breaking

- **Breaking (validation wire codes):** the framework request validators answer under framework-namespaced codes (`<Request>.<Property>.<Rule>`) instead of the generic codes synthesized from a bare property name, and the shared `AddressValidator` answers under `Address.<Field>.<Rule>` wherever the address sits. A generic code such as `Email.Required` or `Title.Required` is also what a consumer's own validator emits, and the error localizer translates by code in every culture, so a framework resource key under it would have replaced the consumer's message. Every new code carries an English key equal to the message the rule shows today (an English response reads as before) and a Spanish key in `ErrorResources.es.resx`. Messages, status codes and `target` values are unchanged; only `code` moves. The address rule classes (`AddressLine1Rules<T>`, `AddressLine2Rules<T>`, `CityRules<T>`, `StateRules<T>`, `ZipCodeRules<T>`, `CountryRules<T>`) gain an optional `codePrefix` constructor parameter (source compatible; recompile), and without one keep the old codes. `ChangePreferencesHandlerBase` refuses a missing request with `User.Preferences.Required` (the code its validator uses) instead of failing on a null reference.
- **Breaking (Testing.Architecture):** `ProtoContractTestsBase` gains `ProtoContracts_ShouldNotBreak_ThePublishedContract`, which reads the published `.proto` files through git at the merge base with `origin/<GITHUB_BASE_REF>` (pull requests) or `origin/main`; a pull-request job whose checkout cannot read that base fails closed (check out with `fetch-depth: 0`).
- **Breaking (privacy):** `PiiAttribute` derives from `DataClassificationAttribute`, so `MMCA.Common.Domain` depends on `Microsoft.Extensions.Compliance.Abstractions`, and `AddServiceDefaults()` enables log redaction of classified values (source-generated logging only).
- **Breaking (configuration):** `AuditTrail:Enabled=true` without `AddAuditTrail()` fails startup and names the call.

  Map and fix for all four: UPGRADING.md, [1.339.0].

### Added

- **`ProtoContractTestsBase.ProtoContracts_ShouldNotBreak_ThePublishedContract`** (MMCA.Common.Testing.Architecture): compares the `.proto` files against the PUBLISHED contract, read through git at the merge base of the branch the change merges into (`origin/<GITHUB_BASE_REF>` in a pull-request job, `origin/main` otherwise, `MMCA_PUBLISHED_CONTRACT_REF` to override). A removed, renumbered, retyped or renamed rpc, field or enum value fails unless `AcceptedBreakingChanges` names the published line with a written reason; additions pass. The frozen snapshot is regenerated in the change that edits it, so on its own it could not tell an addition from a removal. A pull-request job that cannot read the base fails closed (check out with `fetch-depth: 0`); elsewhere the fact skips and names why. Rule methods: `ArchitectureRules.BuildPublishedProtoContract`, `FindBreakingProtoChanges`, `AssertNoBreakingProtoChanges`, `ResolvePublishedContractRef`.
- **`ServiceCallCycleTestsBase`** (MMCA.Common.Testing.Architecture): fails on a cycle in the synchronous service call graph, built from source (each host's `Add...Client(` calls, resolved to the `*.Contracts` project whose `Add...Client` registration calls `AddTypedGrpcClient`), unless `AllowedCycles` lists it with a reason; an allowed cycle that no longer exists also fails, so the list only shrinks. Rule methods: `ArchitectureRules.BuildServiceCallGraph`, `FindServiceCallCycles`, `AssertNoUnapprovedServiceCallCycles`.
- **Configurable supported cultures** (MMCA.Common.Shared, Infrastructure, UI): `SupportedCultures` reads `Localization:SupportedCultures` from host configuration at startup (`AddInfrastructure` and `AddUIShared` apply it), validated by `SupportedCultures.Validate` (well-formed names, no pseudo locale, no repeats, must include `en-US`); absent or empty keeps `en-US` and `es`, now also exposed as `SupportedCultures.FrameworkCultures`. `IsSupported`, `ResolveClosest`, the domain's preferred-culture invariant, request localization and the culture switcher follow the configured list. A host translates the framework's resources for a culture it adds additively: error codes through `AddErrorResources<TResource>` as before, UI strings through the new `AddUiResourceTranslations<TFrameworkResource, TTranslations>()` (consulted only while the UI culture is outside the framework's own, English as the fallback). The culture switcher names a culture with no framework resource key by its native name.
- **`AddedCultureTranslationTestsBase`** (MMCA.Common.Testing.Architecture): the consumer-side gate for added cultures. Every culture a listed host settings file configures beyond the framework's must translate every key of each framework resource the host maps to its translation anchors, and every one of the host's own `.resx` resources. Vacuous while no culture is added. Rule methods: `ArchitectureRules.ReadConfiguredCultures`, `FrameworkResourcesAreTranslated`.
- **Deterministic AI answer scorers** (MMCA.Common.AI.Testing): `IResponseScorer` and `ResponseScore`, with `ResponseScorers.MustInclude`, `MustNotInclude`, `Length` and `JsonShape` (required top-level properties and their kinds, a surrounding code fence allowed). `ScoredCorpusTestsBase` scores every committed recording of a corpus offline with the scorers declared per case and fails when the corpus pass rate falls below its `MinimumPassRate`, listing every failing case and reason. A model judge stays a consumer's own `IResponseScorer`, outside the per-PR gate.
- **`MainPageBase.UseDarkNavigationBarIcons`** and the Android **`OnSystemBarsResync(Activity, AppTheme)`** hook (MMCA.Common.UI.Maui, Run 22 D13): the system bars are re-synced when the page attaches and on every app theme change, immediately and again on the next frame, because the platform re-applies its theme's bar appearance after a Day/Dark toggle. The hook runs first (override it to re-run the head's `EdgeToEdge.Enable`, restoring the navigation-bar scrim), then the status and navigation icon overrides apply.
- **Streamed hold-back window for the content policy** (MMCA.Common.AI). `ContentPolicySettings.StreamedHoldBackCharacters` (default `DefaultStreamedHoldBackCharacters`, 128; validated 0 to `MaxStreamedHoldBackCharacters`, 4096) keeps the last N characters of a streamed answer unreleased while `BlockedResponsePatterns` is non-empty: each update is inspected joined to that tail and is yielded only once its text has left the window, so a blocked pattern split across two updates is caught before any of it reaches the caller, at a latency of N characters rather than the whole answer. A match longer than N can straddle released text and is still missed on the streamed path; raise N or use the buffered path for those. The mechanism is the new default interface member `IChatGuardrail.StreamedHoldBackCharacters` (0 by default, so an existing guardrail keeps its per-update behavior), which `GuardrailChatClient` honors for any guardrail. With no response pattern configured nothing is held back.
- **Spanish translations for framework validator wire codes** (MMCA.Common.API). `ErrorResources.resx` and `ErrorResources.es.resx` gain 31 keys each for the codes the framework validators emit under a framework-owned name: `ChangePassword.*` (8), `Register.*` (14), `User.Preferences.Required`, `User.PreferredCulture.Invalid`, and the `Address.*` codes of the shared `AddressValidator` on an `Address` property (7). The English values equal the validators' current messages, so an English response reads as before; a Spanish response now answers in Spanish. The framework validators that answered under a code synthesized from a bare property name (`Email.Required`, `Title.Required`, `Token.Required` and similar, which consumer validators also produce) now answer under namespaced codes with keys of their own (see Breaking), so a framework key never replaces a consumer's own message.
- **`[Pii]` is a data classification, and the service defaults redact it in logs** (MMCA.Common.Domain, MMCA.Common.Aspire). `PiiAttribute` now derives from `DataClassificationAttribute` (`Microsoft.Extensions.Compliance.Abstractions`, the one package `MMCA.Common.Domain` takes) and carries `PiiAttribute.PiiClassification` (taxonomy `PiiAttribute.TaxonomyName`, `MMCA`, value `Pii`); its constructor, usage and every existing fitness rule are unchanged. `AddServiceDefaults()` now enables log redaction (`EnableRedaction()`) with `ErasingRedactor` as the fallback for every classification, so a `[Pii]` property of an object logged through a `[LoggerMessage]` method with `[LogProperties]` reaches every provider with its value erased. Coverage is source-generated logging only, compiled by the extended generator in `Microsoft.Extensions.Telemetry.Abstractions`, which the project declaring the logger must reference directly; ad-hoc `Log*` calls, destructuring and interpolated messages are not classified. A host that wants a different redactor for the classification (for example a keyed hash for correlation) registers it with its own `AddRedaction(...)` call.
- **Outbox and inbox recovery drill** (tests only, no package change). `OutboxInboxRecoveryDrillTests` backs up, loses and restores a real `SqliteDbContext` database holding outbox and inbox rows, then drives the framework's `OutboxProcessor` and `EfInboxStore` over the restored database: only the rows never dispatched are published, and every message consumed before the disaster is still recorded, so a broker replay of it is refused. Unlike the backup-primitive drill beside it, a framework change can fail this one.
- **A `broker-faults` alert in the deployment sample** (`samples/deployment`). `main.bicep` provisions a sixth log-search alert over `broker.fault.count` (the `MMCA.Common.Broker` meter the framework telemetry always subscribes), paging when integration events are dead-lettered above the new `brokerFaultAlertThreshold` parameter (default 0: the first dead letter pages). It is quiet in a host that wires no broker. `OPERATIONS.md` carries its runbook section, and `SampleDeploymentObservabilityTests` pins the alert.
- **`PerMessageLogLevelTestsBase`** (MMCA.Common.Testing.Architecture, rule `ArchitectureRules.PerMessageLogsStayBelowInformation`): fails when a `[LoggerMessage]` in the messaging pipeline namespaces a subclass names, whose template marks it per-message (`{MessageId}`, `{EventType}`, `{CommandId}` or `{CommandType}`), is declared at Information, or when a pipeline type calls `LogInformation` directly. Success lines stay at Debug and failures at Warning and above. Reviewed exceptions go in `AllowedInformationLogs` with their written reason; an empty reason or a stale entry fails. MMCA.Common subclasses it over its outbox, inbox, internal-command and broker types, allow-listing the three no-handler and no-upcaster lines that fire only on misconfiguration.
- **A licence scan with a reviewed allow-list** (`.github/actions/license-scan`, a composite action like `wasm-payload-budget`). It reads every package of a restored graph, direct and transitive, from `dotnet list package --include-transitive --format json`, takes each licence from the package's `.nuspec` in the NuGet global packages folder (no network, no secret), and fails on any licence key not on the allow-list the caller names (`allow-list` input), failing closed on a missing list, a failed listing, a missing nuspec or an empty graph. `ci.yml` runs it in `build-and-test (facts + audit)` over `MMCA.Common.slnx` with `.github/license-allowlist.txt`, reviewed against the 586 package versions of the current graph; two package-scoped entries are flagged for owner review (`Deque.AxeCore.Commons`, MPL-2.0; `SonarAnalyzer.CSharp`, Sonar Source-Available). A consumer runs the same action over its own list.
- **Navigation color tokens** (MMCA.Common.UI): `--mmca-nav-hover-background` (white at 8%) and `--mmca-nav-active-background` (the lightened primary at 16%) in `app.css`, the two navigation washes MudBlazor has no palette slot for. The shared layout's nav color overrides now read the theme (`--mud-palette-appbar-text`, `--mud-palette-drawer-text`, `--mud-palette-drawer-icon`) or these tokens instead of raw literals, and every remaining forced override in `NavMenu.razor.css` and `MainLayout.razor.css` carries a one-line reason. The override count is unchanged (42); the idle nav-link text moves from white at 72% to the theme's 70%.
- **Graceful-shutdown gate over the UI gallery host** (tests only; rubric section 29). `GalleryGracefulShutdownTests` in `MMCA.Common.UI.E2E.Tests` subclasses `GracefulShutdownTestsBase` over the gallery, which boots Production-pinned over its stub backends through the default `ProductionHostApplicationFactory`, so a framework hosted service in the Blazor Web host that refuses to drain now fails Common's own required `ui-e2e` check. No package change.
- **A raw `HttpClient` outside six reviewed sites fails the build** (tests only, no package change; C8.1). `RawHttpClientFitnessTests` in `MMCA.Common.Architecture.Tests` scans `Source/**/*.cs` and `*.razor` as text and fails on `new HttpClient(`, `new HttpClient {` (an object initializer, across a line break too) or a target-typed `new(` assigned to an `HttpClient` field, local or property, so packaged code takes its clients from `IHttpClientFactory`. The `MMCA.Common.Testing*` packages are out of scope as test infrastructure. Six files are allow-listed by path, each with its written reason: the Cosmos emulator client in `CosmosDbContext`, the self-HTTP warm-up in `SelfHttpWarmupTaskBase`, the AWS and Google Cloud OTLP exporter client delegates, the AppHost h2c prober `H2cEndpointHealthCheck`, and the WASM configuration bootstrap `MmcaClientConfigBootstrap`. A listed file that no longer constructs a raw client fails too, so the list only shrinks.

### Fixed

- **A sign-in, confirmation or password-reset link opened in the app while its page is already showing is read** (MMCA.Common.UI, Run 22 D1, U-48). The MAUI WebView treats a navigation that changes only the fragment as an anchor jump and raises no `LocationChanged`, so the pages never saw the second link. `DeepLinkListener` now raises the new scoped `SameRouteDeepLinkNotifier` after such a navigation, and `SignInLink`, `ConfirmEmail` and `ResetPassword` handle it like a location change (idempotent where both arrive: reading the fragment consumes it).
- **`/auth/oauth-complete` reads a second completion URL on the open page** (MMCA.Common.UI). The page processed its query only on first render, so a completion deep link re-delivered to the page already showing (a native head reopening the URL with a different error, or with no code) kept the previous error text. It now acts on each new query once (still after render, since the flow-state store needs JS interop), and stops once a successful exchange navigates away.
- **Toasts reflow on narrow viewports** (MMCA.Common.UI, `app.css`; WCAG 1.4.10). Below 1024px the top-centre toast had `min-width: 0`, so MudBlazor's `left: 50%` centring held it to half the viewport and its message wrapped one letter per line beside the action buttons. The toast now keeps a floor of `min(288px, calc(100vw - 2rem))`, spans the width (less 2rem) below 600px, and wraps its message at word boundaries.
- **A URL sort survives a list page that awaits a lookup before fetching** (MMCA.Common.UI, `DataGridListPageBase`). On a list with a default column sort whose fetch awaits a lookup first (an event-scoped list), the first load resolved its sort after that await, by which time the first-render setup had put the restored sort on the grid and cleared the pending flag: the load sent the default sort from its own copy of the grid state and wrote it back to the URL. The sort now resolves when the load starts, as the column-filter restore already did, so `?s=Floor&sd=desc` is sent and kept.
- **A cross-site `DELETE /auth/session-cookie` or `POST /auth/session/token` answers 403** (MMCA.Common.API). The bodiless 403 was re-executed by a Blazor Web host's `UseStatusCodePagesWithReExecute("/not-found")`: the DELETE then answered 302 to `/login` (the fallback challenge) and the POST 400 (the component endpoint's antiforgery check). The refusal now switches status-code pages off for its response, as the same-origin API proxy does. The protection itself was already in place; only the status was wrong.
- **A throttled external sign-in lands on the login page, not a raw 429** (MMCA.Common.API, Aspire, UI.Web, Gateway: the shared `OnRejected` in `RetryAfterRejection`; MMCA.Common.UI). Every MMCA limiter answered a refused request with a bodiless 429, so a Google sign-in from a throttled address showed the browser's "HTTP ERROR 429" page with no message and no way back. A refused top-level navigation (`GET`, `Sec-Fetch-Dest: document` or `Sec-Fetch-Mode: navigate`, or `Accept: text/html` when the browser sends no Fetch Metadata) to an `/auth/oauth/*` route (the challenge and the callback, also behind a path prefix) now redirects to `/login?error=oauth_throttled` (prefixed by `OAuth:UIBaseUrl` when configured), and the login page reads "Too many sign-in attempts from this network. Wait a minute and try again." in English and Spanish. Every other rejection keeps the 429 and its `Retry-After`.
- **The Android app web view pinch-zooms** (MMCA.Common.UI.Maui, `MainPageBase`; WCAG 1.4.4). The page's viewport meta allowed zoom, but nothing enabled it on the Android web view, so a pinch did nothing. The web view now supports zoom with the built-in gesture and no on-screen zoom buttons.
- **Add to calendar on Android offers the calendar apps** (MMCA.Common.UI.Maui). `MauiSensitiveFileSaver` staged an `.ics` and opened the share sheet, but Samsung Calendar and Google Calendar register only VIEW for `text/calendar`, so no calendar app was offered. A `text/calendar` file is now opened with VIEW first (`Launcher.OpenAsync(OpenFileRequest)` on Android, through the new `IStagedFileViewer` / `MauiStagedFileViewer`, registered by `AddMauiDeviceCapabilities`), falling back to the share sheet when no app opens it. Every other content type, and every other platform, keeps the share sheet.
- **A corrupt photo picked on Android is no longer re-encoded into a valid one** (MMCA.Common.UI.Maui, `MauiMediaPickerService`). The pick ran the platform resize (1024 px, quality 85), which decoded a truncated PNG as far as it went and re-encoded it into a valid, half-black JPEG that the server saved. On Android a picked photo is now read as its original bytes and re-encoded on the device only when it is larger than the 2 MB avatar cap (downscaled to 1024 px, JPEG 85, EXIF rotation applied, no metadata) or carries an EXIF rotation; otherwise it is uploaded as picked, so a corrupt file reaches the server and is refused as undecodable. A 3 MB photo still shrinks. Capture, and pick on the other platforms, keep the platform resize.

### Changed

- The framework's own translation coverage gate is scoped to `SupportedCultures.FrameworkCultures`, so a host's configured culture never demands a framework `.resx` sibling.
- **Lock files**: every project whose closure includes `MMCA.Common.Domain` gains `Microsoft.Extensions.Compliance.Abstractions` (and, through `MMCA.Common.Aspire`, `Microsoft.Extensions.Telemetry` and `Microsoft.Extensions.Compliance.Redaction` as direct dependencies); consumers regenerate their `packages.lock.json` on the version bump as usual.
- **`AuditTrail:Enabled` without `AddAuditTrail` fails startup** (MMCA.Common.Infrastructure). The `AddInfrastructure` startup tripwire now checks the audit trail as it checks native push, passkeys and machine clients: an enabled `AuditTrail` section whose interceptor was never registered fails the host with a message naming `services.AddAuditTrail(configuration)`, instead of starting with no trail table and no recorded change. A host that calls `AddAuditTrail`, or leaves the switch off, is unaffected.
- **The weekly load tier also runs on SQL Server and PostgreSQL** (`Tests/Performance/MMCA.Common.LoadTests`, `load-tests.yml`). `MMCA_LOAD_ENGINE` (`sqlite`, the default; `sqlserver`; `postgresql`) selects the engine, the server engines run in a Testcontainers container on the images of the `sqlserver-integration` and `postgresql-integration` tiers, and the workflow runs one matrix leg per engine, so the outbox scenario now measures a server engine's write contention as well as SQLite's single writer. Each engine has its own floors (`Support/LoadEngine.cs`; the server floors come from one measured local run with about 4x headroom). It stays weekly plus dispatch, never a merge gate.
- **The required-checks lists name twelve contexts** (`CONTRIBUTING.md`, `AGENTS.md`): `RabbitMQ integration (Testcontainers)`, `Package-mode consumer (pack + local feed)` and `AppHost integration (Aspire.Hosting.Testing)` join the nine. Branch protection is the authority and moves separately. Three stale folder-rename entries leave `.claude/settings.local.json`.
- **`ErrorResourceCoverageTests` now covers the framework validators' wire codes** (MMCA.Common.API.Tests). The codes are computed from every validator `AddApplication()` registers (child and included validators under their parent's property path) through the production `ToErrors` conversion, and both `ErrorResources.resx` and `ErrorResources.es.resx` must carry each one. A framework validator code with no key in either file fails the build.

## [1.338.0] - 2026-12-06

UI, Hosts and Hosting alignment pass: one Blazor Server sign-in fix, helpers ADC and Store each hand-copied move here, a palette guard, a bilingual offline page, and a comment pass over the UI and hosting packages. All additive; nothing to adopt for the fix.

### Fixed

- **Blazor Server: a call that leaves the bearer to `AuthDelegatingHandler` carries the calling circuit's token** (MMCA.Common.UI.Web). `IHttpClientFactory` builds the `"APIClient"` handlers in a handler scope that every circuit shares for the handler's lifetime, so the storage the handler read was one `ServerTokenStorageService` answering for every user: it sent a circuit's connect-time cookie token, never refreshed, and after any circuit's first expired-cookie read it sent no bearer at all, so such calls read the anonymous view (for example an organizer's event lookup returning only published events). `AddCommonServerTokenStorage()` now registers a scoped `ITokenStorageService` that, during a circuit's inbound activity, forwards every member to that circuit's own storage (published by a `CircuitHandler` it also registers); outside a circuit (the SSR prerender) it answers from the request's cookie as before. Services that attach the bearer themselves (`AuthenticatedServiceBase`, `ApiUserPreferenceReader`, `ApiFileDownloadButton`) are unchanged. WebAssembly and MAUI are unaffected.
- `ServerTokenStorageService` no longer makes memory the source of truth after a token acquisition that could not run (no JS interop, a 429, a 5xx): the next read starts from the connection request again.

### Added

- **`ApiFileFetcher.GetAsync`** and **`ApiFile`** (MMCA.Common.UI): read a file an API endpoint returns (an export, a calendar file) into memory as `Result<ApiFile>` with the bytes, the `Content-Disposition` file name and the content type. Error responses become the API's Problem Details errors, transport faults and timeouts become failures, the GET runs through the shared transient-failure retry, and the body is capped (`DefaultMaxBytes`, 25 MiB; `TooLargeErrorCode` `Http.FileTooLarge`, localized by code like the other client-synthesized HTTP failures). `ApiFileDownloadButton` now uses it, so its download also retries a transient failure (for up to about 4 seconds) before it shows the failure toast.
- **`MudPaletteVariableTestsBase`** (MMCA.Common.Testing.UI, `Theming`): fails when an application stylesheet references a `--mud-palette-*` variable MudBlazor does not define (read from a rendered `MudThemeProvider`, light and dark). CSS resolves an undefined variable to nothing, so the declaration silently drops: `--mud-palette-background-grey` (MudBlazor defines only `background-gray`) rendered transparent surfaces in two consumer apps. Subclass it with the repo root; reviewed exceptions go in `AllowedUndefinedVariables`, and a stale exception fails.
- **`E2ETestBase.AcceptTermsIfPromptedAsync(IPage)`** (MMCA.Common.Testing.E2E): the terms acceptance gate for a page of a second browser context; the parameterless form delegates with `Page`.

### Changed

- **`BunitComponentTestBase`** (MMCA.Common.Testing.UI) registers the device-capability defaults (`AddDeviceCapabilityDefaults()`) and the browser-origin `IPublicLinkBuilder`, as `AddUIShared` does on every head, so a consumer test base no longer registers them by hand. Both use `TryAdd`, so a test that registers its own implementation afterwards still wins.
- The offline page (`offline.html`, MMCA.Common.UI.Web) reads in English and Spanish.
- Comment pass over MMCA.Common.UI, UI.Web, Aspire, ServiceHost and the Testing packages: doc comments that no longer matched the code now do. No behavior change.

## [1.337.0] - 2026-12-06

Two Azure Monitor exporter fixes. No API change and nothing to adopt.

### Fixed

- **`AddAzureMonitorExporter()`** (MMCA.Common.Azure.Startup) switches off the Azure Monitor distro's trace-based log sampler (`AzureMonitorOptions.EnableTraceBasedLogsSampler`, on by default). With it on, a log written inside a sampled-out trace was dropped, so a host running `Telemetry:TracesSampleRatio` 0.25 exported only about one in four request-path logs, Critical and Error included, and alerts reading `AppTraces` or `AppExceptions` undercounted or never fired. Every log the logging filters let through is now exported; log volume follows the log-level floor (for example `Logging:OpenTelemetry:LogLevel:Default`), not the trace ratio. The adapter sets this after configuration binding, so it is not a configuration switch.
- **`AddAzureMonitorExporter()`** binds the distro's own `AzureMonitor` configuration section again when `Telemetry:TracesSampleRatio` is set. That path called the `UseAzureMonitor` overload taking a delegate, which skips the binding, so a host setting both (for example `AzureMonitor__EnableLiveMetrics=false` beside a ratio) kept the distro defaults and Live Metrics stayed on. The ratio is now applied with `PostConfigure` after the binding.

### Changed

- `MMCA.Common.slnx` Solution Explorer folders are regrouped by role and dependency order. No project, path or package change.

## [1.336.0] - 2026-12-05

Shared/Domain/Application/Infrastructure/API alignment pass: helpers ADC and Store each hand-copied move here, three latent persistence and validation fixes, and a comment pass that brings every changed doc comment back in line with the code. All additive.

### Added

- **`Money.FitsCurrencyScale()`** and **`Money.FitsScale(decimal, int)`** (MMCA.Common.Shared): whether an amount fits a currency's minor units, the check `Money.Create` already applied. Methods, so the wire shape of `Money` is unchanged.
- **`CommonInvariants.IsEndAfterStart`** and **`EnsureEndIsAfterStart`** (MMCA.Common.Domain), each with a nullable form that passes when either side is null: the strict ordering check `EnsureEndIsNotBeforeStart` pointed callers to.
- **`UtcDateTimeExtensions.AsUtc`** (MMCA.Common.Shared, `DateTime` and `DateTime?`): Utc kept, Local converted, Unspecified stamped Utc.
- **`HttpsUrl.IsAbsoluteHttps`** (MMCA.Common.Shared, `string` and `Uri`) and **`CommonInvariants.EnsureUrlIsAbsoluteHttps`** (MMCA.Common.Domain): an https-only sibling of `EnsureUrlIsWellFormed`.
- **`ApiSettings.BrowserApiEndpoint`** (MMCA.Common.UI): the first non-blank of `SameOriginApiEndpoint`, `WasmApiEndpoint`, `ApiEndpoint`.
- **`ClientAddressPartitionKey.For`** (MMCA.Common.API): the per-IP partition key every framework limiter uses (IPv4-mapped addresses unmapped, IPv6 keyed by its /64).
- **`AuthUserCredentialExtensions.HasStoredPassword`** (MMCA.Common.Domain): whether an `IAuthUser` holds a stored password.
- **Error catalog** (MMCA.Common.Testing.Architecture): the scan reads the code passed to `ICurrentUserService.RequireUserId` and treats it as shared by design, so a module's caller refusal counts again without failing uniqueness.
- **`WebAssetsRestoreTestsBase`** (MMCA.Common.Testing.Architecture), over `ArchitectureRules.LockedBlazorProjectsStateWebAssets`: a Web or BlazorWebAssembly project with `.razor` files and a committed `packages.lock.json` must state `<RequiresAspNetWebAssets>true</RequiresAspNetWebAssets>`. Without it a Docker restore from a layer holding only project and lock files drops the implicit `Microsoft.AspNetCore.App.Internal.Assets` package and fails `--locked-mode` with NU1004, a failure PR CI does not see because it does not build images. Subclass it with the repo root; stating the property changes no lock file.

### Fixed

- The sign-in-sessions section of the data export writes `CreatedAt`, `ExpiresAt` and `RevokedAt` as UTC (they serialized without a zone on SQL Server).
- After a failed save, `DomainEventSaveChangesInterceptor` and `AuditTrailSaveChangesInterceptor` discard only the rows their own abandoned capture added; an outbox row from `BrokerEventBus` or `InProcessEventBus`, or a trail row from `AuditTrailWriter`, is now saved by the retry instead of dropped.
- `EmailRules` caps its length rule at `EmailInvariants.MaxLength` (256), so a caller passing a larger limit can no longer validate an address the `Email` value object then refuses.

## [1.335.0] - 2026-12-05

Onboarding 26-29 and DevOps second-pass wave: device and cloud adapters that fail as Results, tighter architecture gates, and a shared workflow lint action.

**Breaking (AI):** `IAiTokenEstimator` is removed and `BoundedChatClient.EstimateInputTokens(messages, options)` loses its estimator parameter: the estimate is the built-in heuristic over message text, tool calls and tool results.

**Breaking (UI):** `IPushDeviceTokenProvider` gains `Task RequestPermissionAsync(CancellationToken)`, which shows the platform's notification-permission prompt; registration calls it outside the registration lock and never times it out, because it waits on the user. `ApiFileDownloadButton.StagingFolderName` is removed: on a native head the button saves through `ISensitiveFileSaver`, which stages in its own folder and purges it on every identity transition.

**Breaking (Testing.Architecture):** `DomainEventHandlerSaveTestsBase.AllowedSavingTypes` defaults to empty, and the framework types that save by design are the fixed `FrameworkWalkExclusions`, so the walk now reaches into framework helpers. `RawQueryableConventionTestsBase.AllowedFiles` entries are repo-relative paths resolved against the new virtual `RepoRoot`, and a stale entry fails. `ErrorCatalogTestsBase` reads each module's Domain, Application, Shared, API and Infrastructure assemblies. `CryptographyUsageTestsBase` scans only module layers when the map declares modules, restricts HKDF, KMAC and the post-quantum types, and fails an allow-list entry that matches nothing.

Map and fix: UPGRADING.md, [1.335.0].

### Added

- **`DeviceInstallationId`** (MMCA.Common.Shared): `IsValid` accepts 1 to `MaxLength` (128) characters of `[A-Za-z0-9_-]`; the push device endpoints answer 400 `PushDevice.InvalidInstallationId` on anything else, on PUT and DELETE.
- **`Ai:CacheTtl`** (`AiSettings.CacheTtl`, default `AiSettings.DefaultCacheTtl`, one hour): the lifetime of a cached model response.
- **`DomainEventHandlerSaveTestsBase.FrameworkWalkExclusions`** and **`RawQueryableConventionTestsBase.RepoRoot`** (MMCA.Common.Testing.Architecture).
- **`.github/actions/lint-workflows`**: a composite action that fails on an unpinned `uses:`, an expression inside a `run:` body, or a checkout without an explicit `persist-credentials`. Common runs it over its own workflows; ADC, Store and Helpdesk pin it to this release.

### Changed

- **Push registration**: the permission prompt runs outside the registration lock; the FCM token fetch is bounded at 10 seconds; sign-out still sends the server DELETE when the lock wait (5 seconds) times out.
- **Device adapters** (clipboard, geolocation, geocoding, biometrics, haptics, accessibility) never throw; biometrics fail closed. The browser link service applies the scheme allow-list.
- **Cloud adapters**: SQS work queues keep messages 14 days; SNS sends with bounded parallelism (16 users at a time); credential failures in S3, the SNS registrar and Blob storage return failed Results; the GCS client is built and validated at start-up; FCM registrar transport failures and unreadable Notification Hubs responses become failed Results; the first GCP telemetry token fetch is bounded.
- **AI**: the content-policy guardrail also inspects tool results; the input-token estimate counts tool calls and results; the MCP per-tool limit counts on the shared limiter when rate limiting is distributed.
- **Testing.Architecture**: navigation guards keep every claim and permission they were given; the data-source engine list is pinned to the `DataSource` enum.
- **Release workflow**: the pack job refuses a tag whose version has no CHANGELOG.md section, before any registry write; registry keys reach the push commands through the environment.

## [1.334.0] - 2026-12-05

Onboarding 17-25 second-pass wave: disabled modules register nothing, one permission rule, and client state cleared on every identity transition.

**Breaking (modules):** `IModule.RegisterDisabledStubs` is removed: a module disabled in `ModulesSettings` now registers nothing. A contract an enabled module still resolves is registered by the host (a remote client; list the module in `RemoteDependencies` when the consumer sets `RequiresDependencies`). `ModuleConformanceTestsBase.Module_ShouldRegister_ExpectedDisabledStubs` and `AssertDisabledStubs` are removed.

**Breaking (UI):** `AuthUIService` loses its `ILocalCacheStore? localCache` constructor parameter. The device-local cache is wiped by `JwtAuthenticationStateProvider` through the new `IIdentityTransitionParticipant` on sign-in, sign-out and a session ended on the server.

Map and fix: UPGRADING.md, [1.334.0].

### Added

- **`IIdentityTransitionParticipant`** and **`IdentityTransition`** (MMCA.Common.UI): an app registers a participant with `services.TryAddEnumerable(ServiceDescriptor.Scoped<IIdentityTransitionParticipant, T>())` to clear its own client state when the signed-in identity changes. `JwtAuthenticationStateProvider` runs every participant on `SignInAsync`, `SignOutAsync` and a server-ended session, never on an observed anonymous state (an access token expiring offline also reads as anonymous). Each participant is isolated (a throw or a hang is logged and skipped) and bounded to 5 s, and may run off the renderer's thread.
- **`ClaimsPrincipal.HoldsPermission(IPermissionRegistry?, string)`** (MMCA.Common.Shared): the single permission rule, authenticated AND (the permission claim OR a role the registry grants it). The policy handler, the MFA role handler, the Roles, Users and MachineClients admin ceilings and the output-cache bypass all call it.

### Changed

- **The CQRS `AuthorizationGate`** evaluates `HoldsPermission` on the current principal: an unauthenticated principal is denied even when it carries a permission claim or a granting role, and roles come from the principal's role claims (`ICurrentUserService.Roles` is no longer consulted).
- **Device-local cache wipe** runs on sign-in and on a server-ended session as well as on sign-out, so the offline write queue and offline snapshots never carry over to the next account. A write queued offline does not survive a server-ended session, and the sign-in wipe also drops OAuth flow attempts still pending in another tab.
- **`ScopedMemo<T>`** is lock-guarded, so `Invalidate` is safe from any thread.
- **`OfflineFirstPageSnapshot`** documents audience scoping: pass a `userScope` only for a privileged reader whose rows differ from the public projection.

## [1.333.0] - 2026-12-04

### Added

- **`PagePermissionRouteAuthorizationTestsBase`** (MMCA.Common.Testing.Architecture): the permission twin of `RouteAuthorizationTestsBase`. A subclass maps each governed routable page to the permission it must state, and the gate fails a page that lacks `[HasPagePermission("<that permission>")]` or carries `[AllowAnonymous]`, with the same non-vacuity floor. Lets a UI move its admin pages from role gates to capability gates without losing the fitness rule.
- **`NavigationContractTestsBase.PermissionConstantsTypes`** (MMCA.Common.Testing.UI): the permission form of the navigation contract now accepts several permission constants classes, for an application whose pages draw on more than one module's permissions. It defaults to `PermissionConstantsType` alone, so a subclass overriding only the single type behaves as before.

## [1.332.0] - 2026-12-04

Security hardening wave: account proof on email confirmation, crypto agility for token signing, a public edge and MAUI client hardening, and a release pipeline that attests its SBOMs.

**Breaking (identity):** `ConfirmEmailHandlerBase` takes `(IUnitOfWork, IEmailConfirmationTokenService, ILogger, ICurrentUserService, IAccountClaimService)`; `IAccountClaimService` is new and registered by `AddEmailConfirmation`. Confirming an unconfirmed account that holds a password now needs proof of the account (signed in as it, its current password, or a new password that claims it and ends every session and second factor), else `EmailConfirmation.PasswordRequired` and nothing changes. `IEmailConfirmationTokenService` adds `ValidateAsync`; `IEmailConfirmationUIService` adds `ConfirmEmailWithPasswordAsync`. `IAuthenticationService.ExternalLoginAsync` gains `bool emailVerified` before the token and is abstract on `AuthenticationServiceBase` (CS0534 until an app implements it); `Auth.ExternalLoginNotSupported` is gone. `IMachineClientService.CreateAsync` / `RotateAsync` take an optional caller-permission predicate, and the admin endpoints answer 403 `UserAdministration.PrivilegeCeiling` when the client's role grants a permission the caller lacks.

**Breaking (tokens and keys):** outside Development, start-up fails on any configured RSA key (signing, JWKS or additional) below `Jwt:MinimumRsaKeySizeBits` (default 3072, never below 2048) and on any EC key not on P-384. Framework JWT validators allow 30 seconds of clock skew (was 5 minutes). `JwksAdditionalKey.CreateValidationKey()` returns `AsymmetricSecurityKey` and `JwksSettings.CreateAdditionalValidationKeys()` an `IReadOnlyList<AsymmetricSecurityKey>`; `RsaJwksProvider` gains an optional `IOptions<JwtSettings>?` constructor parameter (recompile). `JwtTokenGenerator.DefaultPrivateKeyPem` / `DefaultPublicKeyPem` are a new 3072-bit pair and `EphemeralRsaKeyPair.KeySizeInBits` is 3072.

**Breaking (API edge):** `MapJwksEndpoint` and `MapOidcDiscoveryEndpoint` require the `wellknown` rate-limit policy, which `AddCommonRateLimiting` registers (`AddMmcaServiceHost` already calls it). `/openapi/v1.json` is served only in Development unless `OpenApi:ExposeOutsideDevelopment` is true. JSON bodies above `Api:MaxJsonBodyBytes` (1 MiB) to an endpoint without request-size metadata answer 413, through the new `JsonBodySizeLimit` pipeline step after `Routing`.

**Breaking (UI):** `IAuthUIService.ExchangeOAuthCodeAsync` / `AuthUIService.ExchangeOAuthCodeAsync` gain `string? codeVerifier` before the token. `MauiLocalCacheStore` has no public constructor (register it through `AddMauiDeviceCapabilities`).

Map and fix: UPGRADING.md, [Unreleased].

### Added

- **Token signing algorithms**: `Jwt:SigningAlgorithm` accepts `PS256` and `ES384` besides `RS256` (default) and `HS256`; ES384 reads P-384 keys from `Jwt:EcPrivateKeyPem` / `Jwt:EcPublicKeyPem` / `Jwks:EcPublicKeyPem`. Each `Jwks:AdditionalKeys` entry takes an optional `Algorithm` (default RS256) and `EcPublicKeyPem`, so a rotation can change the algorithm. Asymmetric validators accept exactly RS256, PS256 and ES384; the HMAC path exactly HS256.
- **`CryptographyUsageTestsBase`** (MMCA.Common.Testing.Architecture): limits key-holding `System.Security.Cryptography` primitives to an allowlist of types.
- **Proof key for the MAUI external sign-in** (RFC 7636, S256): the broker sends a challenge and presents the verifier at `/auth/oauth/exchange`; a flow started with a challenge redeems only with its verifier. `OAuthCodeExchangeRequest.CodeVerifier`, `OAuthFlowStateStore.BeginWithCodeVerifierAsync` / `FindCodeVerifierAsync`.
- **Auth counters** on the `MMCA.Common.Auth` meter: `mmca.auth.refresh_reuse`, `mmca.auth.lockout`, `mmca.auth.admin_action` (tag `action`).
- **Options**: `RateLimiting:WellKnownPermitLimit` (60 per minute per IP), `Api:MaxJsonBodyBytes` (1 MiB), `OpenApi:ExposeOutsideDevelopment` (false), `Jwt:MinimumRsaKeySizeBits` (3072).

### Changed

- **External sign-in**: Google and Apple pass their `email_verified` claim to `ExternalLoginAsync`; GitHub passes false. An app marks a new account confirmed, or links by address, only when it is true.
- **JWKS and OIDC discovery** are serialized once and served with `Cache-Control: public, max-age=300`; JWKS publishes `alg`, `kty` and the RSA or EC members per key, and discovery advertises the distinct algorithms of the published keys in `id_token_signing_alg_values_supported` (RS256 when none).
- **Tracing** replaces the value of any `access_token` query parameter with `REDACTED` in `url.query`, `url.full`, `http.target` and `http.url` before export.
- **RabbitMQ transport** logs one start-up warning outside Development when its connection string is absent, uses the default guest credentials or uses cleartext `amqp://`.
- **MAUI offline cache** is encrypted at rest (AES-256-GCM, random key in SecureStorage) in a folder left out of device backups; sign-out deletes documents and key. Documents and queued offline writes from earlier versions move into the encrypted store on first run.
- **MAUI app lock**: while enabled, the Android window is secure (no screenshots or recording) and the iOS / Mac Catalyst window is covered in the app switcher; the Android prompt accepts only strong (Class 3) biometrics or the device credential (strong biometrics only on Android 9-10).
- **Release pipeline**: both CycloneDX SBOMs are attested with build provenance beside the packages and attached to the GitHub release; the MAUI workload set is pinned (`MAUI_WORKLOAD_VERSION`); a non-required `workflow-lint` job runs actionlint at a pinned commit.
- **Deployment sample**: Key Vault has purge protection and a default-deny network ACL; Key Vault and SQL audit records go to the workspace; a `signin-failures` alert and a Security signals runbook section.

### Fixed

- The export-stop log line in `EntityControllerBase` strips CR and LF from the error code and message.

## [1.331.0] - 2026-12-03

Onboarding 09-16 second-pass hardening wave (caching, navigation, notifications, API pipeline, messaging, modules, UI authentication and UI client).

**Breaking (MMCA.Common.Application, MMCA.Common.Infrastructure, messaging):** `IInboxStore.IsProcessedAsync` is replaced by `GetProcessedConsumersAsync(Guid messageId, CancellationToken)`, which returns the set of consumers that already handled the message (`""` marks a legacy message-wide row); the receive loop reads it once per message. `DeleteUserHandlerBase` requires its refresh-session store, view-as grant store and internal-command scheduler (no nullable parameters). Start-up throws when every module is disabled, and duplicate module or seeder names (case-insensitive) throw. A restored hop whose tenant does not match the row throws (the row or message retries, then dead-letters). gRPC messages are capped at 4 MiB in both directions (`ResourceExhausted`).

**Breaking (MMCA.Common.Application, notifications and navigation):** `INotificationRecipientProvider.GetRecipientUserIdsAsync` is replaced by `GetRecipientPageAsync(afterUserId, take)` (keyset, every page full unless the walk ends) and `CountRecipientsAsync`. `PushNotificationCreated` is removed and `PushNotification.Create` raises no domain event. `FKNavigationDescriptor` is reshaped: `ChildForeignKeySelector` becomes `ChildKeySelector`, `ParentKeySelector` is `Func<TEntity, object?>`, `AssignAction` is `Action<TEntity, TChild?>` and `TChildId` is `notnull`. A navigation child load past 10000 rows (`NavigationLoader.MaxChildRowsPerLoad`) throws `InvalidOperationException`.

**Breaking (removed surface):** `CacheOptions.DefaultExpiration` and `CacheOptions.Create`; the one-argument `SmtpEmailSender` constructor; `MiddlewarePipelineStepNames.PreForwardedCapture`; `JwtForwardingDelegatingHandler`; `IApiSettings` (use `IOptions<ApiSettings>`); `NotificationRoutePaths.NotificationInboxItem(int)`; `IAuthUIService.TryRefreshTokenAsync` (with the `ITokenRefresher` parameter of the `AuthUIService` constructor).

**Breaking (signatures):** `IRoleAdministrationService.SetStoredPermissionsAsync` gains a `callerHoldsPermission` parameter; `IdempotencyRecord` gains a trailing `RequestTargetHash` (its `Deconstruct` has six outputs); `IAuthSessionIssuer` gains `SignOutByRefreshTokenAsync`; `NotificationHub` takes an optional `TimeProvider` (binary change for a hub built by hand).

**Breaking (behavior):** a reused `Idempotency-Key` on another path or query answers 422 `target_mismatch` (records stored before the upgrade replay on the body alone). Adding a permission the caller does not hold to a role answers 403 `UserAdministration.PrivilegeCeiling`. Cache `DefaultDuration` below 1 second and a cache key prefix that is not empty and does not end in `:` fail start-up validation. A malformed notification `ScopeKey` is a validation error, and the scope key pattern no longer accepts a trailing newline. AI cache keys move under `{namespace}:ai:` (old entries expire unused). AppHost `With*DataSource` throws on a blank logical name or one containing `:` or `__`.

Map and fix: UPGRADING.md, [1.331.0].

### Added

- **`POST auth/session/end`** (`AuthControllerBase.EndSessionAsync`): anonymous, not idempotent, not throttled (like refresh), body `EndSessionRequest` with `refreshToken` only, always 204; ends only the live session that token names.
- **`IInternalCommandDeadLetterHandler<TCommand>`** and `InternalCommandDeadLetterNotice`: a best-effort callback after an internal command dead-letters; a push notification whose delivery page dead-letters is marked Failed.
- **`PeriodicBackgroundService.CycleLock` / `CycleLockKey`**: the notification, refresh-session, internal-command, outbox and PostgreSQL dead-letter sweeps run on one replica per interval (fails open).
- **PostgreSQL dead-letter retention**: hourly sweep, `MessageBus:PostgreSql:DeadLetterRetentionDays` (default 30, 0 keeps all); metrics `broker.dead_letter.depth` and `broker.settle.failure.count`.
- **Options**: `Cache:MemoryEntryLimit` (100000, the memory store owns its capped cache); `PushNotifications:MaxChannelsPerConnection` (32), `ChannelJoinsPerMinute` (60), `ChannelJoinBurst` (32); `NotificationSettings.DeliveryPageSize` (500).
- **`JwtTokenInfo.DefaultExpirySkew`**, **`OidcReservedProviderNames`**, **`AuthErrorCodes.TwoFactorRecentSignInRequired`**, `FrameworkActivitySourceNames` (the framework sources every host exports).

### Changed

- **Sign-out**: `DELETE /auth/session-cookie` ends the server-side session first through `auth/session/end` (best effort, 5 second bound), then deletes the cookies and the view-as overlay; sign-out under view-as ends the view; each sign-out step is bounded at 10 seconds.
- **`/client-config`** serves an `oAuth` section from the head's `IOAuthUISettings` (no secrets); a head must not add its own OAuth extra.
- **Rate limiting**: per-IP limiters treat one IPv6 /64 as one client and unmap IPv4-mapped addresses (sign-in history keeps the real address).
- **Telemetry**: `AddAzureMonitorExporter` honors `Telemetry:TracesSampleRatio` as a fixed percentage instead of the distro's rate-limited sampler.
- **Redis**: counters and the fixed-window limiter skip Redis for 10 seconds after a connection fault.
- **Offline write queue**: a non-transport handler throw keeps the write and continues the pass (`HttpRequestException` and `IOException` still stop it); subscribers are isolated.
- **UI client**: hub reconnect delays are jittered; a refused live-channel join is retried by the next join; `ApiFileDownloadButton` caps a download at 25 MiB; `ChildEntityServiceBase.DeleteByIdAsync` retries; antiforgery runs after authentication; `/culture/set` writes no cookie on a cross-site request; MFA exemptions match whole path segments; `JwtTokenInfo.IsFresh` reads only `exp` (about 12 times faster, no allocation).
- **API pipeline**: a client abort during save answers 499; expected 409 conflicts log at Warning; the public output cache varies by API version; the base register action declares 202.
- **gRPC**: the default resilience handler is removed before the standard one; the client limiter is 1000 permits with no queue; deadlines are timed from the first attempt; error codes are escaped.
- **Messaging**: PostgreSQL dead-letters a message after 10 claims no redelivery explains (`delivery-limit`); a failed settle is held back 30 seconds on both transports.

### Fixed

- `PrerenderStateBudget` keeps the page-wide tally when `PersistAsJson` rejects a duplicate key.
- Value-type query results are cached (`CachingQueryDecorator` reads them through `TryGetAsync`).
- A data-export section that times out degrades on its own and no longer fails the export.

## [1.330.0] - 2026-12-02

Onboarding 01-08 second-pass hardening wave (domain, querying, events and outbox, CQRS, persistence, authentication).

**Breaking (MMCA.Common.Shared, money):** `Money.Create` fails with `Money.ExcessScale` (validation) when the amount needs more decimal places than the new `Currency.MinorUnits` (2 for USD and EUR); trailing zeros do not count. The JSON constructor, EF materialization, `+`, `*` and `Add` are unchanged, so request DTOs carrying `Money` need the same rule in their validators.

**Breaking (MMCA.Common.Shared, MMCA.Common.Application, MMCA.Common.Infrastructure, removed surface):** `DomainHelper` (and the `MMCA.Common.Shared.Extensions` namespace), `UsCityRules<T>`, `IDbSeeder`, `ReadRepositoryExtensions.GetByIdOrFailAsync`, `SoftDeletedUserCache.MarkDeletedAsync`, `NullableEnumerationValueConverter<T>`, `NullableStronglyTypedIdValueConverter<TSelf, TValue>`, the contract-less `QueryFilterService.ApplyFilters` / `ValidateFilters` and `QueryFieldService.ApplySorting` / `Validate(fields, map, allowWriteableFields)` overloads, `IEntityQueryService.CursorPagingNotSupportedErrorCode` / `ChangeFeedNotSupportedErrorCode` and `UserSessionsAdministrationService.GetSignedInUserIdsAsync` are removed. `IFilterStrategy` is internal.

**Breaking (MMCA.Common.Application, abstract members):** `IRepository.TouchConcurrencyToken`, `IEntityQueryService.GetPageByCursorAsync` / `GetChangesSinceAsync`, and the formerly defaulted members of `ITokenService`, `IAuthSessionIssuer` and `IRefreshSessionStore` have no default bodies; `IRefreshSessionStore` gains `QueryUserIdsWithLiveSessions`.

**Breaking (behavior, MMCA.Common.Infrastructure, events and outbox):** `IEventBus.PublishAsync` inside an open unit-of-work transaction runs its in-process handlers after the commit, and not at all on rollback (both `InProcessEventBus` branches); `BrokerEventBus` wakes the processor after the commit. `MessageBusSettings.IsInboxEnabled` is false for the in-process provider even with `MessageBus:EnableInbox=true`. The new `Inbox:RetentionDays` (default 30) replaces the inbox's use of `Outbox:RetentionDays`; the processed, dead-letter and inbox windows are independent and cleanup stops only when all three are 0. The receive pipeline dead-letters, unrun, an event older than the inbox horizon (`past-inbox-horizon`), and a republish window that starts before it is refused (`Outbox.RepublishWindowPastInboxHorizon`).

**Breaking (behavior, MMCA.Common.Infrastructure, persistence):** enumeration and currency columns throw `InvalidOperationException` naming a NON-EMPTY stored value that matches no member (empty name text still reads null, an empty currency code still reads `Currency.None`). A write with no resolved tenant to a row carrying a tenant id throws `CrossTenantWriteException` outside `SetAllTenants`. `BatchedDelete.DeleteAsync` throws `OperationCanceledException` when cancelled between batches. Administration list skips above 10000 are refused with `InvalidSkip`. `TransactionCommitAmbiguousException` answers a coded 500 `Transaction.CommitOutcomeUnknown` with `X-Commit-Outcome: unknown`, and neither the UI client nor the Aspire HTTP retry resends it.

**Breaking (behavior, MMCA.Common.Application, MMCA.Common.API, validation and CQRS):** generated validation codes of `ICommandWithRequest` commands drop the leading `Request.` segment (`Error.Target` keeps the full path); a failure with no code answers `{Property}.Invalid` or `Invalid`. A throwing handler still evicts its cache prefix before the exception propagates. Caller cancellation is recorded as `outcome=cancelled`.

**Breaking (behavior, authentication):** the registration, forgot-password, email-confirmation and sign-in-link throttles answer 429 with `Retry-After` instead of 401. Passkey ceremonies require user verification. Locking a user answers 503 `UserAdministration.LockMarkerNotWritten` when the soft-deleted marker cannot be confirmed in the shared store (the lock and the session revocation still apply). A role's permission replace is serialized per role and answers 409 `PermissionGrant.RoleBusy` when busy. The unknown-account password burn runs at the current work factor. `LoginRequest` caps Email at 100, Password at 1024 and TwoFactorCode at 64 characters. `PermissionRegistryBuilder.Grant` after `Build` throws.

**Breaking (constructors):** `AuthenticationValidators` takes an `ILoggerFactory` (the `AuthenticationServiceBase.Logger` virtual is removed); `CookieTokenReader` and `TotpTwoFactorService` take a `TimeProvider`; `ViewAsOverlayCookie.Write` takes `now`; `OutboxAdministration` and `OutboxCleanupService` take `InboxPosture`; `IntegrationEventConsumer<TEvent>` requires its `serviceProvider`.

Map and fix: UPGRADING.md, [1.330.0].

### Added

- **`Inbox:RetentionDays`** (`InboxSettings`, default 30) and `InboxPosture`, the one resolved answer to whether the inbox is wired and what its horizon is.
- **`EventConventionTestsBase.EventNames_ShouldBe_Unique`** (MMCA.Common.Testing.Architecture): fails when two event types declare the same `[EventName]`.
- **`SoftDeleteEnforcementTestsBase`** fact against a parameterless `IgnoreQueryFilters()`; name the filter (`IgnoreQueryFilters(["SoftDelete"])`).
- **`SessionCookieSettings.RefreshTimeout`** (default 10 seconds) bounds the cookie session refresh call.
- **`UserSessionsAdministrationService.GetSignedInFilterAsync<TUser>`**: a composed EXISTS query when users and refresh sessions share a data source, otherwise a capped id list.
- **Refresh-session retention indexes** `IX_RefreshSessions_ExpiresAt` and `IX_RefreshSessions_RevokedAt` (consumers add a migration).
- **`CommitOutcomeUnknown`** (MMCA.Common.Shared.Http): the wire code, header and classifier for a commit with an unknown outcome.

### Changed

- **Ordering keys never starve the outbox fetch:** when the fetch window holds a keyed row, the processor re-fetches with the per-key guard before the batch cut, so one key takes at most one slot and per-key order still holds across batches and replicas.
- **Offline write queue** keeps an `Unexpected` failure (500, 502, 504) queued and continues the pass; an unknown commit settles as rejected.
- **Audit-trail key fix-up** commits atomically with the insert (inside the execution strategy) and runs one set-based update per 256 rows.
- **Cross-source keys** are sent as SQL parameters; the filter property cache is keyed on the canonical name and capped; int, long and decimal filters share one strategy.
- **Unique-constraint detection** reads provider error codes before message text.
- **AuditableBaseEntity** soft-delete errors name the concrete entity type as `Target`.
- **Dependencies:** Anthropic 13.16.0, Microsoft.Playwright 1.65.2, System.IdentityModel.Tokens.Jwt 8.25.0.

### Security

- **Passkeys** reject an assertion or registration without user verification.
- **Unknown-account timing** no longer reveals account existence: the dummy hash runs at the current 210000-iteration work factor.
- **OAuth exchange** is behind the per-IP auth limiter.
- **Soft-deleted marker writes** are confirmed in the shared store (HybridCache swallows an L2 write failure).
- **Stored type names** outside `IDomainEvent` / `IInternalCommand` are refused when an outbox or internal-command row is resolved.

## [1.329.0] - 2026-12-02

Onboarding DevOps hardening wave (shared Aspire CLI and gitleaks installers, per-job DR freshness proof, release tag validation, shim removal).

**Breaking (binary only, MMCA.Common.Azure):** the type forwards for `AzureKeyVaultConfigurationExtensions`, `AzureMonitorExporterExtensions` and `AzureDataProtectionExtensions` are removed from `MMCA.Common.Azure` (13 forwarded PublicAPI entries). The three classes live in `MMCA.Common.Azure.Startup` under the same namespace `MMCA.Common.Azure`, and `MMCA.Common.Azure` still references that package, so source is unchanged. Only an assembly compiled against an `MMCA.Common.Azure` older than the move and run against this one without a rebuild loses them. Fix: rebuild the host against this version (every MMCA.Common package is upgraded in lockstep anyway).

Map and fix: UPGRADING.md, [1.329.0].

### Added

- **`aspire-cli` composite action** (`.github/actions/aspire-cli`): installs one exact Aspire CLI release on a linux-x64 runner, verified against its SHA-512 before extraction, and puts `aspire` on PATH. Inputs `version` (default `17.0.0`) and `sha512` (default the 17.0.0 archive digest); overriding `version` without `sha512` fails. `ci.yml` uses it in place of its two inline install steps, and consumers pin it by commit SHA like the other shared actions.
- **`gitleaks-install` composite action** (`.github/actions/gitleaks-install`): installs one exact gitleaks release on a linux-x64 runner, verified against its SHA-256, puts the binary on PATH and returns its absolute path as the `path` output. Inputs `version` (default `8.30.1`) and `sha256` (default that archive's digest); overriding `version` without `sha256` fails. For the consumers' secret-scan workflows; the scan itself stays in the caller.
- **Failure-keyed freshness** (`.github/actions/freshness-gate`): new optional input `failure-key-job-prefix` (default empty, which keeps the previous behavior exactly). When set, the gate also walks the newest `max-runs` completed runs newest first, and a job whose name starts with the prefix that concluded `failure` (or `timed_out`) with no `success` of the same job name in a newer run fails the gate, naming the job and the run URL. Cancelled and skipped jobs neither block nor clear. After a failed DR drill of one database, only a green drill of that same database clears the deploy block (callers name the job `drill (<database>)` and pass `drill (`).

### Changed

- **Redis tier is a required check** (CI): `Redis integration (Testcontainers)` joins the required merge gates on `main` (nine in all); the other Testcontainers and emulator tiers stay advisory.

### Security

- **Release tag validation** (`release.yml`): the tag reaches every script through `env:` and must match `^v[0-9]+\.[0-9]+\.[0-9]+$` in the first step of `pack` and `pack-maui` (and before its use in `github-release`), so a malformed `v*` tag fails before checkout and no tag-derived value is spliced into a script with `${{ }}`. The version passed to build and pack is the validated value, read through `env:`.

### Fixed

- **Release test step** (`release.yml`): raises the inotify instance limit before the two-framework test run, as the `ci.yml` framework legs already do, so the configuration reload watchers of parallel test hosts cannot hit the runner's 128-instance cap on a tag build.

## [1.328.0] - 2026-12-02

Onboarding 26-29 hardening wave (device capability layer, AI integration, cloud adapters, testing infrastructure).

**Breaking (MMCA.Common.UI, MMCA.Common.UI.Web, MMCA.Common.UI.Maui):** `IFormFactor` is removed together with `WasmFormFactor`, `WebFormFactor`, `MauiFormFactor` and their registration helpers `AddWasmFormFactor()`, `AddCommonWebFormFactor()` and `AddMauiFormFactor()`. Nothing in the framework or the consumers read it, and `AddMmcaBlazorWebHost` no longer registers one. Fix: delete the `AddWasmFormFactor()` call in the WASM client `Program.cs` and the `AddMauiFormFactor()` call in `MauiProgram.cs`; there is no replacement.

**Breaking (MMCA.Common.UI):** `IDevicePreferences.IsPersistent` is removed (with `InMemoryDevicePreferences`, `BrowserDevicePreferences` and `MauiDevicePreferences.IsPersistent`). No component gated on it. Fix: delete the member from any custom `IDevicePreferences` implementation or test double.

**Breaking (MMCA.Common.UI):** `ILocalCacheStore.ClearAsync` is no longer a default interface member. The no-op default failed open: a custom store that forgot it kept the previous account's offline snapshots after sign-out. Fix: implement `Task ClearAsync(CancellationToken cancellationToken = default)` on any custom `ILocalCacheStore` (delete every entry the store holds).

**Breaking (MMCA.Common.UI.Maui):** `MauiLocalCacheStore` takes its folder in the constructor, `new MauiLocalCacheStore(string directory)`, and exposes `MauiLocalCacheStore.FolderName` (`mmca-cache`). `UseMauiDeviceCapabilities` / `AddMauiDeviceCapabilities` register it over `Path.Combine(FileSystem.AppDataDirectory, MauiLocalCacheStore.FolderName)`, so a head using those calls changes nothing. Fix (only for a head that constructs the type itself): pass that path.

**Breaking (MMCA.Common.Testing.Architecture):** `ArchitectureRules.PinnedPackageMajorBelow` (both overloads) and the two-argument `ArchitectureRules.ModulesDeclareLayers(map, required)` are removed. The first had no use left after the MassTransit exit; a banned package family uses `ArchitectureRules.NoPackageVersionWithPrefix`. Fix for the second: call `ModulesDeclareLayers(map, required, overrides: null)`; `LayerDependencyTestsBase` already does.

**Breaking (MMCA.Common.Testing, MMCA.Common.Testing.E2E):** `FeatureManagementTestExtensions.ConfigureTestFeatureFlags` is removed (set `FeatureManagement:*` configuration directly), and `ResetPasswordPage.ResetAsync` and `ResetPasswordPage.SuccessAlert` are removed (no caller).

Map and fix: UPGRADING.md, [1.328.0].

### Added

- **Stronger shared gates** (MMCA.Common.Testing.Architecture): `RouteAuthorizationTestsBase` fails a governed page carrying `[AllowAnonymous]`; `ProtoContractTestsBase` fails an unlisted `*.Contracts/Protos/**/*.proto`; `PiiConventionTestsBase` adds the name-based `[Pii]` marking facts (`UnmarkedPersonalDataAllowList` for deliberate exceptions, string members only); `CostTagConventionTestsBase` checks every declared SQL database for a `service:` tag; the concurrency rule scans module Shared and API as well as Application; the error catalog reads codes passed to `CommonInvariants.Ensure*`, and steps over a computed argument after the code (an interpolated or `string.Create` message), so far more factory and helper codes are checked (expect new prefix and shared-code findings in a consumer catalog); FolderWidth counts code under `Resources/`, and under `Platforms/` unless it sits beneath a MAUI head.
- **Non-vacuity floors** (MMCA.Common.Testing.Architecture): `MinimumContracts`, `MinimumAuditedEntities` and `MinimumPersonalDataMembers`, default 0.
- **OpenAPI breaking-change detector reads composition** (MMCA.Common.Testing): single-arm `oneOf`/`anyOf`/`allOf` nullable wrappers, multi-arm `allOf`, `additionalProperties` and `enum`; new `OpenApiBreakingChangeKind.RemovedEnumValue`.
- **Transport conformance on the adapter transports** (tests): the Amazon SQS (LocalStack) and Azure Service Bus (emulator) tiers run `BrokerTransportConformanceTestsBase`.

### Changed

- **Prompt-injection hardening** (MMCA.Common.Mcp, MMCA.Common.AI): `McpHiddenText` treats variation selectors as hidden text (every U+E0100-E01EF, and every U+FE00-FE0F except one presentation selector directly after an emoji), so a tool description carrying one fails the startup inspection and tool results lose them. `ContentPolicyGuardrail` built-in markers accept any whitespace between words, and every marker matches on user text with invisible characters removed. `BoundedChatClient` refuses a response calling a tool the request did not offer (`ChatGuardrailException`).
- **One MCP caller key** (MMCA.Common.API, MMCA.Common.Mcp): the `mcp` endpoint policy and the per-tool limit key a caller the same way (user id, name, then IP). A caller with no user and no remote address no longer bypasses the endpoint limit: such callers share one bucket of `RateLimiting:McpPermitLimit`.
- **External links allow-list** (MMCA.Common.UI, MMCA.Common.UI.Maui): `ExternalLink` renders plain text, and the MAUI `IExternalLinkService` returns false, for a scheme other than http, https, mailto, tel, sms or otpauth.
- **Map label honored** (MMCA.Common.UI, MMCA.Common.UI.Maui): `IMapNavigationService` applies the label (Android and Apple pin name, web search text; Windows ignores it).
- **A dismissed browser share sheet counts as shared**, so `SharePageButton` no longer copies the link after a cancel.
- **`WithMmcaUi` waits for the services without referencing them** (MMCA.Common.Aspire.Hosting): the UI gets only the gateway's `services__` variables; the AppHost-Bicep parity parser counts only the gateway edge.
- **`FallbackAuthorizationTestsBase`** no longer follows redirects: a public path that 3xx-redirects to `/login` fails.
- **`SqlServerIntegrationTestFixtureBase`** re-points every SQL Server `DataSources` entry from the host's appsettings (base plus Testing), so consumer fixtures no longer override them by hand.
- **`OpenAiProviderFactory`** no longer re-checks `Model`/`ApiKey`; settings arrive validated by `AiSettings` (stated on `IAiProviderFactory.Create`).

### Fixed

- **Atomic device cache writes** (MMCA.Common.UI.Maui): `MauiLocalCacheStore.SetAsync` writes a temp file and replaces the document in one rename, so a kill or a cancelled write keeps the previous document (it could truncate the offline write queue); keys map to file names one to one.
- **Notification-tap routes are checked** (MMCA.Common.UI.Maui): `MauiLocalNotificationService.ScheduleAsync` throws `ArgumentException` for a route that is not app-relative and safe to publish; the tap bridge drops and logs such a route instead of throwing out of the plugin callback.
- **Adapters answer failure instead of throwing** (MMCA.Common.UI.Maui, MMCA.Common.UI, MMCA.Common.Azure, MMCA.Common.Aws, MMCA.Common.Gcp): the MAUI auth broker, text-to-speech, map and link services; `CapabilitiesJsModule` absorbs the JS-interop timeout; a Notification Hubs attempt that times out is a transient hub failure (the registrar returns `UpsertFailed`/`DeleteFailed`, including the unretried listing in `DeleteAllForUserAsync`); the SNS and FCM senders count every failure except the caller's cancellation in `NativePushOutcome.FirstFailure`; the file stores share one transport-failure classification (Blob and Cloud Storage report a `TimeoutException` as `FileStorage.*Failed`).
- **Push unregistration waits for a registration in flight** (MMCA.Common.UI.Maui), so the logout DELETE comes after its PUT.
- **`NullSensitiveFileSaver`** applies the file-name check the contract states.
- **Secrets reload failures are logged** (MMCA.Common.Aws, MMCA.Common.Gcp) as a Warning naming the prefix.

## [1.327.0] - 2026-12-01

Onboarding 17-25 hardening wave plus the NuGet audit of 2026-12-01 (#836).

**Breaking (MMCA.Common.Application, MMCA.Common.Domain, identity):** the find-the-account-by-address read is the framework's. `AuthenticationServiceBase<TUser>`, `ForgotPasswordHandlerBase<TUser, TCommand>`, `SendEmailConfirmationHandlerBase<TUser, TCommand>`, `SendSignInLinkHandlerBase<TUser, TCommand>` and `RedeemSignInLinkHandlerBase<TUser, TCommand>` no longer declare the abstract `FindUntrackedByEmailAsync`; `TUser` must implement the new `MMCA.Common.Domain.Auth.Credentials.IEmailIdentifiedUser` (`Email Email { get; }`, met by the aggregate's mapped `Email` property), and every base reads through `UserEmailLookup` (untracked, soft-delete filter on, through `GetReadRepository`). `UserEmailLookup.HasEmail<TUser>(Email?)` is public for an app's own existence check. `RedeemSignInLinkHandlerBase.OnEmailOwnershipProvedAsync` takes a `bool confirmedByThisRedemption` before the cancellation token (true when this redemption ran the aggregate's confirm transition), replacing state an app had to record inside its lookup override. Fix: add `IEmailIdentifiedUser` to the `User` aggregate, delete each `FindUntrackedByEmailAsync` override, add the new parameter to any `OnEmailOwnershipProvedAsync` override, and point mocked unit-of-work tests at `GetReadRepository<User, ...>().FirstOrDefaultAsync(predicate, includes, asTracking: false, ignoreQueryFilters: false, ct)`.

**Breaking (MMCA.Common.Application, personal-data export):** `ExportUserDataHandlerBase<TUser, TQuery>`'s constructor takes an `IAuditTrailWriter` after `sections`: `(IUnitOfWork unitOfWork, IEnumerable<IUserDataExportSection> sections, IAuditTrailWriter auditTrailWriter, TimeProvider timeProvider, ILogger logger)`. Fix: add an `IAuditTrailWriter auditTrailWriter` parameter (namespace `MMCA.Common.Application.Interfaces`) to the app's `ExportUserDataHandler` and pass it to the base; `AddInfrastructure` registers it, and unit tests pass a mock.

**Breaking (MMCA.Common.UI.Maui):** `UseMauiDeviceCapabilities` and `AddMauiDeviceCapabilities` take the head's sensitive-file staging folder name (required). The call now registers the native `ISensitiveFileSaver` and an app-start purge of that folder. Fix: pass the folder the head already stages its personal-data export in, so files a previous version staged still purge (`builder.UseMauiDeviceCapabilities("mmca-exports")`), delete the head's hand-written app-start purge, and replace the data card's native stage-and-share branch and browser save with one `ISensitiveFileSaver.SaveAsync` call.

**Breaking (binary only, MMCA.Common.UI):** `NotifyOnFailure` and `NotifyOnFailure<T>` gained a trailing optional `string? fallback = null`, and `SendRequestAsync` moved from `EntityServiceBase` to its base `AuthenticatedServiceBase` (with `CreateRequestClientAsync`, now protected). Existing calls compile unchanged; a consumer member with the same signature as one of the new protected members now hides it (CS0108, an error under TreatWarningsAsErrors). Fix: recompile; delete such a copy and use the inherited member.

Map and fix: UPGRADING.md, [1.327.0].

### Added

- **Export caller gate** (MMCA.Common.API): `EntityControllerBase.ExportAsync` checks a new `protected virtual Result AuthorizeExport()` before anything else and answers a failure as Problem Details (a `Forbidden` error is a 403 carrying its code). The default admits every caller. `ExportNotPermitted()` builds the standard refusal (`Export.NotPermitted`, translated in en and es). A controller that overrode `ExportAsync` only to put a caller check in front of `base.ExportAsync` declares that audience through the hook instead.
- **Personal-data exports are recorded on the audit trail** (MMCA.Common.Application, MMCA.Common.Infrastructure): `ExportUserDataHandlerBase` writes one `Exported` row (account type and id, the caller as actor, time, trace id, tenant; never content) through the new `IAuditTrailWriter` before returning the package; a failure to write it fails the export. The writer does nothing unless `AuditTrail:Enabled` maps the trail table.
- **Unexpected-failure wording** (MMCA.Common.UI): `NotifyOnFailure` takes an optional `fallback`: an `ErrorType.Unexpected` failure toasts the page's own wording instead of diagnostic text, while a refusal the API stated still toasts its localized message. `ResultUiExtensions.ActionErrorMessage(result, L, fallback)` returns the same message as a string.
- **`ScopedMemo<T>`** (MMCA.Common.UI): a per-scope memo with a time-to-live for Scoped UI lookup services; concurrent callers share one fetch, only a successful `Result<T>` is kept, and `Invalidate()` drops it.
- **Shared request dispatch on `AuthenticatedServiceBase`** (MMCA.Common.UI): `SendRequestAsync` (both overloads) and `CreateRequestClientAsync` are protected members of the base, so a non-CRUD UI service gets the retry, `Idempotency-Key` and `If-Match` handling without copying it. `StorageRenewsRejectedTokens` and `ReadRenewedAccessTokenAsync` are protected too (they were private protected), so a service that replays a request after a 401 reads the token the auth handler already renewed instead of refreshing a second time.
- **Public CSV writer** (MMCA.Common.Shared): `MMCA.Common.Shared.Serialization.CsvWriter` beside `CsvReader`, the ADR-078 writer behind the generic `/export` endpoint (RFC 4180 quoting, CRLF, one explicit UTF-8 byte order mark, invariant formatting, no formula prefix), so an Application-layer report can reach it. `EntityCsvExporter` output is byte-identical.
- **Sensitive file hand-off** (MMCA.Common.UI, MMCA.Common.UI.Maui): `ISensitiveFileSaver.SaveAsync(fileName, contentType, content, shareTitle)` saves an in-memory file the way the head can receive it: browser heads through `file-download.js`, MAUI heads by staging it in the head's own temp folder (emptied before each write, purged at app start) and opening the share sheet. The default presents nothing. `SafeFileName.Reduce` is the bare-file-name reduction the staging paths use.
- **Id reconciliation for factories** (MMCA.Common.Domain): `Type.TryResolveId`, `Type.TryResolveImportedId` and `Type.ResolveIdOrNewGuid` in `MMCA.Common.Domain.Extensions` replace the hand-written id ternaries in aggregate and child factories; a missing required id is an Invariant error through the Try pattern instead of an exception. `IsIdValueGenerated` caches its attribute lookup per type.

### Changed

- **No outbox row for a local event nothing handles** (MMCA.Common.Infrastructure, MMCA.Common.Application): on an outbox-enabled relational context the save interceptor no longer writes an outbox row, or dispatches in-process, for a local domain event (not an `IIntegrationEvent`) that has no `IDomainEventHandler<T>` registered for its exact type in the host's container; such a row used to cost an INSERT plus an UPDATE and reach nothing. Integration events always keep their row. Presence comes from the new `DomainEventDispatcher.HasDomainEventHandlers(Type)`, which answers true when the container cannot say; a host that replaces `IDomainEventDispatcher` keeps every row.
- **A role change no longer signs the account out** (MMCA.Common.Application): `UserAdministrationServiceBase.SetRolesAsync` no longer revokes the account's live refresh sessions. The refresh path re-reads the account and mints from the stored role, so the new role arrives at the next refresh; an access token already issued keeps its old role until it expires either way. Locking an account still writes the marker and revokes the sessions.
- **Keyed join creates** (MMCA.Common.UI): `ChildEntityServiceBase.PostAsync` (both overloads) sends an `Idempotency-Key` minted once per call and runs through the shared retry policy with that key on every attempt, so a join create whose response was lost is replayed by the `[Idempotent]` endpoint instead of surfacing as an error.
- **OAuth button settings by default** (MMCA.Common.UI): `AddUIShared` registers `ConfigurationOAuthUISettings`, over the configuration passed to it, as the default `IOAuthUISettings`; a head with no `OAuth` section still shows no provider. The internal `DefaultOAuthUISettings` is removed.
- **Microsoft.Data.SqlClient 8.0.0** (MMCA.Common.Azure through Microsoft.Data.SqlClient.Extensions.Azure 8.0.0, MMCA.Common.Testing directly), up from 7.1.2. Behavior a host picks up: an omitted `MultiSubnetFailover` defaults to `true` on eligible TCP connections, a wait for a pooled connection now counts against `Connect Timeout`, SQL Server 2005 connectivity is removed, and Azure credentials need Azure.Identity 1.21.0 or later (the framework pins 1.21.0). Set `MultiSubnetFailover=False` in the connection string to keep the old networking default.
- **Other dependencies**: System.Linq.Dynamic.Core 1.8.0, Anthropic 13.15.0, AWSSDK.Core 4.1.1.3, AWSSDK.S3 4.1.3.1, AWSSDK.SecretsManager 4.1.1.3, AWSSDK.RDS 4.1.2.1, AWSSDK.SimpleNotificationService 4.1.0.3, AWSSDK.SQS 4.1.0.3, AWSSDK.DynamoDBv2 4.1.0.4, Plugin.LocalNotification 14.2.0 (MMCA.Common.UI.Maui); build-time Grpc.Tools 2.86.0 and Meziantou.Analyzer 3.0.344.

### Fixed

- **Case-insensitive field maps** (MMCA.Common.Application): `EntityQueryService` matches `DTOToEntityPropertyMap` keys case-insensitively whatever comparer an override was built with (a case-insensitive copy made once per map instance, or the override as is when already `OrdinalIgnoreCase`), so `?sortColumn=fullname` no longer misses the map and falls through to an entity property EF may not map. A map that declares two keys differing only by case throws `InvalidOperationException` on the first query.

## [1.326.0] - 2026-12-01

**Breaking (MMCA.Common.API, MMCA.Common.UI.Web, view-as):** the view-as overlay cookie `mmca_view_as` (ADR-137) is protected with ASP.NET Core DataProtection under the new constant `ViewAsOverlayCookie.ProtectionPurpose` (`"MMCA.Common.API.SessionCookies.ViewAsOverlayCookie"`), distinct from `SessionCookieEndpoints.AccessTokenCookieProtectionPurpose`, so a value written into one cookie never unprotects as the other. Its readers never validate the JWT signature, so a raw token a browser planted used to be trusted as the viewed user by server rendering, `POST /auth/session/token`, the Blazor Server handoff and the proxy's forwarded bearer. `ViewAsOverlayCookie.TryRead(HttpRequest, DateTimeOffset, out string?, out DateTime)` becomes `ViewAsOverlayCookie.TryRead(HttpRequest, IDataProtectionProvider, DateTimeOffset, out string?, out DateTime)`, and `ViewAsOverlayCookie.Write(HttpContext, string, DateTime, SameSiteMode)` becomes `ViewAsOverlayCookie.Write(HttpContext, IDataProtectionProvider, string, DateTime, SameSiteMode)`; the purpose is bound inside the class. A value that does not unprotect reads as no overlay, exactly like an expired one (the proxy deletes it and forwards the staff user's own session bearer); `IsPresent` stays a plain presence check. A raw overlay cookie already in a browser reads as no overlay after deploy, which ends that view-as session; there is no compatibility shim. `MapSessionCookieEndpoints()` now resolves `IDataProtectionProvider` for `POST /auth/session/token`, which every host that registers the session-cookie refresher already has. Fix: pass the host's `IDataProtectionProvider` to `TryRead` and `Write`, and protect a test-seeded `mmca_view_as` value with that provider and `ViewAsOverlayCookie.ProtectionPurpose`.

**Breaking (MMCA.Common.Grpc, MMCA.Common.Shared, gRPC):** `RpcException.ToResult()` and `ToResult<T>()` take the call's `CancellationToken` as a required first parameter; when the call ended with `StatusCode.Cancelled` and that token is cancelled they throw `OperationCanceledException` (inner exception: the `RpcException`) instead of returning a failure. `ResultGrpcExtensions.UnwrapOrThrow<T>()` is removed (no callers). `ServiceContractAttribute(string version)` and `ServiceContractAttribute.Version` are removed (never set or read). Fix: `ex.ToResult<T>(cancellationToken)` and delete any hand-written `when (ex.StatusCode == StatusCode.Cancelled && cancellationToken.IsCancellationRequested)` filter; replace `UnwrapOrThrow` with `TryGetValue` plus `throw new ResultFailureException(result.Errors)`; use the bare `[ServiceContract]`.

**Breaking (behavior, MMCA.Common.Grpc):** a gRPC transport fault without structured trailers decodes by status. Unauthenticated, PermissionDenied and Unimplemented (a rejected service or forwarded token, a refused edge policy, a contract mismatch) stay `ErrorType.Unexpected` (HTTP 500); every other status (peer down, deadline expired, an open circuit breaker reported as Internal, a connection reset and the rest) is now `ErrorType.Unavailable` (HTTP 503) instead of `Unexpected`. Errors decoded from the peer's own `error-{i}-*` trailers are unchanged. Such a fault carries a fixed message, never the transport detail (an exception chain naming internal hosts), because the edge writes the message into the Problem Details a page shows; the status stays in the code `Grpc.{StatusCode}`. `AddTypedGrpcClient` clients now put `HttpResilienceDefaults.GrpcCallDeadline` (5 s, below the 8 s attempt timeout) on every unary call that sets no deadline (a caller-set deadline wins), and their circuit breaker opens on gRPC status Unavailable, Internal, Unknown or DeadlineExceeded and on calls ended by their own deadline (it previously saw only refused connections). The service-token bearer validates with a 30 s clock skew (was the 5 min library default) and `Grpc:ServiceToken:LifetimeMinutes` must be 2 to 60 (was 1 to 60). Fix: tests that expected a 500 for a peer outage expect a 503; drop hand-rolled per-adapter deadline constants that equal the default.

**Breaking (MMCA.Common.Application, module system):** `ModuleLoader` no longer adds `modules.{name}.json` or `modules.{name}.{environment}.json` configuration sources before calling `IModule.Register`; a module reads the host's configuration only (such a file used to override Key Vault and environment variables). `ModuleLoader.DiscoverAndRegister` loses its `environmentName` parameter: `DiscoverAndRegister(IServiceCollection, IConfigurationBuilder, ApplicationSettings, ModulesSettings, IEnumerable<Assembly>)`. `ModuleLoader.ValidateRemoteDependencies(IServiceProvider)` is removed (it could never fire: an extracted host never discovers its peers). `MMCA.Common.Application` no longer references `Microsoft.Extensions.Configuration.Json`. `ModulesSettings` matches module names case-insensitively, as `ModuleLoader` already did. `AddModuleHost` no longer registers `IOptions<ModulesSettings>` (nothing resolved it). Fix: delete the environment-name argument (or switch to `AddModuleHost` plus `pipeline.Register(moduleHost.RegisterModules)`); move per-module JSON into the host's `appsettings*.json`; delete any `ValidateRemoteDependencies` call; a project that called `AddJsonFile` and got the package only through `MMCA.Common.Application` adds its own `Microsoft.Extensions.Configuration.Json` reference.

**Breaking (MMCA.Common.Infrastructure, messaging):** `MessageBus:PrefetchCount` and `MessageBus:ConcurrentMessageLimit` fail startup below 1 (`[Range(1, int.MaxValue)]`, validated on start) instead of being silently ignored; unset still keeps the transport default. `BrokerTransportPolicies.ResolvePrefetchCount` and `ResolveConcurrentMessageLimit` are removed. Fix: read `MessageBusSettings.PrefetchCount` / `ConcurrentMessageLimit` directly in a custom `IBrokerTransport`; remove zero or negative values from configuration.

**Breaking (MMCA.Common.UI):** `NavigationHistoryService` is removed with its `AddUIShared` registration and the `historyLength` / `historyBack` exports of `_content/MMCA.Common.UI/nav-interop.js` (nothing called it; the MAUI back gesture uses `MauiBackNavigationBridge`). The legacy constructors `ServerTokenStorageService(IHttpContextAccessor, CookieTokenReader, ISessionCookieSync, ITokenRefresher)` and `WasmTokenStorageService(ISessionCookieSync, ITokenRefresher)` are removed; DI needs a registered `TimeProvider`, which `AddUIShared` provides. `DeleteConfirmation.ShowAsync(string? entityName)` returns `Task<bool>` (cancel and Escape answer `false`, not `null`) and asks through `IAppDialogService`, which gains `ConfirmAsync(string title, string message, string confirmText, string cancelText, bool destructive, string confirmTestId)`. Fix: use `NavigationManager`; use the remaining token-storage constructor; a hand-written `IAppDialogService` adds the overload; a page test that substitutes `IAppDialogService` answers the delete prompt through the substitute (`destructive: true`, `"confirm-delete"`) instead of clicking a rendered dialog.

**Breaking (behavior, MMCA.Common.Aspire, MMCA.Common.Gateway, MMCA.Common.Testing, hosting):** gateway downstream health checks from `AddGatewayDownstreamHealthChecks` are tagged `optional` instead of `ready`: they still run on `/health` and still fail as Unhealthy (availability tests still alert), but one unreachable service no longer takes the gateway, and every healthy route, out of readiness. The `MmcaGatewayHardeningTestsBase` fact `Readiness_IncludesADownstreamCheckPerService` is renamed `Health_ReportsADownstreamCheckPerService_OutsideReadiness`. `AddCommonSerilog` removes the default `ConsoleLoggerProvider` (only it), so each log line reaches stdout once; a log query that matched the default provider's `info: Category[id]` format matches the Serilog format instead. The startup tripwire for the retired `DataProtection:SsmParameterPrefix` key is removed. Fix: none in code; re-point any console-log query at the Serilog line format.

Map and fix: UPGRADING.md, [Unreleased].

### Changed

- **Snackbar defaults** (MMCA.Common.UI): `AddUIShared` applies the framework snackbar configuration (top centre, three visible) as its first configure step, so MAUI heads get it too and host configuration still wins.
- **Redis output cache** (MMCA.Common.Aspire): `AddRedisOutputCaching` reuses the host's `IConnectionMultiplexer` (one connection per replica instead of two).
- **JS interop failures** (MMCA.Common.UI, MMCA.Common.UI.Web): one internal `JsInteropFailure` predicate replaces eleven drifted copies.

### Fixed

- **Pinned toasts** (MMCA.Common.UI): `StaleToastSweeper` no longer removes a pinned push or live-poll toast on navigation.
- **Anonymous auth calls** (MMCA.Common.UI): login, register, OAuth exchange, sign-in link, passkey sign-in, forgot and reset password and email confirmation no longer send the stored bearer.
- **Read all** (MMCA.Common.UI): `IEntityService.GetAllAsync` returns every entity instead of stopping silently at the first 500; `PagedReadAll` fails with `PagedReadAll.TruncatedCode` at its 40-page guard instead of reporting success.
- **Authenticated file download** (MMCA.Common.UI): `ApiFileDownloadButton` with `RequiresAuthentication` sends the circuit's own bearer on a Blazor Server circuit.
- **Theme bootstrap** (MMCA.Common.UI): absorbs a JS interop timeout instead of ending the circuit.
- **Cached health round** (MMCA.Common.Aspire): the shared round no longer belongs to its first caller; a disconnect or a probe timeout stops only that caller's wait.
- **Comments**: stale startup, ScopedUserOverride, DatabaseInitStrategy and keep-alive comments corrected.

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

Map and fix: UPGRADING.md, [1.325.0].

### Added

- **`PublicCachedReadScopeTestsBase`** (MMCA.Common.Testing.Architecture): fails a `[PublicCachedReads]` controller that overrides `GetReadSpecificationAsync` or `GetExportSpecification`, because a per-user scope behind a shared output cache serves one caller's rows to another. Role-only scopes whose elevated roles bypass the cache are listed in `ReviewedReadScopeOverrides`; `MinimumScannedControllers` guards an empty scan.
- **`ClaimsPrincipalExtensions.IsRoleClaim`** (MMCA.Common.Shared): the one role-claim predicate behind `GetRoleValues`, `ICurrentUserService.Roles`, the targeting context and MFA role withholding.

### Changed

- **Refresh grace cache** (MMCA.Common.UI.Web): `CookieSessionRefresher` keys the rotation grace entry on a SHA-256 of the refresh token, never the token itself, and a grace hit from a different browser origin (IP and user agent) is a miss.
- **Memory cache prefix invalidation** (MMCA.Common.Infrastructure): `MemoryCacheService` uses in-process prefix generations instead of a shadow key index and lock stripes; an invalidated entry stays in memory until its TTL.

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

Map and fix: UPGRADING.md, [Unreleased].

### Added

- **Model contributors for optional tables** (MMCA.Common.Infrastructure, `IModelContributor`, `ModelContributorPhase`): `ApplicationDbContext` no longer carries a gate, a field and a configure call per optional feature. Each optional table is an `IModelContributor` (`Phase`, `AppliesTo(PhysicalDataSource)`, `Configure(ModelBuilder, DataSource)`) registered as a singleton by its feature's own call (`AddStoredPermissionGrants`, `AddReloadableFeatureFlags`, `AddMachineClients`, `AddWebhooks`, `AddScheduledJobs`, `AddAuditTrail`, and `AddInfrastructure` for refresh sessions, view-as grants and passkeys), resolved when the context is configured and run from `OnModelCreating` in phase order (`BeforeEntityPasses`, `AfterEntityPasses`), relational engines only. The model cache key carries the applying contributor types in place of the settings gate mask. `DesignTimeDbContextOptions` gains `ModelContributors` and `AddModelContributor(...)` for a host's own contributors; the `Enable*` flags register the framework's. The generated EF model is unchanged (`FrameworkModelSnapshotTests` goldens for SQL Server, PostgreSQL and SQLite are byte-identical across the change). A context built from a hand-assembled service provider maps an optional table only when that table's contributor is registered: its settings alone no longer map it.
- **Per-handler inbox identity** (MMCA.Common.Application, `InboxConsumerNameAttribute`, `InboxConsumer.NameOf`, `IInboxRecorder`): `[InboxConsumerName("...")]` gives a handler a stable inbox name (at most `InboxConsumerNameAttribute.MaxLength`, 256) that survives a rename. A handler on `ScopedIntegrationEventHandlerBase` stages its inbox row through `IInboxRecorder.Stage` inside the scope it opens per delivery, so the row commits atomically with the handler's own save, and `IInboxRecorder.RevokeAsync` removes a row a save already committed when the handler then fails or is cancelled, so the redelivery runs it again. `EfInboxRecorder` is registered (scoped) only when the inbox is enabled, and is inert outside a broker consume, so the in-process dispatch of an integration event writes no inbox rows.
- **`CqrsContractTestsBase`** (MMCA.Common.Testing.Architecture, rule `ArchitectureRules.CqrsContractsMatchHandlers`): every request that declares its result through `ICommand<TResult>` or `IQuery<TResult>` (so every `IInternalCommand`) must be handled by a handler of the same kind returning that type, across every assembly in the `IArchitectureMap`. A repo with no marked requests passes.
- **`ValidationErrorCodeTestsBase`** (MMCA.Common.Testing.Architecture, rule `ArchitectureRules.ValidationErrorCodesAreNotValidatorNames`): fails on a literal code ending in `Validator` passed to `WithErrorCode`, assigned to `ValidationFailure.ErrorCode` or passed to an `Error` factory, and on any read of `ValidationFailure.ErrorCode` outside `ToErrors`.
- **`RegistrationGraphSnapshot`** (MMCA.Common.Testing, `Capture`, `CaptureText`, `TypeName`): one line per registration (service, lifetime, implementation, forward target, or the decorator chain outermost first), independent of how a mechanism writes its descriptors, so a host can pin its composed registration graph across a framework upgrade.
- **`Extensions.FrameworkMeterNames`** (MMCA.Common.Aspire): the one list of MMCA.Common meter names, which `ConfigureOpenTelemetry()` (run by `AddServiceDefaults()`) registers in a single `AddMeter` call; a framework fitness test fails when a Common meter is missing from it.
- **`EntityQueryParameters<TEntity>.DefaultOrdering`** (MMCA.Common.Application): the ordering a list read applies when the request sends no sort, set by `EntityQueryService` from the specification's `OrderBy`.

### Changed

- **Shared decorator cores** (MMCA.Common.Application, internal): the FeatureGate, Validating and Timeout command and query twins each delegate to one core (`FeatureFlagGate`, `ValidationGate`, `TimeoutBudget`), the way the Authorization pair shares `AuthorizationGate`, and the lazily built failure factory copied into six decorators is one `ResultFailure<TResult>` holder. The Logging twins stay separate on purpose. Behavior is unchanged: the shared decorator test suites run unchanged against both twins.
- **Own scan and decorate** (MMCA.Common.Application, MMCA.Common.Infrastructure, MMCA.Common.UI): `AddApplicationDecorators` lists each pipeline outermost first, in execution order, and applies it innermost first. `VerifyDecoratorPipeline` also reports an open generic handler registration, which no decoration can wrap.
- **Query cache populate lock waits 5 s by default** (MMCA.Common.Application, MMCA.Common.Infrastructure): `QueryCachePipelineSettings.DefaultPopulateLockTimeout` and the `CacheSettings.PopulateLockTimeout` default are five seconds (they were unbounded), so a wedged populate degrades its waiters to uncached reads instead of queueing them indefinitely. Zero or a negative value still means no bound.
- **One split-query heuristic** (MMCA.Common.Application, MMCA.Common.Infrastructure): `EFQueryableExecutor.Include` routes through `SpecificationEvaluator.ApplyIncludes`, so the navigation-metadata path and the specification path cannot choose differently for the same include; `EntityQueryPipeline` no longer forces split mode itself.
- **Internal-command claim keys on the dead-letter stamp alone** (MMCA.Common.Infrastructure): `InternalCommandProcessor`, `InternalCommandLaneProcessor` and `InternalCommandAdministration` drop the leftover `Attempts < MaxAttempts` term, since a row is already stamped `DeadLetteredOn` when it is abandoned. No schema change.

### Fixed

- **Reads honour the whole specification** (MMCA.Common.Application): `EntityQueryService.GetAllAsync` and the by-id read with a specification passed only the specification's `Criteria` to the pipeline, so a `WithSoftDeleted()` scope, includes and tracking were silently lost. Both now start from `IReadRepository.QueryFor`.
- **In-process dispatch finalizes each event on its own** (MMCA.Common.Infrastructure): `DomainEventSaveChangesInterceptor` dispatches each outbox-backed local event separately, marks the delivered ones processed and releases the lease on the rest for the outbox processor. One failing handler used to leave the whole batch unprocessed, so the retry re-ran the handlers that had succeeded. An event with an `OrderingKey` stops only at the first failure within its own key.

## [1.323.0] - 2026-11-29

**Breaking (MMCA.Common.Shared, error taxonomy):** `ErrorType.Failure` ("general/unclassified", HTTP 400) and its factory `Error.Failure(...)` are removed, and `ErrorType.Unavailable` with `Error.Unavailable(code, message, source, target)` is added: a dependency failed or did not answer in time, the request was fine, and retrying later can succeed. It answers HTTP 503 (`ErrorHttpMapping`), gRPC `StatusCode.Unavailable` (`ResultGrpcExtensions`, both directions), and ranks 65 in `ErrorTypeSeverity` (below `Unexpected` 70, above `Unauthorized` 60), so a `[Validation, Unavailable]` failure answers 503. There is no unclassified bucket any more: `Validation`, `Invariant` or `UnprocessableEntity` when the caller can fix the request, `Unavailable` when retrying later can succeed, `Unexpected` when neither holds. The member values are pinned explicitly (`Unexpected = 8`, `TooManyRequests = 9`, `Unavailable = 10`; 7 is retired), so no existing in-process or persisted value moves; the HTTP and gRPC wire forms carry the member name. `Error.RetryAfter` on an `Unavailable` error is answered as the `Retry-After` header of the 503 (`ApiControllerBase.HandleFailure`), as it already was for a 429. `ProblemDetailsResultReader.FromHttpStatusCode` reads 503 as `Unavailable` and any other unmapped 4xx as `Validation` (was `Failure`); the reverse mapping is now lossy only between `Validation` and `Invariant`. The gRPC trailer decoder rebuilds an unknown `error-{i}-type` as `Unexpected` (was `Failure`). `OfflineWriteQueue` treats an `Unavailable` send failure as transient, so a queued write is kept and retried through an outage. `ArchitectureRules.ErrorCatalog` recognizes the `Unavailable` factory in place of `Failure`. `HttpResultExecutor` transport and timeout errors and the trailer-less gRPC transport error stay `Unexpected`.

**Breaking (behavior, framework error types and status codes):** every framework site that returned `Error.Failure` now names its meaning. To `Unavailable` (was 400, now 503): `Request.TimedOut` from `TimeoutQueryDecorator` and `TimeoutCommandDecorator`; `FileStorage.UploadFailed` and `FileStorage.DeleteFailed` from the Azure Blob, Google Cloud Storage and S3 storage adapters; `PushDevice.UpsertFailed` and `PushDevice.DeleteFailed` from the FCM, SNS and Azure Notification Hubs registrars; `Webhooks.DeliveryFailed` for a failed remote delivery (`DeliverWebhookInternalCommandHandler`); `InternalCommands.ReceiverCoolingDown` (`InternalCommandLaneProcessor`). To `Unexpected` (was 400, now 500): `FileStorage.NotConfigured` (`NullFileStorageService`); `Webhooks.SecretUnreadable` (`DataProtectionWebhookSecretProtector`, `WebhookSignature`, and the delivery handler); the two-factor secret unprotect failure (`DataProtectionTwoFactorSecretProtector`); `Webhooks.DeliveryFailed` while webhooks are disabled in the host; `InternalCommands.NotSerializable` (`InternalCommandScheduler`); `ViewAs.NotConfigured` (`ViewAsService`); `OfflineWrites.Unavailable` (`OfflineWriteQueue`); and the load-failure fixtures of `RoleAdminListPageTestsBase` and `DetailPageLoadStateTestsBase` (MMCA.Common.Testing.UI). To `Validation` (still 400): `Auth.ExternalLoginNotSupported` (`IAuthenticationService`), the passkeys-not-supported error (`PasskeyErrors`) and `SignInLinkErrors.NotSupported`. To `TooManyRequests` (was 400, now 429): `OfflineWrites.QueueFull`. A dependency outage now reaches 5xx alerting instead of reading as a client error.

**Breaking (MMCA.Common.Shared, Result):** the unused railway helpers are removed: `ResultExtensions` (the `BindAsync`, `MapAsync`, `MatchAsync` and `TapAsync` extensions over `Task<Result<T>>`), `Result<T>.Ensure`, `Result<T>.Tap`, `Result<T>.MatchAsync` and `Result.OnFailure`. `Match`, `Map`, `Bind`, `BindAsync`, `Combine`, `TryGetValue` and the implicit conversions stay. The `Result()` constructor and `Result.AddErrors` are now `private protected`: a `Result` is built only through its factories and `Result<T>`, and cannot be subclassed outside MMCA.Common.Shared.

**Breaking (MMCA.Common.Shared, MMCA.Common.API, domain exceptions):** `DomainException` and `DomainInvariantViolationException` (the whole `MMCA.Common.Shared.Exceptions` namespace) and `DomainExceptionHandler` (MMCA.Common.API) are removed, since nothing threw them. `AddCommonExceptionHandlers()` registers four handlers: `OperationCanceledExceptionHandler`, `DbUpdateExceptionHandler`, `ValidationExceptionHandler` and `GlobalExceptionHandler`.

**Breaking (MMCA.Common.Shared, MMCA.Common.Infrastructure, MMCA.Common.API, unused value objects):** `DateRange` and `DateTimeRange` (the whole `MMCA.Common.Shared.ValueObjects.Time` namespace), `PhoneNumber` and `PhoneNumberInvariants` (`MMCA.Common.Shared.ValueObjects.Contact`), `PhoneNumberValueConverter` and `NullablePhoneNumberValueConverter` (`MMCA.Common.Infrastructure.Persistence.Conversions`), and the error translations only they emitted (`PhoneNumber.Empty`, `PhoneNumber.InvalidLength`, `PhoneNumber.InvalidFormat`, `DateRange.Invalid`, `DateTimeRange.Invalid`, in `ErrorResources.resx` and `ErrorResources.es.resx`) are removed. A consumer that emits one of those codes itself supplies its own translation.

**Breaking (MMCA.Common.Domain):** `PiiRedactor.Redact` and `PiiRedactor.RedactToString` are removed (no caller); `PiiRedactor` keeps `HasPii(Type)` and `RedactedToken`, which the audit trail uses, and still records `RedactedToken` for `[Pii]` and `[Sensitive]` properties.

Map and fix: UPGRADING.md, [Unreleased].

### Added

- **`AuditedSecretConventionTestsBase`** (MMCA.Common.Testing.Architecture, with the rule `ArchitectureRules.AuditedSecretsAreMarked`): on every `IAuditedEntity` in the repo's Domain assemblies, a public property whose name ends in `Hash`, `Secret`, `Token`, `Salt` or `Password` must carry `[Sensitive]` or `[Pii]`, so the audit trail records the redaction placeholder instead of the secret. A consumer subclasses it with its `IArchitectureMap`; a repo with no audited entity passes.

### Changed

- **One page cap** (MMCA.Common.Application, MMCA.Common.UI): `EntityQueryPipeline.MaxUnboundedResultLimit` and the list page URL ceiling in `ListPageQueryStateService` are defined as `KeysetPageRequest.MaxPageSize`. The value (1000) is unchanged.

## [1.322.0] - 2026-11-29

### Fixed

- **The framework's own sign-outs end in one navigation to their destination** (MMCA.Common.UI, `MainLayout`, `NavMenu`, `TermsAcceptanceGate`, `BiometricGate`, `TwoFactorAccount`, `Sessions`): each signed out and then navigated itself, so on an `[Authorize]` page the sign-out re-rendered the page into `RedirectToLogin`, whose own navigation to `/login?returnUrl=...` went first. Logout from a protected page navigated twice and offered the next person to sign in the previous user's page, and the two-factor page's "sign in again" step lost its `?reason=` notice (its `returnUrl` query parameter was even re-read from the redirect's URL). All six now sign out through `SignOutNavigator`, keeping their destinations (`/login`, and `/login?reason=...&returnUrl=...` for the two-factor page). The signed-in devices page's "Sign out everywhere" holds the redirect off for the whole account-wide revoke; a refused revoke keeps the session, navigates nowhere and shows its error as before. The app-lock sign-out is now a forced load like the others. Each of these components now injects `SignOutNavigator` for its sign-out; `AddUIShared` registers it, so a host needs no change, but a bUnit test that renders one of them registers `SignOutNavigator` over its `IAuthUIService` double (`Services.AddScoped<SignOutNavigator>()`).
- **A list page's restored state is no longer overwritten by its own first load** (MMCA.Common.UI, `DataGridListPageBase`): when `sessionStorage` held state for a fresh visit, the first-render hydrate wrote the recovered entry into `ListPageStateService`, and a first load that completed and saved between that write and the page reading it back replaced the entry, so the page saw its own save, skipped the restore and the user lost the restored page and filters. The page now restores from the hydrate's own answer and puts the recovered entry back before the `sessionStorage` persist. A fresh visit with empty `sessionStorage` still loads the grid once.

## [1.321.0] - 2026-11-28

### Fixed

- **A repeated action toast is no longer dropped** (MMCA.Common.UI, `IToastService.ShowAction`): MudBlazor keys a snackbar on its text and, under the default `PreventDuplicates`, discarded a second identical toast while the first was on screen, so removing two cart lines in a row lost the second Undo. Action toasts now opt out of duplicate prevention, so each is shown with its own action; plain toasts keep the host's de-duplication.
- **Closing the Language menu returns focus to the Language control** (MMCA.Common.UI, `CultureSwitcher`): Escape, or choosing a language, left focus on `<body>`, so the next Tab restarted at the skip link (WCAG 2.4.3). Focus goes back to the switcher's own activator unless the close moved it to another control.
- **The WebAssembly render follows the browser language when there is no culture cookie** (MMCA.Common.UI, `MmcaCultureBootstrap.SetBrowserCultureAsync`): with no cookie the server picks the culture from `Accept-Language`, but the bootstrap fell back to en-US, so a Spanish browser saw a Spanish prerender and an English interactive page. The bootstrap now tries the cookie, then `navigator.languages` (exact or parent culture, at most three, as request localization matches), then `SupportedCultures.Default`. The cookie still wins, so a chosen or stored preference is unchanged.
- **The culture cookie is Secure on HTTPS Development requests** (MMCA.Common.API, `MapCultureEndpoint`): it was Secure outside Development only; it now follows the session cookie rule (always outside Development, and in Development whenever the request is HTTPS).
- **A list page's first visit loads the grid once** (MMCA.Common.UI, `DataGridListPageBase`): on a fresh session the first-render `sessionStorage` hydrate took the page's own first-load save, written while the hydrate was outstanding, for recovered state, so the grid reloaded with the state it had just used and a page that toasts on a failed lookup during its load (Store OrderList, ShoppingCartList, InventoryItemList) toasted twice. The 1.320.0 layout gate, which sends the hydrate one viewport round trip later, made that order much more likely. Only state the hydrate actually recovered reloads the grid now.

### Added

- **`SignOutNavigator.SignOutAsync(destination)`** (MMCA.Common.UI, registered scoped by `AddUIShared`): signs this device out and force-loads `destination` (a safe local path, otherwise `/`) with exactly one navigation. `LogoutAsync` followed by a forced `NavigateTo` from a protected page is raced by `RedirectToLogin`, whose own navigation to `/login?returnUrl=...` reaches the browser first; while this sign-out is in flight `RedirectToLogin` stands down.

## [1.320.0] - 2026-11-27

### Fixed

- **Retry on a failed first page no longer flashes the empty state** (MMCA.Common.UI, `MobileInfiniteScrollList`): while the retried first page is in flight the list shows its loading bar, not `EmptyMessage`, so a phone reader no longer sees "no records" between the failure and the result.
- **Phone list pages no longer render the desktop grid first** (MMCA.Common.UI, `ListPageShell` and `DataGridListPageBase`): the shell holds both layouts back behind a viewport-high loading placeholder until the page's first viewport notification, then renders the grid or the card list, which fetches once. Before, the prerender and the first interactive render took the grid, and a phone swapped it for the card list and fetched again, moving everything below the list (CLS 0.3 to 0.44 on a phone). A page wired the usual way (`ServerData="LoadServerData"`) gets it with no markup change; `ListPageShell.IsLayoutKnown` overrides the inference, and the new protected `DataGridListPageBase.IsLayoutKnown` lets a page with its own `@if (IsMobile)` markup gate the same way. The viewport subscription now runs before the `sessionStorage` hydrate, so the rows wait on one round trip, not two. `ConfigureDataGridListPageHost` (MMCA.Common.Testing.UI) answers the viewport subscription with a desktop breakpoint, so a consumer's list page tests still render the grid.
- **A redirect from a list page is no longer cancelled by the list's own URL write** (MMCA.Common.UI, `DataGridListPageBase`): a derived page that leaves in response to a same-route navigation (a signed-out reader following a link that needs sign-in) calls the new protected `NavigateAway(uri, forceLoad, replace)`, after which the base neither reloads on a location change nor mirrors its state to the URL. Before, the base reloaded on that same location change and, on Blazor Server, its replace navigation landed after the redirect and cancelled it.
- **A sign-in link opened on the open sign-in-link page is read** (MMCA.Common.UI, `/auth/sign-in-link`): the page read its fragment on first render only, so on MAUI a second app link landing on the page already showing (the in-page "Email me a new link" flow) was ignored. It now reads the fragment of every location change to its own route and waits for Continue on the new link; a token Continue already posted is never offered or posted again.
- **The MAUI scanner no longer hides check-in outcomes or resubmits a code** (MMCA.Common.UI.Maui, `MauiBarcodeScannerService`): a loop that called `ScanAsync` again the moment its outcome rendered reopened the full-screen camera at once, so the operator never saw "Checked in", and a code left in view was submitted again about once a second. Use the new `ScanContinuouslyAsync` (below) for such a loop.

### Added

- **`IBarcodeScannerService.ScanContinuouslyAsync(onScanned, cancellationToken)`** (MMCA.Common.UI): scans code after code until the user or the token ends the session, awaiting `onScanned(payload, token)` for each and skipping the code just handled while it stays in view (5 seconds from its last sighting). The default interface implementation loops `ScanAsync`, so web and null scanners need no change. The MAUI implementation keeps one camera page open, pauses detection on each decode, shows the text `onScanned` returns over the camera view (announced to screen readers) until the next new code, and resumes after 1.5 seconds; cancel, back, the page disappearing and the token each end the session once and pop the page once. Scanner faults still end the session quietly; an exception thrown by `onScanned` ends it and is rethrown.

## [1.319.0] - 2026-11-25

### Fixed

- **External sign-in failures no longer answer 500** (MMCA.Common.API): a provider round trip that fails before the OAuth completion (the user cancels at the provider, the correlation cookie expires during a long wait, a forged or stale state) on the Google, GitHub, Apple or OIDC callback now redirects to `{OAuth:UIBaseUrl}/login?error=oauth_failed`, or to the allow-listed native callback with `?error=oauth_failed` when the challenge carried one, instead of an unhandled-exception problem response.
- **Role change on an unknown account with an unknown role** (MMCA.Common.API, `UsersAdminControllerBase`): with a permission registry registered, `PUT {userId}/roles` for an account that does not exist now returns the service's answer, which validates the requested role first (the app's invalid-role 400 for an unknown role, 404 for a valid one), instead of always 404 from the privilege-ceiling lookup.

### Changed

- **Dependencies:** AWSSDK.S3 4.1.2.1, AngleSharp 1.11.0.

## [1.318.0] - 2026-11-24

**Breaking (MMCA.Common.Testing.Architecture):** the package no longer depends on NetArchTest.eNhancedEdition (or Mono.Cecil). Its rules run on an own engine over System.Reflection.Metadata with the same verdicts, and the NetArchTest type leaves the public API: `ArchitectureAssert.NoViolations(NetArchTest.Rules.TestResult, string)` is replaced by `ArchitectureAssert.NoViolations(ArchitectureRuleResult, string)`. A consumer that only subclasses the `*TestsBase` classes (ADC, Store, Helpdesk) deletes `global using NetArchTest.Rules;` and its NetArchTest PackageReference, and changes nothing else. A consumer that wrote its own NetArchTest rules either keeps its own NetArchTest reference or moves them to the new entry point: `Types.InAssembly(a)` becomes `ArchitectureTypes.InAssembly(a)`, `.GetResult()` is dropped (the condition returns the `ArchitectureRuleResult` directly), and `FailingTypes` becomes `FailingTypeNames` (nested types spelled `Outer+Inner`). The engine covers `That`, `HaveName`, `HaveNameEndingWith`, `HaveAttribute`, `DoNotHaveDependencyOnAny`, `Should` / `ShouldNot` with `HaveDependencyOnAny` / `HaveDependencyOnAll`, and `GetTypeNames`.

**Breaking (MMCA.Common.Azure):** native push talks to Azure Notification Hubs through an own REST client instead of the Microsoft.Azure.NotificationHubs SDK (no release since February 2024). The HTTP traffic is the SDK's, request for request, including its retry policy. `AzureNotificationHubDeviceRegistrar` and `AzureNotificationHubNativePushSender` become internal and `INotificationHubClient` is no longer registered: a host that resolved or constructed either type directly calls `AddAzureNotificationHubsPush(configuration)` and resolves `IPushDeviceRegistrar` / `INativePushSender` instead. The `NativePush` configuration (`Enabled`, `ConnectionString`, `HubName`) is unchanged. A malformed connection string still fails on first use, now as a `FormatException`.

**Breaking (MMCA.Common.Aws, configuration):** `AddAwsDataProtection()` persists the DataProtection key ring to one S3 object instead of Systems Manager Parameter Store, and the Amazon.AspNetCore.DataProtection.SSM dependency is gone. The gate key `DataProtection:SsmParameterPrefix` is replaced by `DataProtection:S3ObjectUri` (`s3://bucket/path/keys.xml`); `DataProtection:KmsKeyId` now selects SSE-KMS for that object (without it the bucket's default encryption applies), and `DataProtection:ApplicationName` is unchanged. Writes are conditional (`If-None-Match` / `If-Match`), so concurrent replicas never lose a key. The identity needs `s3:GetObject` and `s3:PutObject` on the object and `s3:ListBucket` on the bucket (without it a missing object reads as 403 and the first start fails), plus `kms:GenerateDataKey` and `kms:Decrypt` when a key is set. With no `IAmazonS3` registered the default client uses the SDK default region and credential chain. Keys already in Parameter Store are not read: a deployment that used the old key moves to the new one by letting the ring regenerate (users sign in again once) or by copying the XML elements into the object before the switch. A host that still sets `DataProtection:SsmParameterPrefix` now fails startup, naming the new key.

Map and fix: UPGRADING.md, [Unreleased].

### Changed

- **Third-party dependencies replaced by framework code** (no behaviour change unless stated): Otp.NET (MMCA.Common.Infrastructure; an own RFC 6238 TOTP, identical codes and window; a stored secret that decodes to no key now verifies false instead of throwing), Microsoft.AspNetCore.WebUtilities (MMCA.Common.UI; an internal query-string codec), Microsoft.Extensions.Options.DataAnnotations (MMCA.Common.UI; `[OptionsValidator]` source-generated validators with the same pass and fail cases; the failure message now reads `ApiEndpoint: The ApiEndpoint field is required.`), and OpenTelemetry.Instrumentation.Runtime (MMCA.Common.Aspire; the built-in `System.Runtime` meter, same `dotnet.*` metric names).
- **MiniProfiler is wired** (MMCA.Common.ServiceHost): with `ApplicationSettings:UseMiniProfiler` true, `AddMmcaServiceHost` registers the profiler, the profiling decorators (outermost, after the sealed pipeline) and the middleware after tenant resolution. The default stays off. The `/profiler` results now answer only in Development (401 elsewhere); a host that wants them in another environment sets `MiniProfilerOptions.ResultsAuthorize` and `ResultsListAuthorize`.
- **Security pins dropped:** System.Security.Cryptography.Pkcs and Microsoft.OpenApi are no longer pinned or referenced directly. Microsoft.Data.SqlClient 7.1.2, Aspire.Hosting.SqlServer 17.0.0 and Microsoft.AspNetCore.OpenApi now require patched versions themselves, and the restore audit stays clean on both framework lines. The two net11.0 `NuGetAuditSuppress` entries for Pkcs are gone with the pin.
- **Build:** MinVer and Microsoft.EntityFrameworkCore.Tools are gone. Release packages still carry the tag as their version; every other build is `0.0.0-dev`, so no build needs git history.

## [1.317.0] - 2026-11-24

**Breaking (MMCA.Common.AI, startup behavior):** `Ai:RequireGuardrail` (default `true`) is now satisfied only by a prompt-injection defense: an `IChatGuardrail` or `IChatRequestRedactor` registration whose implementation type implements the new marker interface `IPromptInjectionGuardrail` (`MMCA.Common.AI.Guardrails`). `ContentPolicyGuardrail` implements it; `PiiRedactionGuardrail` does not, because it strips contact details and lets injected instructions through. An enabled host whose only guardrail is `AddPiiRedactionGuardrail()` (or any unmarked guardrail or redactor) now throws `InvalidOperationException` from `AddMmcaChatClient`. Fix, one of: call `services.AddContentPolicyGuardrail(configuration)` before `AddMmcaChatClient` (keep `AddPiiRedactionGuardrail()` beside it if the host wants both); or implement `IPromptInjectionGuardrail` on the host's own injection defense and register it by implementation type, instance, or a factory typed as the implementation (a keyed registration, or a factory typed only as the interface, is not recognized); or set `Ai:RequireGuardrail` to `false` deliberately.

**Breaking (MMCA.Common.AI.Testing):** `GoldenReplayCase` gains a required fourth positional parameter, `PromptContractHash`: the `PromptContract.Hash` the case's recording was made against. `GoldenReplayTestsBase` gains the abstract `CurrentContract` (the `PromptContract` the code under test sends) and the fact `EveryGoldenCase_WasRecordedAgainstTheCurrentContract`, which fails, naming every case, when a case's recorded hash is not `CurrentContract.Hash`, and asks for a re-recording. Fix: in each subclass add `protected override PromptContract CurrentContract => <the contract the service sends>;`, and pass the hash as the fourth argument of every case, as a string literal (`new("id", "what it pins", "Evaluation/Golden/case.json", "5c7c...")`). The value is the one `PromptContractPinTestsBase`'s pin file already records for `<Name>@<Version>`. Do not pass `CurrentContract.Hash` itself: a computed hash always matches and the gate passes vacuously. If the gate fails after upgrading, the recordings predate the current prompt: re-record them, then update the literal.

Map and fix: UPGRADING.md, [Unreleased].

### Added

- **`IPromptInjectionGuardrail`** (MMCA.Common.AI, `MMCA.Common.AI.Guardrails`): the marker `Ai:RequireGuardrail` checks for (see Breaking). `ContentPolicyGuardrail` implements it.
- **Golden recordings pinned to the prompt contract** (MMCA.Common.AI.Testing): `GoldenReplayCase.PromptContractHash`, `GoldenReplayTestsBase.CurrentContract` and the fact `EveryGoldenCase_WasRecordedAgainstTheCurrentContract` (see Breaking). The empty-corpus refusal now runs in both facts.
- **Navigation fitness bases** (MMCA.Common.Testing.UI, `MMCA.Common.Testing.UI.Navigation`), lifted from MMCA.ADC so every app runs one implementation. `NavigationContractTestsBase` is the Route Contract drift gate: the `## Route Contract` table (`| Route | Page | Access |`) of the document named by `DocEnvironmentVariable`, else `../Website/docs-src/guides/<DocFileName>`, must match the `@page` routes under `SourceRoot` and the access guard each declares; a missing document fails. The subclass supplies `RepoRoot`, `DocFileName`, `DocEnvironmentVariable`, `MinimumRoutes` and `RoleNamesType`; `PageRoles` (default: every constant on `RoleNamesType`) narrows the role words, and `PermissionConstantsType` (default `null`, off) enables the `[HasPagePermission(X.Y)]` form as `Permission: <value>`. `DiscoverPageRoutes()` returns the pages as `NavigationPage` records. `NavItemGuardContractTestsBase` fails any `IUIModule.NavItems` entry looser than the guard of the page it opens, over the pages of the subclass's `NavigationContract` plus the framework's routable components with their `AddUIShared` policies; a module loads by reflection when its assembly sits next to the tests, else from source, resolving `RoleNamesType` constants. Adoption is a subclass each, in a test project that references MMCA.Common.Testing.UI.

### Changed

- **Dependencies:** Anthropic 13.13.0 (MMCA.Common.AI.Anthropic) and RabbitMQ.Client 7.3.0 (MMCA.Common.Infrastructure). A consumer that pins either package moves the pin and regenerates its lock files.
- **`ContentPolicySettings.BlockedResponsePatterns` documents why it ships empty** (MMCA.Common.AI): response patterns are domain-specific, so the framework ships the mechanism and each host supplies its patterns or its own response `IChatGuardrail`. No behavior change.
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

Map and fix: UPGRADING.md, [Unreleased].

### Added

- **Broker contract for adapter transports** (MMCA.Common.Infrastructure, `MMCA.Common.Infrastructure.Messaging.Broker`): `IBrokerConsumerBuilder`, `BrokerTopology`, `BrokerSubscription`, `BrokerConsumerKind`, `BrokerNaming`, `BrokerHeaders`, `IBrokerPublisher`, `IBrokerReceivePipeline`, `IncomingBrokerMessage`, `OutgoingBrokerMessage` and `BrokerDisposition` (`Completed`, `Redeliver`, `DeadLetter`). A transport moves bytes and applies the disposition the framework pipeline returns.
- **Broker tracing** (MMCA.Common.Infrastructure, MMCA.Common.Aspire): publish and consume spans on the `MMCA.Common.Messaging` activity source, with W3C `traceparent` and `tracestate` in the message headers, so a trace crosses the broker and an unsampled request stays unsampled. `AddServiceDefaults()` subscribes the source.
- **`IOutboxAdministration.RepublishProcessedAsync`** (MMCA.Common.Application, MMCA.Common.Infrastructure): publish the integration events processed inside a window again, for a broker-side loss or a transport cutover (see Breaking).
- **`ArchitectureRules.NoPackageVersionWithPrefix`** (MMCA.Common.Testing.Architecture): fails when `Directory.Packages.props` declares a `PackageVersion` whose id starts with a banned prefix.
- **CI:** non-required `azure-integration` (Service Bus emulator) and `rabbitmq-integration` (RabbitMQ container) Testcontainers tiers, each running the shared transport conformance scenarios, beside the existing PostgreSQL and LocalStack tiers.

### Changed

- **The startup configuration summary** (MMCA.Common.Infrastructure) logs `ProvisionTopology` instead of `EnableDelayedRedelivery`, and the RabbitMQ delayed-message plugin warning is gone.
- **Compile-time transport boundary for the framework's own core layers** (`Source/Build/MMCA.Common.LayerEnforcement.targets`): MMCA.Common.Shared, Domain and Application may not reference a broker client, MassTransit, `Grpc.*` or `Google.Protobuf`, the reference-level mirror of the runtime transport rule.
- **`.github/dependabot.yml`** no longer ignores `MassTransit*` majors.

### Fixed

- **Outbox and internal-command processing honor the request's sampling decision** (MMCA.Common.Infrastructure): the processors rebuild the parent span from the stored `TraceFlags` instead of treating every row as sampled (see Breaking for the schema change).

## [1.315.0] - 2026-11-22

**Breaking (net11.0 consumers, EF Core and Npgsql):** on net11.0 the packages now depend on Entity Framework Core 11.0.0 and on Npgsql and Npgsql.EntityFrameworkCore.PostgreSQL 11.0.0; net10.0 stays on EF Core 10.0.15 and Npgsql 10.0.4. A consumer that builds for net11.0 and pins the EF Core packages itself must set its own EF Core version to 11.0.0 for net11.0 in the same upgrade, or restore fails with NU1605 (package downgrade). The fix is in [UPGRADING.md](UPGRADING.md#13150---2026-11-22).

### Added

- **`McpHiddenText`** (MMCA.Common.Mcp): the hidden-text check the endpoint runs over every description at startup (R023), now public so a tool can apply it to the text it returns. `Find` reports each Unicode format character (category Cf), tag character (U+E0000 to U+E007F) and HTML comment opener; `Strip` removes every format and tag character from third-party text (a profile, an abstract) and keeps the visible text verbatim. The startup inspection now calls `Find`, so the two cannot drift.

### Changed

- **Entity Framework Core 11 on the .NET 11 line** (MMCA.Common.Infrastructure, MMCA.Common.Aspire): `MmcaEfCoreVersion` is 11.0.0 for net11.0 (EF Core 11 ships net11.0 assets only), now that Npgsql.EntityFrameworkCore.PostgreSQL 11.0.0 is stable. Npgsql and its EF Core provider read a new `MmcaNpgsqlVersion` property (10.0.4 on net10.0, 11.0.0 on net11.0), so the readiness-check driver and the provider stay on one build. `Microsoft.Data.Sqlite` follows the EF Core line as before. `ApplicationDbContext` logs `RelationalEventId.MigrationsNotFound` instead of throwing, so a source whose migrations assembly holds no migrations still migrates on net11.0 as it does on net10.0 (EF Core 11 raises that event as an error by default). See Breaking.
- **Dependencies:** the dotnet/extensions train (`Microsoft.Extensions.AI`, `AI.OpenAI`, `Caching.Hybrid`, `Http.Resilience`, `ServiceDiscovery`, `TimeProvider.Testing`) 10.11.1 on net10.0 and 11.0.1 on net11.0; `Microsoft.OpenApi` 2.13.1 on net10.0; Anthropic 13.12.0; AWSSDK.Core 4.1.1.2, AWSSDK.RDS 4.1.1.1, AWSSDK.DynamoDBv2 4.1.0.3; Azure.Storage.Blobs 12.30.2; QRCoder 1.9.0; build-time analyzers Meziantou.Analyzer 3.0.342 and SonarAnalyzer.CSharp 10.37.0.15768. `Microsoft.Testing.Platform` stays at 2.5.2 (deprecated as legacy, no advisory) until xunit.v3 resolves 2.5.3.

## [1.314.0] - 2026-11-22

**Breaking (MMCA.Common.Application, MMCA.Common.Infrastructure, two-factor):** calling `AddTwoFactorAuthentication` now arms the sign-in second-factor challenge by itself. The container builds `AuthenticationValidators` through a new constructor that carries the registered `ITwoFactorAuthenticator`, and `AuthenticationServiceBase` uses it whenever its own `twoFactor` constructor argument is null; an explicit argument still wins. Before, the call changed nothing about sign-in until the app's `AuthenticationService` passed the authenticator to its base constructor. A host that calls `AddTwoFactorAuthentication` registers its `ITwoFactorStore` (the authenticator cannot be built without one, so sign-in fails to resolve otherwise), and a host that wants the enrollment endpoints without a challenge at sign-in overrides `ChallengeSecondFactorAsync`. The app's `AuthenticationService` constructor does not change. ADC, Store and Helpdesk do not call `AddTwoFactorAuthentication` today, so nothing changes for them until they adopt it.

**Breaking (MMCA.Common.Application, MMCA.Common.API, registration):** with `Authentication:EmailConfirmation:RequireConfirmedEmail` set and a `User` that implements `IEmailConfirmableUser`, registration creates the account and opens no session: `RegisterAsync` returns a success carrying `RegistrationOutcome.ConfirmationPending` (no token pair, no refresh session), and the base register action answers 202 with `RegistrationPendingResponse` (the address as typed) instead of 201 with tokens. The rule is the sign-in gate itself (`CheckEmailConfirmed`), so registration opens no session exactly when sign-in would refuse the new account. A consumer that overrides the register action returns the new `AuthControllerBase.RegistrationResult(result, request.Email)` in place of writing the 201 itself, and adds the 202 to its own response annotations (the base action adds none, so a consumer that does not adopt keeps its OpenAPI document unchanged). With the setting off, or a user type without confirmation, registration is unchanged. Both ADC and Store run with the setting off.

### Added

- **A role that requires a second factor** (MMCA.Common.API, MMCA.Common.Shared): `Authorization:MultiFactor:RequiredForRoles` lists roles whose accounts need a second factor. When a bearer token is validated for an account in a listed role and the token carries no `mfa` claim, the framework withholds that role and the permission claims that come with it for the request, and records what it withheld in marker claims (`AuthClaimTypes.MultiFactorWithheldRole`, `MultiFactorWithheldPermission`; `GetMultiFactorWithheldRoles()` and `HasMultiFactorWithheldRole()` read them). Every check that asks for a role or a permission therefore sees an account without the listed role: `[HasPermission]`, `OwnerOrAdminFilter`'s bypass role, the current-user service, the output-cache bypass and app code alike. A `[HasPermission]` check that the withheld role would have passed answers a 403 problem document carrying `Authorization.MultiFactorRequired`; plain `[Authorize]` endpoints stay reachable, so the account can still use its own data, its profile and the two-factor endpoints. Machine clients and service tokens are exempt, a gRPC request keeps the default refusal, the token itself is unchanged, and each service applies the rule with its own configuration. Work the request schedules in the background carries the same withheld principal; work scheduled by a session that carried the factor is unchanged. With the list empty, which is the default, nothing changes. A host enrolls its existing privileged accounts before it sets the list.
- **A listed role is granted only to an enrolled account** (MMCA.Common.API): with the list set and an `ITwoFactorStore` registered, `UsersAdminControllerBase` refuses to assign a listed role to an account that has not turned on two-factor authentication, with 409 `UserAdministration.SecondFactorNotEnrolled`. With the list empty, or no store registered, role assignment is unchanged.
- **`TwoFactorControllerBase<TBegin, TConfirm, TDisable, TRegenerate>`** (MMCA.Common.API): the HTTP surface for the existing two-factor handler bases: status, begin enrollment, confirm, regenerate recovery codes and disable, every action plain `[Authorize]` and refused for machine clients. Beginning and confirming an enrollment require a recent sign-in (`Authentication.TwoFactorRecentSignInRequired`), a response that carries the shared key or recovery codes is never cached, and confirming an enrollment or turning the factor off ends the account's other sessions.
- **`AddTwoFactorUI()`** (MMCA.Common.UI): an opt-in account page at `/profile/two-factor` (enroll with a QR code or the text key, confirm with a code, see the recovery codes once, regenerate them, turn the factor off), its navigation item, and a redirect to that page when an API call is refused because a second factor is required. After enrolling, the page signs the user out so the next sign-in carries the factor. A host that does not call it has no page, no navigation item and no redirect. An account that signs in only through an external provider or a sign-in link sets a password or registers a passkey before enrolling, because those two sign-in paths refuse an enrolled account.
- **A code step on the shared sign-in page** (MMCA.Common.UI): when the server answers that a second factor is required, the page asks for the authenticator or recovery code and signs in with it. It appears only for an account that enrolled.
- **Registration that ends in "check your mail"** (MMCA.Common.UI): the shared Register page shows a confirmation-pending state with a resend action when registration opened no session (see Breaking), and `AuthUIService` reports that result without touching token storage.
- **`EmailConfirmationResendPrompt`** (MMCA.Common.UI): a reusable resend action for the confirmation mail, shown on the shared sign-in page when sign-in is refused because the address is not confirmed, and on the Register page's pending state. The resend endpoint keeps its existing limits.
- **`SendSignInLinkHandlerBase.OnNoAccountAsync(Email, CancellationToken)`** (MMCA.Common.Application): an extension point for a sign-in link request whose address has no account, so an app whose invitations create the account on first use can send a fresh invitation. The handler's answer is the same success whatever the override does.
- **Shared types** (MMCA.Common.Shared): `AuthErrorCodes.MultiFactorRequired`, `TwoFactorRequired`, `TwoFactorInvalid` and `EmailNotConfirmed`; `TwoFactorStatusResponse`; `RegistrationPendingResponse` and `RegistrationOutcome`.

### Changed

- **`AddAuthorizationPolicies` wraps the registered authorization result handler** (MMCA.Common.API) so the second-factor refusal carries its coded body; every other result is passed to the original handler unchanged. A host that registers its own `IAuthorizationMiddlewareResultHandler` after the call replaces the wrapper and gets a plain 403 for that refusal.
- **The same-origin proxy turns a token-issuing response into session cookies only on 200 or 201** (MMCA.Common.UI.Web): any other success on such a path (a registration that awaits confirmation answers 202) is copied through unchanged, writes no cookie, keeps a view-as overlay and is marked `no-store`.
- **The `Authorization.MultiFactorRequired` message** (MMCA.Common.API) now tells the user to set up two-factor authentication or sign in again with a code.
- **`E2ETestBase.RegisterNewUserAsync` handles the confirmation-pending page** (MMCA.Common.Testing.E2E): when registration ends in "check your mail", the helper reads the confirmation mail through `MailDevInbox`, follows its link, signs in and returns a signed-in page as before, so a consumer's browser suite keeps working with `RequireConfirmedEmail` on. Without a mail catcher it fails with a message that says so. The signed-in path is unchanged.
- **`ci.yml` installs the Aspire CLI from the versioned release archive** and checks it against a pinned SHA-512 before extracting it.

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

### Added

- **`ServiceTokenDefaults.ServiceCallerPolicy`** and **`ClaimsPrincipal.IsServiceCaller()`** (MMCA.Common.Grpc): an authorization policy (`ServiceCaller`) that admits only a service token carrying the `svc` claim, registered by `AddServiceTokenAuthentication` beside `InternalCallerPolicy`, which still admits a user or a service. An internal edge that only another service calls takes the new policy; an edge that takes both uses `IsServiceCaller()` to let a service through and compare a user caller with the subject it asked for.
- **Privilege ceiling on user administration** (MMCA.Common.API, MMCA.Common.Application): see Breaking. `IUserAdministrationService<TUserDto>.GetRoleAsync` returns an account's current role, and the controller logs one Information line naming the action, the target and the acting administrator after a successful role change, lock or unlock.
- **`PublicEndpointOutputCachePolicy(TimeSpan, string[] bypassRoles, string[] bypassPermissions, string[] tags)`** (MMCA.Common.API): a caller holding any of the bypass permissions, by claim, by role or by stored grant, is neither served from nor stored into the shared cache. The existing constructors keep their behavior.
- **Sign-in outcome signal** (MMCA.Common.Application, MMCA.Common.Infrastructure, MMCA.Common.Aspire): a counter `mmca.auth.signin` on the meter `MMCA.Common.Auth`, one increment per password sign-in with the single tag `outcome` (`success`, `invalid_credentials`, `locked_out`, `second_factor_required`, `second_factor_failed`, `email_not_confirmed`, `rejected`), exported by the service defaults. A failed outcome logs one Warning through the service's `Logger` with the outcome and a truncated hash of the address, never the address; `LoginProtectionService` logs each recorded failed attempt at Information.
- **`IPasswordHasher.BurnVerificationCost(string)`** (MMCA.Common.Application): a default interface member the sign-in path calls for an address with no password credential. The shipped `PasswordHasher` burns at the highest work factor a stored record can carry, so that answer costs the same as verifying a legacy-format record. A custom hasher that still verifies records at an older, higher work factor overrides it.
- **`IRedisConfigurationOptionsConfigurator`** and **`AddRedisConfigurationOptionsConfigurator`** (MMCA.Common.Infrastructure): one extension point that adjusts the StackExchange.Redis `ConfigurationOptions` of every Redis connection the framework opens (the distributed cache, the Redis client, the output cache, the SignalR backplane and the Redis health check). With none registered every connection is built from its connection string exactly as before.
- **`AddAzureRedisEntraAuthentication(IConfiguration)`** (MMCA.Common.Azure): Microsoft Entra token sign-in for Azure Cache for Redis and Azure Managed Redis through `Microsoft.Azure.StackExchangeRedis` 3.3.1, so a cache can run with access keys off. Gated on `AzureRedis:EntraAuthentication:Enabled`, with an optional `AzureRedis:EntraAuthentication:ManagedIdentityClientId`; it refuses a connection string that carries a password or turns TLS off, and a host that sets the gate without the call fails at startup naming it.
- **Azure Service Bus sign-in with a managed identity** (MMCA.Common.Azure): `MessageBus:AzureServiceBus:FullyQualifiedNamespace` (with an optional `MessageBus:AzureServiceBus:ManagedIdentityClientId`) makes the transport sign in with a token credential instead of a SAS connection string, so a namespace can run with local authentication off. The namespace wins when both it and `MessageBus:ConnectionString` are set.
- **`EntityControllerBase.ExportIncludeChildren` and `ExportIncludeFKs`** (MMCA.Common.API): two protected virtual switches, both false by default, that make a controller's CSV export load child collections and foreign keys, so a DTO value computed from a loaded navigation (a child count, a parent's name) is exported instead of 0 or empty. A child collection still produces no CSV column.
- **`ITwoFactorSecretProtector`** (MMCA.Common.Application) and its Data Protection implementation (MMCA.Common.Infrastructure), registered by `AddTwoFactorAuthentication` (see Breaking).

### Changed

- **The antiforgery cookie follows the request scheme** (MMCA.Common.UI.Web): `AddCommonBlazorWebHost` sets the cookie's secure policy to `SameAsRequest`, so behind a TLS-terminating ingress, where `UseCommonUiForwardedHeaders` applies the forwarded https scheme first, the cookie carries `Secure`. The framework default never set the flag.
- **No `Server` response header** (MMCA.Common.Aspire): `AddServiceDefaults` turns the Kestrel header off for every host.
- **The gateway removes its limiter headers from proxied requests** (MMCA.Common.Gateway): `AddMmcaGateway` strips the configured trusted-caller and synthetic-traffic headers after the limiter has read them, so no downstream service receives them.
- **Azure Service Bus configuration is checked when the bus is registered** (MMCA.Common.Azure): with neither a namespace nor a connection string, `AddBrokerMessaging` fails naming both options; the failure used to surface later, at bus start.
- **A startup Warning names a missing channel join authorizer** (MMCA.Common.Infrastructure): `AddPushNotifications` logs once when no `IChannelJoinAuthorizer` is registered. Join behavior is unchanged.
- **A startup Warning names a key ring with no at-rest key** (MMCA.Common.Azure.Startup, MMCA.Common.Gcp): `AddAzureDataProtection` and `AddGoogleCloudDataProtection` log once outside Development when the persisted key ring is not encrypted at rest (`DataProtection:KeyVaultKeyUri`, `DataProtection:GcpKmsKeyName`).
- **The release workflow packs in read-only jobs** (`release.yml`): restore, build, audit, tests, pack and the SBOM gate run in jobs holding `contents: read` only (`pack`, `pack-maui`); the `release` environment jobs that hold the registry identity (`publish`, `publish-maui`) download the packed files, attest them and push, and neither registry receives a package until both pack jobs pass. The MMCA.Common.UI.Maui path restores in locked mode and runs the shared vulnerability audit.
- **`SECURITY.md`** names the current Key Vault configuration call, `AddAzureKeyVaultConfiguration()` in MMCA.Common.Azure.Startup.

### Fixed

- **The audit trail redacts an owned value object under a `[Pii]` navigation** (MMCA.Common.Infrastructure): when the owner marks the navigation itself (an `[Pii] Address` on a customer), every column of the owned entry records the redaction token on both sides of a change, whether or not the owned type marks its own members. Only owned types that marked their own members were redacted before.
- **The audit trail never records two-factor secret material** (MMCA.Common.Infrastructure): `ITwoFactorUserState.TwoFactorSecret` and `TwoFactorRecoveryCodeHashes` are treated like the password hash and salt and always record the redaction token. `IsTwoFactorEnabled` stays readable, so the trail still shows a second factor being turned on or off.
- **A recovery code is spent once** (MMCA.Common.Infrastructure): the match and the spend run under the per-account two-factor lock against state re-read inside it, the lock the time-based code path already took.
- **A failure message is logged on one line** (MMCA.Common.API): `EntityControllerBase.HandleFailure` removes carriage returns and line feeds from the message it logs.
- **A deep-linked list page's pager matches the rows on screen** (MMCA.Common.UI): on a restored deep link such as `?p=1&ps=5` the first load puts the pager on the restored page before it returns that page's rows, so the label no longer reads the first page's range over them for a moment, and the restore no longer reloads the same page.
- **A paging choice made during a deep link's restore wins** (MMCA.Common.UI): asking for the first page while the restore is still pending lands on the first page, and the URL agrees; the restore used to override it.
- **Every request that carries the session's bearer gets the API 401 handling** (MMCA.Common.UI): one renewal, and a refused renewal ends the session, now also for the preference reader and writer, the account calls of `AuthUIService` and the notification hub's direct handshake on a server-rendered or MAUI host; the notification inbox read replay no longer forces a second token refresh after the handler renewed. A handshake a browser refuses is not covered, because the browser hides its status.
- **Confirm email and Reset password read a new link in a changed query string** (MMCA.Common.UI): a link that differs only in its query string, opened in a tab already on `/confirm-email` or `/reset-password`, replaces the stale values, is redeemed (or prefilled) once, and its email and token are removed from the address bar, as a changed fragment already was.

## [1.312.0] - 2026-11-21

### Added

- **`CrossServiceCacheKeys`** (MMCA.Common.Application) and **`CacheKeyPrefixOptions.CrossServiceKeyPrefix`** (MMCA.Common.Infrastructure, `Cache:CrossServiceKeyPrefix`): a cache key that starts with `CrossServiceCacheKeys.Prefix` (`xsvc:`) is a record one service writes and another reads. The two-level cache qualifies it with a namespace every service of one deployment shares instead of the host's own: `Cache:CrossServiceKeyPrefix` when set (set the same value on every service), otherwise the token audience `Jwt:Audience`, otherwise the host's own namespace. Such a key carries no generation token, so a prefix invalidation in one service never hides it from the others. Every other key keeps the host's namespace (see Fixed).
- **`ISessionAwareTokenStorage.RenewRejectedAccessTokenAsync(string)`** (MMCA.Common.UI): a default interface member (it changes nothing, so a storage written against 1.311.0 keeps compiling and behaving as before) that `AuthDelegatingHandler` calls when the API answers 401 to a bearer the storage holds. `WasmTokenStorageService`, `SecureStoreTokenStorageService` and `ServerTokenStorageService` (MMCA.Common.UI.Web) implement it (see Fixed).
- **`ListPageShell<TItem>.SearchAriaLabel`** (MMCA.Common.UI): an optional accessible name for the search field; it defaults to the placeholder text (see Fixed).

### Fixed

- **A locked or deleted user is refused by every service, not only Identity** (MMCA.Common.Application, MMCA.Common.Infrastructure; BR-133): the soft-deleted-user marker key is now `xsvc:user:deleted:{id}`, a cross-service key. Each Store and ADC service sets its own `Application:Namespace` and `Cache:KeyPrefix`, so Identity wrote `store-identity:hc:user:deleted:{id}` while Sales read `store-sales:hc:user:deleted:{id}` and kept answering 200 to the locked user's old token. With every service of a deployment configured with the same `Jwt:Audience` (as Store and ADC are), the marker now lands where all of them read it, and an unlock clears it for all of them. A marker written before the upgrade is no longer addressed; it covered at most one access-token lifetime.
- **An ended view-as grant is refused by every service, not only the grant-store host** (MMCA.Common.API; ADR-137): the "grant ended" marker key is now `xsvc:viewas:ended:{grant}`, a cross-service key. The end endpoint wrote it under the store host's own cache namespace, so a service with a different `Application:Namespace` or `Cache:KeyPrefix` (each Store service) never read it and kept serving the ended view-as token until it expired.
- **An API 401 ends a session whose refresh is refused** (MMCA.Common.UI, MMCA.Common.UI.Web): a session ended only when a refresh was refused, and a 401 never caused one, so after a lock the web and MAUI apps stayed signed in behind "You are not signed in, or your session has expired" with no redirect. `AuthDelegatingHandler` now reports a 401 to a request that carried a bearer to the storage that holds it, which drops the token and makes ONE refresh through its single-flight: a refused refresh clears the stored tokens and raises `SessionEnded`, so a protected page lands on `/login`; an acquired token serves the next call. The 401 response itself is passed through unchanged and never replayed, a token produced by such a refresh is never refreshed again on its own 401 (no loop), and the token refresh POST (`SkipBearer`) and anonymous requests are left alone. `AuthenticatedServiceBase` records which storage attached a bearer, because in a browser host the handler's own scope holds a different storage instance than the component.
- **Confirm email and Reset password read a new link opened on the page** (MMCA.Common.UI): both pages read the URL fragment on the first render only and filled only empty fields, so a new link opened in a tab already on `/confirm-email` or `/reset-password` (after "link expired, send me a new one") was ignored: the old token stayed in the form, nothing was redeemed and the new single-use token stayed in the address bar. A location change that carries a fragment is now taken (which scrubs it), its values replace the stale ones (a value it does not carry is cleared), and it is redeemed (confirm email) or prefilled (reset password) once, as in a fresh tab. The first render keeps its fill-empty-only rule. `ResetPassword` now implements `IAsyncDisposable` to drop its location handler (its new logic lives in a `ResetPassword.razor.cs` code-behind; `ConfirmEmail.MergeLinkFragment` is the one fragment reader both pages share).
- **A deep-linked list page never shows first-page rows under the restored pager** (MMCA.Common.UI): a cold deep link such as `/products?p=1&ps=5` ran the grid's first load with its page reset to 0 while the restore waited behind two JS interop round trips, so under Slow 4G the pager read "6-10 of 36" over page-1 rows and the URL dropped `p` for 0.6 to 2.3 s. While a page restored from the URL or saved state is not yet on the grid and the grid still reports page 0, `DataGridListPageBase<TDto>` now fetches and saves the restored page (the prerender-persisted shortcut included); once the first-render restore has run, every load takes the grid's own page.
- **A page past the end of a list shows the last page** (MMCA.Common.UI): a hand-typed or stale `?p=` beyond the last page (or rows deleted since the link was made) came back with no rows but a non-zero total, so the grid showed nothing, a pager like "1-2 of 2" and no empty-state text. `DataGridListPageBase<TDto>` now refetches the last page when a page past it comes back empty with `TotalItems > 0`, moves the pager there and saves that page to the URL. An empty list still answers its single empty first page.
- **The list search field has an accessible name** (MMCA.Common.UI; WCAG 4.1.2): `ListPageShell`'s search input carries an `aria-label`, the new `SearchAriaLabel` parameter when set and otherwise the placeholder text (`SearchPlaceholder`, or the shared `List.Search.Placeholder`), so every consumer list is named with no change.

- **The Language control takes keyboard focus in the browser** (MMCA.Common.UI; WCAG 2.1.1): the `app.css` rule that gives `CultureSwitcher`'s activator wrapper a box is now `.mud-menu.culture-switcher > div.mud-menu-activator` (specificity 0,3,1). The 1.311.0 selector `.culture-switcher > .mud-menu-activator` (0,2,0) lost to MudBlazor's own `.mud-menu>div.mud-menu-activator{display:contents}` (0,2,1), so the wrapper stayed `display: contents`, `focus()` was a no-op and forward Tab still skipped the control in the app bar and the phone top row. A Playwright check in the gallery tier (`CultureSwitcherKeyboardE2ETests`) now reads the computed display, real focus by Tab and Enter opening the menu on every engine.
- **Auth email fields accept an internationalized local part** (MMCA.Common.UI): the email field on Login, Register, Forgot password, Reset password, Confirm email (resend) and the sign-in link page is a text input with `inputmode="email"` (the email keyboard), `autocapitalize="none"` and `spellcheck="false"`, keeping its `autocomplete`, instead of `type="email"`, whose browser check refused a non-ASCII local part before the form submitted (web Chrome and the MAUI WebView). The DataAnnotations and server-side validation are unchanged and already accept such an address.

## [1.311.0] - 2026-11-20

### Added

- **`DataGridListPageBase<TDto>.MobileListRef`** (MMCA.Common.UI): a protected virtual property, default `null`, that a page rendering a `MobileInfiniteScrollList<TDto>` on a phone overrides to expose it, as `GridRef` exposes the grid. The base uses it to reload the card list after a same-route navigation (see Fixed).

### Fixed

- **Mail reaches an address with a non-ASCII local part** (MMCA.Common.Infrastructure): `SmtpEmailSender` sends with `SmtpDeliveryFormat.International` (SMTPUTF8), so confirmation, reset, sign-in link and invite mail to such an address no longer throws "only configured for E-mail addresses with ASCII local-parts". ASCII addresses are sent as before. The relay must offer SMTPUTF8 for a Unicode address.
- **Stored feature-flag overrides no longer flap between services that share one Redis** (MMCA.Common.Infrastructure; ADR-031): the override snapshot key now carries the owning service (the host's `IHostEnvironment.ApplicationName`, or the entry assembly name without one) as well as `FeatureFlags:DataSourceName`, so two services that keep the default `Default` source no longer share one snapshot, where the last loader won and either service's invalidation dropped the other's. The invalidation prefix follows the key. Existing snapshot entries are simply no longer addressed and expire.
- **A transport-level gRPC failure is a retryable server fault, not a 400** (MMCA.Common.Grpc): `RpcException.ToResult()` and `ToResult<T>()` turn a fault that carries no structured trailers (`Unavailable`, `DeadlineExceeded` and any other transport status) into `ErrorType.Unexpected` (HTTP 500 at the edge, the top rank in `ErrorTypeSeverity`) instead of `ErrorType.Failure` (400), keeping the `Grpc.{StatusCode}` code and the source. A peer outage no longer reaches clients as a definitive "not available".
- **List-page column filters: one rule for the fetch and the URL** (MMCA.Common.UI): a filter row with no operator yet (the second row a user adds on a filtered column) is ignored by both the fetch and the saved `c:` state, and of the complete rows on a column the newest wins in both. Before, the fetch took the incomplete row (no filter) while the URL kept the first.
- **A column filter restored from the URL reaches the first fetch however long `OnBeforeFetchAsync` takes** (MMCA.Common.UI): the grid's state is a copy taken when its load starts, so when the first-render setup put the restored filter on the grid while the load awaited a slow lookup, the load sent no filter and dropped `c:` from the URL (WASM). The load now remembers that a restore was pending when it started.
- **A same-route navigation reloads the active layout** (MMCA.Common.UI): back/forward, or a link to the list page the reader is on with other filters, now reloads the phone card list (through `MobileListRef` and `ReloadActiveLayoutAsync`, or `OnMobileDataRequestedAsync` for a page without one) instead of only the grid, so the phone no longer keeps the cards of the old filters.
- **List-page search is forgotten on sign-in** (MMCA.Common.UI): a successful login, register, passkey or OAuth sign-in clears `ListPageStateService` (memory and `sessionStorage`) before it announces the new account, as every sign-out already did. A session revoked from another device while a WASM tab was closed ends without `SessionEnded`, and a different account can sign in over a tab that still looks signed in, so the sign-in itself drops the previous account's search. It does so on every sign-in, the same account's included; a token refresh keeps the state.
- **The Language control is reachable by keyboard** (MMCA.Common.UI; WCAG 2.1.1): `CultureSwitcher`'s focusable control is MudMenu's own activator wrapper (`role="button"`, `tabindex="0"`, Enter and Space open the menu), which MudBlazor renders `display: contents` and so takes no focus. The menu root now carries `culture-switcher`, and `app.css` gives that wrapper a box sized like the app-bar icon buttons, so forward Tab reaches it on desktop and phone and the existing `.mud-menu-activator` focus rings draw around it. The name stays the text inside it ("Language" / "Idioma"); `CultureSwitcher.razor.css` is removed.

## [1.310.0] - 2026-11-19

### Added

- **Startup tripwire checks for the AWS RDS and Google Cloud SQL IAM gates** (MMCA.Common.Aspire, MMCA.Common.Aws, MMCA.Common.Gcp; ADR-134): `HostIntegrationNames.AwsRdsIamAuthentication` and `HostIntegrationNames.GoogleCloudSqlIamAuthentication`, the receipts `services.AddAwsRdsIamAuthentication(configuration)` and `services.AddCloudSqlIamAuthentication(configuration)` now leave once past their gate, and two boolean-gate checks beside the Azure PostgreSQL Entra one. A host with `Rds:IamAuthentication:Enabled` or `CloudSql:IamAuthentication:Enabled` true and no matching adapter call now fails at startup naming the call, instead of logging in with whatever password its connection string carries; a value that is neither blank nor a boolean fails too, as the Entra gate already did. A host that makes the call, or leaves the gate false or blank, changes nothing.
- **`/client-config` forwards Common.UI's own settings sections** (MMCA.Common.UI.Web): `MapClientConfigEndpoint` now writes the server head's `Layout`, `Registration`, `SignIn` and `Legal` configuration into the document (`layout`, `registration`, `signIn`, `legal`), beside `api` and `modules`, so a brand, footer, legal link or sign-in option set where production values are set (an environment variable, Key Vault, `appsettings.Production.json` on the UI container) renders the same after hydration as in the prerender, with no hand-synced copy in the WebAssembly bundle. Only the properties the matching settings class declares are written (a server-only or secret key under the same section name, and computed members such as `LegalSettings.HasFooterLinks`, never are), and only the keys the server sets; a section the server does not configure is left out, so the client's defaults hold. A head that still adds one of these sections through its `ClientConfig` callback keeps working unchanged: its own section replaces the forwarded one, and no reserved-name error is raised. The client half is unchanged: `MmcaClientConfigBootstrap` already loads the whole document into configuration.
- **MAUI WebView host rules in Common.UI's `app.css`** (MMCA.Common.UI): `.status-bar-safe-area`, the status-bar spacer a MAUI head's `index.html` places before `#app`, sized `max(env(safe-area-inset-top, 0px), var(--mmca-status-bar-fallback, 0px))` from the fallback `theme-prepaint.js` already sets, painted in `--mmca-sidebar-bg-dark` and stacked at `calc(var(--mud-zindex-drawer, 1100) - 1)` so the scrolling chrome slides under it while every MudBlazor overlay stays above; and `.host-loading-spinner` with its `host-loading-spin` keyframes on `var(--mmca-primary)`. A head that keeps its own copy of these rules still works (its sheet loads later and wins); a head can now delete it. Both classes match only MAUI host markup, so the web heads are untouched.
- **`PageExtensions.DismissSnackbarsAsync(this IPage page, string? text = null)`** (MMCA.Common.Testing.E2E): closes the MudBlazor snackbars on screen (only those whose text contains `text`, when given) and waits until none is left, instead of waiting each toast's whole lifecycle out. It matches both close shapes: the close icon `.mud-snackbar-close-button` a timed toast renders and, for a toast without one (a `RequireInteraction` notification), the button in `.mud-snackbar-content-action`; the close icon is preferred so an action with a side effect is never clicked to dismiss. Bounded: up to five close-then-wait rounds (a queued toast that takes a freed slot is closed on the next one), then a 15 s wait, then a `TimeoutException` naming what is still on screen. With nothing matching on screen it returns at once (it does not wait for a toast to appear). `RoleAdminPage` uses it in place of its private copy.

### Changed

- **`Api:ApiEndpoint` and `Api:WasmApiEndpoint` must be URLs, not just present** (MMCA.Common.UI.Web): `MapClientConfigEndpoint` now refuses an `Api:WasmApiEndpoint` that is not an absolute http(s) URL (before, only a blank one), and `AddMmcaBlazorWebHost` refuses an `Api:ApiEndpoint` that is neither an absolute http(s) URL nor an Aspire service-discovery name such as `https+http://gateway` (before, only a missing one). Both reuse the test the Blazor CSP already applied to the same keys, now one internal helper, and keep their messages with a sentence naming the required shape. **Behavior change: a host still carrying a placeholder such as `SET-VIA-ENVIRONMENT-VARIABLE` (an environment variable lost from the deployment) now fails at startup (`Api:ApiEndpoint`) or answers `/client-config` with a server error (`Api:WasmApiEndpoint`)** instead of booting its clients against a non-URL with the CSP silently narrowed to `'self'`. ADC, Store and Helpdesk configure valid values in every development, test and deployed path. No API change.

### Fixed

- **The Azure startup calls leave their tripwire receipt only when they registered something** (MMCA.Common.Azure.Startup; ADR-134): `AddAzureKeyVaultConfiguration()`, `AddAzureDataProtection()` and `AddAzureMonitorExporter()` now add their `HostIntegrationMarker` after their "do nothing" gate, as the six AWS and GCP twins already did. Before, a call made while its gate key (`KeyVault:Uri`, `DataProtection:BlobStorageUri`, `APPLICATIONINSIGHTS_CONNECTION_STRING`) was still blank registered nothing yet satisfied the startup check, so a key that arrived through a source added after the call (calling `AddAzureDataProtection()` before `AddAzureKeyVaultConfiguration()` with the blob URI held in the vault, for one) left every replica on its own in-memory key ring with no startup error. **Behavior change: such a host now fails at startup, naming the missing call**; move the call below the source that supplies its key. `AddAzureMonitorExporter()` still refuses to run before `AddServiceDefaults()` whether or not the connection string is set. No API change.

## [1.309.0] - 2026-11-19

### Added

- **`ViewAsSubject.IsLocked`** (MMCA.Common.Application, namespace `MMCA.Common.Application.Auth.ViewAs`; ADR-137): an init-only flag, default `false`, that an `IViewAsSubjectResolver` sets from the app's lock state.
- **`FilePickerButton`** (MMCA.Common.UI, namespace `MMCA.Common.UI.Components.Forms`): a file picker a keyboard can reach. The `<input type="file">` is visually hidden but keeps its tab stop (the `hidden` attribute removes it from the tab order, so a keyboard or switch user could not open the picker: WCAG 2.1.1), a `<label for>` styled as a `MudButton` opens it on click and names it, and the wrapper shows a focus ring while the input has focus (WCAG 2.4.7). Parameters: `Text`, `OnChange`, optional `InputId` (for pages and tests that select the input by id), `Accept`, `AriaLabel`, `Disabled`, `Multiple`, `Icon`, `Variant`, `Color`, `Size`, `Class`; unmatched attributes go to the input.
- **`RatingInput`** (MMCA.Common.UI, namespace `MMCA.Common.UI.Components.Ratings`): the editable twin of `RatingStars`. `MudRating` inside a `role="radiogroup"` named by the visible `Label`, with `ErrorText` linked through `aria-describedby` while it is shown (WCAG 1.3.1 and 3.3.1); bind it with `@bind-Value` (0 means no star).

### Fixed

- **Sign-out no longer waits on a hung backend** (MMCA.Common.UI): `AuthUIService.LogoutAsync` bounds its best-effort server-side revoke to 10 seconds before signing out locally, instead of the API client's 90 second `HttpClient.Timeout`.
- **View-as refuses a locked account** (MMCA.Common.Application): since 1.308.0 a lock writes the soft-deleted-user marker (ADR-047), so a view-as token minted for a locked account answered 401 on its first call after its grant row had been written. `ViewAsService.StartAsync` now refuses a subject with `IsLocked` set, with the validation error `ViewAs.TargetLocked`, before writing the grant. A resolver that does not set the flag behaves as before.

- **Server-side `"APIClient"` no longer cuts a request off at 30 seconds** (MMCA.Common.UI.Web): `AddMmcaBlazorWebHost` takes the standard resilience handler that `AddServiceDefaults()` puts on every factory client back off the UI's `"APIClient"`, so the Blazor Server render mode runs the same pipeline as WebAssembly and MAUI: one `HttpClient.Timeout` of `HttpResilienceDefaults.TotalRequestTimeout` (90 s), with user-facing retries owned by the UI service base classes. Before, the handler's 30 s attempt timeout (with POST never retried) failed a large upload in Server mode, where the request body streams from the browser over the circuit at the user's own upload speed. Other factory clients keep the handler. No API change.

## [1.308.0] - 2026-11-19

**Breaking (MMCA.Common.Domain):** the unused `MMCA.Common.Domain.AssemblyReference` and `MMCA.Common.Domain.ClassReference` anchor types are removed. Nothing in the framework or in ADC, Store or Helpdesk resolved the Domain assembly through them. A consumer that did replaces `MMCA.Common.Domain.AssemblyReference.Assembly` with `typeof(MMCA.Common.Domain.Entities.BaseEntity<>).Assembly` (or any other Common.Domain type).

**Breaking (MMCA.Common.Application):** `ISoftDeletedUserMarkerWriter` (namespace `MMCA.Common.Application.Auth.SoftDeletedUsers`) gains `Task ClearMarkerAsync(UserIdentifierType userId, CancellationToken cancellationToken)`, which removes the marker on an unlock. An implementation of the interface outside the framework no longer compiles until it adds the member; implement it as `SoftDeletedUserCache.ClearMarkerAsync(cache, userId, cancellationToken)` over the cache the marker is written to. The shipped `SoftDeletedUserMarkerWriter`, which `AddApplication` registers, implements it, and no first-party consumer implements the interface, so a host that only resolves it changes nothing.

### Added

- **`UserAdministrationServiceBase<TUser, TUserDto>`** (MMCA.Common.Application, namespace `MMCA.Common.Application.Auth.Administration`; ADR-116): the shared `IUserAdministrationService<TUserDto>` workflow. It loads the account or answers not found, applies a lock or unlock, saves, and on a lock writes the soft-deleted user marker through `ISoftDeletedUserMarkerWriter` (ADR-047) before revoking the live refresh sessions, so a lock refuses the account's already-issued access tokens on every host at once instead of leaving them working until they expire; an unlock of a locked account clears the marker. For roles it refuses anything but exactly one role (with the app's own error), returns success with nothing saved when the stored role is unchanged, and otherwise saves and revokes the live refresh sessions. The marker write and clear are best effort, as in `DeleteUserHandlerBase`: a cache fault is logged as a warning and the saved change still succeeds. The app supplies `MapToDto`, `IsLocked`, `ApplyLockState`, `GetRole`, `ApplyRole` and `CreateExactlyOneRoleError` (the whole error, code included, so the code-keyed error localizer keeps passing the app's message through), and may override `ValidateRequestedRole` to refuse an unknown role before the account is loaded.
- **`SoftDeletedUserCache.ClearMarkerAsync`** and **`ISoftDeletedUserMarkerWriter.ClearMarkerAsync`** (MMCA.Common.Application; ADR-047): remove the marker from the shared store, which `SoftDeletedUserMiddleware` reads, so no replica's local copy delays the unlock. The marker now means "deleted or locked"; its key and lifetime are unchanged.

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

**Breaking (MMCA.Common.UI, MMCA.Common.UI.Web):** `UseAuthenticatedNoStore(this IApplicationBuilder)` moves from `MMCA.Common.UI.Extensions.WebApplicationExtensions` (MMCA.Common.UI) to `MMCA.Common.UI.Web.Hosting.AuthenticatedNoStoreExtensions` (MMCA.Common.UI.Web), with the same name and behavior. MMCA.Common.UI no longer references `Microsoft.AspNetCore.Mvc.Core` 2.3.x, so the ASP.NET Core 2.3 server types it carried (`IApplicationBuilder`, `HttpContext`, `StatusCodes` from `Microsoft.AspNetCore.Http.Abstractions` 2.3) stop flowing to consumers through it. `UseMmcaBlazorWebPipeline` already calls the method, so a host on the composed pipeline changes nothing; no first-party consumer calls it directly.

| Old | New |
|---|---|
| `using MMCA.Common.UI.Extensions;` for `app.UseAuthenticatedNoStore()` | `using MMCA.Common.UI.Web.Hosting;` (reference MMCA.Common.UI.Web) |
| `MMCA.Common.UI.Extensions.WebApplicationExtensions.UseAuthenticatedNoStore(app)` | `MMCA.Common.UI.Web.Hosting.AuthenticatedNoStoreExtensions.UseAuthenticatedNoStore(app)` |
| a WebAssembly-safe project that compiled against `HttpContext`, `StatusCodes` or `IApplicationBuilder` through MMCA.Common.UI | move that code to a server project, or reference the package that owns the type directly |

### Added

- **`IForbiddenReExecutionDetector`** (MMCA.Common.UI, namespace `MMCA.Common.UI.Services.Navigation`): answers whether the page being rendered is a status-code re-execution of a request already answered with 403. `NotFound.razor` reads it to render Access Denied instead of reading `HttpContext` itself. `AddUIShared` registers an always-false default (WebAssembly, MAUI, interactive renders); `AddMmcaBlazorWebHost` (MMCA.Common.UI.Web) replaces it with one that reads the current request's status. A server host that does not use `AddMmcaBlazorWebHost` and wants the 403 rendering registers its own implementation.

### Changed

- **Aspire 17.0.0** (MMCA.Common.Aspire, Aspire.Hosting, Testing.Aspire and every package that carries an Aspire client integration): every `Aspire.*` pin moves from 13.6.5, and `Aspire.Hosting.Dotnet` (MMCA.Common.Aspire.Hosting, Testing.Aspire) and `Aspire.Hosting.AppHost` (the sample AppHost) join them. The other Aspire 17 breaking changes touch nothing in this repo: no code reads `ResourceUrlAnnotation.DisplayOrder`, configures a Cosmos client through `configureClientOptions`, sets `TerminalOptions.ShowTerminalHost` or declares a required parameter that may be empty (the service-token signing key is generated), and the 64 MiB OTLP request default comes from OpenTelemetry 1.18, already in effect on the 1.21 line pinned here. The apphost-testing and consumer-source-build CI jobs install Aspire CLI 17.0.0 before they build an AppHost.
- **MMCA.Common.UI's ASP.NET Core dependencies are its real ones** (MMCA.Common.UI): `Microsoft.AspNetCore.WebUtilities` (QueryHelpers) moves off the 2.3.x line to the framework version (10.0.x on net10.0, 11.0.x on net11.0), `Microsoft.Extensions.Hosting.Abstractions` (IHostEnvironment) is now a direct reference, and the `Microsoft.AspNetCore.Mvc.Core` 2.3.14 reference is removed. All three stay WebAssembly-safe (no `Microsoft.AspNetCore.App` framework reference).
- **Four security pins retired because upstream now floors a patched build** (MMCA.Common.Infrastructure, Aspire, Aspire.Hosting, Passkeys, Testing, Testing.Azure): `SSH.NET` (Testcontainers 4.17.0 floors 2026.0.0, patched for GHSA-q939-rpr3-3284), `MessagePack` (SignalR.StackExchangeRedis floors 2.5.303 and Aspire.Hosting 2.5.307, both past the 2.5.301 fix for GHSA-hv8m-jj95-wg3x), `System.Formats.Cbor` (Fido2 4.3.3 floors 9.0.24, patched for GHSA-vmv3-wvjp-wqpj) and `SQLitePCLRaw.bundle_e_sqlite3` (EF Core Sqlite floors 2.1.13, past the vulnerable 2.1.11 range of GHSA-2m69-gcr7-jv3q). The packages are no longer direct references, so a consumer resolves the upstream floor: MessagePack on the 2.5.x line instead of 3.1.12 and SQLitePCLRaw on 2.1.x instead of 3.0.5. A consumer that wants the newer lines references them itself.
- **Dependency bumps**: `Microsoft.Playwright` 1.65.1 (MMCA.Common.Testing.E2E), `AWSSDK.S3` 4.1.2 (MMCA.Common.Aws), and `Serilog.AspNetCore` 11.0.0 on the net11.0 line only (MMCA.Common.Aspire; net10.0 stays on 10.0.0, because 11.x pulls the Microsoft.Extensions.* 11 packages into a net10.0 closure).

- **The dependency readiness checks are the framework's own** (MMCA.Common.Aspire): the SQL Server, PostgreSQL, SQLite and RabbitMQ checks `AddServiceDefaults` registers are internal `IHealthCheck` classes under `Health/`, replacing the four Xabaril `AspNetCore.HealthChecks.*` packages (`SqlServer`, `NpgSql`, `Sqlite`, `Rabbitmq`), which no longer flow to consumers. Check names, tags, failure status and timeouts are unchanged, as is the PostgreSQL check's use of the host's configured data source. The drivers are now direct references: `Microsoft.Data.Sqlite` on the EF Core line and `RabbitMQ.Client` 7.2.2 (the build MassTransit.RabbitMQ already resolves), beside the existing `Microsoft.Data.SqlClient` and `Npgsql`. A consumer that called the Xabaril `AddSqlServer`/`AddNpgSql`/`AddSqlite`/`AddRabbitMQ` extensions itself and relied on the package arriving transitively must now reference it directly.

## [1.306.0] - 2026-11-18

### Fixed

- **`AccountDeletionTestsBase` no longer throws "Unsupported RegularExpression flags"** (MMCA.Common.Testing.E2E): the v1.305.0 sign-in-page assertion passed a `RegexOptions.CultureInvariant` pattern to `ToHaveURLAsync`, which sends it to the browser as a JavaScript RegExp and accepts only `IgnoreCase`, `Multiline` and `Singleline`. With `E2E_API_BASE_URL` set, `DeleteAccount_ShouldLogOutAndPreventRelogin` failed on every attempt in both consumers (Store deploy run 44396146113). The pattern now carries `IgnoreCase` only.

### Changed

- **Integration events leave the outbox as soon as they are written** (MMCA.Common.Infrastructure): `Outbox:ProcessingDelaySeconds` now defaults to 0 (was 5). The post-save signal already woke the processor at once, but every row was held back 5 s first, so each cross-service event (a broker publish, and the consumer's own follow-up events) arrived about 5-6 s after the write; it now goes out within the processor's next cycle, typically tens of milliseconds. The delay never bounded duplicate dispatch: local domain-event rows are inserted under the `Outbox:LeaseSeconds` lease, sync-path rows never dispatch in-process, and handlers are idempotent regardless (ADR-003). A host that wants the old pause, for example before the processor retries a failed in-process local dispatch, sets `Outbox__ProcessingDelaySeconds=5`.
- **The outbox and internal-command processors no longer wake a second late** (MMCA.Common.Infrastructure `PollingLoop`): a row that was not yet ready got its wait floored at one second, so a wake landing a few milliseconds before eligibility cost a full extra second. A not-yet-ready row is now waited for exactly, plus a 50 ms margin for the strict eligibility cutoff; the one-second floor stays for rows that are already due but left for a later cycle, so nothing can hot-loop.
- **`RoleAdminPage.SetPermissionAsync` closes the previous "saved" toast instead of waiting it out** (MMCA.Common.Testing.E2E): a second save on the same editor used to wait up to the snackbar's display timer (several seconds) for the first toast to vanish; it now clicks the toast's close button and confirms it is gone, so a grant-then-revoke journey no longer idles between its two saves.
- **`E2ETestBase.ScanGridAsync` documents its precondition** (MMCA.Common.Testing.E2E): the scan waits for a first grid row, so the caller must make sure the list has one. The old comment claimed every scanned list page is seeded, which is not true for lists a consumer's seeder leaves empty.

## [1.305.0] - 2026-11-18

### Changed

- **`AccountDeletionTestsBase` asks the backend first** (MMCA.Common.Testing.E2E): when `E2E_API_BASE_URL` is set (new `E2ETestConfiguration.ApiBaseUrl`), the refused re-login is asserted as a 401 from the sign-in endpoint (new virtual `SignInApiPath`, default `/Auth/login`), and the sign-in form then only has to show its error alert. The UI check no longer waits out the 15s `AuthGraceTimeout` it needs when the UI is the only witness. Without the variable the journey behaves as before.

## [1.304.0] - 2026-11-18

**Breaking (MMCA.Common.API):** `MMCA.Common.API.JsonConverters.CurrencyJsonConverter` is removed, and `AddAPI` no longer adds it to the MVC JSON options. It duplicated the converter `Currency` already declares through `[JsonConverter]` in MMCA.Common.Shared, which now serves MVC as it serves every other serializer. Reading, writing and the zero sentinel are unchanged; the only visible difference is the 400 text for an unknown code, now `Invalid currency code 'XYZ'.` (was `Invalid currency code: XYZ`). No first-party consumer names the type.

### Added

- **`LayerDependencyTestsBase.Grpc_ShouldNotDependOn_Domain`, `_Application` and `_Infrastructure`** (MMCA.Common.Testing.Architecture, rules `ArchitectureRules.GrpcDoesNotDependOnDomain`, `GrpcDoesNotDependOnApplication`, `GrpcDoesNotDependOnInfrastructure`): the Grpc transport layer depends on Shared only. Grpc is an optional layer, so a map that declares no `Layer.Grpc` assembly satisfies the three rules vacuously.
- **`DetailPageLoadStateTestsBase<TPage, TId, TDto>`** (MMCA.Common.Testing.UI, namespace `MMCA.Common.Testing.UI.Pages`): pins a consumer detail page's wiring of `DetailPageBase` and `DetailLoadStateContent` (loading, not found, failed with Retry, a superseded route id never overwrites the newer record). Hooks: `LoadedId`, `OtherId`, `NotFoundText`, `CreateRecord`, `RecordMarker`, `SetupFetch`; virtual `LoadingLabel`, `NotFoundError`, `IdParameterName`.
- **`DataGridListPageTestsBase<TPage, TDto>`** (MMCA.Common.Testing.UI): pins a consumer list page's wiring of `ListPageShell` (title, empty state, a failed fetch shows Retry rather than the empty state, the first `RowLinkCell` href or none). Hooks: `PageTitle`, `EmptyStateText`, `FirstRowMarker`, `CreateRows`, `SetupFetch`; virtual `FirstRowHref`. The data-grid host is configured on the first `RenderList`.
- **`AuthPreferencesTestsBase<TFixture>`** (MMCA.Common.Testing, namespace `MMCA.Common.Testing.Conformance.Identity`): the six `PUT/GET /Auth/preferences` integration facts (round trip, null-field merge, per-user isolation, unsupported culture and theme rejected, anonymous 401). Hook: `RegisterAndAuthenticateAsync(email)`.
- **`FallbackAuthorizationTestsBase<TEntryPoint>`** and **`UiHostHardeningTestsBase<TEntryPoint, TCircuitCeiling>`** (MMCA.Common.Testing, namespace `MMCA.Common.Testing.Conformance.UiHost`): a Blazor UI host's fallback-authorization sweep, its public-path theory (the subclass declares `public static TheoryData<string> PublicPaths`) and the no-`/Error`-exemption fact; the singleton circuit ceiling and the edge rate limiter registration.
- **`InstallableWebAppTestsBase`** (MMCA.Common.Testing.E2E, namespace `MMCA.Common.Testing.E2E.Workflows.Pwa`): the manifest-and-icons and root service-worker facts. Hooks: `ExpectedName`, `ExpectedThemeColor`.

### Changed

- **Dependencies:** Anthropic 13.10.0, AWSSDK.S3 4.1.1, AWSSDK.Core 4.1.1.1, AWSSDK.SecretsManager 4.1.1.2, AWSSDK.RDS, AWSSDK.SimpleNotificationService and AWSSDK.DynamoDBv2 4.1.0.2, Google.Cloud.Kms.V1 3.28.0, Google.Cloud.Firestore 4.7.0, Microsoft.Playwright 1.65.0 (MMCA.Common.Testing.E2E consumers install the matching browser build). `Microsoft.Testing.Extensions.Retry` stays at 2.5.2 until xunit.v3 resolves Microsoft.Testing.Platform 2.5.3.

## [1.303.0] - 2026-11-18

### Added

- **`PageHeadingTestsBase`** (MMCA.Common.Testing.Architecture, rule `ArchitectureRules.PageHeadings`): every routable page renders exactly one h1, either inline or through a heading component (`FrameworkHeadingComponents`: PageHeader, ListPageShell and the framework admin pages). A subclass sets `RepoRoot` and `MinimumRoutablePages`, and lists pages whose h1 sits in separate loading and loaded branches in `BranchedHeadingPages`; stale exemptions fail. axe-core's WCAG tag set does not run `page-has-heading-one`, so this is the check that does.
- **`AccountDeletionTestsBase`** (MMCA.Common.Testing.E2E): the self-service delete-account journey (delete, confirm, signed out, cannot sign in again), with label and flow hooks (`DeleteSectionText`, `DeleteButtonName`, `ConfirmDialogTitle`, `ConfirmDialogMessage`, `CancelsBeforeConfirming`, `AcceptsTermsAfterSignIn`).
- **`MailDevInbox` / `MailDevMessage`** (MMCA.Common.Testing.E2E, namespace `MMCA.Common.Testing.E2E.MailDev`): reads the MailDev REST API for E2E email assertions (`WaitForMessageAsync`, `WaitForMessageWithSubjectPrefixAsync`); bodies are HTML-decoded. The port comes from the same internal constant `MMCA.Common.Aspire.Hosting` publishes, so the MailDev image and its reader move together.
- **`EvictOutputCacheAssertions`** (MMCA.Common.Testing, namespace `MMCA.Common.Testing.Support`) and **`LocalPacing`** (MMCA.Common.Testing.E2E, namespace `MMCA.Common.Testing.E2E.Infrastructure`): lifted from identical copies in both consumers.

### Changed

- **MMCA.Common.Testing.E2E** now references `Microsoft.Testing.Extensions.Retry`, pinned beside xunit.v3 and moved with it by one Dependabot group, so an E2E project gets `--retry-failed-tests` through the package. Consumers drop their own Retry pin and `PackageReference`; a lingering pin is harmless but can drift from the Microsoft.Testing.Platform version xunit.v3 resolves.

## [1.302.0] - 2026-11-18

### Added

- **`AppHostBicepParityTestsBase`** (MMCA.Common.Testing, namespace `MMCA.Common.Testing.Conformance.ServiceDiscovery`): pins the service-discovery topology a consumer declares twice, in its Aspire AppHost (`WithReference`, plus the `WithMmcaGateway` / `WithMmcaUi` arguments) and in its Bicep template (`services__{peer}__{endpoint}__0` on each container app). Two facts: every AppHost edge has a Bicep entry, and every Bicep entry has an AppHost edge, so a cross-service call wired only in the AppHost fails the build instead of failing in production with an unresolvable service name. Both files are read as text (the AppHost hangs headless). A subclass names `AppHostProgramPath` and lists `KnownAppHostOnlyEdges`, each with a reason; `BicepPath` defaults to `infra/main.bicep`. `WithJwksDiscovery` is not an edge: state a gRPC dependency on Identity with its own `WithReference`.

### Fixed

- **`GatewayReverseProxyExtensions` documentation** (MMCA.Common.Gateway) no longer advertises an "h2c rollback switch": the cluster profile is resolved per property by `GatewayClusterProfileConfigFilter` (the cluster's own `HttpRequest`, then `ClusterRequestOverrides`, then `ClusterRequestDefaults`) and forwarded exactly as resolved.

## [1.301.0] - 2026-11-17

**Breaking (MMCA.Common.UI):** the client-side read cache is removed: `IUiReadCache`, `UiReadCache`, `UiReadCacheOptions` (the `UiReadCache` configuration section), the `IUiReadCache? readCache` parameter of the `EntityServiceBase`, `AuthUIService` and `JwtAuthenticationStateProvider` constructors, `EntityServiceBase.ReadCache` and `EntityServiceBase.GetCachedAsync<T>(url, cancellationToken, bypassCache)`. No consumer registered a cache-backed service. A derived service that called `GetCachedAsync` calls the new `SendGetAsync<T>(url, cancellationToken)`, the same plain GET through the retry pipeline. `JwtAuthenticationStateProvider` has one constructor, `(ITokenStorageService, ListPageStateService? listPageState = null)`; `AuthUIService` callers that passed the cache positionally drop that argument. A `UiReadCache` section in a host's configuration is now ignored and can be deleted.

**Breaking (MMCA.Common.UI):** `LayoutSettings.HideNotificationPagesWhenUnregistered` and `LayoutSettings.ClearToastsOnNavigation` are removed, and so are their `Layout:` configuration keys (delete them from appsettings). Both behaviors are now unconditional: a host that registered no `NotificationUIModule` (no `AddNotificationUI()`) answers `/notifications`, `/notifications/inbox` and `/notifications/send` with the not-found page (404, signed in or out), and `MainLayout` always renders `StaleToastSweeper`, so a toast shown before a navigation does not follow the user onto the next page.

**Breaking (MMCA.Common.UI):** `UIModuleConfiguration.IsModuleEnabled(configuration, name)` adopts the service hosts' rule (`ModulesSettings.IsModuleEnabled`, ADR-059): a module is enabled only when `Modules:{name}` exists and its `Enabled` is not false. A module missing from the section, or a head with no `Modules` section, is now disabled (it was enabled). A UI head that gates module registration on it must list every module it registers under `Modules`.

**Breaking (MMCA.Common.UI):** `IAppDialogService` gains `ConfirmAsync(string title, string message, string confirmText, string cancelText, bool destructive)`. Only a hand-written implementation of the interface is affected (Moq mocks are not); a test that sets up the four-argument overload and drives a framework component that now confirms through the destructive one (see Changed) sets up the five-argument overload instead.

**Breaking (MMCA.Common.UI):** `DeleteConfirmationDialog` is replaced by `ConfirmationDialog` (`Title`, `Message`, `ConfirmText`, `CancelText`, `Destructive`, `ConfirmTestId`), the one dialog both `DeleteConfirmation` and `IAppDialogService` open. `DeleteConfirmation` is unchanged for its callers, and its Delete button keeps `data-testid="confirm-delete"`.

**Breaking (MMCA.Common.Testing.Architecture):** `PageE2ECoverageTestsBase` gains `AllowList_HasNoStaleEntries` (rule `ArchitectureRules.PageE2EAllowlistHasNoStaleEntries`): every `AllowedUntestedRoutes` entry must still name a route an `@page` directive declares AND still be reached by no E2E literal. Fix: delete each entry the failure message lists.

### Added

- **`ClientConfigEndpointExtensions.ModulesSectionName`** (MMCA.Common.UI.Web) and a `modules` section in `/client-config`: every entry of the head's own `Modules` configuration with only its resolved enabled flag (`{ "Identity": { "enabled": true } }`), never its other settings; a head with no `Modules` section serves an empty one. The WebAssembly client loads the document into configuration before it registers modules (`MmcaClientConfigBootstrap`), so it registers exactly the modules the server head does and a module disabled on the server no longer returns after hydration. A WASM client's own static `Modules` section is now redundant and can be deleted. `ClientConfigBuilder.Add` refuses `Modules` as it refuses `Api`.
- **`IAppDialogService.ConfirmAsync(..., bool destructive)`** (MMCA.Common.UI): `destructive: true` draws the confirming button in the error color, otherwise the primary color. The four-argument overload is the non-destructive one.
- **A page error boundary in `MainLayout`** (MMCA.Common.UI): a page that throws while rendering shows a localized error state in place of itself (an alert, new resource `Layout.PageError` in English and Spanish, plus a Retry that re-renders it) instead of ending the whole Server circuit, unsaved forms included. Navigating to another location recovers the boundary. `#blazor-error-ui` still reports an error outside the boundary. `MainLayout` now implements `IDisposable`.

### Changed

- **`EntityServiceBase.UpdateAsync` sends an `Idempotency-Key` beside `If-Match`** (MMCA.Common.UI). The key is minted once per update, outside the retry, so every attempt carries the same key and the same precondition. An update whose first attempt landed and lost its response (a dropped connection, a 5xx from a proxy, an attempt timeout) is now replayed by the server's idempotency filter (`[Idempotent]` PUT, stored 204) instead of answering 412 "someone else changed this item" for the user's own write. `DeleteAsync` is unchanged.
- **`IAppDialogService.ConfirmAsync` opens a Cancel-first dialog** (MMCA.Common.UI) instead of `ShowMessageBoxAsync`: the declining button is rendered first and takes initial focus, so a stray Enter declines, and Escape closes the dialog and answers false. The `mud-message-box` classes stay, and the confirm button carries `data-testid="confirm-action"`. Every caller of the interface (framework, apps, Helpdesk) gets the new shape with no code change.
- **Framework confirmations that end or remove something use the destructive overload** (MMCA.Common.UI): locking an account (`UserAdminList`; unlocking and role changes stay non-destructive), signing out one device or every device (`Sessions`), removing a passkey (`PasskeysPanel`) and leaving a form with unsaved changes (`UnsavedChangesGuard`).

## [1.300.0] - 2026-11-17

**Breaking (MMCA.Common.API):** `MapCommonScalarUi()` is removed, and with it the `Scalar.AspNetCore` dependency of MMCA.Common.API (no host called it). The rate-limit policies "FixedPolicy" and "UserPolicy" are removed (no endpoint named them), together with the settings only they read (`RateLimitingSettings.PermitLimit`, `QueueLimit`, `PerUserPermitLimit`) and the matching parameters of the permit-count `AddCommonRateLimiting` overload, which is now `AddCommonRateLimiting(int globalPermitLimit = 300, int authIpPermitLimit = 30)`. A call with no arguments is unchanged.

**Breaking (MMCA.Common.Infrastructure):** `IdentityModuleDbSeederBase<TUser>.ShouldSeed` is removed (no app overrode it). The seeder seeds every account it is given; whether sample accounts are seeded is the caller's decision, made in the app's `IModuleSeeder` (for example on `Seeding:IncludeSampleUsers`). A `<see cref>` to `ShouldSeed` in an app's XML docs must go.

**Breaking (MMCA.Common.Testing.Architecture):** `ControllerConventionTestsBase.ControllersExemptFromApiControllerBase` (rule `ArchitectureRules.ControllersInheritApiControllerBase`) now fails on a stale entry: one that names no module controller, or one that names a controller already on `ApiControllerBase` or `EntityControllerBase`.

### Added

- **`DbSeeder.SaveToleratingConcurrentSeedAsync(IUnitOfWork, CancellationToken)`** (MMCA.Common.Infrastructure): the concurrent-replica save `IdentityModuleDbSeederBase` used privately, now protected on `DbSeeder` for any seeder. It saves, reads a unique or primary-key violation (classified by the unit of work's engine-aware `IUniqueConstraintViolationDetector`, else the SQL Server one) as a lost race, detaches the failed save's pending entries and returns false; every other failure propagates. `IdentityModuleDbSeederBase` calls it and logs the same line as before.

### Changed

- **`UsersAdminControllerBase` refuses to lock, unlock or re-role the caller's own account** (MMCA.Common.API): `LockAsync`, `UnlockAsync` and `SetRolesAsync` answer 403 with error code `UserAdministration.Self` (localized in en and es) when the target is the signed-in caller, before the service runs.
- **`UsersAdminControllerBase.LockAsync` and `UnlockAsync` declare `[NonIdempotent]`** (MMCA.Common.API), so an app controller that only inherits them satisfies the POST idempotency fitness rule; an override that exists only to add the attribute can be deleted.

## [1.299.0] - 2026-11-17

**Breaking:** `IPushDeviceRegistrar` (MMCA.Common.Application, `MMCA.Common.Application.Interfaces.Infrastructure.Notifications`) gains `Task<Result> DeleteAllForUserAsync(UserIdentifierType userId, CancellationToken cancellationToken = default)`, the owner-scoped delete of every native-push installation a user owns. `NullPushDeviceRegistrar`, `AzureNotificationHubDeviceRegistrar`, `SnsPushDeviceRegistrar` and `FcmPushDeviceRegistrar` implement it. Only a consumer with its own `IPushDeviceRegistrar` implementation or hand-written test double is affected (none of ADC, Store or Helpdesk has one; Moq mocks are unaffected): add the member. See [UPGRADING.md](UPGRADING.md).

**Breaking (binary only):** `DeleteUserHandlerBase<TUser, TCommand>` takes one more optional trailing constructor argument, `IInternalCommandScheduler? internalCommandScheduler = null`. Source compatible: every existing subclass compiles unchanged, so a recompile is the whole fix. See [UPGRADING.md](UPGRADING.md).

**Breaking (MMCA.Common.Testing.Architecture):** `CommandValidatorCoverageTestsBase` and `RawQueryableConventionTestsBase` now fail on a stale allowlist entry, and the command-validator rule now sees the framework's own request validators and exempts the generic delete command by itself. A consumer subclass whose `AllowedUnvalidatedCommands` names `MMCA.Common.Application.UseCases.Crud.DeleteEntityCommand`, or a command bridged (`ICommandWithRequest<T>`) to a request validator shipped in MMCA.Common.Application (forgot and reset password, send and confirm email confirmation, send and redeem sign-in link), or a command that has its own validator, or a name that matches no handled command, is red until the entry is deleted. The same holds for an `AllowedFiles` entry of `RawQueryableConventionTestsBase` that names no scanned file or a file with no raw `IQueryable` use left. Fix: delete each entry the failure message lists as stale. See [UPGRADING.md](UPGRADING.md).

### Added

- **Account erasure deletes the user's native-push installations** (MMCA.Common.Application, Infrastructure, Azure, Aws, Gcp). `IPushDeviceRegistrar.DeleteAllForUserAsync` finds the owner's installations and deletes each only while it still carries the owner's stamp, so an installation handed over to another user in the meantime survives: Notification Hubs lists the registrations under the `user:{id}` tag and reads each one's `$InstallationId:{id}` system tag, then deletes through the owner-checked `DeleteAsync`; SNS reads the DynamoDB `UserId` index and removes each distinct endpoint, then each row conditionally on the owner; FCM reads the Firestore registry by user and deletes each document conditionally on the owner. `DeleteUserHandlerBase` schedules the new `DeleteUserPushInstallationsInternalCommand` (`MMCA.Users.DeletePushInstallations.v1`) in the erasure's unit of work when the subclass forwards an `IInternalCommandScheduler`, so the row commits with the anonymized account (or rolls back with it) and the processor retries it until the push provider answers; a scheduling failure fails the erasure. `AddApplication()` registers the command's handler, so a host registers nothing new. The command runs on the host that wrote the row, which therefore needs the push adapter registered; with the inert default registrar it completes having deleted nothing.
- **A sign-in sessions section in the data-subject export** (MMCA.Common.Application, Infrastructure). `RefreshSessionUserDataExportSection` (section name `SignInSessions`) exports every `RefreshSession` row the user holds, revoked and expired ones included, as `UserSessionExportDTO`: created, expiry and revocation instants, the revocation reason, IP address, user agent and the seven device fields. No token hash or other secret is projected. `AddInfrastructure` registers it beside the refresh-session store, so every app whose export handler derives from `ExportUserDataHandlerBase` includes it with no app code; it appears in registration order relative to the app's own sections.
- **`InternalCommandExecution`** (MMCA.Common.Application, `MMCA.Common.Application.InternalCommands`): an ambient marker the internal-command processor opens around every dispatch (`IsActive`, `Begin()`), so a handler that one command type serves both inline and as a scheduled internal command can tell the durable path from the inline one.

### Changed

- **The confirmation email scheduled as an internal command now retries a failed send** (MMCA.Common.Application `SendEmailConfirmationHandlerBase`). On the durable path (`InternalCommandExecution.IsActive`) a failed SMTP send propagates and a throttle refusal returns its failure, so the `InternalCommands` row is retried with backoff (and dead-lettered, visibly, if it never clears) instead of being acknowledged with the mail lost. The inline HTTP resend path keeps the anti-enumeration rule unchanged: every outcome is a success. Malformed address, unknown account and already-confirmed stay successes on both paths, which keeps the at-least-once execution idempotent; a retry issues a fresh token that replaces the undelivered one.
- **`CommandValidatorCoverageTestsBase` reads validators from the framework Application assembly** (MMCA.Common.Testing.Architecture, rule `ArchitectureRules.CommandsHaveValidators`): the assembly that declares `ICommandHandler<,>`, plus any framework Application layer the map declares, public validators only, as `AddApplication()` registers them. The generic `DeleteEntityCommand<TEntity, TId>` is exempt without an entry. An allowlist entry that matches no handled command, or only commands that are validated or exempt, is reported as stale.
- **`RawQueryableConventionTestsBase` reports a stale `AllowedFiles` entry** (MMCA.Common.Testing.Architecture): one that names no scanned file, or only files with no raw `IQueryable` use left.
- **`CancellationTokenConventionTestsBase` always exempts the framework's `NotificationHub.JoinChannelAsync` and `NotificationHub.LeaveChannelAsync`** (MMCA.Common.Testing.Architecture), on top of the subclass's `CancellationTokenExemptMethods`. A consumer whose map reaches the framework layers no longer copies those two entries; leaving them in place changes nothing.

## [1.298.0] - 2026-11-17

**Every host that maps refresh sessions (`RefreshSessions:Enabled`, or its own call to `ApplyRefreshSessionConfiguration`) needs one migration on the Identity database**: seven new nullable columns on `RefreshSessions`, all 256 wide: `DeviceId`, `DevicePlatform`, `DeviceFormFactor` and `DeviceType` non-unicode (`varchar(256)` on SQL Server), `DeviceName`, `DeviceModel` and `DeviceManufacturer` unicode (`nvarchar(256)`). A host with a personal-data inventory (`PiiInventoryTestsBase` over the framework Domain assembly) also needs a row for each of the seven new `[Pii]` members.

### Added

- **Per-session device metadata** (MMCA.Common.Shared, Domain, Application, Infrastructure, API). A signed-in device is one `RefreshSession`, and it now records what a native client reports about itself: `DeviceId` (a per-install id), `DeviceName`, `DeviceModel`, `DeviceManufacturer`, `DevicePlatform`, `DeviceFormFactor` and `DeviceType`, each `[Pii]`, truncated to `RefreshSession.DeviceFieldMaxLength` (256) and stored as null when blank (`RefreshSession.RecordDevice`). Rotation carries them to every successor session, and `Anonymize()` clears them with the IP and user-agent, so account erasure covers them with no app code. The shape on the wire is the new `DeviceMetadata` record (MMCA.Common.Shared.Auth).
- **`PUT auth/sessions/current/device`** (MMCA.Common.API, `AuthControllerBase.RecordCurrentSessionDeviceAsync`; MMCA.Common.Application, `IAuthSessionIssuer.RecordDeviceAsync`). Authenticated; takes a `DeviceMetadata` body and records it on the session the access token's own `sid` claim names. 204 on success; 404 (`Auth.SessionNotFound`) when the token carries no `sid`, or names a session that is another account's, revoked, or expired, and nothing is written. Every consumer inheriting `AuthControllerBase` gets the endpoint.
- **Device metadata on the session responses** (MMCA.Common.Shared, UI). `RefreshSessionSummaryResponse.Device` and `SignInSummaryResponse.Device` (`DeviceMetadata?`, null for a browser session) on the device list, the sign-in history and the administrator's view of both. The signed-in devices page, the sign-in history table and the administrator's sessions table label a reporting device "{Name} ({Model} on {Platform})" (new resource `Auth.Sessions.Device.NamedFormat`, English and Spanish) and keep the user-agent label otherwise.
- **Native device reporting** (MMCA.Common.UI, UI.Maui). `IDeviceMetadataReporter` (`Task<bool> ReportAsync`, true once the server recorded it), with a no-op `NullDeviceMetadataReporter` default on every head. `AuthUIService` calls it after every successful sign-in (password, register, OAuth exchange, sign-in link, passkey). `SecureStoreTokenStorageService`, where a native head actually refreshes, calls it after a successful refresh until one report in the process has succeeded, so a session signed in before this release records its device within one access-token lifetime with no new sign-in; a failed report is retried on the next successful refresh only. Every call is bounded to 3 seconds with every failure logged and swallowed, so it never fails or holds up a sign-in or a refresh. `AddMauiDeviceCapabilities()` registers the MAUI implementation: `DeviceInfo` name, model, manufacturer, platform, idiom and physical/virtual, plus a random per-install id kept in device preferences (`mmca.device.installationId`), sent over the authenticated API client.
- **`AuthUIService` and `SecureStoreTokenStorageService` take two more optional constructor arguments** (MMCA.Common.UI): `IDeviceMetadataReporter? deviceMetadataReporter` and an `ILogger<T>? logger`, both resolved from DI.

### Changed

- **`SoftDeleteEnforcementTestsBase` always allows MMCA.Common's own row-erasing types** (MMCA.Common.Testing.Architecture): `EFRepository<TEntity, TIdentifierType>`, `BatchedDelete`, `InternalCommandAdministration`, `EFPermissionGrantStore`, `EFViewAsGrantStore` and `EFPasskeyCredentialStore` are allowed by the base itself, each still named individually so a new framework eraser fails Common's own architecture run. `AllowedHardDeleteTypes` stays the extension point for a repo's own purge and erasure types and still defaults to empty. A consumer that re-lists those six framework types in its override can delete them; leaving them in place changes nothing.
- **Dependencies.** Scalar.AspNetCore 3.0.0 (major; MMCA.Common.API `MapCommonScalarUi`); Microsoft.OpenApi 3.11.1 on `net11.0`; Anthropic 13.9.0; AWSSDK.Core 4.1.1, AWSSDK.S3, AWSSDK.RDS, AWSSDK.SimpleNotificationService and AWSSDK.DynamoDBv2 4.1.0.1, AWSSDK.SecretsManager 4.1.1.1; MudBlazor 9.14.0; the Testcontainers family 4.17.0 (Testcontainers, Testcontainers.MsSql, Testcontainers.PostgreSql, Testcontainers.Redis, Testcontainers.RabbitMq, Testcontainers.ServiceBus, Testcontainers.LocalStack and Testcontainers.Firestore, now one version again); SSH.NET 2026.0.1; AngleSharp 1.10.4 (test projects).

### Removed

- **`MMCA.Common.Shared.AuthenticationRequest`** (MMCA.Common.Shared). The device-aware request record had no caller anywhere; its seven device fields live on as `DeviceMetadata` (without `Email`), recorded per session by `PUT auth/sessions/current/device`.

## [1.297.0] - 2026-11-17

### Added

- **Shared enums carry explicit values** (MMCA.Common.Testing.Architecture `SharedLayerTestsBase.ModuleShared_Enums_ShouldHave_ExplicitValues`, rule `ArchitectureRules.ModuleSharedEnumValuesAreExplicit`): every member of an enum declared in a module Shared project must write its value (`Pending = 0,`, never a bare `Pending,`). A Shared enum is persisted as its number and crosses the wire to installed clients as a number, so an implicit value renumbers silently when a member is inserted or reordered. The compiled metadata cannot tell an explicit value from an implicit one, so the rule reads the `.cs` files of each module Shared project (comments, literals and attribute arguments masked out) and reports every implicit member as `file:line`. The project folders default to the folders under `Source/` named after each module Shared root namespace, found from `{RepoToken}.slnx`; override `ModuleSharedSourceDirectories()` for another layout. Every repo that subclasses `SharedLayerTestsBase` inherits the fact with no new code, so an implicit Shared enum fails its architecture tests on upgrade: give each member its current value (declaration order from 0) to keep the stored numbers.

### Removed

- **The unused `coverlet.collector` test dependency** (tests only, no package change): it is a VSTest data collector and does nothing under Microsoft Testing Platform, where CI already collects coverage with `dotnet-coverage`. The package references, the central `PackageVersion`, the Dependabot group entry and the unreferenced `coverlet.runsettings` are gone, and the lock files no longer list it.

### Fixed

- **MMCA.Common.UI.Maui no longer breaks iOS and Mac Catalyst app builds**: the Razor SDK puts `Components/NativeThemeSync.razor` in `Content`, and the Apple SDK embedded it in the ios and maccatalyst assemblies as a bundle resource under the pack runner's absolute path (`__monotouch_content_D:_sa_s...`), which every consuming app build refused to extract ("would extract to ... which is outside of the target directory"). The `.razor` Content items now carry `PublishFolderType="None"`, so no bundle content ships (1.295.0 and 1.296.0 were affected). CI's build-maui job now fails on any `__monotouch_content_` resource in those assemblies.

## [1.296.0] - 2026-11-16

### Added

- **AppHost front-door helpers** (MMCA.Common.Aspire.Hosting `GatewayUiExtensions`): `WithMmcaGateway(httpsPort, params services)` references and waits for each service, marks the gateway's endpoints external, gates its startup on liveness (`/alive`, never `/health/ready`, whose aggregate includes every downstream probe and so wedged `ui.WaitFor(gateway)` on 2026-08-29) and pins its `https` endpoint to `httpsPort`. `WithMmcaUi(gateway, httpsPort, params services)` marks the UI's endpoints external, references and waits for the gateway and then each service, gates on readiness (`/health/ready`; nothing waits for the UI, so no startup cycle) and pins its `https` endpoint. `WithGatewayApiEndpoints(gateway)` sets the UI's `Api__ApiEndpoint` and `Api__WasmApiEndpoint` to the gateway's `https` endpoint: the browser cannot resolve a service-discovery name, and a SignalR `HubConnection` never sees the discovery handler. Opt-in: an AppHost replaces its hand-written chain with the calls.
- **`MmcaReplicas`** (MMCA.Common.Aspire.Hosting): `FromEnvironment(variableName)` reads a replica count from the AppHost's environment (unset, unparsable or 1 or less reads as 1), and `WithMmcaReplicas(replicas, distributedRateLimiting)` runs a service at that many replicas behind Aspire's proxy, with `RateLimiting__Distributed=true` when asked (pass `false` for the gateway, whose edge limiters stay per replica, as in production). A count of 1 or less changes nothing. The proxy balances per connection, so a run proves correctness under concurrency, not capacity.
- **`DesignTimeDbContextOptions.UseSqlServerServiceDatabase(dataSourceName, connectionStringVariable, localDatabaseName, migrationsAssembly)`** (MMCA.Common.Infrastructure): one call for a database-per-service migrations factory. It sets `DataSourceName` and declares the ONE named `DataSources` entry, with the connection string from the environment variable (a trusted local connection to `localDatabaseName` when it is unset) and the migrations assembly's name. With no top-level connection string, `DataSourceResolver` promotes that entry to `Default` as it does in the running host, so the `Default`-gated host-scoped tables (`ScheduledJobs`, `RefreshSessions` and the like) stay in the scaffolded model, and the collapsed `Default` source picks up the migrations assembly from the entry. Opt-in: a factory replaces its hand-written block with the call.

### Changed

- **`AddMailDev` pins the MailDev image to 3.0.0** (MMCA.Common.Aspire.Hosting; new const `Extensions.MailDevImageTag`). The untagged `maildev/maildev` let a fresh pull (CI) take 3.0.0 while a developer's persistent container stayed on 2.2.1, and the REST path moved between the two: 3.x serves the message list at `/api/email`, where `/email` is 404. A test that reads MailDev's REST API targets `/api/email`. A persistent MailDev container created from an older image keeps running until it is removed (`docker rm -f` with the AppHost stopped).
- **`WithE2eRegistrationThrottleLift` also lifts the Identity service's auth-ip limiter** (MMCA.Common.Aspire.Hosting): under its existing trigger (`E2E_LIFT_REGISTRATION_THROTTLE` or `E2E_FORCE_WASM`) it now also sets `RateLimiting__AuthIpPermitLimit=100000`. The whole E2E suite arrives from one loopback IP, and with passkeys offered every login-page visit spends one auth-ip permit on the passkey autofill options call before the login spends another, so the suite ran out of permits and its logins failed with 429. E2E only: without the trigger nothing is written and production keeps its configured limit.
- **`CookieSessionRefresher` is covered across access-token expiry on a fake clock** (tests only, no package change; Store manual case X-17). With `FakeTimeProvider`, a token is not refreshed while more than the 30-second skew remains, is refreshed exactly once at the threshold with both session cookies replaced, and a refused refresh past expiry is `Rejected` with no cookie written.

### Fixed

- **`E2ETestBase.LoginAsync` returns only after its own post-login reload** (MMCA.Common.Testing.E2E). When the sign-in verdict came from the logout button while the page was still on `/login` (immediately so when another account was already signed in), the interactivity wait was satisfied by the old login page, and the Login page's pending `forceLoad` reload of `/` then overrode the caller's next navigation. It now waits for the navigation away from `/login` to load before waiting for Blazor interactivity; a sign-in that renders in place with no navigation behaves as before.

## [1.295.0] - 2026-11-15

### Added

- **`POST auth/revoke/current`** (MMCA.Common.API `AuthControllerBase.RevokeCurrentSessionAsync`): signs out the calling device only, revoking the refresh session named by the access token's `sid` claim. A token with no `sid` (minted before the claim shipped) revokes every session, as `auth/revoke` does. An already-revoked or missing session answers 204. A host that serves `AuthControllerBase` regenerates its committed OpenAPI document for the new route.
- **`SameOriginApiProxySettings.RevokeCurrentPath`** (MMCA.Common.UI.Web, default `auth/revoke/current`): the proxy treats it like `RevokePath`, clearing the session cookies whatever the upstream answers.
- **An actions slot on the phone list cards** (MMCA.Common.UI `ClickableCard.Actions`, `MobileInfiniteScrollList<TItem>.CardActionsTemplate`, `ListPageShell<TItem>.CardActionsTemplate`; Store manual test Run 4 O2): controls such as a delete button render beside the card body instead of inside the element that carries the card's button role, so a clickable card that holds actions is no longer axe nested-interactive and tapping an action does not open the row. With actions supplied, the button role, tab stop, Enter/Space activation and focus ring move to a wrapper around the body; without them the card renders exactly as before. An actions template that renders nothing for a row leaves no gap. A page whose `CardTemplate` holds a button or link while `OnCardClick` is bound moves those controls to `CardActionsTemplate`.
- **`RateLimitPartitions.FixedWindowWithRemainingRetryAfter<TKey>(key, permitLimit, window)`** (MMCA.Common.API; Store manual test Run 4 O6a): an in-memory fixed-window partition for a host's own rate-limit policies whose 429 `Retry-After` states the seconds left in the window, as the framework's own policies do, rather than the whole window that `RateLimitPartition.GetFixedWindowLimiter` reports. No requests are queued.
- **`RazorComponentsEndpointConventionBuilder.AllowHead()`** (MMCA.Common.UI.Web `RazorComponentsEndpointExtensions`; Store manual test Run 4 O9): chained on `MapRazorComponents<TApp>()`, every page endpoint also accepts `HEAD`, keeping the methods it already accepted, so an uptime probe or link checker sending `HEAD /` gets the page's status instead of a 404. The .NET 10 page endpoint lists `GET` and `POST` only; the .NET 11 one already lists `HEAD`, so there the call changes nothing. Opt-in: a head adds the call.
- **`MainPageBase.UseDarkStatusBarIcons`** (MMCA.Common.UI.Maui; Store manual test Run 4 O14): a head over a light app bar overrides it to return `true` and the Android status bar draws dark icons (`WindowCompat` insets controller, `AppearanceLightStatusBars`), applied when the page attaches to its window and again on every app theme change, so an override may answer per theme. The default `null` leaves the platform theme's icons as before; iOS, Mac Catalyst and Windows ignore it.
- **Test-gap fitness bases** (MMCA.Common.Testing.Architecture `HandlerTestCoverageTestsBase`, `PageE2ECoverageTestsBase`, `ManualCaseTraitTestsBase`; ADR-147): a subclass fails the build when a command or query handler is named by no test source file, when an `@page` route is reached by no E2E test literal (a `{param}` segment matches one concrete segment or an interpolation hole), or when a `[Trait("Case", id)]` names a case missing from the repo's manual suite (`Docs/ManualTestSuite`, a missing folder fails). Each reads source text under the repo root, carries an allowlist (stale entries fail) and a non-vacuity floor, and is opt-in.
- **`E2ERouteRecorder`** (MMCA.Common.Testing.E2E, wired into `E2ETestBase`): with `E2E_ROUTE_LOG_DIR` set, each E2E test writes the paths of its main-frame navigations (client-side ones included) and its same-origin API requests (the UI host, plus `E2E_API_BASE_URL` when set) to its own JSON Lines file. Query strings and fragments are dropped before anything is written. Unset, nothing changes.
- **`.github/actions/coverage-ratchet`**: composite action that reads Cobertura reports and fails on new risk only: `check: crap` fails on a method above CRAP 30 that the committed baseline does not list, or a baselined method whose CRAP rose; `check: entrypoints` fails on a controller (or other configured entry-point class) method with no coverage in the given reports that the baseline does not list. Stale entries warn, missing or empty input fails closed, `mode: write-baseline` creates the file; self-test in `test/Test-Ratchet.ps1`.
- **Coverage for the Testcontainers tiers and a `coverage-risk` CI job**: the Redis, PostgreSQL, SQL Server, AWS and GCP integration jobs collect Cobertura with `dotnet-coverage` and upload `integration-coverage-*`; the new non-required `coverage-risk` job merges them with the unit report and runs the CRAP ratchet against `.github/coverage-baselines/crap.txt`. The required `coverage` job is unchanged.

### Fixed

- **The role editor's "Back to roles" link is underlined** (MMCA.Common.UI `RoleAdminEdit`; Store manual test Run 4 O1): the link carries `Underline.Always`, so it is told apart from the surrounding text by more than colour and older axe versions no longer flag link-in-text-block in dark mode.
- **A sign-in lockout's 429 says when to try again** (MMCA.Common.Infrastructure `LoginProtectionService`, MMCA.Common.Shared `Error.RetryAfter`, MMCA.Common.API `ApiControllerBase.HandleFailure`; Store manual test Run 4 O6b): a lockout also stores the instant it ends (`login:lockout-until:<key>`, with the lockout's own lifetime), `Auth.TooManyAttempts` carries the time left as the new optional `Error.RetryAfter`, and `HandleFailure` answers a 429 whose errors carry it with a `Retry-After` header in whole seconds, rounded up (the longest when several do). The lockout flag still decides whether the account is locked, so a lockout cached before this release reads as locked, without the header. The two-factor and password-change handlers pass the same lockout error through unchanged, so their 429s carry the hint as well. `LoginProtectionService`'s constructor gains an optional `TimeProvider? timeProvider = null` parameter; it is resolved from DI, so no consumer code changes.
- **The prerender state budget is page-wide as well as per key** (MMCA.Common.UI `PrerenderStateBudget`; Store manual test Run 4 O8): the circuit-start message measured 28.5 KB of SignalR's 32 KB because two components each persisted just under the 14 KB per-key cap. `TryPersistAsJsonWithinBudget` now also keeps a running total per `PersistentComponentState` instance and skips a key that would take it past the new `MaxTotalJsonBytes` (16 KB); that component fetches on its interactive pass, as an over-budget key always has. The per-key cap is unchanged.
- **The app-lock overlay holds focus on every lock and makes the page behind it inert** (MMCA.Common.UI `BiometricGate`; Store manual test Run 4 O13): every lock, at start-up and on resume, moves focus to Unlock while the platform prompt is still open (before, only a declined prompt did), and while locked a small module (`app-lock.js`) sets `inert` on everything outside the overlay, removed on unlock or sign-out, so a pointer, a screen reader or a programmatic focus cannot reach the page underneath.
- **Keyset paging orders by an enum column** (MMCA.Common.Infrastructure `KeysetQueryBuilder`): a seek predicate over an enum or nullable enum sort property threw `InvalidOperationException` ("The binary operator GreaterThan is not defined"), because expression trees define no relational operator on an enum. The comparison now runs on the enum's underlying integral value, the column an enum maps to by default.
- **The retry policy's comment states its real bound** (MMCA.Common.UI `AuthenticatedServiceBase.RetryPolicy`; Store manual test Run 4 X-13): the "under four seconds" figure covers only the waits between attempts for a fast failure; a backend that hangs is cut off by the API client's 90-second timeout, which is not retried. Comment only.

### Changed

- **Logout signs out this device, not every device** (MMCA.Common.UI `IAuthUIService.LogoutAsync`, Store manual test Run 4 C-64 / AI-27): it calls `auth/revoke/current`, so the account stays signed in on its other devices. Signing out everywhere stays the explicit "sign out of all devices" action on `/profile/sessions` (`RevokeAllSessionsAsync`, `auth/revoke`), and locking an account or changing its role still revokes every session. The login path that discards a session it could not store also revokes only that session now.

## [1.294.0] - 2026-11-15

The last frame of Store manual test Run 4's X-30.

### Fixed

- **The theme toggle shows the right icon on a MAUI head's first frame** (MMCA.Common.UI `ThemeService`): the service takes the head's optional `IInitialThemeModeSource` and seeds `IsDarkMode` from it at construction, so the app-bar toggle's icon and label match the dark page from the first render instead of showing "switch to dark mode" until initialization. A web head registers no source and starts light as before.

### Changed

- **`ThemeService`'s constructor** (MMCA.Common.UI) gains an optional `IInitialThemeModeSource? initialModeSource = null` parameter. The service is resolved from DI, so no consumer code changes.

## [1.293.0] - 2026-11-15

Two defects of Store manual test Run 4.

### Added

- **`ColumnFilterState` and `ListPageState.ColumnFilters`** (MMCA.Common.UI): the grid's own column filters as a list page saves them (operator plus an invariant-culture value), with the URL key `c:<property>=<operator>:<value>`.

### Fixed

- **List pages keep their column filters** (MMCA.Common.UI `DataGridListPageBase`): a MudDataGrid column filter is saved with the rest of the list state (URL, in-memory state, `sessionStorage`) and put back on the grid when the page is restored, so it survives opening a row and pressing Back, a refresh and a shared link. The first load after a restore already sends the restored filters; a filter on a column the grid does not render, or whose value no longer parses, is dropped. Every list page on the shared base gets this with no change of its own.
- **A MAUI relaunch right after a theme switch paints the right colour mode from the first frame**: `theme-prepaint.js` also stamps `data-mmca-color-mode` before the first paint when its script tag carries `data-stamp-color-mode` (for a head that keys its own dark roles on that attribute through `Layout:StampColorModeOnDocument`), and iOS and Mac Catalyst now hand the natively saved mode to the page as the `MmcaTheme/dark|light` user agent token that Android already sends (MMCA.Common.UI.Maui `MainPageBase`).

### Changed

- **Out-of-solution lock files** regenerated for the #720 dependency bumps (build-time only).

## [1.292.0] - 2026-11-14

Observations from ADC manual test Run 17.

### Fixed

- **`/forbidden` tells a signed-out visitor to sign in** (MMCA.Common.UI `Forbidden`): it reads the cascading authentication state, so a signed-out visitor sees "You need to sign in to view this page." and a Sign In button to `/login` (with a `returnUrl` back to the original page on a 403 re-execution) instead of "You are signed in, but you do not have permission". A signed-in visitor keeps the permission message and the home button.
- **The support access log date filters use the viewer's days** (MMCA.Common.UI `SupportAccessLog`): From and To send the start of the picked day, and of the day after To, on the viewer's clock (`ViewerTimeZone`) converted to UTC, rather than UTC midnight; until the browser zone is known they stay UTC days.
- **A blocked read gives up sooner** (MMCA.Common.UI `AuthenticatedServiceBase`, `IdempotentReadRetry`): the retry backoff is 0.5s, 1s, 2s plus up to 250 ms of jitter (three retries, under four seconds of waiting), so a failing lookup surfaces in seconds rather than spinning about 16. A 429 `Retry-After` is still waited out as before.

### Changed

- **Dependencies.** AWSSDK.Core 4.1.0.1 (MMCA.Common.Aws).
- **Analyzers and test tooling (build-time only, nothing flows to a consumer).** Meziantou.Analyzer 3.0.340; AngleSharp 1.10.3 (test projects).

## [1.291.0] - 2026-11-14

The ten defects of ADC manual test Run 17.

**Breaking:** `IExternalAuthBroker.SignInAsync` (MMCA.Common.UI, `MMCA.Common.UI.Services.Capabilities.Auth`) returns `Task<ExternalSignInResult>` instead of `Task<bool>`, so a provider sign-in the server refused carries the server's error code to the Login page. `UnavailableExternalAuthBroker` and `MauiExternalAuthBroker` change with it. Only a consumer that implements or calls the broker is affected (none of ADC, Store or Helpdesk does): return `ExternalSignInResult.Success` or `ExternalSignInResult.Failed(errorCode)`, and read `Succeeded` where the `bool` was read. See [UPGRADING.md](UPGRADING.md).

### Added

- **`ExternalSignInResult`** (MMCA.Common.UI): `Succeeded`, `ErrorCode`, `Success` and `Failed(errorCode)`.
- **`E2eRenderMode.Resolve(IConfiguration, HttpContext)`** (MMCA.Common.UI.Web): `null` (static rendering) for a page marked `[ExcludeFromInteractiveRouting]`, otherwise the head's render mode. Apply it to `Routes` and `HeadOutlet` in `App.razor` (with a cascading `HttpContext`) so such a page stays static.

### Fixed

- **A signed-out visitor in Server mode reconnects after a connection drop on .NET 11** (MMCA.Common.API). .NET 11 SignalR runs the fallback authorization policy for a hub method that carries any attribute, with a `HubInvocationContext` resource, so Blazor's `ConnectCircuit` was refused "because user is unauthorized" and the reconnect dialog froze. `FallbackAuthorizationHandler` now exempts a hub invocation whose connection path is under an exempt prefix (`/_blazor`), exactly as it exempts the connection itself. The .NET 10 line is unchanged (it never ran the fallback per invocation).
- **The reconnect dialog falls back to resume, then reload, when the server refuses a rejoin** (MMCA.Common.UI `ReconnectModal.razor.js`) instead of freezing; a server it cannot reach still waits for the next retry.
- **`/Error` stays static after the interactive router takes over** (MMCA.Common.UI.Web): the page is `[ExcludeFromInteractiveRouting]`, so it keeps "Error." instead of flipping to "Page Not Found" (needs the `E2eRenderMode.Resolve` overload above in the host's `App.razor`).
- **A form body over the endpoint's request size limit answers 413** (MMCA.Common.API): a global resource filter, ordered after `[RequestSizeLimit]` and `[RequestFormLimits]`, reads the form before model binding for an action that binds a form or a form file, so the server's oversize refusal reaches `GlobalExceptionHandler` ("Payload Too Large") instead of becoming the 400 model-state error "Failed to read the request form". A malformed form still gets the 400 it got, and an action that binds no form is not touched.
- **List pages keep the page restored from a URL or the saved state** (MMCA.Common.UI `DataGridListPageBase`): MudDataGrid's `CurrentPage` setter and `SetSortAsync` load only after the grid's first load completes, so a page restored while that load was still running (a page awaiting lookups, a slow network) showed the first page's rows under the restored pager and saved `p=0`. The restore now reloads whenever it moved the page, also when it applied a restored sort.
- **Widening from the phone cards back to the grid keeps the page, the page size and the sort** (MMCA.Common.UI `DataGridListPageBase`), and the URL keeps `p` and `ps`.
- **The gateway accepts a non-ASCII `X-Correlation-ID`** (MMCA.Common.Gateway): `AddMmcaGateway` makes Kestrel read that one header as Latin-1 (chained in front of any selector the host set), so the correlation middleware replaces it with a generated id instead of Kestrel answering an empty 400.
- **The sign-in history and signed-in devices tables fit a phone card** (MMCA.Common.UI): their stacked rows wrap the value and the "this sign-in" chip, so Spanish at 320 px has no sideways scroll inside the card.
- **Passkey "Added" and "Last used" show the viewer's local date** (MMCA.Common.UI `PasskeysPanel`), through `ViewerTimeZone` like the sign-in history, not the UTC date.
- **A MAUI relaunch right after a theme switch paints the new theme from the first frame** (MMCA.Common.UI.Maui, MMCA.Common.UI): `MainPageBase` hands the natively saved mode to the WebView as a `MmcaTheme/dark|light` user agent token on Android, and `theme-prepaint.js` prefers it on the session's first page over the lazily flushed WebView storage.
- **A MAUI provider sign-in the server refuses shows the mapped refusal text** (MMCA.Common.UI, MMCA.Common.UI.Maui), for example the unverified-email wording, as the web flow does, instead of the generic "External sign-in did not complete".

## [1.290.0] - 2026-11-13

The 2026-11-13 NuGet audit plus one new architecture fitness base. No breaking change.

### Added

- **`CrossModuleReferenceTestsBase`** (MMCA.Common.Testing.Architecture) and `ArchitectureRules.CrossModuleReferencesMatchAllowlist`. Reads every `.csproj` under the repo's `Source/Modules` (`ModulesFolder`, overridable) and pins each `ProjectReference` from one module's project to ANOTHER module's project, in both directions, against the subclass's `AllowedCrossModuleReferences` (entries written `"{Module}.{Layer} -> {Module}.{Layer}"`): an undeclared reference fails, and so does an entry that matches no reference. It sees couplings the IL-based isolation rules cannot, such as an inlined `const` or a `global using` alias. The modules found on disk must equal the architecture map's modules, the map must declare at least one, and a module project outside `{RepoToken}.{Module}.{Layer}` is reported, so the fact cannot pass vacuously. A single-module app states an empty allowlist.

### Changed

- **Dependencies.** OpenTelemetry 1.21.0 (Api, OTLP exporter, Extensions.Hosting, Instrumentation.AspNetCore, Http and Runtime, Exporter.InMemory); AWSSDK 4.1.x (Core, DynamoDBv2, RDS, S3, SecretsManager, SNS); Microsoft.Data.SqlClient and Microsoft.Data.SqlClient.Extensions.Azure 7.1.2 (move them together); MudBlazor 9.13.0; StackExchange.Redis 3.4.35; Anthropic 13.8.0; Scalar.AspNetCore 2.21.0; Fido2 4.3.3; FirebaseAdmin 3.7.1; bunit 2.15.2 with AngleSharp 1.10.2.
- **Per-framework versions for the dotnet/extensions train and the OAuth providers.** Microsoft.Extensions.Http.Resilience, ServiceDiscovery, Caching.Hybrid, AI, AI.OpenAI and TimeProvider.Testing resolve 10.11.0 on `net10.0` and 11.0.0 on `net11.0`; AspNet.Security.OAuth.Apple and AspNet.Security.OAuth.GitHub resolve 10.1.0 and 11.0.0. The 11.x extensions assets would floor a `net10.0` consumer's `Microsoft.Extensions.*` runtime packages at 11.0.0, and OAuth 11.x ships `net11.0` assets only, so the .NET 10 line stays on 10.x.
- **Analyzers (build-time only, nothing flows to a consumer).** Meziantou.Analyzer 3.0.339, SonarAnalyzer.CSharp 10.36.0.15337 and StyleCop.Analyzers 1.3.180 (a trial of the first stable 1.3 build), with the shared `.editorconfig` baseline tightened where a full build measured zero violations and every catch-all documented with a `CA1031` pragma stating its reason.

## [1.289.0] - 2026-11-12

**Breaking:** two unused components are removed from MMCA.Common.UI. `PageStateScope` (`MMCA.Common.UI.Components.PageState`) and the `registerBfcacheHandler`/`unregisterBfcacheHandler` functions of `nav-interop.js` are removed with no replacement; no consumer used them. `MobileCardList<TItem>` (`MMCA.Common.UI.Components.Lists`) is removed; use `MobileInfiniteScrollList<TItem>`. `ClickableCard` is unchanged. See [UPGRADING.md](UPGRADING.md).

**Breaking:** `MMCA.Common.Application.Auditing.AuditTrailEntryDTO` is moved and renamed to `MMCA.Common.Shared.Auditing.AuditHistoryEntryDTO` (same members, same `required` set), and `IAuditTrailReader.GetForEntityAsync` returns `Task<IReadOnlyList<AuditHistoryEntryDTO>>`; the `MMCA.Common.Application.Auditing` namespace no longer exists. No consumer references the old type. Replace the `using`. See [UPGRADING.md](UPGRADING.md).

**Breaking (binary only):** `SetConcurrencyETag(object?)` moves from `EntityControllerBase<TEntity, TEntityDTO, TIdentifierType>` to `ApiControllerBase`. Source compatible: every existing call compiles unchanged, so a recompile is the whole fix. See [UPGRADING.md](UPGRADING.md).

**Breaking (MMCA.Common.Testing.Architecture):** `FormsConventionTestsBase.RequiredMarkers` now expects the `CreatePageBase` member names (`IsDirtyAccessor="() => IsDirty"`, `@ref="Form"`, `Result="SaveResult"`, `Messages="Form?.Errors"`; the `_isDirty`, `_saveResult` and `_form` markers are gone), and the new fact `AdminCreateForms_InheritCreatePageBase` requires every `*Create.razor` to derive from `CreatePageBase`. A consumer subclass is red until its create forms move to the base: rename `_isDirty` to `IsDirty`, `_form` to `Form`, `_saveResult` to `SaveResult` and `_cts.LifetimeToken()` to `PageToken`. Every create form moves in the same change as the upgrade: overriding `RequiredMarkers` does not satisfy `AdminCreateForms_InheritCreatePageBase`. See [UPGRADING.md](UPGRADING.md).

**Breaking (MMCA.Common.Aspire.Hosting):** `WithE2eForceServer(bool unlessAlso)`, `WithE2eRegistrationThrottleLift(bool alsoLiftWhen)` and `WithE2eGatewayRateLimitLift(bool alsoLiftWhen)` lose their parameter; the helpers read `E2E_FORCE_WASM` themselves. Fix: delete the argument; replace an inline `E2E_FORCE_WASM` parse with `ui.WithE2eForceWebAssembly()`; make App.razor use `E2eRenderMode.Resolve(Configuration)`. See [UPGRADING.md](UPGRADING.md).

### Added

- **`[PublicCachedReads(policyName)]`** (MMCA.Common.API, `MMCA.Common.API.Caching`). A controller convention for an entity controller: the inherited base reads (both `GetAllAsync` overloads, `GetAllForLookupAsync`, `GetByIdAsync`, inherited or overridden) get `[AllowAnonymous]` and `[OutputCache(PolicyName = ...)]` endpoint metadata, each only when the selector does not already carry one (an override's own `[OutputCache]` wins), and the by-id read gets the route name `ByIdRouteName ?? "Get{EntityName}ById"` unless an override declared one. The export, the writes and app-declared actions are untouched; nothing is added to the action filters. A controller not deriving from `EntityControllerBase` throws when the convention runs, and so does an overridden base read that declares its own `[Authorize]` or permission attribute without `[AllowAnonymous]`: the anonymous marker would otherwise replace that requirement silently, so a read that needs a gate belongs on a controller without the attribute. Authorization declared on the controller class (gated writes, public reads) is unaffected.
- **`[RefuseMachineClients]`** (MMCA.Common.API, `MMCA.Common.API.Authorization`). An authorization filter for a controller or an action where a person takes part (casting a vote, saving a bookmark, checking in). A machine client holds what its backing role holds, so an endpoint that asks only for a signed-in caller is open to every machine client; this attribute answers a request whose token carries `token_use` = `machine` with 403 (a problem response with the error code `MachineClients.EndpointRefused`) and lets every other caller through. Declared on a controller it covers every action, the permission-gated ones included. It adds nothing to the API description, and a controller that does not carry it is unchanged.
- **`[EvictOutputCache(params tags)]`** (MMCA.Common.API, `MMCA.Common.API.Caching`). A class- or method-level result filter: a write (not GET or HEAD) whose final status is 2xx evicts the tags before the response body, best effort through `TryEvictTagsAsync` under `CancellationToken.None`, after `[SupportsIfMatch]` rewrote a conflict to 412 (which evicts nothing). Each tag is evicted once per request (`EvictedTagsItemKey`). No `IOutputCacheStore` registered means nothing is evicted.
- **Conditional-write helpers on `ApiControllerBase`** (MMCA.Common.API). `HandleConditionalCommandAsync` (204) and `HandleConditionalCommandWithResponseAsync` (200 with the handler value and its `ETag`) read the `If-Match` token `[SupportsIfMatch]` decoded, build the command from it, dispatch it, await an optional `onSuccess` callback, and answer `HandleFailure` on failure. Without `[SupportsIfMatch]` they throw `InvalidOperationException` and the handler never runs. `SetConcurrencyETag` now resolves the token from the row's runtime type (cached per type), so any controller can use it.
- **Cursor paging on list endpoints** (MMCA.Common.Application, MMCA.Common.API). `IEntityQueryService.GetPageByCursorAsync(KeysetPageRequest, specification, ct)`, a default interface member answering `CursorPagingNotSupportedErrorCode` (500) for an implementation that predates it, overridden by `EntityQueryService` (sort column validated against the response contract and mapped through `DTOToEntityPropertyMap`). `[SupportsCursorPaging]` on a controller opts in to `GET {controller}/cursor` (`EntityControllerBase.GetCursorPageAsync`); a controller without it has no such endpoint and an unchanged OpenAPI document.
- **Change feed with tombstones** (MMCA.Common.Shared, MMCA.Common.Application, MMCA.Common.API). `EntityChange<TEntityDTO, TIdentifierType>` (`Id`, `IsDeleted`, `ChangedOn`, `Item`); `IEntityQueryService.GetChangesSinceAsync(since, cursor, pageSize, specification, ct)`, a default interface member answering `ChangeFeedNotSupportedErrorCode` (500), overridden by `EntityQueryService`: one keyset read over `(LastModifiedOn, Id)` ascending with the soft-delete filter lifted (the tenant filter stays), `since` inclusive and normalized to UTC, deleted rows as tombstones with no item. `[SupportsChangeFeed]` opts a controller in to `GET {controller}/changes` (`EntityControllerBase.GetChangesAsync`).
- **Bounded upload reads** (MMCA.Common.API, `MMCA.Common.API.Uploads`). `IFormFile?.ReadBoundedAsync(maxBytes, invalidUpload, ct)` returns `UploadedFileContent` (bytes, declared file name and content type) or a failure carrying exactly the caller's error for a missing, empty, oversize or truncated file; `IFormFile?.ReadCsvAsync(...)` adds CSV parsing and returns `CsvUpload` (the raw upload and the `CsvTable`), passing the reader's `Csv.Malformed` and `Csv.Empty` errors unchanged.
- **Import report** (MMCA.Common.Shared, `MMCA.Common.Shared.Imports`). `ImportReportDTO` (`DryRun`, `TotalRows`, `Added`, `Updated`, `Unchanged`, `Rejected`, `RowErrors`, never null), for an application to derive its own counts from; `ImportRowErrorDTO` with `FromError(error, lineNumber, column)`; `ImportConventions.DryRunFieldName` (`dryRun`) and the documented dry-run convention.
- **Audit-history endpoint base** (MMCA.Common.API, `MMCA.Common.API.Controllers.Administration`). `AuditHistoryControllerBase(reader, params auditedEntityTypes)` serves `GET {prefix}/{entity}/{key}?page=&pageSize=` as a bare array of `AuditHistoryEntryDTO`, newest first, with `AuditHistory.UnknownEntity` (404) and `AuditHistory.KeyRequired` (400) refusals; the class is gated on the new `AdministrationPermissions.ViewAuditTrail` (`audit:view`, MMCA.Common.Shared). A host mounts it with a one-line derived controller.
- **Audit-history panel and client** (MMCA.Common.UI), the UI half of the endpoint above. `services.AddAuditHistoryUI()` (once, after `AddUIShared`; `TryAddScoped`, idempotent) registers `IAuditHistoryUIService` (`MMCA.Common.UI.Services.Auditing`), whose `GetPageAsync(routePrefix, entityAlias, entityKey, page, pageSize, ct)` sends one bearer-authenticated, retried GET to `{routePrefix}/{alias}/{key}?page=&pageSize=` (alias and key escaped) and returns the bare array as `AuditHistoryEntryDTO`s, or a failed `Result` for a non-2xx answer or a transport fault. `AuditHistoryPanel` (`MMCA.Common.UI.Components.Auditing`) renders the entries over a `FetchPage(page, pageSize, ct)` delegate as a table (when in `DisplayTimeZone`, default UTC, with the zone name; who through `UserLabel`, or "System" for a null user; the change kind; the field through `PropertyLabel`; before; after), fetches nothing during prerender, offers "Load more" while a page comes back full (`PageSize`, default 20), shows the shared empty and retry states, and cancels its fetch on `ReloadAsync()` and on dispose. The panel is opt-in; nothing in the framework renders it. New shared resource keys under `AuditHistory.*`.
- **Offline write queue (`IOfflineWriteQueue`, `AddOfflineWriteQueue`, `AddOfflineWriteHandler`, `OfflineWriteNotifier`)** (MMCA.Common.UI, `MMCA.Common.UI.Services.Offline`). A durable queue of writes made offline, kept as one list in the device's `ILocalCacheStore` (`IsAvailable` is false on Blazor Server) and scoped to the signed-in user. `EnqueueAsync(kind, payload, options)` stamps an id, an idempotency key (supplied or a new GUID), the payload as web JSON, the user, the time and an optional row version (`PendingWrite.IfMatch` formats it as the weak ETag) and coalesce key, refusing with `OfflineWrites.Unavailable` or `OfflineWrites.QueueFull`; `CancelPendingAsync(coalesceKey)` drops writes that cancel each other out. `ReplayAsync` (single flight, online only, also started when the device reconnects) walks the user's writes oldest first through the `IOfflineWriteHandler` registered for each kind: success settles `Completed`; a transport failure, timeout, unexpected, too-many-requests or unauthorized error keeps the write with one more attempt and stops the pass; a conflict settles `Conflict`; any other failure settles `Rejected`; a write without a handler is kept; a write older than `MaxAge` settles `Expired` unsent. The server keeps idempotency replays for 24 hours, so `MaxAge` defaults to 24 hours. `WriteSettled` and `PendingChanged` report changes. `OfflineWriteNotifier`, rendered by Common's `MainLayout` right after `OfflineBanner`, drains the queue on its first interactive render and toasts conflicts, refusals and expiries (`Describe` overrides the text, `ShowCompleted` adds a success toast); with no queue registered it does nothing. Signing out clears the store, and with it the queue. New shared resource keys under `OfflineWrites.*`.
- **Strongly typed identifiers at design time** (MMCA.Common.Infrastructure). `DesignTimeDbContextOptions.StronglyTypedIdAssemblies` and `AddStronglyTypedIdAssembly(assembly)` (deduplicating, chainable) name the assemblies whose strongly typed identifiers (ADR-115) the design-time model maps; when the list is not empty, `DesignTimeDbContextHelper` registers a `StronglyTypedIdRegistry` over them, as `AddStronglyTypedIds` does at runtime, so `dotnet ef` can map a wrapped key. An empty list (the default) builds the model exactly as before.
- **`EnumerationNameValueConverter<TEnumeration>`** (MMCA.Common.Infrastructure, `MMCA.Common.Infrastructure.Persistence.Conversions`). Stores an `Enumeration<TEnumeration>` member as its `Name` and reads it back through `FromName` (case-insensitive), so a text column that holds a CLR enum's names keeps its type and its stored values when the enum becomes a smart enumeration. The read leg follows the `EnumerationValueConverter` contract: an unknown name materializes as `null`.
- **Two controller convention rules** (MMCA.Common.Testing.Architecture). `ArchitectureRules.ReadOverridesDoNotRedeclarePublicCaching` and `ArchitectureRules.ConditionalActionsDoNotRedeclarePreconditionResponses`, each run over module API layers by a new `ControllerConventionTestsBase` fact (below).

- **`Error.For<TTarget>(source)`** (MMCA.Common.Shared). Returns a copy of the error with `Source` set to `source` and `Target` set to `typeof(TTarget).Name`, the same result as `WithSource(source).WithTarget(typeof(TTarget).Name)` in one call, with no validation. The generic CRUD handler bases (`MutateEntityHandlerBase`, `ChildEntityHandlerBase`, `DeleteEntityHandler`) now build their not-found errors with it; the `Source` and `Target` they report are unchanged.
- **`ICacheInvalidating<TEntity>` and `EntityCachePrefix`** (MMCA.Common.Application). A command that implements `ICacheInvalidating<TEntity>` and declares no `CachePrefix` evicts `"{typeof(TEntity).FullName}:"`, the prefix the generic CRUD commands already default to, supplied as a default interface member of the non-generic `ICacheInvalidating` the caching decorator reads. `EntityCachePrefix.For<TEntity>()` and `EntityCachePrefix.For(Type)` build that prefix; `UpdateEntityCommand` and `DeleteEntityCommand` now initialize their settable `CachePrefix` from it (same value, same empty-string opt-out). Existing `ICacheInvalidating` commands keep working unchanged.
- **`CacheInvalidationConventionTestsBase`** (MMCA.Common.Testing.Architecture). One fact: every concrete `ICacheInvalidating` implementer in the mapped Application assemblies (framework and module) implements `ICacheInvalidating<TEntity>` and declares no `CachePrefix` of its own, or is named in the overridable `AllowedCustomPrefixTypes` (empty by default; an open generic definition exempts its closed forms, and a type deriving from an allow-listed type is exempt). The failure names each offending type. MMCA.Common subclasses it, allow-listing the generic `UpdateEntityCommand` and `DeleteEntityCommand`, whose settable prefix is the per-instance opt-out; a consumer that subclasses the base and derives its own commands from those keeps that exemption.
- **`CreatePageBase` and `CreateSubmitOptions`** (MMCA.Common.UI, `MMCA.Common.UI.Pages.Common`). The base for an admin create form owns `Form` (bound with `@ref="Form"`), `IsSaving`, `IsDirty` with `MarkDirty()`, `SaveResult` (fed to `<ErrorSummary Result="SaveResult">`) and `SubmitAsync(saveAsync, onCreated, options)`: it validates the form (a warning toast with the validation message when invalid), runs the optional `PreCheck` (a non-null message is shown as a warning and stops the submit), saves with `PageToken`, and on success clears `SaveResult` and the dirty flag before calling `onCreated`, so a navigation there is not blocked by the unsaved-changes guard. A failure keeps the result in `SaveResult` and raises the composed failure toast through `options.Localizer` unless `ToastOnFailure` is false; a cancel returns false and any other exception propagates. `IsSaving` is false again on every path, and the base raises no success toast. The page keeps its model and its service call.
- **`CancellablePageBase`** (MMCA.Common.UI, `MMCA.Common.UI.Pages.Common`). The page-token base shared by `DetailPageBase` and `CreatePageBase`: `PageToken` is cancelled when the page is disposed and stays readable (already cancelled) afterwards; an override of `Dispose(bool)` releases its own resources and then calls the base, which cancels and disposes the source once.
- **`DataGridListPageBase.MobilePageFetcher` and `OnBeforeFetchAsync`** (MMCA.Common.UI): one fetch method and one filter callback now serve both the grid and the phone list. `MobilePageFetcher(fetchAsync, additionalFilters, defaultSortColumn, defaultSortDirection, afterFetchAsync)` returns the `MobileInfiniteScrollList.FetchPageResult` delegate: a fresh ordinal filter bag per call filled only by the callback, the page and size passed through, the sort column with `"asc"`/`"desc"` (or no sort when the column is blank), the `Result` returned unchanged with no toast and no page state change, and `afterFetchAsync` run with the items on success only. The virtual `OnBeforeFetchAsync(cancellationToken)` (no-op by default) is awaited before the filter bag is built, by that delegate and by `LoadServerDataAsync`, `LoadVirtualizedServerDataAsync` and `LoadMobileDataAsync` with the fetch's token; a throw there is reported like a failed fetch. The persisted pre-render shortcut does not call it, and a page that uses neither sends exactly the requests it sent before. `UserAdminList` adopts the helper for its phone list (same filters, `Email` ascending).
- **`ListPageShell<TItem>` and `RowLinkCell`** (MMCA.Common.UI, `MMCA.Common.UI.Components.Lists`). The shell renders what every admin list page hand-copied: the `PageHeader` with the cancel-loading button (`IsLoading`, `OnCancelLoading`, overridable label and accessible name) followed by `HeaderActions`, a search row (`SearchText`/`SearchTextChanged`, debounced, `list-search-field`) holding the page's `Filters`, then either the `MudDataGrid` (`ServerData`, `@bind-CurrentPage`, `RowsPerPage`, `Dense`, `Columns`, `ListNoRecordsContent` whose Retry reloads the grid unless `OnRetry` is set, a pager with `PageSizeOptions` defaulting to 5, 10, 25, 50, 100) or, when `IsMobile`, the `MobileInfiniteScrollList` (`MobileFetch`, `CardTemplate`, `OnCardClick`, `MobilePageSize`), and a `DeleteConfirmation` unless `ShowDeleteConfirmation` is false. It holds no paging, filter, sort, loading or persistence state; the page reaches the rendered parts through `Grid`, `MobileList` and `DeleteDialog`. `RowLinkCell` renders a grid cell's link to the row's detail page (`MudLink` with `Href`, inherited colour, no underline). New shared resource keys `List.Aria.CancelLoading` and `List.Search.Placeholder`.
- **Outbound webhooks** (MMCA.Common.Domain, MMCA.Common.Shared, MMCA.Common.Application, MMCA.Common.Infrastructure, MMCA.Common.API). Opt-in, off by default. `services.AddWebhookEvent<TEvent>(name)` publishes an integration event as a webhook type (lower-case dotted names, `"*"` subscribes to all); `services.AddWebhooks(configuration)` (`MMCA.Common.Infrastructure.Webhooks`) binds `Webhooks:*` (`Enabled`, `DataSourceName`, `TimeoutSeconds`, `MaxPayloadBytes`, `PreviousSecretGraceHours`, `MaxSubscriptionsPerTenant`, `AllowInsecureTargetsInDevelopment`) and registers the EF store, the tenant-scoped `IWebhookSubscriptionService`, the DNS target validator, the data-protection secret protector and the `MMCA.Webhooks` client; `pipeline.AddWebhookDelivery()` registers the decorated `DeliverWebhookInternalCommand` handler (`MMCA.Webhooks.Deliver.v1`). Each matching subscription gets one internal-command row per event, scheduled in one transaction, with a deterministic `webhook-id`; the POST carries the Standard Webhooks envelope and `webhook-id`/`webhook-timestamp`/`webhook-signature` headers (`WebhookSignature` signs and verifies, a rotated secret keeps signing during its grace period). `OutboundAddressPolicy` (`MMCA.Common.Infrastructure.Http`) refuses private, loopback, link-local, multicast and platform-endpoint addresses, and every IPv6 address outside global unicast `2000::/3` or inside it in the Teredo, 6to4 or a documentation prefix, at validation and again at connect time (each checked address is tried in order), the scheme rule is re-applied at send time, redirects are never followed, and a 410 disables the subscription. The `MMCA.Webhooks` client clears every host-default handler (so the internal-command queue is the only retry and failure policy), removes its loggers and propagates no trace headers; a refusal records a fixed `LastFailure` with no address in it. Deliveries run in a dedicated lane, up to `Webhooks:DeliveryConcurrency` (default 4) deliveries at once per replica, never two to one subscription at once, and no lane batch starts a delivery after `Webhooks:TimeoutSeconds` (rows that never started are released uncharged and are due again at once), so a slow or failing receiver never delays the shared internal-command queue; a failing subscription is cooled down for `Webhooks:ReceiverCooldownSeconds` (default 60) and its deliveries due meanwhile fail fast, each spending one attempt; the lane reports on `internal_commands.lane.*`, and `MaxSubscriptionsPerTenant` is a soft limit. `WebhookSubscription` maps to `dbo.WebhookSubscriptions` only while `Webhooks:Enabled` is true on that source (`DesignTimeDbContextOptions.EnableWebhooks` for migrations). `WebhookSubscriptionsControllerBase` (`webhooks:manage`, new `AdministrationPermissions.ManageWebhooks`) lists, creates, updates, rotates, disables, enables and deletes subscriptions, answering 404 while the feature is off. See UPGRADING.
- **Process-manager primitive** (MMCA.Common.Domain, MMCA.Common.Application, MMCA.Common.Testing.Architecture). `ProcessManagerAggregateRoot<TId>` (behaviour only: `GetLastTransitionOn()`, `DecideTimeout(timeout, utcNow)`), `ProcessTimeout` and `ProcessTimeoutDecision` (`MMCA.Common.Domain.ProcessManagers`); `IProcessTimeoutCommand<TId>`, `IProcessTimeoutScheduler`/`ProcessTimeoutScheduler` (arms a timeout through the `runAt` overload of the internal command scheduler), `ProcessTimeoutHandlerBase<TCommand, TProcess, TId>` (loads tracked, lets the aggregate decide, saves once, treats a lost concurrency race as handled, reports through `OnHandled`), `ProcessDomainEventHandlerBase<TEvent, TProcess, TId>` (one scope and one transaction per event, the step owns its saves, a failed step throws `ProcessStepFailedException` by default) and `services.AddProcessManagers()` (`MMCA.Common.Application.ProcessManagers`); `ProcessTimeoutConventionTestsBase` (every timeout command declares a stable `[InternalCommandName]` and has exactly one handler, and the scan finds at least `MinimumTimeoutCommands`, default 1, so the rules cannot pass vacuously). A `NotYetDue` timeout completes its row without re-arming, so each step that still wants the timeout schedules it again and a host keeps a reconciliation sweep. No table, no migration, nothing registered by `AddApplication`. See UPGRADING.
- **MMCA.Common.ServiceHost (new package): `AddMmcaServiceHost` / `UseMmcaServiceHostAsync`.** `builder.AddMmcaServiceHost(MmcaServiceHostOptions)` registers the start-up list every extracted service host repeats, in one order: the configuration-source callback, `ConfigureEndpointsWithHealthProbe(Protocols, RedeclareCleartextEndpoint)`, `AddCommonSerilog(LogFilePath)`, `AddServiceDefaults()`, the after-service-defaults callback, Redis caching (`UseRedisOutputCaching` adds the Redis output cache) and the two-level cache, the module host (`ModuleAssemblies`, logging through a bootstrap logger factory), the infrastructure health checks with a required database, CORS, API versioning and rate limiting from configuration, the output cache (no-cache base policy, then `ConfigureOutputCache`), response compression, the OpenAPI 3.1 pin on the `v1` document with `AddCommonOpenApi`, forwarded JWT validation or in-process token validation (`ServiceHostAuthentication`), the exception handlers, `AddInfrastructure`, `AddAPI`, the services callback, the broker-transport callback, the application pipeline (body: `ConfigurePipeline`), `AddGrpcServiceDefaults` and the per-module health checks; it returns `MmcaServiceHost`. The host keeps its own `builder.Services.AddOpenApi();` line in Program.cs (before or after the call), because the OpenAPI XML-comment generator attaches a project's controller summaries only at an `AddOpenApi` call site compiled in that project; the pin makes that bare call emit 3.1. `app.UseMmcaServiceHostAsync(host)` throws `InvalidOperationException` naming `AddOpenApi` when the host never made that call, then initializes the database (skipped only for the Development design-time run), maps the health endpoints, applies `UseCommonMiddlewarePipeline()`, maps the OpenAPI document and, in Development only, gRPC reflection, and disposes the bootstrap logger factory when the application stops. Cloud-neutral: vendor calls arrive as callbacks (`EnforceServiceHostLayerBoundary`, `CloudVendorIsolationTests`).
- **MMCA.Common.UI.Web: `AddMmcaBlazorWebHost` / `UseMmcaBlazorWebPipeline` / `GetMmcaRazorComponentAssemblies`** (`MMCA.Common.UI.Web.Hosting`). The composed Blazor Server + WebAssembly head: the shared registration list (configuration sources, Serilog, service defaults, Razor components with server circuits, bounded circuits, the UI rate limiter, MudBlazor, the shared UI services, the session cookie pair, the trusted-caller header, session-cookie authentication, the authorization policies, token storage, the same-origin proxy, the state provider, the form factor, the Blazor CSP and the security headers), the shared pipeline (the UI rate limiter directly after the security headers, ahead of the exception handler and the `/not-found` re-execute) and the ordered, de-duplicated additional-assembly list. Head-specific parts arrive through `MmcaBlazorWebHostOptions` and `MmcaBlazorWebPipelineOptions`; render-mode registration stays per head.
- **MMCA.Common.Azure.Startup (new package).** Key Vault configuration, the Azure Monitor exporter and the Blob + Key Vault DataProtection key ring, in namespace `MMCA.Common.Azure`, with no persistence or messaging dependency (`EnforceAzureStartupBoundary`, `AzureStartupPackageBoundaryTests`), for a gateway or any host that needs only start-up wiring.
- **Per-service AppHost extension** (MMCA.Common.Aspire.Hosting). `service.WithMmcaServiceInfrastructure(database, logicalName, cache, mailServer, attachBroker, profile, probeEndpointName)` applies the data source, the cache reference, the broker, the waits (database, broker, cache, mail), the liveness probe chosen by `ServiceEndpointProfile` (`Http2Only`: the h2c check; `Mixed`: the stock HTTP check) and external endpoints, and references no project resource.
- **`WithUiLinks` and `WithIssuer`** (MMCA.Common.Aspire.Hosting, `IdentityLinkExtensions`). `identity.WithUiLinks(ui)` sets `OAuth__UIBaseUrl` and the reset-password, email-confirmation and sign-in-link URLs from the UI's https endpoint; `identity.WithIssuer(gateway)` sets `Jwt__Issuer` to the gateway's https endpoint. Neither adds a reference or a wait. MMCA.Common.API gains `OAuthControllerBase.UIBaseUrlConfigKey` (`OAuth:UIBaseUrl`), which the OAuth callback now reads.
- **Service-token signing key helpers** (MMCA.Common.Aspire.Hosting, `ServiceTokenExtensions`). `builder.AddServiceTokenSigningKey(name = DefaultSigningKeyParameterName)` adds the generated (64 letters and digits), secret, persisted parameter `grpc-service-token-signing-key`; `service.WithServiceTokenSigningKey(signingKey)` sets `Grpc__ServiceToken__SigningKey`.
- **Forced WebAssembly for local runs** (MMCA.Common.Aspire.Hosting, MMCA.Common.UI.Web). `ui.WithE2eForceWebAssembly()` writes `E2E__ForceWebAssembly=true` when `E2E_FORCE_WASM` reads `true` (constants `E2eForceWebAssemblyTriggerVariable`, `E2eForceWebAssemblyConfigurationKey`); `E2eRenderMode.Resolve(configuration)` (`MMCA.Common.UI.Web.Hosting`, keys `ForceWebAssemblyKey`, `ForceServerKey`) returns InteractiveWebAssembly, else InteractiveServer, else InteractiveAuto.
- **`ServiceHostTestFactory<TProgram>`** (MMCA.Common.Testing, `MMCA.Common.Testing.Fixtures`). The base for a per-service integration test factory: `ConfigureWebHost` is sealed and applies, in order, the `Testing` environment (`TestingEnvironmentName`), `Authentication:JwtBearer:RequireHttpsMetadata=false`, the `ConfigureHost(builder)` hook, then one test-services callback that re-points the `Bearer` scheme at the committed test key when `Audience` is set (default null), neutralizes the global rate limiter under `RateLimiterPartitionName` (default `integration-tests`, null leaves the limiter alone) and finally calls `ConfigureTestServices(services)`, so a fake registered there wins over the host's registration. `CreateHost` is not overridden and no environment variable is touched.
- **`ReplaceWithFake`** (MMCA.Common.Testing, `MMCA.Common.Testing.Support.ServiceCollectionFakeExtensions`). `services.ReplaceWithFake<TService, TFake>()` removes EVERY unkeyed `TService` registration and appends `TFake` with the lifetime of the last one (the one DI resolves); `ReplaceWithFake<TService, TFake>(lifetime)` takes the lifetime; `ReplaceWithFake<TService>(instance)` registers a singleton instance. A service the host never registered throws `InvalidOperationException` naming it ("never registered"), leaving the collection unchanged; keyed registrations are neither removed nor counted.
- **Dependency-outage test base** (MMCA.Common.Testing.Aspire, `MMCA.Common.Testing.Aspire.Outages`). `DependencyOutageTestBase<TFixture>.RunOutageAsync(DependencyOutageScenario)` stops a dependency resource through the orchestrator's stop command and asserts the service's probes: a `Database` outage fails `/health` and `/health/ready`, a `Broker` or `Cache` outage fails `/health` while `/health/ready` stays 200, and `/alive` stays 200 throughout; it then starts the resource, asserts recovery and, for a broker outage with `OutboxDatabaseResourceName`, that a row written during the outage was pending and drains (`CountPendingOutboxMessagesAsync`, SQL Server `dbo.OutboxMessages` by default, overridable). Budgets in `DependencyOutageBudget` (2 min state change, 90 s probe, 3 min drain). A database outage recovers only when the stopped resource keeps its files across a stop and start, or the service rebuilds its own schema, because Aspire recreates the container on start. The sample AppHost gains an outage scenario (`--SampleAppHost:Outage=true`: SQL Server, RabbitMQ and the sample service with a real outbox and a schema keeper) exercised by `SampleOutageTests`; the `apphost-testing` CI job now needs Docker and has 40 minutes.
- **Opt-in gateway connect retry** (MMCA.Common.Gateway). `MmcaGateway:Retry` (`GatewaySettings.Retry`, `GatewayRetrySettings`: `Enabled` false, `MaxRetryAttempts` 1 in 1 to 3, `Delay` 200 ms up to 5 s). When enabled, `AddMmcaGateway` replaces YARP's forwarder client factory with one whose outermost handler retries a body-less GET or HEAD whose attempt failed with a name resolution, connection or TLS failure; never a POST, never a body, never a response. A spent budget rethrows the last failure unchanged, so YARP still answers 502. A host that registered its own `IForwarderHttpClientFactory` fails registration when the retry is on.
- **`AddAwsTelemetryExporter()`** (MMCA.Common.Aws), the AWS twin of the Azure Monitor and Google Cloud exporters. Gated on `AwsTelemetry:Region`; exports traces to the X-Ray OTLP endpoint and, when `AwsTelemetry:LogGroup` and `AwsTelemetry:LogStream` are set, logs to the CloudWatch Logs OTLP endpoint, every request signed with AWS Signature Version 4 on both send paths over a fixed header set (`host`, `content-type`, the signer's `x-amz-*` headers and, for logs, `x-aws-log-group` and `x-aws-log-stream`). Credentials are static keys from `AwsTelemetry:AccessKeyId`/`SecretAccessKey`, else the default credential chain, resolved once while the host starts (a failure there logs one Warning and never fails the host) and otherwise by the export itself, synchronously on the exporter's own thread; a failed resolution is retried on the next export. When no credential resolves or signing throws, nothing is sent, the handler answers 401 and logs one Warning per kind of failure with the exception type and message, so no unsigned request leaves the process. The default endpoints are for the commercial `aws` partition; a host in the China or GovCloud partitions sets `AwsTelemetry:TracesEndpoint` and `AwsTelemetry:LogsEndpoint`. Metrics are left to an ADOT collector. Must run after `AddServiceDefaults()`. `HostIntegrationNames.AwsTelemetryExporter` (MMCA.Common.Aspire) and a start-up tripwire row: `AwsTelemetry:Region` set without the call fails the host. The signature, headers, gating and wiring are covered by tests against the SDK signer and a loopback receiver; the call has not been exercised against live X-Ray or CloudWatch Logs endpoints. `AWSSDK.Core` is now a direct reference (4.0.102.19).
- **`AddAzurePostgreSqlEntraAuthentication(configuration)`** (MMCA.Common.Azure). With `AzurePostgreSql:EntraAuthentication:Enabled` true, every PostgreSQL data source logs in to Azure Database for PostgreSQL with a Microsoft Entra access token (scope `https://ossrdbms-aad.database.windows.net/.default`, `DefaultAzureCredential`) through Npgsql's periodic password provider, refreshed every four minutes; a configured PostgreSQL connection string that does not require TLS fails registration naming its key. `HostIntegrationNames.AzurePostgreSqlEntraAuthentication` (MMCA.Common.Aspire) and a start-up tripwire row: the key parsed true without the call fails the host (`false` or blank never trips it), and a value that is neither blank nor a boolean fails the host naming the key and the accepted values.

### Changed

- **`MachineClientAdmin` says when machine clients are not enabled** (MMCA.Common.UI). Every machine-client route answers 404 while `MachineClients:Enabled` is false on the server, and the component showed its generic load failure with a Retry that could never succeed. When the list load answers not found it now renders one notice (resource key `NotEnabled`, `data-testid="machine-clients-not-enabled"`) in place of the create form and the list, so a host can ship the page with the feature switched off. Any other load failure renders as before.
- **Dependency health checks time out** (MMCA.Common.Aspire). Every check `AddInfrastructureHealthChecks` registers (SQL Server, PostgreSQL, SQLite, Redis, RabbitMQ) times out after `HealthChecks:CheckTimeoutSeconds` (`HealthReportCacheOptions.CheckTimeoutSeconds`, 5 by default, 1 to 60; a value outside the range fails registration naming the key) and then reports its failure status, so a dependency that holds the connection without answering turns `/health` 503 within `CacheSeconds` plus the timeout; readiness is unchanged, since the optional broker and cache checks stay excluded from it. The RabbitMQ check also bounds its own connection attempt by the same value. A host whose dependency legitimately needs longer raises it.
- **MMCA.Common.Azure.Startup references `Azure.Storage.Blobs` directly** so a host on that package alone resolves the pinned Blob SDK (12.30.1) instead of the 12.26.0 the DataProtection Blobs package floors at; `EnforceAzureStartupBoundary` is now an allow-list (MMCA.Common.Aspire and MMCA.Common.Shared only).
- **`[SupportsIfMatch]` documents 412 and 428** (MMCA.Common.API). As an action and controller model convention it appends a Problem Details `412 Precondition Failed` and `428 Precondition Required` response type after the action's own, each only when neither the action nor its controller declares that status. An action that already declares both documents exactly as before; runtime behaviour is unchanged. See [UPGRADING.md](UPGRADING.md) for deleting the hand-written pair.
- **`ControllerConventionTestsBase` gains two facts** (MMCA.Common.Testing.Architecture). `ReadOverrides_ShouldNotRedeclare_PublicCaching` (no module controller overrides a base read only to add `[AllowAnonymous]` or `[OutputCache]`) and `ConditionalActions_ShouldNotRedeclare_PreconditionResponses` (no module action carrying `[SupportsIfMatch]` declares 412 or 428 by hand). A consumer that subclasses the base is red until it adopts `[PublicCachedReads]` and deletes the hand-written 412/428 pairs.
- **`AnonymousEndpointTestsBase` reads `[PublicCachedReads]`** (MMCA.Common.Testing.Architecture). A scanned type carrying the attribute itself reports `{Type}.GetAllAsync`, `{Type}.GetAllForLookupAsync` and `{Type}.GetByIdAsync`, the identifiers a deleted attribute-only override produced, so an existing allow-list stays valid; the attribute anywhere in a type's base chain counts as an authorization decision.
- **The push-notification DTO projection is one class** (MMCA.Common.Application). `PushNotificationDTOProjector` is now itself the Mapperly `[Mapper]`, with `ProjectTo` a generated partial instance method; the internal static `PushNotificationDTOProjection` class is removed. No public API change, and the projected values are unchanged. The `IEntityDTOProjector` documentation example shows the same one-class form.
- **`DetailPageBase` derives from `CancellablePageBase`** (MMCA.Common.UI). `PageToken`, `Dispose()` and `Dispose(bool)` are now inherited from the new base instead of declared on `DetailPageBase`; its `Dispose(bool)` override releases the load guard and then calls the base. Source and binary compatible: a derived page that reads `PageToken` or overrides `Dispose(bool)` compiles and behaves unchanged.
- **MMCA.Common.Azure: Key Vault, Azure Monitor and DataProtection extensions moved to MMCA.Common.Azure.Startup (same namespace, type-forwarded; no source change).** `MMCA.Common.Azure` references the new package, so a host on the full adapter still gets all three calls. The start-up tripwire messages now say "Reference MMCA.Common.Azure.Startup (or MMCA.Common.Azure, which includes it)".

### Fixed

- **The offline write queue retries by itself while online** (MMCA.Common.UI). A write queued while the device reported online (an online request failed in transit) waited for the next connectivity change or app start; the queue now keeps one retry timer on its `TimeProvider` while the current user has a replayable write and the device is online, 5 seconds after the write is queued or a pass settles a write, doubling after each pass that settles nothing up to 5 minutes, and removes it when the queue empties, the device goes offline or the queue is disposed, so an idle or offline queue holds no timer.
- **An offline replay pass does not send a write cancelled after the pass started** (MMCA.Common.UI). A pass read the queue once and sent every entry of that snapshot, so a write removed by `CancelPendingAsync` while an earlier entry's request was still running was sent anyway. The pass now re-checks, under the queue's semaphore, that each entry is still stored before it expires or sends it, and skips it otherwise. A write cancelled while its own request is in flight still lands. The `IOfflineWriteQueue.IsAvailable` summary no longer says the queue is unavailable on Blazor Server: it is available on any host that registered a device store, which `AddBrowserDeviceCapabilities` does for Blazor Server and WebAssembly alike.
- **The RabbitMQ health check reuses one connection instead of opening one per probe round** (MMCA.Common.Aspire). The `AspNetCore.HealthChecks.Rabbitmq` check never disposes the connection its factory returns, so every successful probe round of `AddInfrastructureHealthChecks` left one AMQP connection open on the broker. The factory now hands out a single connection held by a singleton: created under `HealthChecks:CheckTimeoutSeconds` with one creation at a time, replaced only once it is no longer open (the old one is disposed), never cached when creation fails, and closed when the host stops.
- **EF's model cache key now covers the gated tables and the declared identifier wrappers** (MMCA.Common.Infrastructure). `DataSourceModelCacheKeyFactory` keyed an `ApplicationDbContext` model by context type, data source name and design time only, while nine tables (scheduled jobs, audit trail, refresh sessions, permission grants, view-as grants, feature-flag overrides, passkeys, machine clients, webhook subscriptions) are mapped only when their gate is on and `StronglyTypedIdRegistry` adds a conversion per declared wrapper. Two contexts of one type on one source that differed in a gate or in the wrapper set shared whichever model was built first. The key now also carries the nine gates and the registry's identifier types (by assembly-qualified name, so two registries that declare the same types still share one model). A host has one configuration, so a running host is unaffected; a process that builds differently gated models, such as design-time model tests, now gets the right model for each.
- **A webhook lane cooldown runs from the failed attempt** (MMCA.Common.Infrastructure). The lane opened a receiver's cooldown when it settled the failed row, after the failure write and any charges of other receivers that ran in between, so the cooldown could end later than the clamp to the shortest retry span assumes. It now opens at the instant the attempt failed.
- **The fail-closed audience rule counts composed service hosts** (MMCA.Common.Testing.Architecture). `ArchitectureRules.ForwardedJwtBearerAudienceIsFailClosed` (run by `ForwardedJwtAudienceTestsBase`) now counts an `AddMmcaServiceHost` call that does not select `ServiceHostAuthentication.TokenIssuer` toward the `MinimumForwardedJwtHosts` floor, alongside direct `AddForwardedJwtBearer` calls (still checked for the guard and for a `??` fallback), so a consumer whose hosts adopted the composed host no longer fails the floor with zero calls found.

## [1.288.0] - 2026-11-11

### Added

- **`net11.0` platform targets in MMCA.Common.UI.Maui.** The package now carries `net11.0-android`, `-ios`, `-maccatalyst` and `-windows10.0.19041.0` beside the four `net10.0` ones, so a MAUI head on either .NET version finds its assets. The `net11.0` targets depend on MAUI 11.0.10, CommunityToolkit.Maui 17.0.0 and Xamarin.AndroidX.Biometric 1.1.0.33; the `net10.0` targets are unchanged (MAUI 10.0.130, 16.0.0, 1.1.0.30). No source change and no API change. **A head that moves to `net11.0-android` compiles against Android API 37**: a `TargetPlatformVersion` of 36.0 is rejected by the .NET 11 Android workload (NETSDK1140), so review the head's target API level when it moves.

## [1.287.0] - 2026-11-11

Security patch release for the 2026-11-10 Microsoft advisories, plus two opt-in or framework-conditional additions. No breaking change.

### Security

- **ASP.NET Core 10.0.15** (CVE-2026-114147, GHSA-wr8v-9x5q-ggcm, high, denial of service). On `net10.0` the packages now depend on ASP.NET Core, `Microsoft.Extensions.*` and EF Core 10.0.15 (was 10.0.14); `net11.0` was already on the patched 11.0.0. **A `net10.0` host must also move its runtime image to 10.0.15**: the advisory covers the shared runtime, not only the packages.
- **Aspire 13.6.5** (CVE-2026-120006, GHSA-f7vh-h5g3-7jrh, high, elevation of privilege in `Aspire.Hosting`). Every Aspire pin moves from 13.6.4; a consumer AppHost should move its own `Aspire.Hosting.*` pins and `Aspire.AppHost.Sdk` to match.
- **`Microsoft.AspNetCore.WebUtilities` 2.3.14** (CVE-2026-118750, GHSA-6527-9fp8-r4x6, moderate, denial of service). MMCA.Common.UI lifts it directly, because `Microsoft.AspNetCore.Mvc.Core` 2.3.14 still resolves the vulnerable 2.3.12.
- **`System.Formats.Cbor` 10.0.15 / 11.0.0** (CVE-2026-118747, GHSA-vmv3-wvjp-wqpj, moderate, denial of service in the CBOR reader). MMCA.Common.Passkeys lifts it directly off the 9.0.0 that Fido2 resolves.

### Added

- **`PushNotifications:CloseConnectionsOnTokenExpiry`** (MMCA.Common.Infrastructure, MMCA.Common.API; off by default). When on, `MapNotificationHub()` has the server close a hub connection when the access token it was authenticated with expires. The shipped client reconnects at once with a fresh token; a user who was locked, lost a role or signed out everywhere cannot obtain one and is refused, so an open connection no longer outlives a revoked session by more than one token lifetime. It needs neither negotiation nor a sticky ingress: each replica enforces it on the connections it holds.

### Changed

- **Zstandard response compression on .NET 11** (MMCA.Common.API). `AddCommonResponseCompression()` registers ASP.NET Core 11's `ZstandardCompressionProvider` ahead of Brotli and Gzip, so a `net11.0` host answers a client that accepts `zstd` with `Content-Encoding: zstd`. A `net10.0` host is unchanged (Brotli, then Gzip), and so is the middleware order. No public API change.

## [1.286.0] - 2026-11-10

Every package now ships for .NET 10 and .NET 11 from one source tree. No public API changes: the surface is identical on both target frameworks.

### Added

- **`net11.0` assets in every package** (all packages except MMCA.Common.UI.Maui, which stays on its four `net10.0` platform targets for now). Each `.nupkg` carries `lib/net10.0` and `lib/net11.0`; a consumer gets the one matching its own target framework and changes nothing. The target frameworks are named once, in `build/Frameworks.props`, which also states the rules for version-specific code (`#if NET11_0_OR_GREATER` only, with the existing code as the `#else` branch).

### Changed

- **Per-framework dependency versions.** On `net11.0` the packages depend on ASP.NET Core and `Microsoft.Extensions.*` 11.0.0 and on `Microsoft.OpenApi` 3.11.0; on `net10.0` they stay on 10.0.14 and 2.13.0. Entity Framework Core stays on 10.0.14 for BOTH frameworks: the only `Npgsql.EntityFrameworkCore.PostgreSQL` 11 build is a release candidate that pins EF Core to that exact candidate. EF Core 10 runs on the .NET 11 runtime.
- **Built with the .NET 11 SDK and C# 15.** `global.json` pins SDK 11.0.100 and `LangVersion` is `15.0` instead of `preview`. A consumer building MMCA.Common from source (`local.props`) needs the .NET 11 SDK; a consumer on packages does not.
- **A dropped browser connection no longer throws from three UI JavaScript call sites** (MMCA.Common.UI): the file-download button, `DocumentLanguage` and the list-page scroll tracking now treat `JSDisconnectedException` as "nothing left to update" instead of letting it escape.

### Notes for a .NET 11 host

- An ASP.NET Core 11 host emits OpenAPI 3.2 by default and orders tags alphabetically. Set `OpenApiOptions.OpenApiVersion` in the host's own `AddOpenApi(...)` call to keep a committed document stable across frameworks.
- NuGet reports `System.Security.Cryptography.Pkcs` 9.0.18 (GHSA-846f-f764-76mx, GHSA-2fmv-rv2c-59x7) on `net11.0` projects that reference the ASP.NET Core shared framework and `Microsoft.Data.SqlClient`. It is a false positive: the shared framework supplies 11.0.0 and that is what loads. `Directory.Build.props` here carries the two `net11.0`-only `NuGetAuditSuppress` entries with the removal condition; a consumer host that sees the same two warnings can carry the same pair until a Pkcs 11.0.1 exists.

## [1.285.0] - 2026-11-10

Dependency release from the 2026-11-10 NuGet audit. No public API changes.

### Changed

- **MAUI 10.0.130** (MMCA.Common.UI.Maui). `Microsoft.Maui.Controls` and `Microsoft.AspNetCore.Components.WebView.Maui` move from 10.0.120; consumer heads pin the same version.
- **CommunityToolkit.Maui 16.0.0** (MMCA.Common.UI.Maui), from 15.0.1. The toolkit now throws `ArgumentNullException` at the call for a null argument it cannot handle, and on Android `CommunityToolkit.Maui.Core` adds a launcher `<queries>` entry to the merged manifest. Heads keep calling `UseMauiCommunityToolkit()`; `MauiSpeechToTextService` needs no change.
- **Minor and patch updates**: xunit.v3 and xunit.v3.extensibility.core 4.0.3 (Microsoft.Testing.Platform 2.5.2; a consumer pinning `Microsoft.Testing.Extensions.Retry` moves it to 2.5.2 with it), bunit 2.14.0 with AngleSharp 1.10.1, Polly and Polly.Core 8.9.1, AspNet.Security.OAuth.Apple and .GitHub 10.1.0, OpenTelemetry.Instrumentation.AspNetCore and .Http 1.20.2, Anthropic 13.7.0, OpenAI 2.15.0, Scalar.AspNetCore 2.19.0, Meziantou.Analyzer 3.0.322, and AWSSDK patch updates.

## [1.284.0] - 2026-11-09

A filter changed on a phone list now survives leaving the page and coming back.

**Breaking:** `ListPageActions.ReloadActiveLayoutAsync(isMobile, mobileList, dataGrid)` is removed (MMCA.Common.UI). A page derived from `DataGridListPageBase<TDto>` calls the new protected `ReloadActiveLayoutAsync(mobileList)` instead, which reloads `GridRef` on a desktop. See [UPGRADING.md](UPGRADING.md).

### Added

- **`DataGridListPageBase<TDto>.ReloadActiveLayoutAsync(MobileInfiniteScrollList<TDto>?)`** (MMCA.Common.UI). Reloads whichever layout is rendered. On a phone it calls `SaveFilterState()` and then resets the card list; otherwise it reloads `GridRef`, whose fetch saves on its own.

### Fixed

- **Phone list filters are saved** (MMCA.Common.UI). A `MobileInfiniteScrollList` fetches through the page's own delegate, which saved nothing, so a search or filter changed on a phone was lost on leaving the page, and an older saved value came back on return (ADC Run 16, D6). `UserAdminList` search is saved the same way.

## [1.283.0] - 2026-11-09

Phone fixes from ADC manual test Run 16: photo uploads are sized on the device, the page bottom clears the Android navigation bar, a denied camera no longer opens a black scanner, and external sign-in logs how each attempt ended.

**Breaking:** `IBarcodeScannerService` gains `EnsureCameraAccessAsync(CancellationToken)` (MMCA.Common.UI), so a caller can explain a denied camera. A custom implementation adds the member; `NullBarcodeScannerService` returns false. `MauiExternalAuthBroker` takes an `ILogger<MauiExternalAuthBroker>` as a new last constructor argument (MMCA.Common.UI.Maui); DI supplies it. See [UPGRADING.md](UPGRADING.md).

### Added

- **`DataGridListPageBase<TDto>.SaveFilterState()`** (MMCA.Common.UI). Saves the page's current filters to the URL, in-memory state and sessionStorage, keeping pager and sort. For a page whose `MobileInfiniteScrollList` fetches through its own delegate, which saves nothing.
- **External sign-in exit logging** (MMCA.Common.UI.Maui). `MauiExternalAuthBroker` logs one start line and the exit taken, with the elapsed time, at Information, so the in-app diagnostics log shows it. Lines carry fixed exit names and the server's error name only, never the callback's code or state or any exception text.

### Fixed

- **Photos are downscaled on the device** (MMCA.Common.UI.Maui). `MauiMediaPickerService` fits take and choose results within 1024 px at JPEG quality 85, applies the rotation to the pixels and drops the metadata. The platform returns the original file when it cannot process one, so a caller with a size limit still checks it.
- **The page bottom clears the Android navigation bar** (MMCA.Common.UI, UI.Maui). `MainPageBase` adds a `MmcaNavigationBar/<css px>` user agent token, `theme-prepaint.js` exposes it as `--mmca-navigation-bar-fallback`, and the footer and drawer pad with the larger of that and `env(safe-area-inset-bottom)`, which reads 0 on a cold launch.
- **A denied camera no longer opens a black scanner** (MMCA.Common.UI.Maui). `MauiBarcodeScannerService` requests the permission before the scan page opens; a denial reads as no scan.
- **The diagnostics log toolbar wraps** (MMCA.Common.UI) instead of overflowing its card on a phone.
- **The language button has an accessible name on Android** (MMCA.Common.UI). The Android WebView exposes no name for an `aria-label` on a button with `aria-haspopup`, which MudMenu always sets, so `CultureSwitcher` names its activator with visually hidden text.

## [1.282.0] - 2026-11-08

Reliability wave: the hub tells a subscriber when a connection has been restored, view-as works over gRPC, an open circuit no longer spends the outbox retry budget, retention deletes are batched, long-running scheduled jobs renew their lease, and the deleted-user marker outlives a raised access-token lifetime.

**Breaking:** `DeleteUserHandlerBase<TUser, TCommand>` takes `ISoftDeletedUserMarkerWriter markerWriter` in place of `ICacheService cacheService` (MMCA.Common.Application; ADR-047), so a host that raises the access-token lifetime cannot silently keep a 20-minute deleted-user marker. A subclass swaps the parameter on its own constructor and passes it to the base as the second argument; `AddApplication` registers the writer, so no DI change is needed. See [UPGRADING.md](UPGRADING.md).

### Added

- **`NotificationHubService.OnConnectionRestored`** (MMCA.Common.UI). Subscribes a `Func<Task>` handler (dispose the returned subscription to unsubscribe) that runs once for each restored connection, after the rejoin of its held channels was attempted, on both reconnect paths (the automatic reconnect and the restart after a close), and even if a join failed, because a page should still refresh once. It does not run for the first successful start of a connection or once the service has been stopped or disposed. SignalR delivers nothing that was sent while the connection was down, so a subscriber re-reads what it shows live. Handlers are awaited one after another; one that throws is logged and affects neither the rejoin nor the other handlers.
- **`ViewAsReadOnlyEndpointAttribute`** (MMCA.Common.Shared, namespace `MMCA.Common.Shared.Auth`; ADR-137). A host marks a read-only gRPC service or method with it, and `ViewAsGuardMiddleware` then treats a POST routed to that endpoint as safe for the METHOD rule only (any other method is still refused): `ViewAs:Enabled` and the grant-liveness check still run, there is no exemption by content type or for gRPC in general, and `ViewAsCommandDecorator` is unchanged. Without the mark, a view-as read that fans out over gRPC is refused on the peer, because gRPC is always POST.
- **`McpToolPublicAttribute`** (MMCA.Common.Mcp) and **`McpToolAccessDeclarationTestsBase`** (MMCA.Common.Testing.Architecture; ADR-138). `[McpToolPublic]` records that a tool is public on purpose, with no runtime effect. The test base fails when an `[McpServerTool]` method, or an override of one, carries anything other than exactly one of `[McpToolPermission]` or `[McpToolPublic]` of its own; the subclass supplies `TargetAssemblies` and an optional `MinimumMcpTools` floor. The rule is also exposed as `ArchitectureRules.McpToolsDeclareAccess` and `ArchitectureRules.CountMcpTools`.
- **`ISoftDeletedUserMarkerWriter`** and **`SoftDeletedUserMarkerWriter`** (namespace `MMCA.Common.Application.Auth.SoftDeletedUsers`), registered scoped by `AddApplication` and needing `ITokenService` only when resolved, plus **`SoftDeletedUserCache.MarkerDurationFor`** and **`SoftDeletedUserCache.MarkDeletedForAsync`** (MMCA.Common.Application; ADR-047); see Fixed.

### Changed

- **Retention deletes run in batches of 1000** (MMCA.Common.Infrastructure). The outbox processed and dead-letter purges, the inbox purge, the internal-command processed and dead-letter purges and the refresh-session purge were single unbatched deletes; they now share the loop `AuditTrailCleanupJob` used (ids read a page at a time, deleted by id). Cancellation is observed between batches, the total deleted is logged even when a later batch throws or the sweep is cancelled mid-batch, a soft-deletable entity is refused, and it runs on every relational engine the purges support. The refresh-session sweep orders by its key. No new table or column.
- **A scheduled job's lease is renewed while it runs** (MMCA.Common.Infrastructure). `ScheduledJobRunner` extends `LockedUntil` every half `Scheduler:LeaseSeconds`, guarded by the claim token and on the cycle's own idle context, stopped before the completion stamp. A renewal matching no row means another replica owns the row: the run is cancelled, nothing is stamped, and one Warning names the job. A failed renewal is logged and retried sooner. A replica that dies stops renewing, so its claim is released when the lease expires, as before.

### Fixed

- **An open circuit no longer consumes the outbox retry budget** (MMCA.Common.Infrastructure, Shared; ADR-087). A `BrokenCircuitException` was charged to the row like a failed publish, so a long broker outage dead-lettered rows that never reached the broker. It no longer increments `RetryCount` and cannot dead-letter the row; the row is re-leased for about `BrokerResilienceDefaults.BreakDuration` plus jitter, capped at the lease, and keeps `LastError`, the `broker.circuit.open.count` counter and the once-per-batch log. Real publish failures and failed half-open probes keep counting. The breaker now also runs on the processor's injected `TimeProvider`.
- **A scheduled job longer than its lease no longer runs twice** (MMCA.Common.Infrastructure). On two or more replicas such a job ran concurrently, its completion stamp was dropped and the schedule never advanced; the renewal above closes it.
- **The deleted-user marker outlives a raised access-token lifetime** (MMCA.Common.Application, API; ADR-047). `SoftDeletedUserCache.MarkerDuration` stays 20 minutes, the floor. `DeleteUserHandlerBase` (through `ISoftDeletedUserMarkerWriter`), `SoftDeletedUserMiddleware` and `MachineClientService` now write max(20 minutes, access-token lifetime plus clock skew), so above 15 minutes a deleted user is no longer served on a host without the validator once the marker lapses. The middleware reads the host's bearer clock skew; the two Application-layer writers assume the 5-minute default.

## [1.281.0] - 2026-11-08

Generic OIDC sign-in, passkeys, machine clients, reloadable feature flags, a permission coverage gate, and background-job failures that keep their cause.

A new package, **MMCA.Common.Passkeys**, joins the framework (the only package that references Fido2NetLib and its native crypto dependency).

**A host that turns on reloadable feature flags, passkeys or machine clients needs one migration** per opt-in (a `FeatureFlagOverrides` table on each database that owns overrides, a `PasskeyCredentials` or `MachineClients` table on the Identity database); see [UPGRADING.md](UPGRADING.md). Nothing changes for a host that opts into none of them.

### Added

- **Generic OIDC sign-in providers** (MMCA.Common.API, Shared, UI; ADR-036). `AddExternalAuthProviders` also registers one OpenID Connect scheme per `OAuth:Oidc:<Name>` section that sets a `ClientId` (with `Authority` and `ClientSecret` required, optional `Scopes`, `DisplayName`, `Domains` and `TrustEmail`, default false): authorization code flow with PKCE into the existing external-login cookie, callback at `/auth/callback/<Name>`. A misconfigured section fails startup naming the key; the names google, github, apple, complete, exchange and discover are reserved, a name must match `^[A-Za-z0-9][A-Za-z0-9_-]{0,63}$`, and a domain claimed by two providers fails startup. The provider key the app's `ExternalLoginAsync` receives is `{tid}|{oid}` when the ID token carries both (Entra ID), else `{iss}|{sub}`, never the email; `email_verified=true` reaches the app only when the provider sets `TrustEmail` AND the token asserts it, so an app that links by verified email never links on an unverified Entra address. `OAuthControllerBase` gains `GET auth/oauth/{provider}` (the literal google, github and apple routes keep precedence; 404 for an unknown name) and `GET auth/oauth/discover?email=` (anonymous, on the `auth-ip` policy; exact domain match; `OidcDiscoveryResponse` or 404). The Common.UI login shows one button per configured provider and, when any provider declares `Domains`, a "Sign in with your organization" email-first step (English and Spanish); a WebAssembly client lists a provider when its client configuration carries `OAuth:Oidc:<Name>:Enabled`. Entra ID tokens carry `email` only when that optional claim is configured on the app registration; without it the sign-in ends with `missing_claims` (there is deliberately no fallback to the unverified `preferred_username`).
- **Passkeys (WebAuthn)** (MMCA.Common.Passkeys, new; MMCA.Common.Shared, Domain, Application, Infrastructure, API, UI, UI.Web; ADR-139). A phishing-resistant sign-in and second factor for web heads. `services.AddPasskeys(configuration)` from the new package (`Passkeys:Enabled`, `Passkeys:RelyingPartyId`, `Passkeys:RelyingPartyName`, `Passkeys:Origins`, `Passkeys:DataSourceName`, validated at startup) registers the Fido2NetLib-backed `IPasskeyCeremony`; no other framework package references Fido2, NSec or libsodium (`EnforcePasskeysBoundary` at build time plus `PasskeysIsolationTests`). `Passkeys:Enabled` true without the call fails startup naming it. `PasskeysControllerBase` (abstract, under `auth/passkeys`): `register/options` and `register` for a signed-in user whose interactive sign-in (`auth_time`) is under 10 minutes old; `GET`, `PATCH {id}` (rename) and `DELETE {id}` (the last passkey goes only while a password or an external login remains, under a per-account lock); anonymous `signin/options` and `signin` on the `auth-ip` policy, with discoverable credentials. Challenges are single-use and live 5 minutes in the shared cache; a decreasing signature counter is refused (0 to 0 is allowed for synced passkeys). A passkey sign-in mints the normal token pair and refresh session through `AuthenticationServiceBase.SignInWithPasskeyAsync`, with the new `mfa` value `passkey`. `PasskeyCredentials` (hard-deleted, so a removed key can never sign in) is mapped only where enabled. Common.UI: a `PasskeysPanel` card for the profile page and a passkey button plus browser autofill on Login when `SignIn:OfferPasskeys` is true; autofill asks for a challenge only on a browser that supports it, and MAUI heads hide passkeys. New consumer hooks on `IAuthenticationService`: `SignInWithPasskeyAsync` and `HasSignInMethodBesidesPasskeysAsync` (both implemented by `AuthenticationServiceBase`), and `AuthenticationServiceBase.HasExternalLoginAsync` (protected virtual, default false: override it when users can sign in through an external provider). The anonymous passkey sign-in path joins the same-origin proxy's default token-issuing paths.
- **Machine clients through OAuth client credentials** (MMCA.Common.Shared, Domain, Application, Infrastructure, API, UI; ADR-140). Programs get a short-lived bearer token every service, and every permissioned MCP tool, already validates. `services.AddMachineClients(configuration)` (`MachineClients:Enabled`, `MachineClients:AccessTokenMinutes` default 15 and at most 15 so a token never outlives the revocation marker, `MachineClients:DataSourceName`) with a consumer-supplied `IServiceAccountProvisioner` (`CreateAsync(name, role)` returning the new user's id, `FindAsync(userId)` returning a `ServiceAccount(UserId, Name, Email, Role)`); enabled without the provisioner, or without the call, fails startup naming it. Each client is backed one-to-one by its own service-account user, so audit stamps, ownership and the per-user rate-limit partition work unchanged; `IAuthUser.IsServiceAccount` (defaulted, false) and `ViewAsSubject.IsServiceAccount` (init-only) let password login, sign-in links, external login, passkeys and view-as refuse such an account. `MachineTokenControllerBase` (route it at `auth/token`): anonymous `POST`, `grant_type=client_credentials` with HTTP Basic or form credentials, on the `auth-ip` policy, answering RFC 6749 JSON or `invalid_client` / `unsupported_grant_type`. The token's `sub` is the service account, its permissions are the role's, and it carries `client_id` and `token_use=machine`, with no refresh token, session, `auth_time` or `mfa`. Secrets are 32 random bytes shown once, stored as SHA-256 and compared in constant time; rotate issues a secondary, promote retires the old primary, revoke writes the soft-deleted marker so every service rejects outstanding tokens. A role granting `users:view-as`, `users:manage`, `roles:manage` or `clients:manage` cannot back a client, checked at create and at every mint. `MachineClientsControllerBase` (abstract, no route, the new `AdministrationPermissions.ManageClients`, `clients:manage`) lists, creates, rotates, promotes and revokes; a Common.UI admin page (no route) with English and Spanish resources. `MachineClients` is mapped only where enabled (`DesignTimeDbContextOptions.EnableMachineClients`).
- **`auth_time` claim** (MMCA.Common.Shared, Application). Every interactive sign-in that opens a session (password, registration, sign-in link, external login, passkey) stamps `AuthClaimTypes.AuthTime` (Unix seconds); a refresh carries it unchanged and a view-as token has none. Passkey registration is its first reader, so a refreshed session cannot pass for a recent sign-in.
- **Reloadable feature flags** (MMCA.Common.Shared, Domain, Application, Infrastructure, API, UI; ADR-031). `AddReloadableFeatureFlags(configuration, params Assembly[] featureAssemblies)`, called after `AddAPI()`, layers stored overrides (on, off, a sticky per-user percentage, or targeted users and groups) over the `FeatureManagement` configuration, so a kill switch flips without a new revision. Configuration stays the default; an override wins until cleared (a soft delete, so the audit fields record who cleared it). Overrides live in the owning service's database (`FeatureFlags:DataSourceName`, default `Default`), are read as one snapshot through `ICacheService` under a generation-suffixed key that every write invalidates (seconds across replicas with the two-level cache; `FeatureFlags:OverrideCacheSeconds`, default 30, bounds staleness otherwise), and only a flag declared with `[FeatureFlag]` in the given assemblies can be overridden (`FeatureFlag.Undeclared`, 404). When the snapshot cannot be loaded, every flag answers from configuration and a Warning is logged. `FeatureFlagsControllerBase` (abstract, no route, `features:manage`, the new `AdministrationPermissions.ManageFeatures`) serves `GET` (each declared flag with lifetime, owner, configured value, override and effective value), `PUT {name}` (a `Reason` is required) and `DELETE {name}`; the `FeatureFlagAdmin` page (no route: the app supplies it) shows one table across the flag sources given to `services.AddFeatureFlagAdministrationUI(params string[] sources)`, in English and Spanish. The `FeatureFlagOverrides` table is mapped only where `AddReloadableFeatureFlags` is called; set `DesignTimeDbContextOptions.EnableFeatureFlagOverrides = true` in the owning service's migrations project to generate it.

- **`PermissionCoverageTestsBase`** (MMCA.Common.Testing.Architecture). A fitness test that fails when a controller, page, MCP tool or menu entry names a permission no role is granted, since nobody can ever pass such a gate. The subclass supplies `TargetAssemblies`, `DeclaredPermissions` (pass `IPermissionCatalog.Permissions` of the registry the token issuer builds, which lists granted permissions only), optional `AdditionalReferencedPermissions` for permissions named in code such as `NavItem.RequiredPermission`, and a `MinimumNamedPermissions` non-vacuity floor (default 1). It reads `[HasPermission]`, `[HasPagePermission]`, `[McpToolPermission]` and a plain `[Authorize(Policy = "perm:...")]` or `"page-perm:..."`. Class-level attributes are read with inheritance, so an app controller derived from a framework base must grant the base's gate; method-level ones only where declared. The match is ordinal, as the permission registry's is. Only this direction is checked: a granted permission nothing names is not an error. The rule is also exposed as `ArchitectureRules.NamedPermissionsAreGranted` and `ArchitectureRules.CountNamedPermissions`. Common runs it over its own API, UI and MCP packages.

### Fixed

- **A failing background job keeps the cause, not only the outer message** (MMCA.Common.Infrastructure). An internal command, outbox message or scheduled job that throws used to record only the outermost `Exception.Message` in `LastError`, in its log text and in its span status, so a wrapper hid the real cause: in Store production on 2026-11-01, `Sales.SendOrderPaidEmail` dead-lettered 21 of 21 attempts as "Failure sending mail." while the SMTP server's reply sat on `InnerException`. All three now record the outer message followed by `" ---> {Type}: {Message}"` for each cause (inside an `AggregateException` too, at most 8 levels, a level repeating the previous message skipped, no stack traces), still cut to each column's width (4000 characters for internal commands and outbox messages, 2048 for scheduled jobs). An exception with no inner exception records exactly what it did before. The text can now include what a cause said, such as a recipient address in an SMTP rejection; it lands in the same column and logs as before. The internal-command processor also writes one new Warning per throwing attempt, "Internal command {CommandId} ({CommandType}) attempt {Attempts} threw", carrying the exception object, so the stack is logged for the first time. The retry and dead-letter lines still carry no exception, so a dead-letter alert that reads AppTraces keeps firing.

## [1.280.0] - 2026-11-07

Support access log for view-as grants, and per-platform phone delivery recorded on each push notification.

**Breaking:** `INativePushSender.SendToUsersAsync` returns `Task<NativePushOutcome>` instead of `Task` (MMCA.Common.Application; ADR-044), and so do `NullNativePushSender` (MMCA.Common.Infrastructure), `AzureNotificationHubNativePushSender` (MMCA.Common.Azure) and the internal SNS (MMCA.Common.Aws) and FCM (MMCA.Common.Gcp) senders. A sender reports a failed send in the outcome instead of throwing: `AzureNotificationHubNativePushSender` no longer rethrows its collected failures (one as itself, several as an `AggregateException`) after the loop. A class of your own that implements `INativePushSender` changes its return type; a caller that awaited the old `Task` keeps compiling. See [UPGRADING.md](UPGRADING.md).

**A host that maps `PushNotification` needs one migration** on its Notification database (five nullable columns: four int counts and a short unit string); see [UPGRADING.md](UPGRADING.md).

**A host that enables `ViewAs` needs one migration on the grant-store database** (two nullable columns on `ViewAsGrants`); see [UPGRADING.md](UPGRADING.md).

### Added

- **`NativePushOutcome`** (MMCA.Common.Application, namespace `MMCA.Common.Application.Interfaces.Infrastructure.Notifications`). Per platform, `Android` and `Apple` (`NativePushPlatformCounts?`: `Sent`, `Failed`, `Attempted`; null when that platform was not attempted), the `Unit` the provider counts in (`NativePushDeliveryUnit`: `Batch` for Azure Notification Hubs, one per 20-user chunk per platform, since the hub reports per send only; `Endpoint` for SNS, by the endpoint's platform application; `Message` for FCM), the `FirstFailure` (an `Exception`), `HasFailures`, `None` (nothing attempted, what `NullNativePushSender` returns) and `From(...)`. The FCM sender reports no per-platform counts, because an FCM installation records platform `fcmv1` on Android and iOS alike; it still returns the first failure. SNS counts a disabled or missing endpoint as failed.
- **The native push outcome is recorded on each notification** (MMCA.Common.Domain, Application, Infrastructure, Shared). `PushNotification.AndroidSent`, `AndroidFailed`, `AppleSent` and `AppleFailed` (nullable int columns; null means not attempted, or a row written before this release) and `NativeDeliveryUnit` (the `NativePushDeliveryUnit` name, max 20 characters; null when nothing was recorded, including an outcome with no per-platform counts and no failure, such as a fully successful FCM send), set by `PushNotification.RecordNativePushOutcome` from `SendPushNotificationHandler`, and carried on `PushNotificationDTO`. When any native send failed, the handler still logs the Warning "Push notification {NotificationId} native (OS-level) delivery failed; inbox and SignalR legs unaffected" WITH the first failure as its exception, so an alert on that exception row keeps firing. The overall `Status` stays the SignalR leg's, and the inbox and SignalR legs are unchanged.
- **A "Phone delivery" column on the notification history page** (MMCA.Common.UI, `NotificationList`). Per platform counted, status first with the unit explicit, for example "Android: delivered (1 of 1 batch)" or "iPhone: partly failed (2 of 3 batches)" (units batch, device or message, singular for a count of 1); "Phones: failed" when the sender reported a failure without per-platform counts (FCM); "-" for a row with no recorded outcome. The status is text, never color alone. English and Spanish.
- **Support access log** (MMCA.Common.Shared, Domain, Application, Infrastructure, API, UI, Testing; ADR-137). Every view-as grant in one place: who viewed whom, why, when, and how it ended. `ViewAsGrantsAdminControllerBase` (abstract, `users:manage`, no route: the app subclasses it, for example at `Admin/ViewAsGrants`) serves `GET` with `ViewAsGrantListRequest` from the query string (`staff` and `viewed` email text, case-insensitive; `from` inclusive and `to` exclusive on the grant instant; `status` `Live`, `Ended` or `Expired`, derived at the read; `pageNumber`; `pageSize`, default 20, clamped to 100) and answers `PagedCollectionResult<ViewAsGrantSummaryResponse>`, newest first. It answers 404 with `ViewAs:Enabled` false or on a service without the grant store (`ViewAs:HostsGrantStore` false), as the grant and end actions do. The `SupportAccessLog` component (a component, not a page: the app supplies the route and the authorization) shows both parties, the reason in full and a status chip with text, with filters and a server pager, in English and Spanish; `services.AddSupportAccessLogUI()` registers its client, `IViewAsGrantsUIService`. Rows still age out after `ViewAs:RetentionDays`.
- **Display snapshot on each view-as grant** (MMCA.Common.Domain, Application, Infrastructure). `ViewAsGrant.StaffDisplay` and `ViewAsGrant.TargetDisplay` keep the staff user's email claim and the viewed account's email (the one `IViewAsSubjectResolver` already reads to mint the token) as they were at grant time, folded to lower case and cut to `ViewAsGrant.DisplayMaxLength` (256), so the log needs no user lookup. `ViewAsService` reads the staff email from the caller (a new optional trailing `ICurrentUserService` constructor parameter), and only when the caller is the staff user. A grant issued before this release has neither. New members: the `ViewAsGrant.Create` overload taking both displays, `ViewAsGrant.NormalizeDisplay`, `ViewAsGrant.StatusAt` (returning `ViewAsGrantStatus`), `ViewAsGrant.ForgetDisplayOf`, and on `IViewAsGrantStore` the paged `ListAsync` and the erasure step `ForgetUserAsync`, implemented by the EF store (inert on a host without the grant store) and by `InMemoryViewAsGrantStore`, both through the shared `ViewAsGrantLogQuery.Filter`. A class of your own that implements `IViewAsGrantStore` implements the two new members.
- **Account erasure blanks the support access log's email snapshot** (MMCA.Common.Application). `DeleteUserHandlerBase` takes an optional trailing `IViewAsGrantStore` and, in the same unit of work as the rest of the erasure, blanks the erased account's email on every grant naming it, as the staff user or as the viewed account. The grant rows (ids, reason, times) stay until `ViewAs:RetentionDays` sweeps them. A subclass forwards the store it injects; one that forwards nothing leaves the snapshots as they are.

## [1.279.0] - 2026-11-07

View-as works in multi-service hosts (ViewAs:HostsGrantStore, a shared-cache ended marker).

### Added

- **`ViewAs:HostsGrantStore`** (`ViewAsSettings.HostsGrantStore`, MMCA.Common.Application; default `true`). Whether this host holds the view-as grant store. Only a host with `ViewAs:Enabled` AND `ViewAs:HostsGrantStore` maps the `ViewAsGrants` table, serves the grant and end endpoints, and checks a view-as request against the grant row; the EF grant store stays registered on every host but is inert without both. A single host is unchanged.

### Fixed

- **Read-only view-as works in a multi-service host** (MMCA.Common.API, MMCA.Common.Infrastructure; ADR-137). `ViewAsGuardMiddleware` checked every view-as request against the local database, but only the Identity database holds `ViewAsGrants`, so the first call to any other service answered 401, the same-origin proxy deleted the overlay cookie on that 401, and the view ended on the first page load; enabling view-as on such a service mapped the grant table into its own database and failed EF Migrate on a pending model change. A service with `ViewAs:Enabled` true and `ViewAs:HostsGrantStore` false now maps no grant table, answers 404 on the grant and end endpoints, keeps the read-only method rule (403), refuses an expired or malformed token, and refuses a token whose grant was ended, read from a "view-as grant ended" marker in the shared `ICacheService` (from the shared store, never a replica's local copy). `AuthControllerBase.EndViewAsAsync` writes that marker after a successful end, living for the token's remaining life plus the host's JWT bearer clock skew (the 5-minute library default when none is set). The marker check fails closed: a service that cannot read the cache, or has none, refuses view-as requests. No new cross-service call.

## [1.278.0] - 2026-11-07

Peer-repo wave: native push failure isolation, sign-in history, read-only view-as support access, the opt-in MCP endpoint (MMCA.Common.Mcp, the 27th package), a tenant-scope fitness rule, tenant-targeted feature flags and an in-app diagnostics log.

**Breaking:** `INativePushSender.BroadcastAsync` is removed from the interface and from every implementation (`NullNativePushSender`, `AzureNotificationHubNativePushSender`, and the internal SNS and FCM senders). A class of your own that implements `INativePushSender` deletes its `BroadcastAsync`; a caller of it has no replacement. The broadcast topics go with it: the `NativePush:Sns:BroadcastTopicArn` and `NativePush:Fcm:BroadcastTopic` settings are removed, and the SNS and FCM registrars no longer subscribe devices to a topic. Delete both keys from configuration; the topics themselves can be deleted. See [UPGRADING.md](UPGRADING.md).

**Every host that maps `RefreshSessions` needs one migration** (a nullable `SignInId` column and one index); see [UPGRADING.md](UPGRADING.md). **A host that enables `ViewAs` needs one more** (the `ViewAsGrants` table).

### Added

- **`TenantScopeConventionTestsBase`** (MMCA.Common.Testing.Architecture). A tenancy host subclasses it for two rules: every entity carrying a `TenantId` implements `ITenantEntity`, and every module entity is tenant-scoped or named in `GlobalEntityTypes`, so a forgotten marker fails the build instead of sharing rows across tenants (ADR-073). The rules are `ArchitectureRules.EntitiesWithTenantIdImplementTenantMarker` and `ArchitectureRules.ModuleEntitiesAreTenantScopedOrDeclaredGlobal`.
- **MMCA.Common.Mcp, an opt-in MCP endpoint** (new package, the 27th; ADR-138). `builder.AddCommonMcpServer(options => options.ToolAssemblies.Add(typeof(MyTools).Assembly))` registers the official MCP C# SDK server (ModelContextProtocol.AspNetCore 2.4.0, stateless streamable HTTP) over the `[McpServerToolType]` classes named, and `app.MapCommonMcp()` maps `/mcp`. Both do nothing unless `Mcp:Enabled` is true, so a disabled host answers 404 there. Per tool: `Mcp:Tools:<name>:Enabled` (default true) removes a tool from `tools/list` and refuses a call to it; `Mcp:Tools:<name>:PermitsPerMinute` limits one caller (user id, else client IP) per instance, and the call after the limit returns an error result; `[McpToolPermission("area:capability")]` checks the caller against the same `perm:` policy as `[HasPermission]`, hiding the tool from `tools/list` and refusing the call for a caller without it. A tool without the attribute is public and needs no token; a permissioned tool needs a bearer token. Refusals are tool error results (`Mcp.ToolUnavailable`, `Mcp.Forbidden`, `Mcp.RateLimited`), and a filtered `tools/list` is marked private to the caller. `MapCommonMcp` refuses to start when any tool name, title, description or input/output schema string, or the server instructions, title or description, contains a Unicode format character (category Cf), a tag character (U+E0000 to U+E007F) or an HTML comment (R023). No write tools, resources or prompts are offered.
- **The `mcp` rate-limit policy** (MMCA.Common.API). `AddCommonRateLimiting` registers `WebApplicationBuilderExtensions.RateLimitPolicyMcp` beside `UserPolicy`: per user id, else per client IP (an anonymous caller is metered, unlike under the global limiter), `RateLimiting:McpPermitLimit` requests per minute (default 60). `MapCommonMcp` applies it.
- **Sign-in history** (MMCA.Common.Domain, Application, Infrastructure, Shared, API, UI). `RefreshSession.SignInId` groups a rotation chain into one sign-in: `RefreshSession.Create` opens a sign-in (its own `Id`), and `CreateSuccessor` carries it to the successor on rotation. `GET auth/my-sign-ins` (`AuthControllerBase.GetMySignInsAsync`) returns the caller's history and `GET {userId}/sign-ins` on `UsersAdminControllerBase` (`users:manage`) an account's, both as `SignInSummaryResponse` (start, last activity, device, `EndedAt`, `EndReason` from `SignInEndReasons`, `IsCurrent`, and a `Kind` extension point), newest first, capped at 50, over what `RefreshSessions:RetentionDays` keeps. The history is aggregated in the store (`IRefreshSessionStore.GetRecentSignInsAsync`, returning `RefreshSessionSignIn`): one grouped statement and one row per sign-in, never one per rotation. New members: `IAuthSessionIssuer.ListSignInsAsync`, `IAuthenticationService.GetSignInsAsync`, `IUserSessionsAdministrationService.GetSignInsAsync`, `IAuthUIService.GetSignInsAsync`, `IUserAdminUIService<TUserDto>.GetSignInsAsync`, and the `SignInHistoryTable` component, shown on the signed-in devices page (`/profile/sessions`).
- **Read-only view-as support access** (MMCA.Common.Shared, Domain, Application, Infrastructure, API, UI, UI.Web; ADR-137). Off by default (`ViewAs:Enabled`). `POST {users}/{userId}/view-as` on `UsersAdminControllerBase` (`users:view-as` on top of `users:manage`, reason of 10 to 500 characters) records a `ViewAsGrant` row and returns a token minted by `TokenService` directly: the viewed account's claims plus `act_sub` and `vag`, no `sid`, no `mfa`, no refresh session, lifetime min(15 minutes, the access-token lifetime), never renewed. Refused for the caller's own account, a deleted account, and an account that itself holds `users:view-as`. `ViewAsGuardMiddleware` (pipeline step `ViewAsGuard`, always present; with view-as disabled it refuses every view-as token) answers 403 to any non-safe method under a view-as token except `POST auth/view-as/end` (`AuthControllerBase.EndViewAsAsync`), and 401 once the grant is ended or expired (fail closed); `ViewAsCommandDecorator` refuses every command. On a web host the same-origin proxy keeps the token in a separate HttpOnly overlay cookie (`ViewAsOverlayCookie`), written only from a 2xx answer whose token carries `act_sub` and `vag`, so the staff user's own session cookies are untouched. `ViewAsBanner` (in `MainLayout`) and `ViewAsButton`. Each grant appears in the viewed account's sign-in history as a `SignInHistoryEntryKind.ViewAs` row ("Viewed by support"); rows are kept `ViewAs:RetentionDays` (90). New consumer contract: `IViewAsSubjectResolver`.
- **Security log events** (MMCA.Common.Application, MMCA.Common.Infrastructure). A Warning when refresh-token reuse revokes an account's live sessions (user id and revoked count), and a Warning when a login lockout first trips (a 12-character prefix of the key's SHA-256 and the lockout seconds, logged once per lockout, never the email). Neither logs an IP address or user agent.
- **Tenant-targeted feature flags** (MMCA.Common.API). `CurrentUserTargetingContextAccessor`, the targeting context `AddAPI` already wires, adds the group `tenant:<tenantId>` to the caller's role groups when the request's `ITenantContext` has resolved a tenant (ADR-073), on anonymous requests too. A flag on the standard `Targeting` filter with the audience group `tenant:acme` is on for requests in tenant acme and off for every other tenant and for a request without one. `CurrentUserTargetingContextAccessor.TenantGroup(tenantId)` and `TenantGroupPrefix` build the group name. Nothing to call: a host without tenancy resolves no tenant and gets no extra group, and the group only matters to an audience that names it.
- **In-app diagnostics log** (MMCA.Common.UI, MMCA.Common.UI.Maui). `services.AddInAppDiagnostics(options => ...)` registers an `ILoggerProvider` that keeps the last `InAppDiagnosticsOptions.Capacity` entries (default 500) at or above `MinimumLevel` (default Information) in an in-memory `InAppLogBuffer`, newest last, so a MAUI store build, where the Debug logger is compiled out, still has a log. Nothing is written to disk or sent anywhere; an entry keeps the formatted message and the exception's type and message (inner exceptions appended), not the stack trace. The `InAppDiagnosticsLog` component shows the entries and lets the user refresh, clear, copy or share them; Share opens the native share sheet on MAUI and copies the log where there is none. Nothing is registered unless the host calls `AddInAppDiagnostics`, and the component needs that call.
- **`IShareService.ShareTextAsync`** (MMCA.Common.UI, MMCA.Common.UI.Maui). Shares plain text. A default interface implementation reports `false` (unavailable), so an existing implementation keeps compiling; `MauiShareService` opens the native share sheet with a `ShareTextRequest`.

### Fixed

- **One failing Azure Notification Hubs send no longer stops the rest of a native push** (MMCA.Common.Azure). `AzureNotificationHubNativePushSender.SendToUsersAsync` attempts every 20-tag chunk on both platforms (FCM v1 and APNs), so an APNs rejection no longer skips the later chunks and the FCM sends after it. The failures are rethrown once every send has been attempted (the single exception as itself, several as an `AggregateException`), so the send handler still logs its "native (OS-level) delivery failed" warning. The caller's own cancellation still stops the loop at once.
- **The soft-deleted user marker lasts 20 minutes** (MMCA.Common.Application). `SoftDeletedUserCache.MarkerDuration` was 15 minutes, the default access-token lifetime, but a token keeps validating for the JWT bearer clock skew past its expiry (the 5-minute library default; the framework sets no `ClockSkew`), so on a host without the validator query a deleted user's token could be accepted for up to 5 minutes after the marker expired.

### Removed

- **`INativePushSender.BroadcastAsync`** (MMCA.Common.Application, MMCA.Common.Infrastructure, MMCA.Common.Azure, MMCA.Common.Aws, MMCA.Common.Gcp). No first-party host called it. User-targeted sends (`SendToUsersAsync`) are unchanged.
- **The broadcast topics of the SNS and FCM push adapters** (MMCA.Common.Aws, MMCA.Common.Gcp). The `NativePush:Sns:BroadcastTopicArn` and `NativePush:Fcm:BroadcastTopic` settings are gone, so neither is required any more for the adapter to register, and a malformed FCM topic name no longer fails startup. The SNS registrar no longer subscribes an endpoint to a topic or writes a `SubscriptionArn` attribute (an existing one is ignored), and the identity no longer needs `sns:Subscribe`, `sns:Unsubscribe` or `sns:Publish` on a topic. The FCM registrar no longer subscribes or unsubscribes registration tokens, so a device registration is the Firestore document alone.

## [1.277.0] - 2026-11-04

Enterprise-scale hardening: prefix cache invalidation without a Redis keyspace scan, a shorter permission-grant refresh, and JWKS signing-key rotation without a 401 wave.

**Breaking:** the distributed-only cache service is removed: a host that registers a Redis `IDistributedCache` must also call `AddCommonHybridCache()` (or `AddCommonHybridCacheWhenRedisConfigured(configuration)`), or resolving `ICacheService` throws, naming the call. `ICacheService.RemoveByPrefixAsync` now requires a prefix that is empty or ends at a `:` boundary and throws `ArgumentException` otherwise, in every shipped store. `PermissionGrants:CacheSeconds` defaults to 30 instead of 300. `Cache:LocalCacheDuration`, when set, must be at least one second (startup validation). See [UPGRADING.md](UPGRADING.md).

### Added

- **JWKS additional keys** (MMCA.Common.Infrastructure, MMCA.Common.API). `JwksSettings.AdditionalKeys` (a list of `JwksAdditionalKey`: `KeyId` plus `RsaPublicKeyPem` or `RsaPublicKeyPath`, the same PEM-or-path rules as the current key) publishes further public keys after the current one at `/.well-known/jwks.json`. Signing stays on the current key. Every local validator accepts the published set: `TokenService.GetPrincipalFromExpiredToken` (the refresh flow) and the in-process RS256 validator from `AddCommonAuthentication`; `AddForwardedJwtBearer` already reads the whole JWKS document. Stage the next key here before switching to it, and keep the previous key here until its tokens expire, and a rotation rejects no live token. A repeated `kid` (including the current `KeyId`), an entry with no key material, or one whose PEM or file does not load fails options validation at startup, naming the kid. Removing a key takes effect at the next restart for the in-process validators, and at the JWT bearer handlers next JWKS metadata refresh (the library default interval unless the host changes it) for `AddForwardedJwtBearer`. The service-token HS256 path is unchanged.

### Changed

- **Prefix cache invalidation is one Redis write, not a keyspace scan** (MMCA.Common.Infrastructure). `HybridCacheService` folds a generation token per `:` boundary of each key into the key it stores (`A:B:C` carries the tokens of `""`, `A:` and `A:B:`), and `RemoveByPrefixAsync` replaces one token under `{prefix}hcg:{invalidation prefix}`. Every caching command's two invalidations (immediate and delayed) no longer walk every Redis primary with SCAN. Another replica stops serving an invalidated prefix within `Cache:LocalCacheDuration` (30 seconds by default) plus one refresh round trip; the Redis tier now proves it with two independent cache instances over one server. `HybridCache.RemoveByTagAsync` was not used: in Microsoft.Extensions.Caching.Hybrid 10.11.0 each process reads a tag's invalidation time once and never refreshes it, so another replica never sees the invalidation. A known token past its local duration is served while one background read per boundary refreshes it, so an L1 hit never waits on Redis; a failed generation read falls back to the last known token, or to the shared baseline for a boundary the process never saw (so the lockout flag, rate-limit counters and idempotency records stay in the keyspace every replica shares during an outage), and is not retried for one local duration. Without an `IConnectionMultiplexer` the tokens are process-local (warned once), where before prefix invalidation was a no-op.
- **The caching command decorator logs a rejected cache prefix at Error and always schedules the delayed re-invalidation** (MMCA.Common.Application). A `CachePrefix` that breaks the boundary contract is a bug in the command, logged with the command name and prefix; the command still succeeds. A transient failure of the immediate eviction no longer skips the delayed one.
- **`PermissionGrants:CacheSeconds` defaults to 30** (MMCA.Common.Application). The stored grants are read by the token-minting Identity service, so the snapshot lag adds to the access-token lifetime before a revoke reaches every service. The cost is one small query per Identity replica every 30 seconds.
- The startup configuration summary reports `cache misconfigured` (instead of `cache distributed`) for a host with a distributed cache and no two-level cache over it.

### Removed

- **`DistributedCacheService` and `RedisPrefixScanner`** (MMCA.Common.Infrastructure, internal types). `AddCaching` registers `MemoryCacheService` only; the shared-store cache is `AddCommonHybridCache`, which every first-party consumer already calls. `AddRedisCaching()` still registers the `IConnectionMultiplexer` (the generation tokens, the Redis distributed lock, the distributed rate limiter and the `redis` health check use it).

## [1.276.0] - 2026-11-04

Nav group descriptions and item order for the shared menu, and permission-guarded Blazor pages in every UI head. No breaking changes.

### Added

- **Nav group descriptions** (MMCA.Common.UI). `IUIModule.NavGroups` (default empty) describes a nav group by its `NavItem.Group` key: `NavGroup(Key, Icon, Expanded, Order)` sets its icon, whether it starts expanded, and its position within the section. A description applies to every module's items with that key, so a module can place a group another module contributes, and the first registered description of a key wins. An undescribed group renders as before: the folder icon, collapsed, in first-appearance order.
- **Nav item order** (MMCA.Common.UI). `NavItem.Order` (init-only, default `0`) orders an item within its group or within its section's ungrouped items. Both sorts are stable, so a host that sets neither renders exactly as before. It sits outside the positional parameters, so no constructor signature changed.
- **Permission-guarded pages in every UI head** (MMCA.Common.UI). `[HasPagePermission(permission)]` gates a Blazor page on a `permission` claim, checked with `HasPermissionClaim` exactly as `NavItem.RequiredPermission` checks it, so a menu entry and its page agree. `AddUIShared` registers one `page-perm:` policy per permission declared in `MMCA.Common.UI` or a registered UI module's assembly, with no host call; the prefix keeps the API's `perm:` policy provider from intercepting it in a host that wires both. It reads the claim only (a UI head has no permission registry), so it suits a host whose tokens carry permission claims.

## [1.275.0] - 2026-11-03

Fixes for the framework defects found by ADC Local Test Run 15, plus authenticated file downloads on every head. No breaking changes.

### Added

- **Authenticated downloads in `ApiFileDownloadButton`** (MMCA.Common.UI). `RequiresAuthentication` (default `false`) makes the browser branch fetch through the same `HttpClientName` client the native branch uses, which attaches the bearer token on every head, a Blazor Server circuit included, and save the bytes through the shipped `_content/MMCA.Common.UI/file-download.js` module (an object URL over a `DotNetStreamReference`). Without it the browser keeps the plain link, which streams a large file without loading it into memory but carries no Authorization header, so an authenticated endpoint answered 401 on a Server circuit. `StagingFolderName` (default `null`) makes the native branch stage the file in a temp sub-folder emptied before each write, for sensitive exports such as a personal-data download. Existing callers behave exactly as before.

### Fixed

- **The credential-link pages work on MAUI** (MMCA.Common.UI.Maui). `AddMauiDeviceCapabilities` (called by `UseMauiDeviceCapabilities`) now registers the capabilities JS module the sign-in-link, confirm-email and reset-password pages read the URI fragment through; before, only the browser registration did, so every MAUI head reported a tapped link as "This link is incomplete."
- **Deep links are checked once percent-decoded** (MMCA.Common.UI). `DeepLinkDispatcher.TryComposeRoute` drops a route whose decoded path holds a control character, a backslash, a protocol-relative `//` opening or a `..` segment; the published route stays encoded. `DeepLinkListener` also guards the cold-start dispatch, so a route the navigation refuses is logged instead of raising the unhandled-error bar and leaving later deep links dead.
- **An unknown restored sort column is ignored** (MMCA.Common.UI). `DataGridListPageBase` forgets a `?s=` column the rendered grid does not have, so a stale or hand-edited URL no longer sends it to the API and fails the list with a 400.
- **The malformed-CSV message keeps its line number in every language** (MMCA.Common.Shared, MMCA.Common.API). `CsvReader` puts the line in the `Csv.Malformed` error's `Target`, the translated resources carry a `{0}` placeholder, and the edge localizer fills it from `Target` (keeping the English message when there is no target).
- **The change-password error summary refreshes with the form** (MMCA.Common.UI). `ChangePasswordCard` re-renders on the form's `ErrorsChanged`, so editing the current-password field clears "The current password is incorrect." from the summary.
- Dependencies: StackExchange.Redis 3.4.31, Anthropic 13.4.0, AngleSharp 1.9.1, Google.Cloud.SecretManager.V1 3.0.0 (Dependabot #661, #662).

## [1.274.0] - 2026-11-02

A redeemed sign-in link signs the browser in behind the same-origin API proxy without host configuration. No breaking changes.

### Fixed

- **A redeemed sign-in link now signs the browser in behind the same-origin API proxy** (MMCA.Common.UI.Web). `SameOriginApiProxySettings.DefaultTokenIssuingPaths` includes `auth/sign-in-link/redeem`, so the proxy moves the redeem response's token pair into the HttpOnly session cookies, as it does for sign-in, registration and the OAuth exchange. Before, a host that offered sign-in links behind the proxy had to list the path in `SameOriginApiProxy:AdditionalTokenIssuingPaths`, or the redeem succeeded at the API and still landed the browser signed out (script may not seed the cookies in proxy mode). A host that already lists it keeps working (the proxy merges both lists into one set) and can drop the entry.

## [1.273.0] - 2026-11-01

Fixes for the silent mobile sign-outs seen on ADC's 2026-10-17 conference day, opt-in sign-in links, a duplicate-email registration that goes straight to sign-in, and a CSV reader.

**Breaking:** `MauiTokenStorageService` is removed (MMCA.Common.UI.Maui; `AddCommonMauiTokenStorage()` now registers `SecureStoreTokenStorageService`). In MMCA.Common.Testing.E2E, `RegisterPage.EmailAlreadyRegisteredAlert` is removed and `UserRegistrationTestsBase.Register_WithDuplicateEmail_ShouldShowError` is renamed `Register_WithDuplicateEmail_ShouldGoToSignInWithTheAddressPrefilled`. `AuthSessionIssuer`'s constructor gains an optional `ILogger` (source-compatible). See [UPGRADING.md](UPGRADING.md).

### Added

- **Opt-in lost-response recovery for refresh rotation** (MMCA.Common.Application, BR-206). `RefreshSessions:LostResponseRecoveryMinutes` (default 0, off) lets a client that never received its rotated pair present the old refresh token again within the window: the never-presented successor is rotated instead of revoking every session the user holds. It applies only while the presented row was revoked as `Rotated` inside the window and its successor is still live and unused; a used or expired successor, or a presentation past the window, keeps the family revocation. A sibling that just recovered the same stale token answers 409 like any rotation race. A recovery logs a Warning through the new optional `ILogger` on `AuthSessionIssuer`.
- **Sign-in links** (ADR-116, all opt-in, nothing changes until a host turns them on):
  - `ISignInLinkTokenService` and `SignInLinkTokenService` (over `ICacheService`): hashed at rest, single use, one active token per address and purpose (`SignIn` 15 minutes, `Invite` 14 days), a per-address request throttle and an attempt cap. An invitation token carries an optional provisioning name. Registered by `AddSignInLinks(configuration)`, settings in `Authentication:SignInLinks` (`Enabled` defaults to false, `SignInUrl`, the two lifetimes, the throttle and the cap). `SignInLinkSettings.ComposeLink` builds the fragment-borne link an app's own invitation email uses.
  - `SendSignInLinkHandlerBase`: always succeeds, so the response never says whether an address holds an account, and never creates an account.
  - `RedeemSignInLinkHandlerBase` with `IRedeemSignInLinkCommand`: spends the token before any account lookup, confirms the address, creates an invited account only through the overridable `ProvisionUser` hook (the default refuses), then opens the session. `OnUserProvisionedAsync` and `OnEmailOwnershipProvedAsync` are the app's post-save hooks.
  - `IAuthenticationService.SignInVerifiedEmailOwnerAsync` (a default member that rejects, so existing implementations keep compiling); `AuthenticationServiceBase` implements it with the app's sign-in gate and refuses an account with an enrolled second factor, so mailbox access alone never bypasses it.
  - `SignInLinkControllerBase`: anonymous `POST sign-in-link` (always 202) and `POST sign-in-link/redeem`, both under the `auth-ip` limiter.
  - UI: the `/auth/sign-in-link` page reads the address and token from the URI fragment and redeems only on a tap of Continue (a mail scanner that renders the page cannot spend the token), with a Terms and Privacy consent line when the host publishes a Terms URL. `ISignInLinkUIService` (implemented by `AuthUIService`). The sign-in page offers "Email me a sign-in link" when `SignIn:OfferSignInLink` is set (new `SignInSettings`, which also carries `SignInLinkLandingPath`). English and Spanish strings. `SignInLinkPageTestsBase` in MMCA.Common.Testing.UI for consumers to subclass.
- **`CsvReader`** (MMCA.Common.Shared, `MMCA.Common.Shared.Serialization`): RFC 4180 reading into a `CsvTable` (quoted fields with commas, doubled quotes and line breaks; CRLF, LF and CR; a byte-order mark; blank lines skipped), header lookup by name or prefix ignoring case (`FindColumn`, `FindColumnStartingWith`), and malformed text reported as a `Csv.Malformed` validation failure naming the line.

### Changed

- **A registration refused because the address already has an account now goes straight to sign-in** (MMCA.Common.UI). The address is prefilled and carried in navigation history state, never the URL, and the sign-in page shows a notice with a Reset password button that opens Forgot password with the address still filled in. The inline alert on the register page and its strings (`Auth.Register.EmailAlreadyRegistered`, `Auth.Register.ResetPassword`) are retired. The 409 already told the caller the account exists, so this reveals nothing new.

### Fixed

- **A MAUI app whose session the server refused stops retrying the refresh and shows sign-in** (MMCA.Common.UI.Maui, MMCA.Common.UI). The MAUI token store re-sent a refresh the server could only refuse on every read and never cleared the dead pair, so the app looked signed in while every call failed (1,465 refresh 401s on ADC's conference day). `SecureStoreTokenStorageService` (MMCA.Common.UI, now unit tested in the slnx) implements `ISessionAwareTokenStorage`: a definitive refusal (400, 401, 403) of a held pair clears the store and raises `SessionEnded` once, so the shell signs out; a 409, 5xx or timeout keeps the pair; a sign-in that lands mid-refresh wins.

## [1.272.0] - 2026-11-01

A list-page fix that MudBlazor 9.12.0 (taken in 1.271.0) exposed. Consumers on 1.270.0 should move straight to this release.

### Fixed

- **`DataGridListPageBase` no longer reloads on an echo of its own saved state** (MMCA.Common.UI). Each save rewrites the URL and suppresses only the writer's own `LocationChanged` echo, so a second live instance on the same route heard it as a back/forward navigation, reloaded, saved, and rewrote the URL for the first instance to hear: the two reloaded each other without end. With MudBlazor 9.12.0 the cycle no longer stops on its own (ADC's bUnit tests that render a list page twice spun to thousands of renders). A location whose query equals what the stored state for the route builds is now treated as already applied; a real back/forward moves the URL off the saved state and still reloads. No API change.

### Dependencies

- `Meziantou.Analyzer` 3.0.318 -> 3.0.320 (Dependabot #651); no new finding at error severity.

## [1.271.0] - 2026-11-01

Dependency refresh from the 2026-11-01 NuGet audit. No API change.

### Dependencies

- NuGet audit 2026-11-01: `Grpc.AspNetCore`, `Grpc.AspNetCore.Server.Reflection`, `Grpc.Net.ClientFactory` and `Grpc.Tools` 2.84.0 -> 2.85.0, `Polly` and `Polly.Core` 8.8.1 -> 8.9.0, `MudBlazor` 9.11.0 -> 9.12.0, `AngleSharp` 1.8.6 -> 1.9.0, `Google.Apis.Auth` 1.77.0 -> 1.78.0, `StackExchange.Redis` 3.4.20 -> 3.4.29, `Scalar.AspNetCore` 2.18.3 -> 2.18.7, `Microsoft.Extensions.Caching.StackExchangeRedis` 10.0.13 -> 10.0.14, `Meziantou.Analyzer` 3.0.317 -> 3.0.318, and patch updates of `AWSSDK.DynamoDBv2` and `AWSSDK.S3`. Every lock file regenerated, the out-of-slnx projects included.
- Dependabot now ignores `Xamarin.Firebase.Messaging` majors and `Xamarin.AndroidX.Biometric` past 1.1.0.30 (both fail the android restore with NU1608 against the AndroidX `.Ktx` bounds), and the `StyleCop.Analyzers` 1.3 prerelease line until it settles.

## [1.270.0] - 2026-10-31

Two pieces the MAUI heads each wrote by hand move into the framework.

### Added

- **`PlatformDeepLinks.TryPublish`** (MMCA.Common.UI.Maui, `MMCA.Common.UI.Maui.Capabilities.Navigation`): one call from a head's `MainActivity` (`OnCreate`, `OnNewIntent`, with the `Intent`) or `AppDelegate` (`OpenUrl`, `ContinueUserActivity`, with the `NSUrl`) turns the link into an in-app route and publishes it to `IDeepLinkDispatcher`. The route is the link's ENCODED path, query and fragment (the scheme and host are dropped), and a route that is not app-relative is dropped silently instead of thrown out of the platform callback (SEC-Common-88, SEC-ADC-65). It replaces the route code each head wrote by hand, which had diverged: one head kept the fragment and the encoding, the other decoded the path and dropped the fragment. Additive; a head that keeps its own code is unaffected.
- **`DeepLinkDispatcher.TryComposeRoute`** (MMCA.Common.UI): the platform-neutral half of the above, which builds the route from encoded parts and applies `IsAppRelativeRoute`. Additive.
- **`AppLockSettingCard`** (MMCA.Common.UI, `MMCA.Common.UI.Components.Capabilities`): the opt-in app-lock switch that `BiometricGate` enforces, for a head's device-settings page. Turning it on asks for the biometric first and stores `DevicePreferenceKeys.AppLockEnabled` only on success (the switch redraws from the real value after a refused check, ADC A-43); turning it off needs no check. Where the device has no fingerprint, face or screen lock, the card says so instead of showing a switch. English and Spanish strings ship with it. Additive.

## [1.269.0] - 2026-10-31

The PrerenderStateBudget API plus the fixes from the 2026-10-31 bug hunt.

### Added

- **`PrerenderStateBudget` is public** (MMCA.Common.UI, `MMCA.Common.UI.Common`): `TryPersistAsJsonWithinBudget<TValue>` serializes once and persists only when the JSON fits `MaxJsonBytes` (14 KB), so a consumer page persisting content-sized prerender state keeps the circuit-start message under SignalR's 32 KB limit without re-implementing the check and serializing twice (drift analysis 2026-10-31: Store's CatalogBrowse copied it by hand). Additive; no consumer change required.

### Fixed

Fixes from the 2026-10-31 bug hunt.

- **A list page no longer steals focus or clears toasts when it writes its grid state into the URL** (M264). `FocusOnInAppNavigate` and `StaleToastSweeper` now ignore a location change that keeps the path and rewrites only the query string or fragment. A freshly loaded list page leaves focus at the document start, so the first Tab reaches "Skip to main content", and a sort, filter or page change no longer removes a toast such as "Deleted". Navigating to another page behaves as before. No consumer change required.
- **Signing out on a slow or degraded circuit always ends signed out, and saving list-page state no longer faults in the background** (L248). `ListPageStateService.ClearAsync`, `HydrateFromSessionAsync` and `PersistToSessionAsync` now swallow a JS interop timeout (`TaskCanceledException`) as they already swallowed the other interop failures. Before, a timeout in the sign-out clear threw before the auth state flipped to anonymous, so the shell stayed signed in until reload. No consumer change required.
- **The Spanish accent gate no longer rejects the verb forms `confirmo` and `visito`** (L249). `SpanishAccentTestsBase`'s default word list drops both: "Confirmo que acepto..." and "Visito..." are correct unaccented Spanish (first-person present), so a consent or visit label no longer needs an `AllowedEntries` exception. Every other word on the list, including `titulo`, `publico` and `limite`, is still rejected. A subclass that listed `confirmo` or `visito` in `AllowedEntries` can remove those entries. To keep rejecting them, add them back with `[.. base.UnaccentedWords, "confirmo", "visito"]`.
- **The cost-tag gate now checks conditional and looped container apps** (L250). `CostTagConventionTestsBase` discovered only container apps declared as `= {`. It now also discovers `= if (cond) {`, `= [for x in xs: {` and `= [for x in xs: if (cond) {`, so an optional or per-item app without a `service` tag fails the gate instead of passing unchecked. Templates that declare every app in the plain form (ADC and Store today) see no change.
- **A US ZIP code with non-ASCII digits is now rejected** (L251). `UsPostalRegions.IsValidZipCode`, and through it `UsZipCodeRules` and `UsAddressValidator`, accepted any Unicode decimal digit (Arabic-Indic or full-width digits, for example), because the pattern used `\d`. It now accepts only ASCII `0-9`. A ZIP like "30135" or "30135-1234", with or without surrounding spaces, is still valid. A request carrying non-ASCII digits that passed validation before now fails it.
- **The AWS adapters treat a dropped connection or a timeout as one failed call, not an unhandled exception** (L252). `SnsNativePushSender`, `SnsPushDeviceRegistrar` and `S3FileStorageService` now handle `HttpRequestException`, `IOException`, `TimeoutException` and an uncalled-for cancellation like an AWS service failure. A native push send logs the failing user lookup or endpoint and still delivers to the rest, a device register or unregister returns the `PushDevice.UpsertFailed` or `PushDevice.DeleteFailed` result instead of a 500, and an S3 timeout is the `FileStorage.UploadFailed` or `FileStorage.DeleteFailed` result. The caller's own cancellation always propagates. No consumer change required.

## [1.268.0] - 2026-10-31

Fix from the 2026-10-31 ADC vs Store drift analysis.

### Fixed

- **A new account now stores the language it registered in, so its confirmation email arrives in that language** (drift analysis 2026-10-31, D1: an ADC attendee who registered from the Spanish UI got the email in English). The email is composed later by an internal command, outside the request, in the recipient's stored culture. `AuthenticationServiceBase.RegisterAsync` now seeds `PreferredCulture` right after `CreateUser` when the user implements `IUserPreferences` and has none: the request's UI culture resolved to the closest supported culture, skipping the pseudo-locale and storing nothing for the default. A culture `CreateUser` already set is kept. No consumer code change; Store can delete its own copy of this seeding from its `CreateUser` override.

## [1.267.0] - 2026-10-31

Fixes from Store Local Test Run 3 (manual suite, 2026-10-31), plus the remaining-window `Retry-After` on every fixed-window limiter.

### Fixed

- **Every in-memory fixed-window rate limiter now answers a 429 with `Retry-After` set to the seconds left in the current window, not the whole window** (Store Local Test Run 2, X-18, saw `Retry-After: 60` from the Gateway edge limiter mid-window). The 1.266.0 remaining-window limiter, until then wired only into `AddCommonRateLimiting`, is now one internal source file (`Source/Build/RateLimiting/RemainingWindowFixedWindowRateLimiter.cs`) compiled into MMCA.Common.API, MMCA.Common.Aspire and MMCA.Common.UI.Web, and backs the Gateway edge limiter (`AddGatewayRateLimiting`) and the Blazor host limiter (`AddUiRateLimiting`) too. MMCA.Common.Gateway links the same source file for its named route policies (`AddGatewayRoutePolicies`), so it still takes no MMCA package reference. No public API change.
- **Signing out now forgets every list page's saved search, filters and paging** (Store Local Test Run 3, D7: the next account signing in on the same tab saw the previous account's My Orders search applied). `JwtAuthenticationStateProvider` takes an optional `ListPageStateService` (new constructor overload, picked by DI on every head) and clears it on every sign-out: Logout, Sign out everywhere, an unrefreshable session, and a session ended on the server (`ISessionAwareTokenStorage.SessionEnded`). The new `ListPageStateService.ClearAsync()` empties the in-memory state and removes only the `mmca.lps:*` keys from `sessionStorage`.
- **A list page no longer persists a prerendered grid page too large for the circuit-start message** (Store Local Test Run 3, D1: a 39 KB prerender snapshot exceeded SignalR's 32 KB `MaximumReceiveMessageSize`, so the circuit closed, reconnected and never became interactive). `DataGridListPageBase` now persists its last grid page only when its JSON is within 14 KB, through one internal helper (`PrerenderStateBudget.TryPersistAsJsonWithinBudget`); over the budget nothing is persisted and the first interactive load fetches, as it does without a prerender. No public API change.

## [1.266.0] - 2026-10-30

Fixes from Store Local Test Run 2 (manual suite, 2026-10-30).

### Added

- Added: `FocusOnInAppNavigate` (MMCA.Common.UI, `MMCA.Common.UI.Layout`), Blazor's `FocusOnNavigate` for in-app navigation only. `Routes` now uses it, so a fresh page load leaves focus at the document start and the first Tab reaches "Skip to main content"; Blazor's component also fired on the first render and put focus on the h1, so the first Tab skipped the skip link. Every in-app navigation still moves focus to the new page's h1.

### Fixed

- Fixed: `DataGridListPageBase` restores a sort from the URL or saved state over the page's default column sort. Every list page seeds a default sort, so `?s=Name&sd=desc` loaded ascending and the URL was rewritten to the default. The restored sort now drives the first fetch and is applied to the grid header; a column the grid does not have is ignored, and once the user sorts a column the grid's own sort is authoritative again.
- Fixed: `MobileInfiniteScrollList` renders its "Loading more items" status while the next page is in flight. The load starts from a JS callback, so nothing rendered until the fetch ended and the status never painted.
- Fixed: the in-memory fixed-window rate limiter's `Retry-After` states the seconds left in the current window, not the whole window (it always read 60). The Redis limiter already did.
- Fixed: the reconnect dialog shows only the "trying again in N seconds" line while retrying. Blazor keeps the first-attempt class on the dialog, so "Rejoining the server..." showed at the same time.
- Fixed: `theme.js` and `theme-prepaint.js` read the stored Day/Dark mode from localStorage first and the `mmca_theme` cookie second. An Android WebView flushes its cookie store lazily, so a MAUI app killed soon after a toggle relaunched in the previous mode.

## [1.265.1] - 2026-10-27

### Added

- Added: `ProfileManagementTestsBase.FillStateAsync(ProfilePage)` (MMCA.Common.Testing.E2E, protected virtual). `ChangeAddress_ShouldUpdateProfileAddress` typed "TS" into the State field, which fails on an app whose State field is a picker (a read-only MudSelect combobox cannot be filled). The default keeps typing into a text field; an app with a picker overrides it to choose an option. Consumers that keep a text field change nothing.

## [1.265.0] - 2026-10-27

### Added

- Added: `IUIModule.PublicAppBarComponentTypes` (default empty). `AppBarComponentTypes` render for a signed-in user only, so an app had no app bar slot for a control a signed-out visitor needs (a storefront's search box or cart). Components in the new slot render for every visitor, ahead of the culture and theme controls, in `MainLayout`'s app bar and in `NavMenu`'s mobile quick-actions row; a component that should differ per sign-in state decides that itself. `AppBarComponentTypes` keep their authentication gate, and a module that contributes nothing leaves the app bar exactly as before.

## [1.264.0] - 2026-10-27

### Added

- Added: installable web app support for Blazor Web hosts (MMCA.Common.UI.Web, [ADR-136](https://ivanball.github.io/docs/adr/136-installable-web-app-service-worker.html)). `app.MapCommonServiceWorker()` serves `/service-worker.js` at the site root, anonymous, uncached and stamped with the package version so each release updates it. The worker handles GET navigations only: it sends every one to the network (with navigation preload) and shows the framework offline page (`_content/MMCA.Common.UI.Web/offline.html`) when the network fails. It never caches a page or a response, because a server-rendered page carries the signed-in user's data; API calls, the Blazor circuit, hubs and framework files never pass through it. `_content/MMCA.Common.UI.Web/pwa-register.js` registers it after the page `load` event, in a secure context only (a file, because the host CSP blocks inline script). `Pwa:ServiceWorker:Enabled=false` is the kill switch: it serves a worker with no fetch handler that deletes the offline cache, which every installed client takes on its next navigation. The host supplies the app identity itself (`manifest.webmanifest`, icons, `theme-color`); the existing CSP already allows a same-origin manifest and worker, and the UI rate limiter already exempts both paths. A host that maps nothing changes nothing.

### Dependencies

- `Polly` and `Polly.Core` 8.8.0 -> 8.8.1, `Google.Cloud.Firestore` 4.5.0 -> 4.6.0, and patch updates of `AWSSDK.DynamoDBv2`, `AWSSDK.RDS`, `AWSSDK.S3`, `AWSSDK.SecretsManager` and `AWSSDK.SimpleNotificationService` (Dependabot #620). Every lock file regenerated, the out-of-slnx projects included.

## [1.263.0] - 2026-10-27

### Added

- Added: `UserPreferencesTestsBase.DarkPaletteBackgrounds` (MMCA.Common.Testing.E2E, protected virtual, default MudBlazor's PaletteDark background `#1a2027` and its rgba form). The two theme tests wait for `--mud-palette-background` to compute to one of these values. An app whose stylesheet re-points that variable at its own dark surface (MMCA.Store's rebrand uses `#1a1416`) overrides it with that value; before, the probe was hardcoded and those tests timed out while dark mode worked. Consumers that keep MudBlazor's dark palette change nothing.

## [1.262.0] - 2026-10-26

### Added

- Added: `IUIModule.FooterComponentTypes` (default empty). A module's footer content (an app's own footer links or brand block) renders inside `MainLayout`'s one `contentinfo` footer, after the footer text and legal links, and the footer renders for module content alone. Visible content registered as a `LayoutComponentTypes` entry is a sibling of the sidebar and main region in the desktop flex row, so it became an extra column beside the page instead of a footer. A module that contributes nothing leaves the footer exactly as before.
- Added: `IUIModule.NotFoundContentType` (default `null`). The framework's not-found page renders the first module-supplied component in place of its default content (icon, title, message, home button), so an app can show its own 404. The page title and the Access Denied view for a re-executed 403 are unchanged; with no module supplying one, the page is unchanged.
- Added: `Layout:ClearToastsOnNavigation` (default `false`). When on, `MainLayout` renders the new `StaleToastSweeper`, which removes the toasts that had been on screen for longer than `StaleToastSweeper.Grace` (750 ms) when the user navigates, so a toast about the page being left does not follow onto the next one. A toast raised in the same moment as the navigation (an action that reports its outcome and moves on) is kept.
- Added: `Layout:StampColorModeOnDocument` (default `false`). When on, `MmcaThemeProviders` mirrors the Day/Dark mode onto `<html data-mmca-color-mode="light|dark">` on its first interactive render and on every toggle (re-stamped after enhanced navigation), so an app's own stylesheet can follow the mode; MudThemeProvider only swaps its palette variables, which gave CSS nothing to select on. The attribute is deliberately distinct from the MAUI head's pre-paint `data-mmca-theme`, whose app.css rules it does not trigger.
- Added: US address support, opt-in. `UsPostalRegions` (MMCA.Common.Shared) lists the 50 states, DC, the five territories and the three military regions by USPS code, with `IsKnownCode`, `ToCode` (accepts a code or a full name) and `IsValidZipCode` (5 digits or ZIP+4), so a UI's state picker and the server accept the same codes. `UsAddressValidator` (MMCA.Common.Application) applies `AddressValidator`'s length rules and requires the city, a known state code and a well-formed ZIP code; the reusable `UsCityRules<T>`, `UsStateRules<T>` and `UsZipCodeRules<T>` follow the existing `*Rules<T>` pattern. `AddressValidator` itself is unchanged, so city, state and ZIP stay optional for apps that are not US-only.

### Fixed

- Fixed: the Redis output-cache store registered by `AddRedisOutputCaching` is now namespaced per application like the cache and distributed-lock keys (SEC-Common-53, ADR-135). `AddCaching` post-configures `RedisOutputCacheOptions.InstanceName` from the same prefix (`Cache:KeyPrefix` when set, otherwise `"{application namespace}:"`), so two applications on one Redis no longer serve or evict each other's output-cache entries and tag sets. An `InstanceName` a host sets explicitly is kept. On first deploy the output cache starts cold under the new prefix; no consumer change is needed. Infrastructure takes a direct `Microsoft.AspNetCore.OutputCaching.StackExchangeRedis` reference for the options type.
- Fixed: source comments and XML docs that contradicted the code they describe (found by the 2026-10-26 ADR audit). Documentation text only.

## [1.261.0] - 2026-10-25

### Changed

- Fixed: with the outbox off (the in-process default) or on a non-relational engine, `DomainEventSaveChangesInterceptor` dispatches each captured domain event on its own, so a throwing handler no longer stops the later events of the save (the isolation is per event: handlers registered after the throwing one for the same event are still skipped). The failure is logged at Error as not retried, instead of the Warning that claimed the outbox processor would retry it; handlers that need retry need the outbox. `SafeDomainEventHandler` now says the event is redelivered only when the outbox is on. (M255)
- Changed: a refresh token whose session was already revoked by reuse detection (`ReasonReuseDetected`) now fails that request alone, like a signed-out or cap-evicted session, instead of revoking the user's new sessions again. A swept row is dead by construction, so the re-revoke bought no theft containment and let any holder of a swept token sign the user out of their re-established sessions on demand. A genuine replay lands on a rotated row and keeps the BR-206 family revoke. Both presentation paths of `AuthSessionIssuer` change. UPGRADING.md, [1.261.0]. (L232)
- Changed: the registration rate-limit cache key carries a hex SHA-256 of the client IP instead of the raw address, so the IP no longer appears in Redis key names or cache read-fault logs. The live per-IP registration counters restart once on deploy (the key names change). (L237)

### Fixed

- Fixed: a `Money` JSON payload that omits the currency or sends it as `null` is refused as a `JsonException` instead of an `ArgumentNullException`, so the MVC body formatter answers 400 with the JSON path instead of a 500 (the Store catalog price and discount endpoints, for example). `Money.Create` still throws `ArgumentNullException` for a null currency. (M259)
- Fixed: the TOTP single-use guard in `TwoFactorAuthenticator` reads, compares and writes the last accepted time step under an `IDistributedLock` on the account's step key, so two concurrent submissions of one code can no longer both pass; a submission that cannot take the lock is answered as an invalid code. (L235)
- Fixed: `IAuditTrailReader.GetForEntityAsync` computes the page offset in `long` and returns an empty page when it exceeds `int.MaxValue` rows, instead of wrapping to a negative offset (which SQLite reads as 0 and SQL Server rejects), and caps the page size at 500, the `OutboxAdministration` cap. (L233)
- Fixed: the outbox dead-letter retention window runs from the last failed attempt instead of `OccurredOn`: the sweep keys on `LockedUntil` (stamped on every failed attempt, cleared by a replay and re-stamped by the next failure), falling back to `OccurredOn`, and the unresolvable-type dead-letter path stamps `LockedUntil` instead of clearing it. A replayed or long-delayed row that dead-letters again keeps its full window instead of being purged on the next sweep. No migration. (L234)
- Fixed: `FaultIntegrationEventConsumer<TEvent>` logs at Error and counts only the faults this host produced. MassTransit publishes every `Fault<TEvent>` to a topic each co-consuming service subscribes to, so a service consuming the same event used to log and count the other services' faults as its own; a fault whose `Host.Assembly` names another assembly now gets one Debug line instead. A fault with no host information keeps the Error. `broker.fault.count` gains a `faulting_assembly` tag. (L236)
- Fixed: `ContentPolicyGuardrail` in Redact mode passes a user content item with no marker through by reference and keeps the `AdditionalProperties` and `Annotations` of a text item it rebuilds, the fidelity `PiiRedactionGuardrail` already had; both guardrails now keep `ChatMessage.CreatedAt` on the message they rebuild. (L244)
- Fixed: the confirmed-tools stamp (`mmca.tool.confirmed`) is read when it arrives as a `JsonElement` string or array, the shape options carried over the wire bind to, so a confirmed consequential tool is no longer stripped silently. (L245)
- Fixed: the SNS native push adapter (MMCA.Common.Aws) publishes once per endpoint instead of once per installation row, so two installation ids holding one device token no longer deliver duplicates; a stale shared endpoint removes every row pointing at it; and deleting one installation removes the endpoint only when no other row of the same user still points at it, so a reinstall no longer lets the old installation id delete the new one's endpoint. A token shared across two users' installation ids remains a documented, self-healing edge. (M260)
- Fixed: the S3 (MMCA.Common.Aws), Cloud Storage (MMCA.Common.Gcp) and Blob (MMCA.Common.Azure) file stores answer a transport failure that never produced a service response (`HttpRequestException`, `IOException`, or a timeout the caller did not request) with the `FileStorage.UploadFailed` / `FileStorage.DeleteFailed` Result instead of letting the exception escape as a 500; the caller's own cancellation still propagates. (M261)
- Fixed: `AiDependencyIsolationTestsBase.GovernedAiPackage_ShouldStayBehind_Infrastructure` now enforces. `ArchitectureRules.GovernedAiPackageStaysBehindInfrastructure` matched the dotted entry `MMCA.Common.AI.`, which NetArchTest never matches (it compares whole namespace segments), so the gate passed vacuously in every subclass; it now matches the new undotted `ArchitectureRules.GovernedAiPackageNamespace` (`MMCA.Common.AI`, which never matches `MMCA.Common.API`). `GovernedAiPackagePrefix` keeps its dotted value for the assembly-name check. (M257)
- Fixed: `FormsConventionTestsBase.AdminCreateForms_ReadRequirednessOffTheirModel` strips Razor and HTML comments from each scanned file before looking for `ModelValidation.IsRequired`, so a commented-out marker no longer satisfies it, the same treatment the marker and password checks got in M238. New `protected virtual string ModulesRoot` points the create-form scan at another folder. (M258)
- Fixed: the slice-cohesion rule checks every handler interface a class implements, not only the first one, and the unique-source upcaster rule rejects a class declaring more than one `IEventUpcaster<,>` contract (the registry indexes one `SourceType` per instance, so such a class silently loses a rung of the chain). (L242)
- Fixed: the Spanish accent gate no longer rejects unaccented `aun`, which is correct Spanish for "even" (the accented form means "still"); it joins `esta` and `solo` among the deliberately omitted words. (L243)
- Fixed: the mobile card load of `DataGridListPageBase<TDto>` keeps the persisted desktop grid page and RowsPerPage (and the URL's `ps=`) instead of overwriting them with 0, which restored nothing and sent a user back to page 1 with 10 rows after narrowing the viewport. The virtualized grid still saves 0 (it has no pager). (L239)
- Fixed: the cached `/health` and `/health/ready` endpoints (`MapCachedHealthChecks`) write the same `Cache-Control: no-store, no-cache`, `Pragma: no-cache` and past `Expires` headers the stock `MapHealthChecks` writes, as their documentation promises. (L240)
- Fixed: `E2ETestConfiguration` (MMCA.Common.Testing.E2E) parses `E2E_TIMEOUT`, `E2E_AUTH_TIMEOUT`, `E2E_AUTH_GRACE` and `E2E_SLOWMO` with the invariant culture (so `30,000` is 30000 under every machine culture) and falls back to the default for a timeout that is zero, negative or not finite (Playwright reads 0 as no timeout); `E2E_SLOWMO=0` stays valid. A new `MMCA.Common.Testing.E2E.Tests` project covers it. (L241)

### Documentation

- Documented: `DataExportControllerBase.CreateQuery` and `IUserOwnedRequest.CurrentUserRole` state that the role passed is the first role claim, the only one on the single-role tokens the framework mints, and that a host issuing multi-role tokens overrides `CreateQuery` to pass its privileged role when `IsInRole` holds. No behaviour change. (M256)
- Documented: `PushNotificationSettings.HubPath` states that the shipped `NotificationHubService` client connects at the default `/hubs/notifications`, so a host moving the hub must also move the client, the gateway route, `RateLimiting:HubPathPrefixes` and the same-origin proxy exemption. No behaviour change. (L238)

## [1.260.0] - 2026-10-25

### Changed

- Dependency updates (#607): ASP.NET Core, EF Core and Microsoft.Extensions packages 10.0.13 -> 10.0.14 (Authentication.Google, Authentication.JwtBearer, Components.Authorization, Components.Web, Mvc.Testing, OpenApi, OutputCaching.StackExchangeRedis, SignalR.Client, SignalR.StackExchangeRedis, EntityFrameworkCore.Cosmos, .Design, .SqlServer, .Sqlite, .Tools, Configuration.Abstractions, Configuration.Json, Http, Localization, Options.DataAnnotations, System.Security.Cryptography.Pkcs), MassTransit family 8.5.11 -> 8.5.12, bunit 2.12.5 -> 2.13.3, AngleSharp 1.8.5 -> 1.8.6. Consumers that pin any of these must align to the same versions to avoid NU1605 package downgrades.

## [1.259.0] - 2026-10-25

### Breaking

- **Breaking:** image normalization leaves the framework. `IImageProcessor` (MMCA.Common.Application) and `SkiaSharpImageProcessor` (MMCA.Common.Infrastructure) are removed, `AddInfrastructure` no longer registers an image processor, and MMCA.Common.Infrastructure no longer depends on SkiaSharp. SkiaSharp's native libraries (about 490 MB per project: 322 MB for the three Windows builds, 149 MB for 13 Linux builds, 16 MB for macOS) were copied into every project that referenced MMCA.Common.Infrastructure. That ran consumer CI runners out of disk, and only one consumer use case ever called the processor. `ImageContentSniffer` stays: it is dependency-free and validates uploads in more than one consumer. An application that normalizes images owns its processor. Map and fix: UPGRADING.md, [1.259.0].

## [1.258.0] - 2026-10-25

### Breaking

- **Breaking:** image normalization runs on SkiaSharp (MIT) instead of SixLabors.ImageSharp. `MMCA.Common.Infrastructure.Storage.ImageSharpImageProcessor` is removed and replaced by `SkiaSharpImageProcessor`, which keeps the same `IImageProcessor` behavior and the same `MaxDecodedPixels` / `MaxDecodedDimension` constants, and `AddInfrastructure` registers it as before. `DependencyVersionTestsBase.ImageSharp_MustNotExceed_MajorVersion3` and `ImageSharpPackageIds` are removed with the pin they guarded. MMCA.Common.Infrastructure now depends on `SkiaSharp` and `SkiaSharp.NativeAssets.Linux.NoDependencies` 4.153.1 and no longer on `SixLabors.ImageSharp`, so the five ImageSharp 3.1.12 advisories accepted in 1.234.0 no longer apply and their `NuGetAuditSuppress` entries are gone; consumers delete theirs. Map and fix: UPGRADING.md, [1.258.0].

### Changed

- Dependency updates: Aspire 13.6.2 -> 13.6.4, Anthropic 12.60.0 -> 13.3.0 (MMCA.Common.AI.Anthropic; the SDK's only breaking change is support for API version 2026-10-21), Microsoft.Maui.Controls and Microsoft.AspNetCore.Components.WebView.Maui 10.0.110 -> 10.0.120, StackExchange.Redis 3.4.5 -> 3.4.20, Microsoft.Playwright 1.63.0 -> 1.64.1, Meziantou.Analyzer 3.0.315 -> 3.0.317, Google.Apis.Auth 1.76.0 -> 1.77.0, Azure.Extensions.AspNetCore.DataProtection.Blobs 1.5.4 -> 1.5.5 and .Keys 1.6.4 -> 1.6.5, Scalar.AspNetCore 2.18.2 -> 2.18.3. AngleSharp stays at 1.8.5: 1.8.6 breaks bUnit 2.12.5 at runtime (TypeLoadException in its generated select-element wrapper). Holds re-verified on MAUI 10.0.120 and unchanged: Xamarin.AndroidX.Biometric 1.1.0.30 and Xamarin.Firebase.Messaging 124.1.2 (NU1608 on the android restore), MassTransit 8.x, Microsoft.OpenApi 2.x.

### Fixed

- MMCA.Common.Aspire references `Microsoft.Data.SqlClient` directly, so the SQL Server health check runs on the central 7.1.1 driver instead of the 5.2.2 floor `AspNetCore.HealthChecks.SqlServer` 9.0.0 carries. That floor pulled in the deprecated `Azure.Identity` 1.11.4, `Microsoft.Identity.Client` 4.61.3, `Microsoft.Identity.Client.Extensions.Msal` 4.61.3 and the legacy `Microsoft.IdentityModel.*` 6.35.0 packages.

- **The MassTransit v8 ceiling now covers every MassTransit package the framework pins.** `DependencyVersionTestsBase.MassTransitPackageIds` listed only `MassTransit`, `MassTransit.RabbitMQ` and `MassTransit.Azure.ServiceBus.Core`, so a v9 bump of `MassTransit.AmazonSQS` (pinned since 1.255.0) or `MassTransit.SqlTransport.PostgreSQL` (1.257.0) went unchecked. Both are now in the default list. Only MMCA.Common subclasses the base with that list; a consumer that subclasses it keeps overriding the list with the ids its own `Directory.Packages.props` declares.
- The `NativePushPayloads` doc comment no longer says every push adapter calls it: the FCM adapter maps the same fields onto FirebaseAdmin's typed message instead.
- MMCA.Common.Testing.Azure.Tests gains the `CloudVendorRulesTests` pin its sibling adapter test projects have, on the type-level rule (the assembly rule also catches any `.Azure`-suffixed reference, so it cannot show that the `MMCA.Common.Testing.Azure` entry is load-bearing).

## [1.257.0] - 2026-10-24

### Added

- **AWS parity for the four capabilities that were Azure-only.** Every call is opt-in, each is a no-op until its gate key is set, and the core packages still reference no AWS SDK.
  - `builder.AddAwsSecretsManagerConfiguration()` loads every secret under `SecretsManager:NamePrefix` into `IConfiguration` with the Key Vault naming rule (the prefix is stripped and `--` maps to `:`, so `adc/prod/ConnectionStrings--Default` arrives as `ConnectionStrings:Default`). Optional keys: `Region`, `ServiceUrl`, `AccessKeyId` + `SecretAccessKey` (else the AWS default credential chain), `ReloadIntervalMinutes`. String-valued secrets only; a batch read error fails startup naming the secret.
  - `builder.AddAwsDataProtection()` persists the DataProtection key ring to Systems Manager Parameter Store (`Amazon.AspNetCore.DataProtection.SSM`) as KMS-encrypted SecureString parameters under `DataProtection:SsmParameterPrefix`, with optional `DataProtection:KmsKeyId`; `DataProtection:ApplicationName` is shared with the Azure call.
  - `services.AddAmazonSnsPush(configuration)` swaps the null `INativePushSender` / `IPushDeviceRegistrar` for SNS mobile push (FCM v1 and APNs platform applications) with installations kept in a DynamoDB table (partition key `InstallationId`, global secondary index `UserId-index` on `UserId`). Keys: `NativePush:Enabled` plus `NativePush:Sns:FcmPlatformApplicationArn`, `ApnsPlatformApplicationArn`, `BroadcastTopicArn`, `InstallationsTable`, `Region`, `ServiceUrl`, `AccessKeyId`, `SecretAccessKey`. A conditional write keeps the existing ownership rules (a conflict unless the request presents the same push channel, owner-scoped delete); broadcast publishes to one topic every endpoint subscribes to; disabled endpoints are pruned on send.
  - `services.AddAwsRdsIamAuthentication(configuration)` authenticates PostgreSQL connections to Amazon RDS / Aurora with IAM tokens (refreshed every 10 minutes), gated on `Rds:IamAuthentication:Enabled` with optional `Region`, `AccessKeyId`, `SecretAccessKey`. The connection string must carry `SSL Mode=Require` or stricter and no password. RDS for SQL Server has no IAM authentication: keep its password connection string in Secrets Manager and load it with `AddAwsSecretsManagerConfiguration()`.
- **`MMCA.Common.Gcp`, the Google Cloud adapter package**, with the same opt-in, gated, one-call-per-capability posture and Application Default Credentials throughout (no HMAC or service-account keys in configuration).
  - `services.AddGoogleCloudStorage(configuration)`: an `IFileStorageService` over `Google.Cloud.Storage.V1`, gated on `FileStorage:GcsBucket` (optional `GcsPublicBaseUrl`, `GcsServiceUrl`, `GcsProjectId`). The `Gcs` prefix keeps the shared `FileStorage` section unambiguous beside the Azure (`ContainerName`) and S3 (`Bucket`) keys.
  - `builder.AddGoogleSecretManagerConfiguration()`: the latest enabled version of every secret under `GoogleSecretManager:NamePrefix` in `GoogleSecretManager:ProjectId`, with the same `--` to `:` naming rule (optional `ReloadIntervalMinutes`).
  - `builder.AddGoogleCloudDataProtection()`: the key ring in one Cloud Storage object (`DataProtection:GcsObjectUri`, `gs://bucket/path/keys.xml`) written under `IfGenerationMatch` with a bounded retry, optionally encrypted at rest with Cloud KMS (`DataProtection:GcpKmsKeyName`). Google's own DataProtection packages are prerelease only, so this is the framework's own repository and encryptor.
  - `services.AddFirebaseCloudMessagingPush(configuration)`: native push over FCM HTTP v1 with a Firestore installation registry (`NativePush:Enabled` plus `NativePush:Fcm:ProjectId`, `InstallationsCollection`, `BroadcastTopic`). FCM registration tokens only: an APNs-platform registration fails validation, so an iOS client registers an FCM token on this adapter. Broadcast goes to an FCM topic; unregistered tokens are pruned on send.
  - `services.AddCloudSqlIamAuthentication(configuration)`: PostgreSQL on Cloud SQL with IAM access tokens (`sqlservice.login` scope, refreshed every minute), gated on `CloudSql:IamAuthentication:Enabled`; SSL Mode Require or stricter, no password. Cloud SQL for SQL Server has no IAM database authentication.
  - `builder.AddGoogleCloudTelemetryExporter()`: traces and logs over OTLP straight to the Google Cloud Telemetry (OTLP) API with an Application Default Credentials bearer token and the quota project header, gated on `GoogleCloudTelemetry:ProjectId` (optional `Endpoint` for a regional endpoint). Called after `AddServiceDefaults()`, like the Azure Monitor exporter; the vendor-neutral OTLP exporter's headers never reach Google. Metrics are not exported by this call: the Telemetry API caps a request at 200 data points and OpenTelemetry .NET offers no supported way to split one metric, so metrics go through the Google-built OpenTelemetry Collector.
  - The `gcp-integration` CI job runs the adapter against fake-gcs-server and the Firestore emulator (not a required check).
- **`MessageBus:Provider=PostgreSql`, a third built-in broker transport**: the MassTransit v8 SQL transport for PostgreSQL (`MassTransit.SqlTransport.PostgreSQL` 8.5.11, Apache-2.0) with the shared receive policies and native delayed redelivery. The bus runs on the shared `NpgsqlDataSource`, so an IAM token provider applies to it. MassTransit's schema migrator connects by connection string only, so `MessageBus:PostgreSql:MigrateOnStartup=false` (default true) lets an IAM-only host create the schema in a separate step; optional `MessageBus:PostgreSql:Schema` and `Role` (both default `transport`). It is the broker option for Google Cloud, which has no MassTransit v8 Pub/Sub transport, and works on any PostgreSQL. Every consumer of MMCA.Common.Infrastructure now restores this package and Dapper.
- `services.AddNpgsqlDataSourceConfigurator(configurator)` and `INpgsqlDataSourceConfigurator` (MMCA.Common.Infrastructure): when one is registered, `PostgreSQLDbContext` and the Npgsql health check share one `NpgsqlDataSource` per connection string, so a password provider reaches both. With none registered the connection-string path is unchanged.
- `NativePushPayloads.BuildFcmV1Payload` / `BuildApnsPayload` are now public in MMCA.Common.Infrastructure (`MMCA.Common.Infrastructure.Notifications.Push`), shared by both push adapters; output is byte-identical to the former Azure-internal builders.
- `HostIntegrationNames.AwsSecretsManagerConfiguration` and `AwsDataProtection`. `AddServiceDefaults()` now also fails startup when `SecretsManager:NamePrefix` or `DataProtection:SsmParameterPrefix` is set without its adapter call, and when both `DataProtection:BlobStorageUri` and `DataProtection:SsmParameterPrefix` are set (two key rings split cookies across replicas). The `NativePush:Enabled` startup failure names both adapter calls.
- The `aws-integration` CI job (LocalStack) now also covers Secrets Manager load and reload, a key ring shared by two DataProtection providers, and the SNS + DynamoDB registry and publish paths (14 tests); the PostgreSQL tier covers a periodic password provider and the PostgreSql broker transport.

### Fixed

- **The type-level cloud-vendor rule never matched an Azure or AWS type.** `ArchitectureRules.CloudVendorDependencies` listed `Azure.`, `Microsoft.Azure.` and `Amazon.` with a trailing dot, which NetArchTest's namespace-segment matching never matches, so `CloudNeutralAssembliesNameNoVendorType` passed vacuously for every Azure and AWS type (the assembly-level rule and the build target still held). The roots now carry no dot, and adapter tests that fail with the old entries pin it.
- The `NativePush:Enabled` startup failure and the key-ring rule now name all three adapters, and the key-ring rule fails when more than one of `DataProtection:BlobStorageUri`, `SsmParameterPrefix` and `GcsObjectUri` is set.

## [1.256.0] - 2026-10-24

### Fixed

- **A `FileStorage` section no longer fails host startup.** The 1.255.0 startup tripwire treated any
  non-blank `FileStorage` value as a declaration that the host stores files, so a service that never
  stores files failed to start (and failed its build-time OpenAPI generation) whenever it shared
  configuration with one that does, for example one user-secrets id across every service of a
  solution. `CloudAdapterTripwire` now checks only `NativePush:Enabled`, a key that does declare
  intent. A host that stores files and lost its adapter call still fails each upload with
  `FileStorage.NotConfigured` from `NullFileStorageService`. The `AddServiceDefaults()` checks
  (`APPLICATIONINSIGHTS_CONNECTION_STRING`, `KeyVault:Uri`, `DataProtection:BlobStorageUri`) are
  unchanged.

## [1.255.0] - 2026-10-24

### Added

- `MMCA.Common.Azure`, the Microsoft Azure adapter package. It holds every Azure dependency the core packages used to carry: Key Vault as a configuration source (`builder.AddAzureKeyVaultConfiguration()`), the Blob + Key Vault DataProtection key ring (`builder.AddAzureDataProtection()`), the Azure Monitor exporter (`builder.AddAzureMonitorExporter()`), Azure Blob file storage (`services.AddAzureBlobFileStorage(configuration)`), Notification Hubs native push (`services.AddAzureNotificationHubsPush(configuration)`), the Azure Service Bus transport (`services.AddAzureServiceBusTransport()`) and the Entra ID SQL authentication provider (`Microsoft.Data.SqlClient.Extensions.Azure`, loaded by referencing the package; no call). Each capability is one registration call.
- `MMCA.Common.Aws`, the AWS adapter package. `services.AddS3FileStorage(configuration)` registers an S3-compatible `IFileStorageService` (Amazon S3, Cloudflare R2, MinIO, the GCS XML API) bound from the `FileStorage` section (`Bucket`, `Region`, `ServiceUrl`, `ForcePathStyle`, `PublicBaseUrl`, `AccessKeyId`, `SecretAccessKey`, and the two checksum knobs, default `WHEN_REQUIRED`). `services.AddAmazonSqsTransport()` registers the Amazon SQS/SNS broker transport for `MessageBus:Provider=AmazonSqs`, configured under `MessageBus:AmazonSqs` (`Region`, `ServiceUrl`, `AccessKeyId`, `SecretAccessKey`; without keys the AWS default credential chain is used). The `MMCA-*` ambient headers travel in the envelope body, not as SQS/SNS message attributes, so they never compete for the 10-attribute cap. An unconfigured `MessageBus:RedeliveryIntervalsSeconds` defaults to `[60, 300, 900]` on this transport, and a configured interval over 900 seconds (the SQS delay cap, which MassTransit would silently shorten to) fails `AddBrokerMessaging`.
- `MMCA.Common.Testing.Azure`, the home of the Azure Service Bus emulator broker-parity fixture (`ServiceBusEmulatorFixtureBase`).
- A broker-transport extension point in MMCA.Common.Infrastructure (`MMCA.Common.Infrastructure.Messaging.Transports`): `IBrokerTransport`, `BrokerTransportContext`, `services.AddBrokerTransport(transport)`, the `MessageBusProviders` constants (`InProcess`, `RabbitMq`) and `BrokerTransportPolicies` (`ApplyReceivePolicies`, `ApplyMessageRetry`, `ApplyBackpressure`, `BuildRedeliveryIntervals`), so an adapter transport applies exactly the retry, redelivery and backpressure the built-in RabbitMQ transport does.
- The cloud vendor boundary, enforced twice: the `EnforceCloudVendorBoundary` build target fails a core project that references an Azure, AWS or vendor MassTransit transport package (or an adapter package), and `CloudVendorIsolationTestsBase` (MMCA.Common.Testing.Architecture, with `ArchitectureRules.CloudNeutralAssembliesNameNoVendorType` and `CloudNeutralAssembliesReferenceNoVendorAssembly`) fails a core assembly that names a vendor type or references a vendor or adapter assembly. Exactly two references are exempt, both database engines: `Microsoft.EntityFrameworkCore.Cosmos` in MMCA.Common.Infrastructure and `Aspire.Hosting.Azure.CosmosDB` in MMCA.Common.Aspire.Hosting.
- `MessageBusSettings.DefaultRedeliveryIntervalsSeconds` (`[60, 600, 3600]`), plus `BrokerTransportPolicies.BuildRedeliveryIntervals(settings, defaultIntervalsSeconds)` and an `ApplyReceivePolicies(cfg, settings, redeliveryIntervals)` overload, for a transport whose broker needs a default of its own.
- The `aws-integration` CI job runs MMCA.Common.Aws against LocalStack (Testcontainers): S3 upload and delete with path-style addressing and the stored headers, and SQS/SNS publish, consume and redelivery with the ambient headers restored. Not a required check.

### Fixed

- A configured `MessageBus:RedeliveryIntervalsSeconds` now REPLACES the default instead of being appended to it. The property carried a `[60, 600, 3600]` initializer and the configuration binder appends a bound list to an existing collection, so configuring `[60, 300, 900]` bound as `{60, 600, 3600, 60, 300, 900}` and `[0]` never turned redelivery off, on RabbitMQ and Azure Service Bus alike. `RedeliveryIntervalsSeconds` is now `null` when unconfigured, and the transport applies its default (`MessageBusSettings.DefaultRedeliveryIntervalsSeconds` on RabbitMQ and Azure Service Bus). **Consumer action:** none for a host that does not set the key. A host that does set it now gets exactly the list it configured, which is a behavior change if it relied on the defaults running first.

### Breaking

- **Breaking:** the core packages are cloud-neutral. Every Azure dependency moves out of MMCA.Common.Infrastructure, MMCA.Common.Aspire, MMCA.Common.API and MMCA.Common.Testing into `MMCA.Common.Azure` and `MMCA.Common.Testing.Azure`; no shim or `[Obsolete]` alias is left behind. Renamed or moved: `AddCommonKeyVaultConfiguration()` -> `AddAzureKeyVaultConfiguration()` (class `KeyVaultConfigurationExtensions` -> `AzureKeyVaultConfigurationExtensions`); `AddCommonDataProtection()` -> `AddAzureDataProtection()` (`DataProtectionExtensions` -> `AzureDataProtectionExtensions`); `AddNativePushNotifications(configuration)` -> `AddAzureNotificationHubsPush(configuration)`; `AddAzureBlobFileStorage(configuration)` keeps its name and moves to `MMCA.Common.Azure.AzureServiceCollectionExtensions`; `MMCA.Common.Infrastructure.Storage.FileStorageSettings` -> `MMCA.Common.Azure.Storage.AzureBlobFileStorageSettings`; `MMCA.Common.Infrastructure.Storage.AzureBlobFileStorageService` -> `MMCA.Common.Azure.Storage.AzureBlobFileStorageService`; `MMCA.Common.Infrastructure.Notifications.Push.NativePushSettings` -> `MMCA.Common.Azure.Notifications.AzureNotificationHubSettings`; `AzureNotificationHubNativePushSender` and `AzureNotificationHubDeviceRegistrar` -> namespace `MMCA.Common.Azure.Notifications`; `MMCA.Common.Testing.Fixtures.ServiceBusEmulatorFixtureBase` -> `MMCA.Common.Testing.Azure.Fixtures.ServiceBusEmulatorFixtureBase`. Configuration sections and keys are unchanged. MMCA.Common.Testing no longer brings Testcontainers.ServiceBus, Azure.Messaging.ServiceBus or MassTransit.Azure.ServiceBus.Core, and MMCA.Common.API no longer references Azure.Messaging.ServiceBus. `Microsoft.Data.SqlClient.Extensions.Azure` (the Entra ID SQL authentication provider) now arrives only through MMCA.Common.Azure, so every process whose connection string says `Authentication=Active Directory ...` references MMCA.Common.Azure (or that package directly). Map and fix: UPGRADING.md, [1.255.0].
- **Breaking:** `MessageBusSettings.Provider` is a `string` and the `MessageBusProvider` enum is removed. The configuration values are unchanged (`InProcess`, `RabbitMq`, `AzureServiceBus`, and the new `AmazonSqs`), compared case-insensitively, and a blank value means `InProcess`; a numeric value such as `"2"` is no longer accepted. `InProcess` and `RabbitMq` stay built in. Azure Service Bus is now an adapter transport: a host whose `MessageBus:Provider` can be `AzureServiceBus` calls `services.AddAzureServiceBusTransport()` BEFORE `AddBrokerMessaging`, which otherwise throws naming the package and the call. An unknown provider name now fails at `AddBrokerMessaging` instead of when `AddInfrastructure` binds the section. Code that compared against `MessageBusProvider.*` compares strings or uses `MessageBusProviders.*`.
- **Breaking:** `AddServiceDefaults()` no longer wires Azure Monitor when `APPLICATIONINSIGHTS_CONNECTION_STRING` is set; OTLP (`OTEL_EXPORTER_OTLP_ENDPOINT`) is the only built-in exporter. A host that ships to Application Insights calls `builder.AddAzureMonitorExporter()` (MMCA.Common.Azure) AFTER `builder.AddServiceDefaults()`; called earlier it throws, because the outbox and probe filter processors must run ahead of the exporter.
- **Breaking:** startup tripwires fail a host whose configuration asks for a vendor capability it never registered, naming the missing call. `AddServiceDefaults()` checks `APPLICATIONINSIGHTS_CONNECTION_STRING` (needs `AddAzureMonitorExporter()`), `KeyVault:Uri` (needs `AddAzureKeyVaultConfiguration()`) and `DataProtection:BlobStorageUri` (needs `AddAzureDataProtection()`). `AddInfrastructure` checks a `FileStorage` section with any non-blank value (needs a storage adapter call and a complete section: `AddAzureBlobFileStorage` or `AddS3FileStorage`) and `NativePush:Enabled=true` (needs `AddAzureNotificationHubsPush` and a complete section). A section holding only blank placeholders stays silent. Both run as `ValidateOnStart` validators, before any hosted service starts.
- **Breaking:** `MessageBusSettings.RedeliveryIntervalsSeconds` is `IReadOnlyList<int>?` and `null` when unconfigured (see Fixed); the framework default moves to `MessageBusSettings.DefaultRedeliveryIntervalsSeconds`. Code that read the property for the effective intervals calls `BrokerTransportPolicies.BuildRedeliveryIntervals(settings)`.

## [1.254.0] - 2026-10-24

### Added

- One startup configuration summary per host (MMCA.Common.Infrastructure). `AddInfrastructure` registers a hosted service that writes a single Information line when the host starts: the MMCA.Common informational version, the database engines the host configures, the message bus provider with its `EnableDelayedRedelivery` value, the cache mode (`memory`, `distributed` or `hybrid`, read from the cache registrations without constructing the cache, so a Redis-backed host still connects on first use) and the tenancy mode (`off`, `shared-database`, or `database-per-tenant`). The engines are derived from whether a connection string is set, never from its text, so no connection string, key or other secret is logged. The registration uses `TryAddEnumerable`, so a host whose modules each call `AddInfrastructure` still writes one line. **Consumer action:** none.
- A startup Warning when `MessageBus:Provider` is `RabbitMq` and `MessageBus:EnableDelayedRedelivery` is false: a handler failure that outlasts the in-process retries is dead-lettered instead of being rescheduled through the broker. The warning names the `rabbitmq_delayed_message_exchange` plugin and the setting. A local Aspire stack on RabbitMQ shows it by design, because the development container does not ship the plugin. Azure Service Bus and the in-process bus never log it.
- The `persistence.concurrency.conflict` counter (meter `MMCA.Common.Persistence`, tag `entity_type`) counts every optimistic-concurrency conflict the API answers: the 409 from `DbUpdateExceptionHandler` and the 412 from `SupportsIfMatchAttribute`, once per conflict. Other `DbUpdateException` failures are not counted. `AddServiceDefaults` (MMCA.Common.Aspire) exports the new meter. No alert ships on it.
- `SUPPORT.md`: where to ask, how to report a vulnerability, which versions are supported, commercial support, and the continuity statement.

### Fixed

- `/login` and `/register` (MMCA.Common.UI) cancel their in-flight sign-in or registration when the page is disposed. `Login` and `Register` implement `IDisposable` (with a protected virtual `Dispose(bool)`) and pass the page-lifetime token to `IAuthUIService.LoginAsync` and `RegisterAsync`, and to the OAuth attempt write on the web-redirect provider buttons. A result that already arrived is handled exactly as before. **Consumer action:** none; a subclass that overrides `Dispose(bool)` calls the base.

### Breaking

- **Breaking:** `AddTypedServiceClient<TInterface, TImplementation>(string serviceName)` (MMCA.Common.Infrastructure) is removed. No first-party consumer (MMCA.ADC, MMCA.Store, MMCA.Helpdesk) calls it; gRPC through `AddTypedGrpcClient<TClient>` is the supported cross-service client. A host that used it registers the typed `HttpClient` itself with `AddHttpClient<TInterface, TImplementation>` plus `AddStandardResilienceHandler`.

## [1.253.0] - 2026-10-23

### Added

- `ChangePreferencesCommandValidatorBase<TCommand>` (MMCA.Common.Application, beside `ChangePreferencesHandlerBase`) holds the change-preferences validation the app Identity modules carried as near-identical copies: the request is required (`User.Preferences.Required`), a supplied culture must be supported (`User.PreferredCulture.Invalid`), and a supplied theme must be light or dark, case-insensitive (`User.PreferredTheme.Invalid`, "Theme must be 'light' or 'dark'."). A null field still means "leave unchanged". The theme rule delegates to `CommonInvariants.EnsurePreferredThemeIsValid`, so the validator and the aggregate share one definition of a valid theme. **Consumer action:** replace the app's `ChangePreferencesCommandValidator` body with `public sealed class ChangePreferencesCommandValidator : ChangePreferencesCommandValidatorBase<ChangePreferencesCommand>;` (module scanning registers validators from app assemblies only, so the sealed subclass stays app-side). ADC's theme message changes from "Theme is not valid." to the message above; the error codes are unchanged. Common's `ErrorResources` (English and Spanish) gain an entry for `User.PreferredTheme.Invalid`, since Common now emits that code.

### Changed

- `ArchitectureRules.UserVisibleTextIsLocalized`, and so every `LocalizedTextConventionTestsBase` subclass, also fails a literal `EntityType` passed to the shared `<DeleteConfirmation>` (bare or namespace-qualified, single- or multi-line tag): the component renders that noun in its title and prompt, so a literal shows "Eliminar Product" to a Spanish user. A razor expression (`EntityType="@L["Entity.Product"].Value"`) or an omitted attribute passes, and an `i18n: allow` line is exempt. The scan covers all of `Source/`. **Consumer action:** MMCA.ADC deletes its local `DeleteConfirmationEntityType_IsNeverALiteral` fact, which the shared rule now covers; no consumer page passes a literal today.

### Fixed

- The XML doc on `AddNotificationControllers` no longer says the MMCA.Common.API assembly "is not scanned by default". The SDK-generated `MvcApplicationPartsAssemblyInfo` already lists it in any host that references it, so the notification controllers are routed, and appear in the host's OpenAPI document, without the call. The doc now says so, and that serving the endpoints also needs `AddNotificationApplicationServices`. No behavior change.

### Security

- The auth services no longer put an email address in a cache key. `LoginProtectionService` (`login:lockout:`, `login:attempts:`), `PasswordResetTokenService` (`pwdreset:token:`, `pwdreset:req:`) and `EmailConfirmationTokenService` (`emailconfirm:token:`, `emailconfirm:req:`) used to key on the normalized address. A key reaches further than its entry: it becomes a Redis key name, `HybridCacheService` logs it in its read-fault warnings, and Redis client exception messages quote it. A Redis fault during sign-in therefore wrote users' addresses to the application logs. Each key now carries a hex SHA-256 of the normalized address, so every spelling of one account still lands on one key. Pinned by `AuthCacheKeyPrivacyTests`, which includes a read fault on the real two-level cache.
- **Consumer action: none in code.** The key names change, so entries written before the upgrade are orphaned once: lockouts and failed-attempt counters restart from zero, and a password-reset or email-confirmation link sent before the deploy stops working (the user requests a new one). Old entries expire on their own TTL.

## [1.252.0] - 2026-10-23

### Added

- `Result<T>.TryGetValue(out T value)` (MMCA.Common.Shared), annotated `[MaybeNullWhen(false)]`: the compiler tracks the check, so the value needs no `!` in the success branch, and deleting or reordering the check breaks the build instead of letting a null escape. A `Result<T?>` keeps its value nullable, so a real null is never hidden.
- `DetailLoadState` and `DetailLoadStateContent` (MMCA.Common.UI.Components.PageState): a single-record page renders loading, not found, or an error with a Retry button as separate states, so a failed fetch no longer reads as "not found". `DetailPageBase` gains `LoadState`, `BeginLoad()` and `CompleteLoad(generation, result)`, which map an `ErrorType.NotFound` failure to NotFound and every other failure to Failed, and leave the state alone for a superseded load.
- `HttpResilienceDefaults.MaxRetryAfterWait` (8 seconds) sets the longest `Retry-After` a client waits out before retrying a 429.
- `AddTypedGrpcClient<TClient>(serviceName, configureResilience)` (MMCA.Common.Grpc) takes an optional `Action<HttpStandardResilienceOptions>` applied after the framework defaults, so a consumer whose gRPC edge is legitimately slower can raise its timeout for that one client instead of changing the default for every edge.
- `RetryAfterHeader` (MMCA.Common.Shared.Resilience) formats a rate-limit retry hint as a `Retry-After` value and reads either header form back (`Format`, `TryGetDelay`, `ExceedsRetryBudget`).
- Every MMCA rate limiter (API `AddCommonRateLimiting`, UI.Web `AddUiRateLimiting`, Aspire `AddGatewayRateLimiting`, Gateway `AddGatewayRoutePolicies`) answers a 429 with a `Retry-After` header in whole seconds when the rejecting limiter has a retry hint, and still runs any `OnRejected` callback the host configured earlier.
- `IPasswordHasher.NeedsRehash(byte[] hash)`, a default interface member that returns false, so a custom hasher compiles unchanged. `PasswordHasher` returns true for a legacy 64-byte hash and for a stored iteration count other than the current one.
- `IPasswordRehashableUser` (MMCA.Common.Domain.Auth): an opt-in `Result RehashPassword(byte[] newPasswordHash, byte[] newPasswordSalt)` that replaces password material without raising a password-changed event.
- `AuthenticationServiceBase` rehashes an outdated password after a successful sign-in when the user implements `IPasswordRehashableUser`, and saves it through the unit of work. The rehash is best effort: a failure is logged and counted on `besteffort.dispatch.failed` (operation `password-rehash`) and never fails the sign-in. `AuthenticationServiceBase.Logger`, a protected virtual property (default no-op), receives that log line when a subclass overrides it.

### Changed

- `PasswordHasher` writes a versioned 69-byte hash: a 0x01 version byte, a 4-byte big-endian iteration count, then the 64-byte PBKDF2-HMAC-SHA512 digest. New hashes use 210,000 iterations, the OWASP figure for PBKDF2-HMAC-SHA512 (600,000 is its figure for SHA-256). Existing 64-byte hashes still verify at 600,000 iterations and are upgraded on the next sign-in for an opted-in user. No schema migration is needed. Supersedes ADR-102.
- `PasswordHasher.VerifyPassword` accepts only a 32-byte salt with either a 64-byte legacy hash or a 69-byte version-0x01 hash whose stored count is between 100,000 and 2,000,000. All other material verifies nothing.
- East-west gRPC clients use their own timeouts, 8 seconds per attempt and 20 seconds in total, instead of the outbound-HTTP 30s/90s. The values are about ten times the measured in-cluster p99 (784 ms worst edge). Every resilience number now lives in `HttpResilienceDefaults`; the gRPC path's own values are its `Grpc`-prefixed members (`GrpcAttemptTimeout`, `GrpcTotalRequestTimeout`, `GrpcCircuitBreakerFailureRatio`, `GrpcCircuitBreakerMinimumThroughput`, `GrpcCircuitBreakerBreakDuration`).
- The UI service base retry policy waits exactly the `Retry-After` delay on a 429 that names one within `MaxRetryAfterWait`, instead of the 2/4/8 second backoff.

### Fixed

- The distributed Redis rate limiter's rejection carries the time until its one-minute window resets, so a 429 from the shared counter tells the client when to come back. It used to carry no metadata at all.
- A 429 whose `Retry-After` exceeds `MaxRetryAfterWait` is no longer retried by the UI service base classes or by the `AddServiceDefaults` standard resilience handler. A rate-limited user action costs one request instead of up to four, and never holds a connection for the rest of a rate-limit window.

### Breaking

- **Breaking:** `GrpcResilienceDefaults` (MMCA.Common.Shared) is removed; its values moved into `HttpResilienceDefaults` so every resilience number lives in one class: `AttemptTimeout` -> `GrpcAttemptTimeout`, `TotalRequestTimeout` -> `GrpcTotalRequestTimeout`, `FailureRatio` -> `GrpcCircuitBreakerFailureRatio`, `MinimumThroughput` -> `GrpcCircuitBreakerMinimumThroughput`, `BreakDuration` -> `GrpcCircuitBreakerBreakDuration`, and the two values gRPC already shared with HTTP, `SamplingDuration` -> `CircuitBreakerSamplingDuration` and `MaxRetryAttempts` -> `MaxRetryAttempts`. No consumer references the type; no code change needed. `AddTypedGrpcClient` gains an optional parameter, which is source compatible and needs a recompile.
- **Breaking:** `IWriteRepository<TEntity, TIdentifierType>.UpdateAsync(TEntity, CancellationToken)` and `IWriteRepository<TEntity, TIdentifierType>.UpdateRange(IEnumerable<TEntity>)` are removed, with their `EFRepository` implementations. A tracked aggregate already saves its changes on `SaveChangesAsync`, and on an untracked entity the methods called `DbSet.Update`, which marks every column modified and invites a lost update. No consumer calls them; no code change needed. A test fake that implemented them keeps compiling with two dead members to delete.
- **Breaking:** the one-argument `ResultUiExtensions.TryGetValue<T>(this Result<T>, out T?)` (MMCA.Common.UI) is removed. `Result<T>.TryGetValue` is an instance method, which C# prefers over an extension, so every existing call already binds to it and no call site changes. The one behaviour difference: a SUCCESS carrying a null value now returns true (the extension returned false), and on a `Result<T?>` the value stays nullable, so the compiler may ask for a null check the extension used to hide. The framework's own client services never produce a success with a null value. The three-argument overload with `errors` is unchanged.


## [1.251.0] - 2026-10-23

### Added

- `DataGridListPageBase<TDto>.EmptyConfirmed` (protected): true only once the NEWEST load completed with `TotalItems == 0`; false before the first load, while a load is in flight, after a failed or cancelled load, and while the renderer is not interactive. Bind it to `ListNoRecordsContent.EmptyConfirmed`. `UserAdminList` does. Adoption: UPGRADING.md, [Unreleased].
- `ISessionAwareTokenStorage` (MMCA.Common.UI): an optional `ITokenStorageService` capability with one event, `SessionEnded`. `WasmTokenStorageService` and `ServerTokenStorageService` implement it. `JwtAuthenticationStateProvider` gains a `(ITokenStorageService, IUiReadCache?)` constructor (the one-argument constructor stays), subscribes to the event, empties the read cache and notifies anonymous.
- `DeepLinkDispatcher(TimeProvider)` (MMCA.Common.UI): the clock for the new duplicate window. The parameterless constructor stays and uses `TimeProvider.System`, and the `AddDeviceCapabilityDefaults` registration resolves either way.

### Fixed

- A list page no longer paints "No ... found." for 60 to 180 ms before its rows appear on in-app navigation (U-35). The loading state cleared, and rendered, before MudDataGrid had received the rows, so a gate on the loading flags confirmed an empty list that was not empty. `EmptyConfirmed` (above) is set from the completed newest result instead.
- Overlapping grid and mobile loads end on the newest load's rows (U-20). Each loader now takes its cancellation source from the swap that started it, instead of re-reading it after awaiting the previous load's cancellation, when a newer load could already have swapped in its own. After every await of a fetch, a superseded load stops on the silent cancellation path. It no longer overwrites the newer cards, raises `LoadFailed` or a toast, or paints the empty state. This fixes the public speaker list showing "No speakers found." after an early reload.
- A session that ended on the server signs the shell out (A-34). When a token refresh answers a definitive "no session" for a session the client held (revoked with "Sign out everywhere" on another device, or the account deleted), the browser token storages raise `SessionEnded` and the auth state flips to anonymous. Before, the client only held a 15-second anonymous grace with no auth-state change, so the shell stayed signed in. The `AuthorizeView`-gated notification bell is disposed with it and stops polling. A transient failure (429, 5xx, dropped connection) and a refresher that cannot tell the two apart still never sign anyone out.
- `ViewerTimeZone.Format` returns an empty placeholder until the browser zone has been read, so prerender no longer paints a UTC time that jumps to the viewer's clock after hydration (Inbox, points history, user "Created on"). `EnsureResolvedAsync` now returns true on the first resolution even when the zone stays UTC, because the rendered text changes. UPGRADING.md, [Unreleased].
- The HttpOnly session cookies are `Secure` on any HTTPS request, Development included, so the local HTTPS stack no longer issues them without the flag. Outside Development they stay `Secure` whatever the request scheme, as a TLS-terminating ingress requires. Only a plain `http://localhost` Development run omits it.
- One deep link is one navigation (A-27). `DeepLinkDispatcher` delivers a route to exactly one listener, the most recently subscribed one still attached (subscribing again moves a listener to the end), instead of raising a multicast event to all of them. It also drops the same route republished within 2 seconds. A second `DeepLinkListener` in the task (a recreated activity, a Custom Tab returning into the app) turned one QR scan into two sponsor-visit posts, and the second answered "already visited" on a first visit. The cold-start buffer of one, the lock discipline and `IsAppRelativeRoute` are unchanged. The ADC head's `LatestListenerDeepLinkDispatcher` replacement can be removed.
- A theme change survives a language switch made right after it. `ApiUserPreferenceWriter` sends its saves one at a time in call order, each waiting at most 5 seconds for the one before. The culture switcher awaits its own save and then force-reloads, so a theme PUT still in flight was cut off by the reload (WASM) or raced the culture PUT on the user row's concurrency token, the server kept the old theme, and the next sign-in applied it.

## [1.250.0] - 2026-10-21

### Fixed

- The role administration components pass WCAG 2.5.3 Label in Name (axe 4.14 `label-content-name-mismatch`, which consumer E2E scans of the role pages failed on all three browsers). `RoleAdminList`'s per-row **Edit permissions** link keeps a per-role `aria-label` but it now begins with the visible text: "Edit permissions for Admin" (was "Edit the stored permissions of Admin"). `RoleAdminEdit`'s **Save permissions** button drops its `aria-label`, so the visible text is the name (was "Save the stored permissions of Admin"), and its `Aria.Save` resource key is removed. The Spanish per-device sign-out label on the Sessions page (`Auth.Sessions.Revoke.Aria`) now contains its visible text too; the English one already did. The `data-testid` attributes are unchanged, so `MMCA.Common.Testing.E2E`'s `RoleAdminPage` needs no change.

  E2E selector map: UPGRADING.md, [1.250.0].

### Breaking

- `ClickableCard.AriaLabel` (MMCA.Common.UI) is removed. An interactive card is always named by its own content: an `aria-label` that replaced the visible text would fail WCAG 2.5.3 Label in Name. No framework or reference-app code set it. The fix: delete the `AriaLabel=` argument and make the card content lead with the row title. UPGRADING.md, [1.250.0].

## [1.249.0] - 2026-10-21

### Changed

- 26 minor and patch dependency updates (Dependabot #576), among them OpenTelemetry 1.20.0, `Microsoft.Extensions.AI` 10.11.0, StackExchange.Redis 3.4.5 and Deque.AxeCore 4.14.0. `SixLabors.ImageSharp` stays at 3.1.12: 3.2.0 enforces a commercial license key at build time, and `dependabot.yml` now ignores it from 3.2.0 up.
- OpenTelemetry.Instrumentation.AspNetCore, .Http and .Runtime 1.20.0 -> 1.20.1, and the sample AppHost's `Aspire.AppHost.Sdk` 13.6.1 -> 13.6.2. `MMCA.Common.Infrastructure` and `MMCA.Common.API` no longer carry `VersionOverride="7.0.3"` on `Microsoft.Data.SqlClient`, so the packages depend on the central 7.1.1, in lockstep with `Microsoft.Data.SqlClient.Extensions.Azure` 7.1.1; the redundant overrides equal to the central pin (`Azure.Messaging.ServiceBus`, `System.IdentityModel.Tokens.Jwt`) are gone too. Holds are unchanged (MassTransit 8.x, ImageSharp 3.1.12, Microsoft.OpenApi 2.x).

### Fixed

- The string grid filter's **is empty** no longer matches emoji-only text on SQL Server. `string.IsNullOrEmpty` translated to `IS NULL OR x LIKE N''`, and under `SQL_Latin1_General_CP1_CI_AS` a supplementary character has no sort weight, so an emoji-only value compared equal to `N''`. IS EMPTY / IS NOT EMPTY now test the length (`IS NULL OR LEN(x) = 0` and its complement). Because `LEN` ignores trailing spaces, a value made only of spaces now counts as empty on SQL Server (it did not under the `LIKE` form); in-memory queries are unchanged.
- `ListNoRecordsContent` takes `EmptyConfirmed` (default `true`, so existing callers are unchanged). A list whose data source is still pending passes `false`, and the component renders nothing instead of flashing "No ... found." when MudDataGrid repaints the fragment with stale parameters (U-35). A failed load still shows the failure and retry UI.
- A toast raised just before a `forceLoad` navigation survives the reload. New `IPendingToastService.QueueAsync(severity, message, ct)` parks one toast in `sessionStorage` (key `mmca.pendingToast`), and the new `PendingToastHost`, placed in the shared `MainLayout`, shows it once on the first interactive render of the reloaded page. Registered by `AddCommonUiFacades` (so by `AddUIShared` and the shipped bUnit harness); storage failures are swallowed.

  Adoption: UPGRADING.md, [1.249.0].
- **Breaking (E2E selectors):** five shared buttons had an accessible name that did not contain their visible text, which fails WCAG 2.5.3 Label in Name (axe 4.14 `label-content-name-mismatch`): a speech-input user saying the visible label could not activate them. They drop the `aria-label`, so the name IS the visible text: the app bar **Logout** (was "Sign out of your account"), **Create Account**, **Send Reset Link**, **Reset Password**, and the Sessions page **Sign out everywhere**. The `.Aria` resource keys for them are removed. `MMCA.Common.Testing.E2E` (`E2ETestBase`, the Identity page objects and workflow bases) selects by the new names.

  Map and fix: UPGRADING.md, [1.249.0].

## [1.248.0] - 2026-10-20

### Fixed

- An edge-to-edge MAUI head no longer draws its app bar under the Android status bar on a cold launch. The Android WebView reports `env(safe-area-inset-top)` as 0 until the first layout, so `MainPageBase` (MMCA.Common.UI.Maui) now appends the native status bar height to the web view's user agent on Android as `MmcaStatusBar/<css px>`, and `theme-prepaint.js` (MMCA.Common.UI) turns it into the `--mmca-status-bar-fallback` custom property before the first paint. Other platforms send no token and leave the property unset. A head adopts it by sizing its status bar spacer with `max(env(safe-area-inset-top, 0px), var(--mmca-status-bar-fallback, 0px))`.

  Map and fix: UPGRADING.md, [1.248.0].

## [1.247.0] - 2026-10-20

### Added

- **Breaking:** deferred work carries the raising user's permission claims (L181). `OutboxMessage.UserPermissions`, `InternalCommandMessage.UserPermissions` and `OutboxOrigin.UserPermissions` (`string?`, a JSON array of strings, null when the user held none) are mapped by `ApplicationDbContext` as new unbounded nullable columns on `OutboxMessages` and `InternalCommands`, and `BrokerMessageBus` sends them as the new `MessageHeaders.UserPermissions` header (`MMCA-User-Permissions`). The outbox processor, the internal-command processor and the broker consumer restore them as `permission` claims, so a claim-only grant passes the gate deferred exactly as inline. The `mfa` claim is still not carried. Every consumer generates one migration per module database.

  Map and fix: UPGRADING.md, [1.247.0].

- **Breaking:** `ITwoFactorAuthenticator.VerifyEnrollmentCodeAsync(UserIdentifierType userId, string secret, string? code, CancellationToken cancellationToken = default)` verifies a code against the pending secret under the same single-use time-step guard as `ChallengeAsync`, so the code that confirmed enrollment cannot be replayed against the first challenge (M228). A custom `ITwoFactorAuthenticator` must implement it; the shipped `TwoFactorAuthenticator` does.

  Map and fix: UPGRADING.md, [1.247.0].

- `EncryptedStringConverter.MarkForReEncryption(EntityEntry entry)` marks every property of the entry stored through an `EncryptedStringConverter` as modified and returns how many it marked, so the next save rewrites those columns under the current key version. A plain load-and-save does not re-encrypt; the rotation remarks say so (L177).
- `DataGridListPageBase<TDto>.OnRestoredStateAppliedAsync(bool needsReload)` (protected virtual, no-op by default) runs once on the first interactive render after the saved list state is applied. `needsReload` is true when the state came late from `sessionStorage`; the base still reloads `GridRef` itself, so a page without one overrides the hook to reload its own data.

### Changed

- **Breaking:** the second-factor handler bases share a per-account lockout (M228). `ConfirmTwoFactorEnrollmentHandlerBase`, `DisableTwoFactorHandlerBase` and `RegenerateRecoveryCodesHandlerBase` take an `ILoginProtectionService`, and the confirm base also takes an `ITwoFactorAuthenticator`. A wrong code on any of the three counts against the key `two-factor:{userId}`, separate from the sign-in and change-password counters. Confirm returns 409 `Authentication.TwoFactorAlreadyEnabled` for an account whose factor is already active, and verifies through `VerifyEnrollmentCodeAsync`.

  Map and fix: UPGRADING.md, [1.247.0].

- **Breaking:** `EfInboxStore` takes an `ICurrentUserService` (between `outboxOptions` and `logger`) and saves as the consume scope's restored user (L179). A DI-resolved host is unaffected. The non-transactional `InternalCommandScheduler.ScheduleAsync` path also saves as the scheduling user.

  Map and fix: UPGRADING.md, [1.247.0].

- **Breaking:** `OwnsAddress` no longer forces `IsUnicode(false)` on the six address columns, which take the provider's Unicode default (`nvarchar` on SQL Server), so free text outside the database code page is no longer silently replaced (M232). A consumer on the old `varchar` columns gets a column-type migration; one that already overrode them to Unicode drops the override with no schema change.

  Map and fix: UPGRADING.md, [1.247.0].

- `fields=` is validated against `TEntityDTO` through `DTOToEntityPropertyMap`, `FieldContract` and the DTO's own properties, as sort and filter keys are (M227). A DTO-only computed member is accepted on a projected read, and an entity-only name that the DTO does not expose is a validation failure (400) instead of a page of empty objects. A non-projected or by-id read still also requires a writable entity property.
- `ResetPasswordHandlerBase` revokes every live refresh session before it applies the new password, and the revocation stands when the aggregate then rejects that password; a revoke failure throws with the password and the lockout unchanged, and the reset link is already spent (M240). `ChangePasswordHandlerBase` saves the revocation before the explicit password save; its remarks document that the two are atomic only when users and refresh sessions share one data source.
- `POST /auth/session-cookie` answers 400 `ValidationProblem` (keys `accessToken`, `refreshToken`) for a missing or blank token instead of a 500 (L184). A claims-only host still answers 204.
- The typed gRPC client retry handles only pre-send `HttpRequestException`s (`NameResolutionError`, `ConnectionError`, `SecureConnectionError`); a post-send transport failure surfaces instead of being resent (M233).
- The UI API client retry resends a POST or PATCH without an `Idempotency-Key` only after a pre-send failure (name resolution, connect, TLS). `AuthDelegatingHandler` records replay safety on the exception; an unmarked exception and every other method keep the previous retry (L185).
- `PUT /Notifications/Devices` hands an installation tagged to another user over to the caller only when the request presents that installation's current push channel (the same device changing hands); otherwise the upsert does not overwrite and answers 409 `PushDevice.InstallationConflict` (L176). `MauiPushRegistrationService` mints and persists a new installation id on that 409 and retries once.
- The Login page's web provider buttons (Apple, Google, GitHub) are `<button>`s instead of `<a href>` links, and the OAuth attempt is minted at the click with a forced-load navigation instead of at first render (M237). The MAUI broker buttons are unchanged.
- `NotificationList` pages the history on the server (20 per page, `MudPagination` over `PaginationMetadata`) instead of reading one 50-row page, so the whole history is reachable (L191).
- `RedisFixedWindowRateLimiter` increments its counter and sets the 65-second TTL in one Lua script (`EVAL`/`EVALSHA`), so a crash between the two can no longer leave a counter without expiry (L203). The Redis user needs script permission.
- `AddMmcaGateway` (both overloads) throws a `ValidationException` at registration for a blank `TraceHeaders.RouteHeaderName` or `ClusterHeaderName`, or a blank passive or active `HealthCheckDefaults` policy or active path; the configuration overload also registers `GatewaySettingsValidator` on the options pipeline, which runs on start (L192).
- `JwtSettings.AccessTokenExpirationMinutes` and `RefreshTokenExpirationDays` carry `[Range(1, int.MaxValue)]`, so a zero or negative lifetime fails host startup instead of every sign-in (L183).
- `UsageRecordingChatClient` records a stream whose consumer stops enumerating before its end with the outcome `canceled` on `mmca.ai.call.duration`, keeping the usage the stream delivered so far (L201).
- `ContentPolicyGuardrail` inserts `ContentPolicySettings.RedactionPlaceholder` as literal text; a `$` sequence in it is no longer a regex substitution (L202).
- `FormsConventionTestsBase` strips Razor (`@* *@`) and HTML (`<!-- -->`) comments before the create-form and inline password-form marker checks, so a commented-out marker no longer counts. The check is public as `static IReadOnlyList<string> MissingMarkers(string markup, IEnumerable<string> markers)` (M238).
- `KeyboardOperabilityTestsBase` accepts a `box-shadow` focus indicator only when it differs from the same element's blurred `box-shadow`; it blurs and refocuses each Tab stop to compare, so a resting elevation shadow is not a focus indicator (L193).
- `MarkupSnapshot` reports a non-match when `UPDATE_SNAPSHOTS=1` refreshes a baseline, so a run that rewrites baselines never passes (L194).
- `StateManagementConventionTestsBase` bounds the singleton-state match to `AddSingleton`'s own type-argument and argument lists, so a call chained after it is not reported, and skips only a directory with `Testing` as a whole dot-separated part, so folders such as `TestingHelpers` are scanned (L196).
- The inline-style rule flags single-quoted (`style='...'`) and bare Razor-expression (`Style=@expr`) values and skips lines inside `@code` and `@functions` blocks (L197).
- `RouteAuthorizationTestsBase` reads every `AuthorizeAttribute` on a page, own and inherited, so any instance naming the role satisfies the gate (L198).
- The error catalog reads codes built through `Error.TooManyRequests`, so they are held to the uniqueness and prefix gates (L199).
- `ObservabilityConventionTestsBase` pairs an alert key with a runbook heading only as a whole token: `-alert-{key}`, an optional `-v{digits}` suffix, then the end of the heading, whitespace, `(` or a backtick. Both pairing facts use it, through the new `protected static bool HeadingNamesAlert(string heading, string key)` (L195).

### Fixed

- The transactional catch rolls back best-effort and rethrows the original exception, so a throwing rollback no longer replaces the transient error the execution strategy judges; the `IDENTITY_INSERT` toggle-off is guarded the same way on the failure path (M229).
- The stored-permission role administration resolves a role to one canonical spelling, and `EFPermissionGrantStore` reads and revokes every stored case-insensitive spelling of a role; grants write the canonical one (M230).
- `EfInboxStore.CompleteAsync` confirms a staged row that is not in the `Added` state still exists and rewrites it when it is gone; `Abandon` no longer logs a false warning (M231).
- The audit trail records the redaction token for a property stored through `EncryptedStringConverter`, which reaches it as decrypted plaintext (L178).
- Outbox and internal-command dead-letter paging clamps `skip + take` instead of wrapping negative for a very deep page (L180).
- The captured roles (the `MMCA-User-Roles` header and the outbox and internal-command roles columns) drop whole trailing roles when the value is truncated, never a partial role name (L181).
- `ClaimBasedUserIdProvider` replaces SignalR's `DefaultUserIdProvider` instead of a `TryAdd` that never took effect, so a principal with only the `sub` claim gets a user identifier (L182).
- The WASM and Server token stores bump a version on `SetTokens` and `ClearTokens`, again after the cookie clear completes; a hydrate that sees the version move discards its answer, so a hydrate started during a clear cannot keep a stale token (M234).
- `ChangePasswordCard` raises its saving flag before the first await and ignores a second submit while a save runs (M235).
- `DataGridListPageBase` checks for disposal after each await of its first-render setup and releases a late JS module, `DotNetObjectReference`, scroll listener and viewport subscription (M236).
- `DirectApiTokenRefresher` (MAUI) reports 408, 429, 5xx, transport failures and timeouts as `TokenAcquisition.Unavailable` (only 400, 401 and 403 are `NoSession`) and disposes the response, so a transient failure no longer signs the user out (L186).
- `InfiniteScrollObserver` holds its module in a `LazyJsModule`, so overlapping observes share one import (L187).
- `NotificationBell` discards an unread-count read superseded by a newer one (L188).
- `RoleAdminEdit` disables the permission checkboxes while saving and applies a save answer only while the same role is shown (L189).
- `NotificationInbox` and `NotificationList` render an inline error with Retry instead of the empty state on a failed load, and keep the previous page on a failed page change (L190).
- `PiiRedactionGuardrail` passes signed reasoning and unchanged items through by reference and keeps `AdditionalProperties`, `Annotations`, `InformationalOnly` and `Exception` on a rebuilt item. `RawRepresentation` is not copied onto a redacted item, because the OpenAI adapters send it verbatim (M239).

### Removed

- **Breaking:** `StronglyTypedIdMappings<TSelf, TValue>.ToNullableValue` and `ToNullableIdentifier` (L200). Mapperly lifts `Nullable<TSelf>` natively through `ToValue` and `ToIdentifier`.

  Map and fix: UPGRADING.md, [1.247.0].

- **Breaking:** the `Login.OnAfterRenderAsync(bool firstRender)` override (MMCA.Common.UI), which minted the OAuth attempt at render (M237). The attempt is minted at the provider click, and the page no longer overrides the method.

  Map and fix: UPGRADING.md, [1.247.0].

## [1.246.0] - 2026-10-19

### Added

- **Breaking:** `PiiConventionTestsBase` (MMCA.Common.Testing.Architecture) runs the ADR-005 rule in both directions. Besides the forward fact, it adds `PropertiesOverwrittenByAnonymize_MustCarryPii` (builds each sample, runs `Anonymize()`, and reports every string or reference property whose value moved without a `[Pii]` marker, so the audit trail would keep the pre-erasure value) and `EveryAnonymizableDomainEntity_IsCoveredBySample` (every concrete `IAnonymizable` type in the module Domain assemblies needs a sample). Samples come from the new `protected virtual IReadOnlyDictionary<Type, Func<object>> AnonymizableSamples`, empty by default, so a repo with no anonymizable module entity passes unchanged. A subclass that already declares facts with those two names no longer compiles (CS0108 under `TreatWarningsAsErrors`).

  Map and fix: UPGRADING.md, [1.246.0].

- `theme-prepaint.js` (MMCA.Common.UI static asset, `_content/MMCA.Common.UI/theme-prepaint.js`): a MAUI head loads it synchronously in `index.html`'s `<head>` to stamp the persisted Day/Dark mode as `data-mmca-theme` before the first paint (ADR-028). `app.css` carries the matching host-surface rules, every selector gated on that attribute so web heads are untouched, with the colours as the overridable tokens `--mmca-prepaint-background-light` and `--mmca-prepaint-background-dark`.
- `app.css` (MMCA.Common.UI) ships the list-surface classes `.list-search-field`, `.mud-table-cell.grid-cell-actions`, `.list-item-text-fill` and `.text-truncate-cell`, which apps had been copying into their own sheets.
- `RefreshSessionRevocation` and its `RevokeAllAsync(IRefreshSessionStore?, TimeProvider?, userId, cancellationToken)` are public, so a user-administration service revokes a user's live sessions without re-implementing the loop. A null store is still a no-op.
- `PaginationHeaderExtensions` (MMCA.Common.API): `HttpResponse.AppendPaginationHeader(PaginationMetadata)` writes the `X-Pagination` header as `JsonSerializerOptions.Web` JSON, and `HeaderName` names it. `EntityControllerBase` uses it.
- `WithE2eForceServer(bool unlessAlso = false)` (MMCA.Common.Aspire.Hosting) forwards `E2E_FORCE_SERVER=true` onto a UI resource as `E2E__ForceServer=true`, beside the other `WithE2e*` extensions.

## [1.245.0] - 2026-10-19

### Changed

- **Breaking:** account erasure now erases the account's refresh sessions. `DeleteUserHandlerBase<TUser, TCommand>` takes two optional trailing constructor parameters, `IRefreshSessionStore? refreshSessions = null` and `TimeProvider? timeProvider = null`. When a store is passed, the handler revokes every un-revoked session of the account (expired ones included) with the new reason `RefreshSession.ReasonAccountDeleted` and calls `Anonymize()` on every session row of the account, revoked ones too, before the unit-of-work save, so the IP address and user agent captured at sign-in are erased with the rest of the account. A host with no store registered still deletes as before. `IRefreshSessionStore` gains `GetAllByUserAsync(userId, cancellationToken)`, which returns every row of the user as tracked instances; `EFRefreshSessionStore` and `InMemoryRefreshSessionStore` implement it, and any other implementation must add it. `GetUnrevokedByUserAsync` is unchanged. The constructor change is source-compatible, but a subclass gets the erasure only once it forwards its store.

  Map and fix: UPGRADING.md, [Unreleased].

- **Breaking:** `OpenApiBreakingChangeDetector` (MMCA.Common.Testing) also compares operation parameters and request bodies. A parameter is identified by its location (`in`) and its name, the name compared case-insensitively, and an operation's parameters are its path item's shared ones overridden by its own; `$ref` parameters and request bodies are resolved like schemas. Seven new `OpenApiBreakingChangeKind` values report a removed parameter, an optional parameter now required, a new required parameter, a changed parameter type, a removed request body, a new required request body, and a removed request media type. A new optional parameter or optional request body is not breaking. Those findings set the new `OpenApiBreakingChange.Detail` (for example `GET /Orders: query parameter 'page'`), which `ToString()` appends in parentheses; the other kinds render exactly as before. A consumer whose `OpenApiContractTestsBase` overrides `BaselineDocumentPath` can see `OpenApiDocument_HasNoBreakingChangesAgainstTheBaseline` fail on a parameter or body change the earlier detector let through.

### Fixed

- `ChangePasswordCard` (MMCA.Common.UI) checks the new password against the shared `PasswordComplexity` rule before it calls the server, with the same message the Register and Reset forms show, so it no longer sends a password the API then refuses. `MaxLength` now defaults to `PasswordComplexity.MaximumLength` (128), the bound the server enforces; set it to `null` to leave the input unbounded. When the server refuses the change with an error that names the current or the new password (a validation target ending in `CurrentPassword` or `NewPassword`, or the `Auth.InvalidCurrentPassword` code), the message also appears under that field until the user edits it. The toast stays.
- `KeyboardOperabilityTestsBase` (MMCA.Common.Testing.E2E) runs `ArrangeAsync` inside the `try` whose `finally` calls `CleanupAsync`, so an arrangement that throws part-way is still cleaned up. An override of `CleanupAsync` must therefore tolerate a partial arrangement.

## [1.244.0] - 2026-10-18

### Changed

- **Breaking:** service tokens are opt-in per gRPC client. In 1.243.0, `AddServiceTokenClient` made `JwtForwardingClientInterceptor` attach the service token to a call with no user token on every typed client. That included clients whose server does not validate service tokens. Such a server's default JwtBearer scheme fetches its OIDC metadata before it can reject the token, and a call made while that endpoint was still starting stalled until its timeout. Now:
  - `JwtForwardingClientInterceptor` forwards only the user's token, and its constructor is `JwtForwardingClientInterceptor(IHttpContextAccessor)` again.
  - `WithServiceToken()` on the `IHttpClientBuilder` that `AddTypedGrpcClient<TClient>` returns adds the new `ServiceTokenClientInterceptor` to that client alone (namespace `MMCA.Common.Grpc.Authentication`). It sends the service token only when the request carries no user token, whichever order the two interceptors run in, and never replaces a caller-set `Authorization` header.
  - `AddServiceTokenClient` still registers `IServiceTokenProvider`, but on its own it attaches nothing.

  Map and fix: UPGRADING.md, [1.244.0].

## [1.243.0] - 2026-10-18

### Added

- Service-to-service tokens on internal gRPC (MMCA.Common.Grpc, namespace `MMCA.Common.Grpc.Authentication`). A calling service with no user in context (an outbox handler, a hosted service) can now prove who it is. `AddServiceTokenClient(configuration)` binds `Grpc:ServiceToken` (`ServiceTokenSettings`: a Base64 `SigningKey` of at least 32 bytes shared by every service, the caller's `ServiceName`, `Issuer` "mmca-service", `Audience` "internal-grpc", `LifetimeMinutes` 5) and registers `IServiceTokenProvider`, which mints a cached HS256 token carrying `sub` and `svc` = `ServiceName` and re-mints once 60 seconds or less remain. `JwtForwardingClientInterceptor` attaches it only when the request carries no user token: a user's bearer token is still forwarded exactly as before, and a caller-set `Authorization` header is never replaced. On the receiving side `AddServiceTokenAuthentication(configuration)` adds the non-default `ServiceToken` JwtBearer scheme (HS256 only, the `svc` claim required) and the `InternalCaller` policy (`ServiceTokenDefaults.InternalCallerPolicy`), which accepts either the user bearer scheme or a service token. A service token never satisfies a plain `[Authorize]`, and a host where the `ServiceToken` scheme would become the default (set explicitly, or as the only registered scheme) fails at startup. Hosts that call neither method see no change.
- `TenantResolutionTestsBase` (MMCA.Common.Testing): a conformance base over the host's `TenancySettings` with three facts. The header strategy must be an explicit opt-in (`AllowsHeaderResolution`), the claim must be tried before the header, and `/health` and `/alive` must stay excluded.
- `OpenApiContractTestsBase` (MMCA.Common.Testing) gains an opt-in baseline diff. Override `BaselineDocumentPath` to point at a committed baseline document, and `OpenApiDocument_HasNoBreakingChangesAgainstTheBaseline` fails only on breaking changes: a removed path, operation or response status code, a request property that became required, a removed response property, or a changed property type. Additive and documentation-only changes pass. Setting `MMCA_UPDATE_OPENAPI_BASELINE=1` rewrites the baseline and fails the run on purpose, so a regeneration is always a reviewed commit. `OpenApiBreakingChangeDetector` exposes the comparison on its own. Consumers that do not override the property see no change.
- `SubstitutabilityTestsBase` (MMCA.Common.Testing.Architecture): an override or interface implementation that throws `NotSupportedException` or `NotImplementedException` fails the build (the Liskov rule). Escape hatch: `ExcludedMembers`, empty by default.
- `PiiInventoryTestsBase` (MMCA.Common.Testing.Architecture): a two-way check between `[Pii]` members and the inventory table in the consumer's PRIVACY.md (`Member | Purpose | Lawful basis | Retention`). Every `[Pii]` member needs a row with all three cells filled, and every row must name a live `[Pii]` member.
- `EventConventionTestsBase` gains `IntegrationEvents_ShouldDeclare_EventName`: every integration event must carry `[EventName]`.
- `KeyboardOperabilityTestsBase` (MMCA.Common.Testing.E2E) checks four keyboard behaviors in a real browser:
  - The skip link is the first Tab stop and moves focus into the main landmark.
  - An open dialog traps focus.
  - Escape closes the dialog and returns focus to its opener.
  - The first Tab stops show a visible focus indicator.

  Override `ArrangeAsync` to sign in or arrange data before each fact navigates, `CleanupAsync` to remove that data after each fact (it runs even when the fact fails), `Dialog` (default: the first `role="dialog"` element) to locate a modal surface rendered without that role, such as a drawer, `FocusReturnTarget` (default: `DialogOpener`) to name where focus must land after Escape, and `NavigateAsync` to route page loads through the app's own navigation helper.
- `ShouldExposeFieldErrorAccessibly(inputId, message)` (MMCA.Common.Testing.UI): a bUnit assertion that a field error has a `role="alert"` element, `aria-invalid="true"` on the input, and an `aria-describedby` reference to an element that holds the message.
- FACTS.md carries a package dependency graph between the MMCA.Common packages.
- `build/consumer-check/Invoke-ConsumerCheck.ps1` runs the package-mode consumer check. CI runs the same script, and contributors can run it locally.

### Changed

- **Breaking:** these four defaults and signatures change:
  - Tenant resolution reads only the claim unless configured otherwise.
  - `JwtForwardingClientInterceptor` gains a constructor parameter.
  - `ObservabilityConventionTestsBase.RequireWorkbook` now defaults to `true`.
  - Integration events must declare `[EventName]`.

  Map and fix: UPGRADING.md, [1.243.0].
- Every framework error code now has an English and a Spanish entry in `ErrorResources`, with 66 codes added (15 to 81 keys per file). A code that used to answer with its English source message now answers with the resx text in the request culture. Seventeen codes whose message is composed at runtime keep their source message, so the runtime detail survives; they are listed in `ErrorResourceCoverageTests.DetailBearingCodes`.
- `ErrorLocalizer` (MMCA.Common.API) tries module error resources before Common's own, so a module's translation of a code wins and Common's is the fallback. Before this release Common was tried first.
- The password-reset and email-confirmation emails (`ForgotPasswordHandlerBase`, `EmailConfirmationHandlerBase`, MMCA.Common.Application) are written in the recipient's stored `PreferredCulture`, falling back to the request culture, with English and Spanish shipped. English output is unchanged, and the Application package now ships an `es` satellite assembly.
- `.skip-nav`, the active navigation bar and the reconnect modal (MMCA.Common.UI) take the brand blue only from `--mmca-primary` and `--mmca-primary-dark`, with no raw-hex fallback. A host page must load the MMCA.Common.UI `app.css`, as every shipped layout already does.


## [1.242.0] - 2026-10-15

### Added

- `[Sensitive]` (`MMCA.Common.Domain.Attributes.SensitiveAttribute`, MMCA.Common.Domain) marks a secret or credential that is not personal data, such as an API key or a signing secret. The audit trail records the redaction token in place of its old and new values. It is deliberately not a PII marker: it does not make `PiiRedactor.HasPii` true, `PiiRedactor.Redact` does not mask it, and it does not require `IAnonymizable`.

### Security

- The audit trail no longer records password hashes and salts. `AuditTrailSaveChangesInterceptor` (MMCA.Common.Infrastructure) redacted only `[Pii]` properties and rendered a byte array as hexadecimal, so on an audited entity implementing `IAuthUser` every password change wrote the old and new hash and salt into `AuditTrailEntries` in readable form. The members implementing `IAuthUser.PasswordHash` and `IAuthUser.PasswordSalt` (resolved through the interface map) and every `[Sensitive]` property now record the redaction token on every row that carries a value, with nothing to mark in the consumer. Rows already written keep their values; a consumer that audits its `User` entity should purge or redact the existing `PasswordHash` and `PasswordSalt` rows of its trail.

### Fixed

- The stored language and theme apply at the first Blazor Server sign-in on a fresh browser. On the interactive circuit `IHttpContextAccessor.HttpContext` is the request that opened the hub connection, sent before sign-in and never updated, and `ServerTokenStorageService` (MMCA.Common.UI.Web) answered every token read from that request's cookie whenever an HttpContext existed. A sign-in therefore stored its token in memory and the very next read (the preference read) got the connection's missing cookie, so the request was never sent; the second sign-in worked because the cookie then existed. The same read kept a circuit sending an expired token for as long as it stayed open. Once the instance has stored, cleared or hydrated a token, memory is now the source of truth on the circuit, an expired in-memory token is re-acquired through the token refresher, and a logout is no longer undone by the connection cookie. Before that, a hub connection request (SignalR hub metadata on its endpoint, or a WebSocket request) answers from its cookie only while that token is fresh or absent, and re-acquires an expired one. The SSR prerender reads the cookie exactly as before. Consumers need no change.
- Dark-mode text alerts reach the WCAG 2.1 AA 4.5:1 text contrast. `MMCATheme` (MMCA.Common.UI) left the dark palette's `InfoDarken`, `SuccessDarken`, `WarningDarken` and `ErrorDarken` to MudBlazor, which darkens each accent; MudBlazor 9.11 paints a text or outlined alert's message in that colour, so on the dark Surface the darkened Info (#2094F3) read 3.82:1 on the alert's tint, Success 4.23:1 and Error 4.31:1. The dark palette now sets Blue 300 #64B5F6, Green 300 #81C784, Orange 300 #FFB74D and Red 200 #EF9A9A (new `BrandColors.Dark*Darken` constants), each at 5.49:1 or better on the tint and on Surface. The same four values are the hover, focus-visible and active fill of filled Info, Success, Warning and Error buttons, chips and FABs in dark mode, which now lighten rather than darken on interaction (the dark on-colour label reads 8.2:1 or better on them). The light palette is unchanged.

## [1.241.0] - 2026-10-14

### Changed

- Tooling and test dependencies move up: Meziantou.Analyzer 3.0.303, Microsoft.VisualStudio.Threading.Analyzers 18.12.1, xunit.v3 and xunit.v3.extensibility.core 4.0.2, every Testcontainers package 4.16.0 (Redis and PostgreSql included, so the family stays on one version), AngleSharp 1.8.4, and the actions/upload-artifact and actions/download-artifact pins. Consumers that pin xunit.v3 or Testcontainers themselves should align to the same versions, or restore reports NU1605 downgrades against MMCA.Common.Testing.
- VS Threading 18.12 adds rule VSTHRD202 (return the Task directly instead of awaiting it as the only operation), and the framework source now complies: about 145 methods across the packages return their Task directly instead of `async`/`await`. The one observable difference: argument validation in those methods (`ArgumentNullException`, `ArgumentException`) now throws when the method is called, not when the returned Task is awaited. Code that awaits the call straight away sees no change. A consumer taking VS Threading 18.12 gets the same rule in its own code.

### Security

- The October 2026 .NET servicing advisories are patched: every 10.0.12 Microsoft pin moves to 10.0.13 (ASP.NET Core, EF Core, Microsoft.Extensions; GHSA-334f-vvp4-7g6p in `Microsoft.AspNetCore.SignalR.Common`, GHSA-7hqp-7c5m-4vq6 / GHSA-c399-9853-6jmj / GHSA-r955-8q5j-3h83 in `System.Security.Cryptography.Xml`). `System.Security.Cryptography.Pkcs` (GHSA-846f-f764-76mx, GHSA-2fmv-rv2c-59x7), which `Microsoft.Data.SqlClient` 7.x and `Aspire.Hosting.SqlServer` pull transitively at 9.0.13, 9.0.18 and 10.0.12, is lifted to 10.0.13 by a direct reference in MMCA.Common.Infrastructure, MMCA.Common.Testing and MMCA.Common.Aspire.Hosting, so consumers inherit the patched version. A consumer that pins these packages itself under Central Package Management needs the same 10.0.13 pins and a `System.Security.Cryptography.Pkcs` `PackageVersion` entry, or restore fails with NU1903 (and with NU1010 in source mode).

### Fixed

- The notification bell stops polling once the server has rejected the session. `NotificationBell` (MMCA.Common.UI) kept its periodic unread-count read running after `GetUnreadCountAsync` answered Unauthorized, which the inbox service reports only after its own forced token refresh and replay have failed. A Blazor Server tab left open on a dead session therefore sent one rejected read plus one failed refresh every poll interval for as long as it stayed open: in production one tab produced about 1,240 rejected reads and 1,150 failed refreshes in a day. An Unauthorized read now stops the periodic timer (the first read never starts it), navigation and push reads keep running, and the first of them that succeeds starts polling again. A transient failure (5xx, timeout, network) keeps polling exactly as before. Consumers need no change.
- A database provider's own cancel report is answered 499 once the client has gone. `OperationCanceledExceptionHandler` (MMCA.Common.API) claimed only `OperationCanceledException`, but SqlClient can surface a command cancelled by `RequestAborted` as a `SqlException` ("Operation cancelled by user."), which then reached `GlobalExceptionHandler` and was logged at Error as an unhandled exception, although the response went nowhere. A `DbException` raised after the client disconnected is now handled like the cancellation it is: status 499, logged at Warning with its stack, so a database fault that coincides with a disconnect stays visible. Any other exception type still falls through to the generic handler, and a `DbException` while the client is connected still answers 500. Consumers need no change.

## [1.240.0] - 2026-10-11

### Fixed

- The outbox dispatches at its pre-1.233.0 rate again. Since 1.233.0 `OutboxProcessor` (MMCA.Common.Infrastructure) wrote two statements per row, a lease renewal before each dispatch and a processed stamp after it, which cut the load tier's 10,000-message drain from about 1,800 to about 50 messages per second on a local SQLite file (about 3,350 to 290 on CI). Delivered rows are now stamped together in one lease-token-guarded update per batch, written at batch end, before any lease renewal and on every early exit (shutdown or a database error) under the existing short shutdown budget; a row another replica has re-claimed is still never stamped by the replica that lost it. The lease is renewed only when less than half of `Outbox:LeaseSeconds` remains, in one statement covering the rest of the batch, and a row found taken over is skipped rather than dispatched. Failed rows keep their per-row retry write. The trade-off: a process killed mid-batch redelivers up to one batch of already-delivered rows when their lease expires (at-least-once, as before), and `ProcessedOn` is the time of the batch write rather than of each delivery. Consumers need no change.

## [1.239.0] - 2026-10-10

### Added

- The user administration list can filter on a phone. `UserAdminList<TUser>` (MMCA.Common.UI) shows the mobile card list without column headers, so a filter the desktop grid offers as a column filter had no control on a phone, and the card-list fetch carried only the search box. Three new members close that: `MobileFilters`, a slot rendered under the search box on a phone only, for the app's own controls; `InjectMobileFilters`, a callback that adds the app's choices to every card-list fetch under the same keys and operators the grid's column filters send (read at fetch time, never run for the desktop grid); and `ReloadAsync()`, which reloads the active layout from its first page after the choice changes. Apps that set none of them see no change.

## [1.238.0] - 2026-10-10

### Fixed

- A cached public endpoint no longer answers 500 when another caller of the same URL disconnects. `PublicEndpointOutputCachePolicy` (MMCA.Common.API) set `AllowLocking`, so ASP.NET Core output caching coalesced concurrent cache misses for one key onto the first request's execution, which runs under that request's `RequestAborted` token: when that client went away mid-query, EF Core threw `TaskCanceledException` and every coalesced waiter got a 500 although its own client was still connected. Seen in production on paged session and speaker lists. The policy now sets `AllowLocking = false`, so each simultaneous miss runs its own query (the only cost: no stampede protection inside one expiry window), and cache lookup, storage, expiry, tags and the tenant vary rule are unchanged. Consumers need no change.

## [1.237.0] - 2026-10-10

### Added

- The same-origin API proxy can accept uploads larger than the server's default body cap. Large uploads through `MapCommonSameOriginApiProxy` (WebAssembly mode) were refused 413 by the UI host before a byte reached the gateway once they passed Kestrel's default `MaxRequestBodySize` of 30,000,000 bytes, whatever the API behind it accepted. The new `SameOriginApiProxy:MaxRequestBodySizeByPath` setting (`SameOriginApiProxySettings.MaxRequestBodySizeByPath`, MMCA.Common.UI.Web) maps a gateway-root-relative path, shaped like `RefreshPath` and matched case-insensitively, to a byte limit: a request whose path equals it or sits below it on a whole-segment boundary gets `IHttpMaxRequestBodySizeFeature.MaxRequestBodySize` set to that limit before the body is read (the longest matching path wins), and every other path keeps the server default. A non-positive limit or a blank or invalid path key fails startup validation with a message naming the key. A key containing `/` cannot be set from an environment variable, so configure it in JSON. Hosts that set nothing see no change. (S-10)

### Fixed

- Signed-in users' saved culture and theme now load and save in Blazor Server. `ApiUserPreferenceReader` and `ApiUserPreferenceWriter` read a fresh token from `ITokenStorageService` but left the bearer to `AuthDelegatingHandler`, which in Server mode resolves in a separate DI scope with an empty token store, so the GET and PUT to `auth/preferences` went out anonymous and were answered 401. Both now attach `Authorization: Bearer` on their own request message (never on the factory client's shared default headers); the fresh-token guard, the writer's rejected-token latch and the swallowed transport errors are unchanged, and WebAssembly and MAUI behave as before because the handler leaves an existing header alone. Consumers need no change. (A-03)
- Every MudBlazor button and menu activator now shows a visible keyboard focus ring (WCAG 2.4.7). MudBlazor 9.11 strips the outline from `.mud-button-root` and leaves only a faint hover tint on focus, and the framework restored a ring only on the desktop app bar, so in-content buttons (a form's submit button, for one) and the phone-width top-row icon buttons showed no focus indicator. `wwwroot/app.css` now declares `.mud-button-root:focus-visible, .mud-menu-activator:focus-visible` with a 2px outline in the active palette's primary, offset 2px, matching the link ring; `NavMenu.razor.css` gives the buttons in `.toprow-actions` the white ring the dark chrome already uses. The scoped app-bar and top-row rules outrank the global one, so no button gets two rings. Consumers need no change. (X-03)

## [1.236.0] - 2026-10-10

### Breaking

- **Breaking:** the user-administration roster moves onto the generic paged entity path, so the search-and-role list path is removed and `IRefreshSessionStore` gains two members. Removed: `UserAdministrationQuery` and `IUserAdministrationService<TUserDto>.ListAsync` (MMCA.Common.Application); the `GET Admin/Users/paged` action `UsersAdminControllerBase<TUserDto>.GetPagedAsync` and its `MaxPageSize` constant (MMCA.Common.API); `IUserAdminUIService<TUserDto>.GetPagedAsync` and `UserAdminService<TUserDto>.GetPagedAsync` (MMCA.Common.UI); `UserAdminList<TUser>.SearchFilterKey` (MMCA.Common.UI). Changed: `IUserAdminDTO` now extends `IBaseDTO<UserIdentifierType>` and its `UserId` is replaced by the inherited `Id`; `UserAdminList<TUser>.FetchPage` is `[EditorRequired]` and non-nullable, and a list rendered without it throws `InvalidOperationException` naming the parameter; the search box reaches `FetchPage` as a "contains" filter under the `Email` key (under `Email~search` when the Email column is also filtered) instead of under `Search`; `IRefreshSessionStore` gains the abstract `GetUserIdsWithLiveSessionsAsync(now)` and `CountLiveSessionsByUserAsync(userIds, now)`. The mechanical fix: serve the user list from a generic `EntityQueryService<User, TUserDto>` paged endpoint (an `EntityControllerBase` paged action under the users-management permission), make the user DTO an `IBaseDTO` whose `Id` is the account id, delete the `ListAsync` implementation and any `UserAdministrationQuery` use, pass `FetchPage` an `IEntityService`-style client's `GetPagedAsync`, read the search box from `filters["Email"]` (and `Email~search`) rather than `filters["Search"]`, and implement the two store members in any custom `IRefreshSessionStore`. Map and fix: UPGRADING.md, [Unreleased].

### Added

- A consumer's user roster can show who is signed in. `IUserSessionsAdministrationService` gains `GetSignedInUserIdsAsync()` (each user holding at least one live refresh session, for a "signed in" filter) and `CountLiveSessionsAsync(userIds)` (the live-session count per requested user, for a "signed in" column; a user with none is absent from the result, and an empty request answers empty without a query). Both take now from the injected `TimeProvider` and run one store query each through the new `IRefreshSessionStore` members, which the EF store evaluates in the database (`RevokedAt` null and `ExpiresAt` strictly after now, the `RefreshSession.IsActiveAt` rule) as a `Distinct` and a `GroupBy`/`Count` over a `Contains` of the distinct requested ids. `InMemoryRefreshSessionStore` (MMCA.Common.Testing) implements both with the same semantics.

- Native MMCA apps identify themselves, so the signed-in devices list names them instead of reporting "Unrecognized device". `AppUserAgent.Build(appName, appVersion, platform, osVersion)` (MMCA.Common.UI) builds a header-safe `User-Agent` such as `AtlDevCon/1.9.2 (Android 15; MmcaApp)`: the app name and version become an RFC 9110 product token (accents folded, anything else collapsed to a hyphen), the platform and OS version go into a comment, and the `MmcaApp` marker (`AppUserAgent.Marker`) always closes it. MMCA.Common.UI.Maui adds `AddCommonMauiAppUserAgent()`, which appends a handler to the `"APIClient"` registration that stamps that header (from `AppInfo` and `DeviceInfo`) on every request; call it after `AddUIShared` in `MauiProgram`. The device label now reads "{App} app on {Platform}" (new `Auth.Sessions.Device.AppFormat` resource, English "{0} app on {1}", Spanish "App {0} en {1}"); the marker is recognized before the browser tokens, MAUI's `WinUI` and `MacCatalyst` read as Windows and macOS, and browser and empty headers keep their existing labels. The Sessions page now reads its label from `UserAgentSummary.Describe`, the logic it shares with the new administrator table. No server change: the header is already recorded at login, register and refresh.
- Administrators can see which devices an account is signed in on (view only). `GET Admin/Users/{userId}/sessions` on `UsersAdminControllerBase<TUserDto>` (under the class's `users:manage` policy) returns the account's live refresh sessions (not revoked, not expired) newest first, each with `IsCurrent` false, through the new `IUserSessionsAdministrationService` (MMCA.Common.Application), resolved per action so neither the controller base constructor nor `IUserAdministrationService` changes. `AddInfrastructure` registers it next to `IRefreshSessionStore`; an account with no live sessions, or no such account, is an empty list. `IUserAdminUIService<TUserDto>.GetSessionsAsync(userId)` calls it, and the new read-only `UserSessionsTable` component shows Device (the same label as the Sessions page), IP address (or "Not recorded"), Signed in and Expires on the viewer's clock, with a "Not signed in on any device" empty state (new `Auth.Sessions.Admin.Empty` resource, English and Spanish) and no sign-out of any kind. Consumers place the component on their own user detail page.

### Changed

- **Dependencies.** Aspire 13.6.1 (every `Aspire.*` package and the AppHost SDK).

### Fixed

- Grid filters that take no value now apply. IS EMPTY and IS NOT EMPTY (any casing, so MudBlazor's "is empty" counts) arrive as `filters[X].operator` with no value key, and `QueryFilterModelBinder` discarded every entry without a value, so the filter never reached the server and the grid listed every row. The binder now keeps an operator-only entry for those two operators; an operator that compares against a value is still discarded without one.
- A list page's search box no longer overwrites a column's own filter on the same property. Pages inject the search term under the column's key, which replaced the column's operator and value. `DataGridListPageBase` now keeps the column filter under its own key and sends the search under the aliased key `Name~search` (new `QueryFilterKeys` in MMCA.Common.Shared), which `QueryFilterService` resolves to the same property, through the same DTO-to-entity map and response-contract gate, and ANDs. Without a collision nothing changes, so every page's existing search mapping keeps working.
- Number column filters from MudBlazor grids now work. MudBlazor sends its number operators as symbols (`=`, `!=`, `>`, `>=`, `<`, `<=`), which the numeric filter strategies refused as unsupported; `QueryFilterService` now maps each symbol onto its word form (EQUALS, NOT EQUALS, GREATER THAN, GREATER THAN OR EQUAL, LESS THAN, LESS THAN OR EQUAL) before validation and application, so int, long, decimal and every other strategy accept both spellings with identical meaning.
- A property typed as the Common `Email` value object now filters like a string (CONTAINS, NOT CONTAINS, EQUALS, NOT EQUALS, STARTS WITH, ENDS WITH, IS EMPTY, IS NOT EMPTY), built into `QueryFilterService` with no startup registration. Against a database the predicate reads the converted column through a `(string)(object)` cast, which EF Core translates to the stored string (SQLite and SQL Server verified); an in-memory query reads `Email.Value` behind a null guard. The value is folded to the lower case `Email.Create` stores, so a match does not depend on collation. Store's Customer Email column filter works with no Store change.
- Every link now shows a visible keyboard focus ring (WCAG 2.4.7). MudBlazor 9.11 ships `a:focus-visible { outline: none }`, and the framework restored a ring only for the page heading, the sidebar nav links and the app bar, so a link rendered with `Underline.Always` or `Underline.None` (the footer legal links, `ExternalLink`, the sign-in and registration page links) had no focus indicator at all. `wwwroot/app.css` now declares `a:focus-visible, .mud-link:focus-visible` with a 2px outline in the active palette's primary, offset 2px, matching the heading ring; links on the dark chrome keep their white rings. Consumers need no change.
- In the dark palette, the label of a hovered, focused or pressed filled primary control now meets the 4.5:1 text contrast floor (WCAG 1.4.3). MudBlazor repaints those states with `PrimaryDarken` while the label keeps the dark `PrimaryContrastText`, and the dark palette's `PrimaryDarken` was the brand `#1565C0`, where that label is only about 3.4:1. It is now the new `BrandColors.DarkPrimaryDarken` (Blue 600, `#1E88E5`, 5.14:1), which still reads as a darker state than the resting `#42A5F5`. The light palette is unchanged. Consumers need no change.

## [1.235.0] - 2026-10-09

### Fixed

- Distributed rate limiting (`RateLimiting:Distributed` with an `IConnectionMultiplexer` registered) now enforces its limits. The ASP.NET Core middleware calls the synchronous `AttemptAcquire` first and only falls through to `AcquireAsync` when that lease is not acquired, and `RedisFixedWindowRateLimiter` granted it, so every request was admitted and the Redis counter never ran. The synchronous path now returns a not-acquired lease without touching Redis, so the shared counter decides. Affects the global per-user limiter, the anonymous hub limiter and "UserPolicy"; the fail-open behavior on a Redis fault is unchanged. Consumers need no change.
- `IdentityModuleDbSeederBase<TUser>` no longer crashes startup when two replicas seed the same missing account at once (#532). A unique or primary-key violation on an account's save is treated as a lost race: it is logged, the failed save's pending entries are detached, and seeding continues with the next account; any other save failure still throws. A new constructor overload takes an `ILogger` for that log line; the existing two-argument constructor logs nothing. Consumers need no change.
- A new pinned toast is now always visible. Pinned toasts (`IToastService.ShowPersistent`, which `NotificationListener` uses for announcements, and `ShowAction` with `requireInteraction: true`) never expire, and MudBlazor displays at most `MaxDisplayedSnackbars` at once, so once that many pinned toasts were open every newer one queued out of sight until the user closed an older one. `MudToastService` now tracks the pinned toasts it raised and, when the ones still open have reached the cap, removes the oldest of them before showing the new one. Timed toasts and snackbars raised outside the service are never removed, and a toast the user already closed is not counted. Tracking is per circuit (Server) or per app (WebAssembly). Consumers need no change.

## [1.234.2] - 2026-10-08

### Fixed

- Sign in with Apple now keeps the user's name. Apple never puts the name in the ID token: it posts it once, in the callback's `user` form field, on the first authorization only, and the AspNet.Security.OAuth.Apple handler reads only the ID token. `AddExternalAuthProviders` now sets the Apple scheme's `OnCreatingTicket` to copy `name.firstName` and `name.lastName` from that field into the `GivenName` and `Surname` claims (trimmed; a claim already present is left alone), so `OAuthControllerBase` creates the account with the real name instead of the "User User" placeholders. A missing or malformed field adds nothing and never fails the sign-in. Accounts already created through Apple keep their placeholder name: a later sign-in matches the existing account and does not rewrite its name, so the user edits it on their profile. Google and GitHub are unaffected. Consumers need no change.

## [1.234.1] - 2026-10-08

### Changed

- The notification history (`/notifications`) and compose (`/notifications/send`) pages now require `notifications:manage` at the page-authorization level, through a new `mmca:notification-manage-pages` policy that `AddUIShared` registers next to the existing `mmca:notification-pages` one. A signed-in caller without the permission is refused at authorization, so a full page load answers 403 with the in-shell Access Denied page instead of a 200 that rendered Forbidden inside the page. The inbox (`/notifications/inbox`) stays open to every signed-in user, and a host that hides the notification pages (`Layout:HideNotificationPagesWhenUnregistered`) still lets every caller through to the not-found answer. The in-page permission check stays as a second layer. Consumers call `AddUIShared` already, so no registration change is needed. (O-23)
- On a head that registers an `IInitialThemeModeSource` (the MAUI head, from device preferences), a known native Day/Dark value is now authoritative at startup: `MmcaThemeProviders` adopts it after the first render instead of the WebView cookie/localStorage value, and reseeds the WebView store with it. A stale WebView value could previously flip the theme a moment after launch and then be mirrored back over the user's native choice by `NativeThemeSync`. Web heads, which register no source, keep resolving the stored or OS preference as before. (X-27)

### Fixed

- `InfiniteScrollSentinel` and `MobileInfiniteScrollList` no longer attach an observer when they were disposed while the `infinite-scroll.js` import was still in flight (the late module is released instead), and treat a `JSException` from `observe` as best effort: the list stops at the pages already loaded instead of the exception escaping the render. `infinite-scroll.js` `observe()` returns early for a missing or disconnected element. (U-20)
- A failed password sign-in on the login page is localized by its error code first, so `Auth.InvalidCredentials` and `Auth.AccountLocked` show the active culture's wording (new `Auth.InvalidCredentials` and `Auth.AccountLocked` resources in English and Spanish) instead of the API's English sentence. English text is unchanged, and any other error code keeps the previous message chain. (X-01)

## [1.234.0] - 2026-10-08

### Security

- `ImageSharpImageProcessor` decodes with a configuration that registers only the JPEG, PNG, WebP and GIF decoders, so any other format (TIFF and BMP among them) is refused as `Image.Undecodable` before its decoder runs. Five ImageSharp 3.x advisories published 2026-10-07 (patched only in 4.1.2, outside the v3 license pin) are accepted in `Directory.Build.props` with a per-advisory reachability note: four are unreachable here (TIFF encoder and decoder, `HistogramEqualization`), and the ICC CLUT one (GHSA-gwg2-r3hj-4w44, moderate) is accepted as a bounded risk. Consumers inherit the package transitively and need the same five `NuGetAuditSuppress` entries if their own audit fails.
- The login path's cost burn for an unknown address (or an account with no stored credential) now runs `IPasswordHasher.HashPassword` on the submitted password and discards the result, instead of verifying it against fixed 64-byte hash and 32-byte salt material. Those sizes were the shipped hasher's, and the shipped hasher rejects material of any other size before deriving anything, so registering a hasher with different sizes would have made that 401 answer instantly again: a membership oracle reopened with no error. A hash and a verification each cost one key derivation for any hasher, so the burn now tracks whichever one is registered.

### Fixed

- `AggregateRootEntityControllerBase.CreateAsync` resolves the `Location` before it returns, and no longer depends on the derived controller declaring a route named `Get{Entity}ById`. It used `CreatedAtRoute` with that name, and a controller without the route got a 500 when the result executed, after the entity had already been saved (no current consumer controller was affected). The named route is still preferred when it resolves, so existing Locations are unchanged; otherwise the Location is the new id appended to the collection path the POST targeted. A new `protected virtual string GetByIdRouteName` overrides the name for a controller whose by-id route is named differently. The result is now a `CreatedResult` rather than a `CreatedAtRouteResult`, so a consumer test asserting the result type needs updating.
- `HybridCacheService` overrides `ICacheService.TryGetAsync`. The interface default infers presence from a non-null `GetAsync` result, so a value-type miss (`default(T)`, never null) was reported as found. The override reports presence from whether `HybridCache` had to call the factory, so a miss is a miss and a cached `0` or `false` is still a hit. An L2 hit is promoted into L1 just as `GetAsync` promotes it.
- `OwnershipHelper.IsAdmin` (and with it `OwnerOrAdminFilter`, `GetOwnershipSpecification`, `RequireResolvableOwner` and `ValidateOwnershipAsync`) checks the bypass role through `ICurrentUserService.IsInRole`, which reads every role claim. It compared against `Role`, the first role claim only, so a caller holding the bypass role as a second role was treated as non-privileged here while an inline `IsInRole` check on the same caller said otherwise. A test mock of `ICurrentUserService` that stubs only `Role` needs `CallBase = true` so the default `Roles`/`IsInRole` members run.

## [1.233.0] - 2026-10-07

### Changed

- `NotificationHubService` connects to the hub with `SkipNegotiation` over WebSockets only, in both the direct and the same-origin proxy mode. Negotiate and connect are two separate requests, and behind a non-sticky ingress with more than one hub replica the connect could land on a replica that never issued the connection id and be refused with a 404, leaving the client retrying forever. **WebSockets are now required**: there is no Server-Sent Events or long-polling fallback (the Blazor Server circuit already requires them). Proxy mode no longer sends the `X-CSRF` header, which only ever served the negotiate POST; the proxy's `Origin` and `Sec-Fetch-Site` checks gate the upgrade. A direct (non-browser) connection builds its own `ClientWebSocket` carrying the bearer and rethrows a refused handshake as `HttpRequestException` with its status, so a 401 or 403 still stops the reconnect loop. **A browser client cannot read the status of a refused handshake**, so a WASM client whose session ended keeps retrying every 30 seconds until the user signs in again, when it reconnects on its own. (C1)
- New `RefreshSessions:ReuseGraceSeconds` (default 10, matching the cookie refresher's rotation grace, range 0-300). A refresh token that a sibling request rotated less than that long ago (two tabs, or one browser served by two replicas) is answered `409 Conflict` (`Auth.RefreshSuperseded`) without revoking anything, on both paths a spent token can arrive by: the lookup that finds the row already rotated, and the loser of the rotation claim, which re-reads the row through the new `IRefreshSessionStore.FindByIdUntrackedAsync` (a default interface member returning null, which keeps the old answer; the EF store overrides it with a no-tracking read). `CookieSessionRefresher` already classifies 409 as `Unavailable`, so the cookie survives and the browser picks up the winner's cookie on its next request. **Security trade-off:** a replay of a stolen refresh token that arrives within `ReuseGraceSeconds` of a legitimate rotation is answered 409 instead of revoking the user's whole session family (BR-206). Past the grace, and for a row revoked for any reason other than rotation (one already flagged as reuse included), the family revocation is unchanged; set the value to `0` to turn the 409 carve-out off. One change holds at any grace, `0` included: the loser of a rotation claim whose row was signed out or evicted by the session cap now fails alone instead of revoking the family. (C2)
- `OAuthControllerBase` has a new four-argument constructor taking an `IDistributedLock?`. With a lock, `ExchangeAsync` reads and burns the single-use code inside `lock:oauth-exchange:{code}` (10-second lease, 5-second wait), so two replicas redeeming one code at the same instant cannot both mint the token pair; a contended redeem is answered as an invalid code (400). The three-argument constructor is kept and redeems without a lock, as before; a multi-replica host gets the protection by adding an `IDistributedLock` parameter to its subclass and passing it through. (C4)

### Fixed

- `LoginProtectionService.CheckLockoutAsync` reads the lockout flag from the shared store, and `SoftDeletedUserMiddleware` reads the deleted-user marker from the shared store and no longer caches a "not deleted" answer. A lockout reset, or a user delete, handled on one replica previously stayed invisible to the others for up to their local cache duration (30 seconds). The cost is one shared-store read per authenticated request on the Identity host and one validator query when no marker is set. The `HybridCacheService.RemoveAsync`/`RemoveByPrefixAsync` and `IPermissionGrantCacheInvalidator` docs now state the per-replica bounds: other replicas' local copies persist up to `Cache:LocalCacheDuration`, and a revoked permission grant can stay live on other replicas up to `Authentication:PermissionGrants:CacheSeconds`. (C3)
- Database initialization runs migration and seeding with a 5-minute command timeout on every relational source (restored afterwards), so a replica waiting on EF's migrations lock while another replica migrates no longer dies at the 30-second default. (C7)
- `OutboxProcessor` renews each row's lease just before dispatching it and writes each row's outcome (processed, retry with backoff, or dead letter) as soon as the row is done, both through an `ExecuteUpdate` guarded on the batch's lock token. A batch that outlived its `Outbox:LeaseSeconds` could previously have a later row claimed and re-published by another replica, and a delivered row was only stamped by one save at the end of the batch; now a row another replica has taken over is skipped (or, if the takeover happened mid-dispatch, its outcome is dropped with a lease-lost Warning instead of overwriting the new owner's), and a crash or shutdown partway through a batch leaves every row already delivered stamped processed. The end-of-batch save and the shutdown flush it needed are gone. Delivery stays at-least-once for the row in flight at a crash. (C5)
- Outbox rows for local (non-integration) domain events are inserted already leased for `Outbox:LeaseSeconds` under a fresh lock token when the save runs through the async path, so no replica's `OutboxProcessor` picks up and double-dispatches an event while the saving process is still handling it in-process. A failed in-process dispatch releases that lease (token-guarded) before signalling, so the processor retries promptly; a crash mid-dispatch leaves the row to be retried once the lease expires instead of after the processing delay. Integration-event rows and rows written by a synchronous save stay unleased. `DomainEventSaveChangesInterceptor` takes an optional `IOptions<OutboxSettings>` as its last constructor parameter (resolved from DI; a host that registers none gets the 300-second default). (C6)
- Direct clients treat a `409` refresh-superseded (`Auth.RefreshSuperseded`) as transient: `DirectApiTokenRefresher` now implements `ISessionAwareTokenRefresher` and reports it as `TokenAcquisition.Unavailable` (or returns a newer pair another in-process refresh already stored), and `AuthUIService.TryRefreshTokenAsync` keeps the stored tokens on any `Unavailable` outcome instead of clearing them, so a stolen-and-rotated token still trips reuse detection (BR-206) on the victim's next refresh.

## [1.232.1] - 2026-10-07

### Fixed

- A client-synthesized HTTP failure (a bodiless status such as the gateway rate limiter's 429, a transport failure, a client timeout) now renders the framework's `SharedResource` translation for the current UI culture when the localizer a page passes to `LocalizedErrorMessage`, `NotifyOnFailure`, `OnFailureSetError` or `<ErrorSummary Localizer=...>` has no `Http.*` key of its own. A page localizing through its own `IStringLocalizer<PageType>` previously showed the English synthesized sentence to a Spanish user. Lookup order is the page's `Http.{status}`, the shared `Http.{status}`, the page's `Http.Status`, the shared `Http.Status`, then the English message; a server-phrased message is still shown verbatim. No consumer change is needed. (X-01)
- The dark palette now sets `TableStriped` (`rgba(0,0,0,0.2)`) and `TableHover` (`rgba(0,0,0,0.32)`). MudBlazor's default white striping turned a striped row on Surface into a grey where the dark link colour was about 2.66:1; the darkening overlays keep links at 5.77:1 or better on striped and hovered rows over both Surface and Background. The light palette is unchanged. (X-02)
- The signed-in devices page (`/profile/sessions`) now renders a revoke button's busy state (disabled, `aria-busy="true"`, progress indicator) as soon as the confirm dialog is answered, for both a per-device sign-out and sign-out everywhere. With a real (asynchronous) confirm dialog the button previously showed no busy state for the whole revoke call. (A-35)
- `/not-found` now renders the Access Denied view of `Forbidden` when it answers a request whose status is already 403, which is what a host's `UseStatusCodePagesWithReExecute("/not-found")` produces for a signed-in user lacking a permission on a full page load. The page previously prerendered "Page Not Found" under the 403 until the client caught up. A 404, and an interactive render with no `HttpContext`, still render Page Not Found, and the response status stays 403. (O-23)

## [1.232.0] - 2026-10-06

### Fixed

- An edit confined to an owned value object (an `OwnsOne` address, an `OwnsMoney` amount) now stamps its owner: `LastModifiedOn/By` move and, on PostgreSQL and SQLite, `RowVersion` is re-stamped, and an audited owner gets one trail row per changed owned column, named `Navigation.Property` (for example `Address.City`) under the owner's type and key. EF tracks the change on the owned entry and kept the owner unchanged, so neither interceptor saw it. Clearing an optional owned reference to null is still not detected (no owned entry remains to read). (M181)
- Same-key outbox rows deferred behind a delivered head row now ask for an immediate re-poll, so a key drains one row per cycle instead of one row per `Outbox:PollingIntervalSeconds` (300s in deployed environments). A head row that fails makes no progress and still waits for its backoff. (M182)
- An unresolvable stored event type name is no longer cached as null, so the retry the outbox grants an unresolvable row really scans the loaded assemblies again. The internal-command type cache follows the same rule for consistency; an unresolvable command type stays terminal on its first attempt (ADR-114). (M183)
- Integration event handlers built on `ScopedIntegrationEventHandlerBase` now run under the delivery's restored tenant, principal and correlation id. The handler opens its own scope from the root factory, which never saw the restore; `AmbientOrigin.Restore` now also publishes the restored origin on the async flow for the duration of the row or message, and `TenantContext`, `ScopedUserOverride` and `CorrelationContext` seed themselves from it when constructed. HTTP requests publish nothing and are unaffected. (M184)
- `AddTypedServiceClient` no longer retries POST or PATCH in its own resilience handler, matching the host defaults and the promise in `HttpResilienceDefaults`. (M185)
- A keyset cursor's `DateTime` and `DateTimeOffset` sort values parse back with their kind and offset (`DateTimeStyles.RoundtripKind`) instead of being converted to local time, which moved the seek boundary by the host's UTC offset. (L122)
- `IRepository.ExecuteUpdateAsync` re-stamps `RowVersion` on PostgreSQL and SQLite, so a bulk update invalidates a stale `If-Match` token as a tracked update does. SQL Server is unchanged. (L123)
- The audit trail no longer records the client-stamped `RowVersion` on every update, and renders a changed `byte[]` column as hexadecimal instead of `System.Byte[]`. (L124)
- Fluent `And`/`Or`/`Not` (and the `AndSpecification`/`OrSpecification`/`NotSpecification` constructors) throw `ArgumentException` for a `QuerySpecification` that carries includes, ordering, paging, tracking or soft-delete scope, instead of silently returning a criteria-only specification that dropped that shape. An unshaped `QuerySpecification` still composes. (M179)
- `SendPushNotificationHandler` no longer swallows a lost dedup-key unique-index race and returns the winner: the failed insert stayed tracked and broke the transactional commit. The loser now gets the persistence failure (409 through `DbUpdateExceptionHandler`) and its retry is answered by the dedup check. (M180)
- The PII redaction guardrail redacts tool results and tool-call arguments that arrive as `JsonElement` (the shape the function-invoking client produces), string values only; numbers and the document structure are kept. (M195)
- A SignalR connection refused by the per-user cap no longer releases a slot on its disconnect, so repeated refusals cannot erode the cap. (M196)
- The sort column is validated as exactly one name, trimmed, with the same rules sorting applies, so a padded name is honored instead of silently ignored, and a comma-separated list is a 400 instead of a 200 sorted by the tie-break. (L120)
- The notification inbox and history report the requested page size for a page past the 32-bit offset range, instead of `PageSize` 0 and `TotalPageCount` 0. (L121)
- The session cookies take their `Max-Age` from `SessionCookieSettings.Lifetime`, else `Jwt:RefreshTokenExpirationDays`, else 7 days, instead of a fixed 7 days. (L126)
- Distributed rate-limit keys carry the application namespace (`rl:{namespace}:{scope}:{partition}:{window}`), so two MMCA applications on one Redis no longer share counters. (L127)
- `/culture/set` treats a `redirectUri` containing a control character as non-local and redirects to `/`, instead of failing with a 500 after writing the cookie. (L128)
- The SignalR `access_token` query-string fallback accepts the token on the configured `PushNotifications:HubPath` as well as under `/hubs`. (L129)
- A non-ASCII or control-character `X-Correlation-ID` is replaced by the generated id instead of being echoed, which made Kestrel fail the response. (L130)
- Both currency JSON converters read the empty code as the zero sentinel (`Money.Zero().Currency`), so a serialized `Money.Zero()` deserializes again. `Money`'s JSON read (`IJsonOnDeserialized`) refuses a non-zero amount with an empty or missing currency with a `JsonException` (a 400 on the MVC path), because its round-trip constructor bypasses `Money.Create`; EF materialization is unaffected. (L144, option C)
- `DateTimeRange.Overlaps` is inclusive on both ends, consistent with `Contains` and `DateRange`: ranges sharing only a boundary instant overlap. (L145)
- `BoundedChatClient` clears a `RequireSpecific` tool mode whose tool the policy filter stripped, instead of sending the provider a tool choice it rejects. (L146)
- The post-save hook docs (`OnMutatedAsync`, `OnCreatedAsync`, `OnAddedAsync`) now state the real contract: the hook runs unguarded after the commit, so an override must catch and log its own failures. (L119)
- `AuthDelegatingHandler` leaves a request that already carries `Authorization` as sent and does not read the token storage, so the forced-refresh 401 replay no longer resends the rejected token. (M187)
- OAuth sign-in on a browser whose storage drops writes fails before the redirect with a clear message (`Auth.Login.ExternalSignInStorageUnavailable`, English and Spanish) and disables the web-redirect provider buttons, instead of failing one redirect later at completion. `OAuthFlowStateStore.BeginAsync` reads the attempt back and throws `InvalidOperationException` when it was not kept. (M188)
- `MobileInfiniteScrollList` skips rows a later page repeats (offset paging plus an insert), which threw a duplicate-key render error, and stops fetching after a page that added nothing new. (M189)
- The UI edge rate limiter counts proxied API traffic whatever its last segment looks like (no file-extension exemption under the proxy prefix), and exempts proxied hub traffic under the proxy's own `SameOriginApiProxySettings.PathPrefix` (read through its options, so a prefix set in code is honored) instead of a literal `/api/hubs`. (M190)
- The push-notification compose page guards against a second send while the first is in flight, so a double click no longer broadcasts twice. (M191)
- `RoleAdminEdit` supersedes an in-flight load when `Role` changes, so a late answer for the previous role can no longer be what Save posts for the current one. (M192)
- `EntityServiceBase` invalidates the endpoint's cached reads after any write outcome except a refusal before the write (validation, 422, 401, 403, 429). A 412, 404, 409, 5xx or transport failure can answer the retry of a write that landed, so the cache no longer pins the pre-write copy. (L131)
- `WasmTokenStorageService` and `ServerTokenStorageService` remember a DEFINITIVE "no session" answer (the token endpoint's 401) for 15 seconds instead of one token round trip per API call for an anonymous visitor; a login ends the grace at once. A transient failure (a 429 or 5xx from the token endpoint, a dropped connection, unavailable JS interop, a cancelled call) is never remembered, so the next read hydrates again and a signed-in user is not treated as anonymous. `mmcaAuthSession.getToken` and `mmcaAuthHandoff.getToken` now answer null only for a 401 and throw for any other failure; `SameOriginProxyTokenRefresher.AcquireAccessTokenAsync` still answers null for both. (L132)
- A login whose session cannot be stored on the device revokes the server session it was just issued and clears the in-memory token, instead of leaving both behind a page that reported failure. (L133)
- `NotificationInboxService` shares one forced token refresh between concurrent reads that both got 401, so a MAUI client no longer presents the same refresh token twice (read as reuse, which revokes the session). The shared refresh runs under no caller's token: a caller that cancels stops waiting without cancelling the refresh the others await. (L134)
- The theme initialization, toggle and persistence no longer let a JS interop failure (asset missing, a malformed `mmca_theme` cookie) escape a component lifecycle; `ThemeService.SetDarkModeAsync` changes `IsDarkMode` only after the value is persisted, and `theme.js` falls back to `localStorage` for a malformed cookie. (L135)
- `RedisDistributedLock` logs a Redis fault on release (a `RedisTimeoutException` included) instead of throwing it, so a committed idempotent action or an issued password-reset token is no longer reported as a 500; the lock expires on its own TTL. (M186)
- `GatewayRateLimiting:BypassPathPrefixes` and `SecurityHeaders:CredentialPathPrefixes` entries must start with `/`: a bad entry fails registration or options validation at startup instead of throwing on every request (`AddCommonSecurityHeaders` now validates on start). A whitespace-only credential prefix is skipped like the gateway's. (M193)
- The gateway applies the service's correlation-id rule to a caller-supplied `X-Correlation-ID`: cut to 64 characters, and replaced by a generated id when it has a non-ASCII or control character, on both the forwarded request and the echo, so the edge never echoes a value Kestrel refuses or the service would not store. (L136, L130)
- `TenantDataSourceTargets.CreateTenantScope` keeps its explicit target inside a restored outbox, broker or internal-command delivery: a scope for another tenant no longer collides with the delivery's tenant, and a shared-target scope stays on the shared source. (M184)
- `MauiTokenStorageService` shares its refresh single-flight across DI scopes (process-wide), so the delegating handler's scope and a component scope can no longer rotate the same refresh token twice. (L137)
- `ModuleIsolationTestsBase.ModuleInternalLayers_ShouldNotReach_OtherModuleInternalLayers` also covers a module's Shared and UI reaching another module's Domain, Application, Infrastructure or Api (as sources only; composing another module's UI or consuming its Shared contracts stays legal). No first-party consumer has such a reference. (M194)
- `RoleAdminPage.SetPermissionAsync` waits for a previous save's toast to clear before saving, so the wait can no longer be satisfied by the earlier toast; the toast is exposed as `RoleAdminPage.SavedToast`. (L138)
- `BlazorNavigateAsync` passes the path to the page as an argument instead of interpolating it into script, and waits only for its path portion, so a query string, fragment or quote no longer times the wait out. (L139)
- `SqlServerIntegrationTestFixtureBase` drops its throwaway database when the host fails after the migration created it (the flag is set before the host builds; the drop is `IF DB_ID` guarded). (L140)
- The proto contract parser reads by statement: an rpc with an option body no longer pops its service (every later rpc used to go unpinned), and one-line message and enum bodies pin their members. Snapshots of protos without those shapes are unchanged. (L141)
- The clock-read rule attributes a read inside an async lambda or async local function to the member that wrote it, so the member's allow-list entry covers it. (L142)

### Added

- `QueryFieldService.ValidateSortColumn<TEntity>(sortColumn, dtoToEntityPropertyMap, fieldContract)`, the single-column validator `EntityQueryService` now uses. (L120)
- `SessionCookieSettings.Lifetime` (`TimeSpan?`): an explicit `Max-Age` for both session cookies. (L126)
- `WasmTokenStorageService(ISessionCookieSync, ITokenRefresher, TimeProvider?)` and `ServerTokenStorageService(IHttpContextAccessor, CookieTokenReader, ISessionCookieSync, ITokenRefresher, TimeProvider?)` constructor overloads taking the clock for the anonymous grace. The existing constructors are unchanged (no binary break); DI picks the longer one when a `TimeProvider` is registered. (L132)
- `ISessionAwareTokenRefresher` (an optional capability of `ITokenRefresher`, implemented by `SameOriginProxyTokenRefresher` and the same-origin proxy's handoff refresher) and `TokenAcquisition` (`AccessToken`, `IsUnavailable`, `Acquired(...)`, `NoSession`, `Unavailable`): tell a definitive "no session" apart from a transient failure. A refresher without the capability keeps the previous reading (null means no session). (L132)

### Changed

- `OwnsMoney` maps the amount as `decimal(18,2)` (`HasPrecision(18, 2)`) on every engine, the SQL Server default made explicit. SQL Server data and DDL are unchanged; the EF model snapshot of a consumer that maps `OwnsMoney` moves, so it needs one snapshot-only migration per affected context (see UPGRADING.md). (L125)
- **Behavior change:** `AnonymousEndpointTestsBase.RequireExplicitAuthorizationDecision` defaults to `true`, and the off branch no longer asserts the vacuous "the two scans cannot overlap" invariant. A subclass that never set it now gets a failure naming every controller or routable page with no authorization decision; opt out explicitly with `false`. MMCA.ADC, MMCA.Store, MMCA.Helpdesk and MMCA.Common already set it to `true`. (L143, decision D7)
- The user-administration search placeholder says what the search does: "Search by exact email address..." (and the matching Spanish text). The email filter matches a complete address only. (L154, decision D8)

## [1.231.0] - 2026-10-06

### Breaking

- **Breaking:** `ConstructorDependencyCountTestsBase` also fails when a ceiling is loose, `FormsConventionTestsBase` changes its `RequiredMarkers` default and gains the two facts both consumers re-authored, an AppHost that keeps a local `WithSelectedBroker` extension no longer compiles against `BrokerSelection`, and a host that keeps an app-local `JwtAudience` beside `MMCA.Common.API.Startup.Auth` gets an ambiguous reference. Map and fix: UPGRADING.md, [1.231.0].

### Added

- `JwtAudience` (`MMCA.Common.API.Startup.Auth`): the fail-closed audience contract next to `AddForwardedJwtBearer`. `ConfigKey` is `Jwt:Audience`; `RequireConfigured(string?)` returns the value or throws naming the key and the `Jwt__Audience` environment variable. Lifted unchanged from MMCA.ADC (ADR-004).
- `ForwardedJwtAudienceTestsBase` and `ArchitectureRules.ForwardedJwtBearerAudienceIsFailClosed`: every `.AddForwardedJwtBearer(` call under `Source/` passes its audience through `JwtAudience.RequireConfigured(...)` with no `??` fallback, above a minimum host count.
- `CostTagConventionTestsBase` (rubric section 34): every `Microsoft.App/containerApps` resource in the embedded `infra.main.bicep` carries a `service` tag, above a minimum-app floor, and the per-service databases carry the same dimension under the repo's database-name prefix.
- `MessageBusBackpressureTestsBase` (rubric section 12): each listed service's embedded `appsettings.json` sets `MessageBus:PrefetchCount` and `MessageBus:ConcurrentMessageLimit` positive, with the prefetch window at least the concurrency. Read with `System.Text.Json` (case-insensitive keys, comments allowed) because the package takes no framework reference; the key names are pinned against `MessageBusSettings` in this repo's tests.
- `InlineStyleTestsBase` and `ArchitectureRules.RazorMarkupCarriesNoInlineStyles` (rubric section 20): no `.razor` file under `Source/` carries `style=`, `Style=`, `CellStyle=`, `HeaderStyle=` or `*StyleFunc=`, above a minimum-file floor, with an empty-by-default prefix allow-list.
- `ComponentLifetimeExtensions.LifetimeToken(this CancellationTokenSource?)` (`MMCA.Common.UI.Common`): the component token read that returns an already-cancelled token once the source is cancelled, disposed or null, instead of throwing `ObjectDisposedException`.
- `LifetimeTokenConventionTestsBase` and `ArchitectureRules.ComponentsReadTheirTokenThroughLifetimeToken`: no `.razor` / `.razor.cs` file under the scan root reads `_cts.Token` directly (optionally plain `.cs` too). Adopting it is breaking until every raw read is migrated: MMCA.Store reads `_cts.Token` raw today.
- `EmailConfirmationControllerBase<TSendCommand, TConfirmCommand>`: the anonymous `POST send-email-confirmation` (202) and `POST confirm-email` (204) actions with `[Idempotent]`, `[AllowAnonymous]` and the `auth-ip` policy, modeled on `PasswordResetAuthControllerBase`. Route, version and commands stay app-side.
- `ChangePasswordCard` (`MMCA.Common.UI.Components.Auth`): the change-password body of a profile page (three required fields, min-length and match validation, ErrorSummary, submit) with `MinLength` (default 8), an optional `MaxLength` on the new-password input, an `AdditionalActions` slot after the submit button, `OnChanged` and `OnFailed`, and its own English and Spanish resources. A refusal toasts the server's reason (localized by code for client-synthesized failures), not a fixed guess. It renders a `MudCardContent`/`MudCardActions` pair inside the page's own card.
- `BrokerSelection` (`MMCA.Common.Aspire.Hosting`): `AddSelectedBroker(environmentVariableName, sqlServer)` returns the attach delegate for RabbitMQ (persistent) or, when the variable reads `servicebus`, the Service Bus emulator; `WithSelectedBroker(attach)` applies it; `IsServiceBusSelected` exposes the switch.

### Changed

- `ConstructorDependencyCountTestsBase` gains `ApplicationServices_`, `Controllers_` and `Handlers_ConstructorDependencyCeilingIsTight`: each fails when the widest class of its population sits below the declared ceiling, naming the population, the ceiling property and value, the observed maximum and the classes at it. A consumer whose ceiling is above its observed maximum goes red until it lowers the ceiling (see Breaking).
- `FormsConventionTestsBase.RequiredMarkers` defaults to the model-bridge set (`Model="_model"`, `Validation="@_validate"`, `<ErrorSummary`, `Result="_saveResult"`, `Messages="_form?.Errors"`, `Validation.CorrectFollowing` plus the guard markers) instead of `Required="true"` / `RequiredError`, and the base gains `AdminCreateForms_ReadRequirednessOffTheirModel` (with the `*FormFields.razor` sibling scan) and `ProfileForm_KeepsErrorSummaryAndPasswordValidation` (virtual `ProfileFormPath`; a page rendering `ChangePasswordCard` passes). See Breaking.
- Common.UI's own markup carries no inline style: the 20 inline styles across 13 files moved to semantic classes in `wwwroot/app.css` (`mmca-auth-actions`, `mmca-auth-status`, `mmca-auth-links`, `mmca-status-icon`, `mmca-hero`, `mmca-app-lock-overlay`, `mmca-break-all`, `mmca-search-field`, `mmca-min-w-0`, `mmca-actions-cell`, `.notification-card.unread` / `.deep-linked`) or, for `QrCodeImage`, its scoped stylesheet. Every value is unchanged and declared `!important`, keeping the precedence the inline style had, so nothing renders differently. A host that does not link `_content/MMCA.Common.UI/app.css` and its scoped-CSS bundle loses this styling.
- Common.UI reads every component token through `LifetimeToken()` (28 reads across 12 files, `DetailPageBase.PageToken` and `DataGridListPageBase` included), so a load that resumes after navigation stops through `OperationCanceledException` instead of throwing.

## [1.230.0] - 2026-10-06

### Fixed

- Register keeps the spaces around the optional Code of Conduct phrase in the terms-acceptance sentence. Razor drops the whitespace around a code block, so the phrase ran into the links on either side whenever `Legal.CodeOfConductUrl` was set.

### Security

- `MessagePack` 3.1.10 -> 3.1.11 fixes an LZ4 decompression integer overflow ([GHSA-7rj2-5w9w-r9jx](https://github.com/MessagePack-CSharp/MessagePack-CSharp/security/advisories/GHSA-7rj2-5w9w-r9jx)). The pin is a direct `PackageReference` in `MMCA.Common.Infrastructure` and `MMCA.Common.Aspire.Hosting`, so consumers pick up the fix with the package bump.

### Dependencies

- `Anthropic` 12.52.0 -> 12.53.0, `Scalar.AspNetCore` 2.17.12 -> 2.17.13.
- `Meziantou.Analyzer` 3.0.290 -> 3.0.294 and `Roslynator.Analyzers` 5.0.0 -> 5.0.1; no new finding at error severity, so the shared `.editorconfig` baseline is unchanged.

## [1.229.0] - 2026-10-05

### Added

- `IInitialThemeModeSource` (`MMCA.Common.UI.Theme`, single member `bool? IsDarkMode { get; }`): an optional synchronous source for the Day/Dark mode of the first render, read by `MmcaThemeProviders` during initialization. `null`, or no registration, leaves the first render to the JS path as before. `AddMauiDeviceCapabilities()` registers the MAUI implementation.
- `ProblemDetailsResultReader.TryGetSynthesizedStatus(Error, out int)`: whether an error carries the reader's own English default sentence for a bodiless or unreadable status response, as opposed to a message the server phrased.

### Fixed

- Login shows a specific message for the refusal codes that carry a recovery path, looked up as `Auth.Login.ExternalError.{code}` before the generic refusal (English and Spanish): `Auth.AccountLocked` (locked by an administrator, contact the organizers), `Auth.ExternalProviderAlreadyLinked` (provider-neutral: the email already signs in another way, sign in that way or use Forgot password) and `Auth.ExternalEmailNotVerified` (the provider did not confirm the email as verified). Every other code still shows the generic refusal; `oauth_failed` and `missing_claims` are unchanged. Found in ADC local test run 6.
- `TermsAcceptanceGate` shows its localized `Legal.Gate.AcceptFailed` for every failed accept that is not a validation refusal (transport failure, timeout, any server error), and the server's text only for a validation refusal. Every HTTP failure carries a message, so the localized fallback was never shown. Found in ADC local test run 6.
- `ResultUiExtensions.LocalizedErrorMessage` localizes the failures the client synthesized by their error code against the shared UI resources (`Http.{status}` for the common statuses, then the `Http.Status` format for any other, `Http.TransportFailure`, `Http.Timeout`; English and Spanish), so a Spanish user no longer reads "The request failed with HTTP status code 429.". A message the server phrased is still shown verbatim, and a localizer without these keys keeps the English text. Found in ADC local test run 6.
- `FeatureGateCommandDecorator` and `FeatureGateQueryDecorator` fail with the generic "The requested feature is not currently available." that `DisabledFeatureHandler` already uses, instead of a message naming the internal flag. The `Feature.Disabled` code is unchanged. Found in ADC local test run 6.
- MAUI: the first render already uses the stored Day/Dark mode. The MAUI `IInitialThemeModeSource` reads the preference `MauiThemeStore` keeps, so a dark-mode app no longer paints light and flips to dark once JS interop runs. Found in ADC local test run 6.
- MAUI: `MauiLocalNotificationService` sets the Android `AllowedDelay` to 15 minutes, so an inexact alarm that fires late still posts its reminder; the plugin default of 1 minute silently dropped it. Found in ADC local test run 6.
- The app-bar buttons, icon buttons and menu activators in `MainLayout`, and the brand link in `NavMenu`, show a visible 2px `:focus-visible` outline on the dark chrome in both themes. Found in ADC local test run 6.
- The reconnect modal's buttons keep their sentence case (`text-transform: none`) instead of MudBlazor's uppercase. Found in ADC local test run 6.

## [1.228.0] - 2026-10-05

### Added

- `IUIModule.ContentHeaderComponentTypes` (default empty): components a UI module renders inside `#main-content`, before the page body and after `OfflineBanner`. `LayoutComponentTypes` still render after the body (drawers, listeners), which placed a top-of-page banner at the bottom of the page.
- `EntityServiceBase.PagedIncludeFKs` (protected virtual, default `false`): a derived service whose list shows a foreign-key name overrides it to send `includeFKs=True` on `GetPagedAsync`, instead of copying the paged URL builder. The default paged URL is unchanged.
- `MmcaCultureBootstrap.SetBrowserCultureAsync(IJSRuntime, bool allowPseudoLocale)`: a WASM client passes `builder.HostEnvironment.IsDevelopment()` so a `qps-Ploc` culture cookie survives hydration in Development. The one-argument overload still falls back to the default culture.
- `DeleteConfirmationDialog`, the dialog `DeleteConfirmation` now opens: initial focus on Cancel, Escape closes it as Cancel. `ShowAsync` still returns `true` or `null`.

### Fixed

- Hidden notification pages answer 404. With `HideNotificationPagesWhenUnregistered` on, signed-out `/notifications` and `/notifications/inbox` were challenged (302 to sign-in) before the router's gate ran; the pages now use an internal `mmca:notification-pages` policy registered by `AddUIShared` and the gate calls `NavigationManager.NotFound()`. With the option off nothing changes.
- The credential `Cache-Control` value (`no-store, no-cache, must-revalidate, max-age=0`) and `Pragma` are re-applied at response start, so a downstream component can no longer drop `must-revalidate`.
- An anonymous request with an unsupported `api-version` answers 400 `UnsupportedApiVersion` instead of 401: the deny-by-default fallback policy lets API versioning's rejection endpoints through. Output-cache hits keep the `api-supported-versions` header.
- `BadHttpRequestException` answers its own status (413 for an oversize body, 400 otherwise) as ProblemDetails and is logged at Warning; it surfaced as 500 with an Error log.
- CSV exports write a `Money` cell as `49.99 USD`, a `Currency` cell as its code, and any other record value as compact JSON, never compiler-generated record text.
- MAUI: `NativeThemeSync` stores the resolved theme in device Preferences and `MainPageBase()` applies it to `Application.UserAppTheme` before the WebView paints, so a cold launch in dark mode no longer flashes the light theme. Heads must derive their main page from `MainPageBase`.
- `DeleteConfirmation` no longer opens with focus on the destructive button and now closes on Escape (MudMessageBox 9.11 always focuses its Yes button).
- `AssertNoAccessibilityViolationsAsync` waits for running CSS transitions before scanning (a filled button fades in over 250 ms and axe sampling mid-fade reported a false color-contrast failure), and each violating node now carries axe's check message (ratio and colors).

## [1.227.0] - 2026-10-04

### Added

- `RegistrationSettings` (`MMCA.Common.UI`, configuration section `Registration`, bound by `AddUIShared` like `LegalSettings`): `CollectAddress` (default `true`) shows the optional address block on the Register page; a host that stores no address sets it to `false`, which hides the block and skips its validation, so nothing is collected and then dropped.
- `NotificationScopeKey.MetadataKey` (`"scopeKey"`) and `NotificationHubService.NotificationFilter`: a scoped push carries its scope key in the live SignalR metadata, and `NotificationListener` uses the filter with `INotificationScopeProvider` so a notification for another scope (another event, another tenant) neither toasts nor bumps the badge. Unscoped sends and unscoped hosts behave as before.
- Login reads the `error` query parameter (`Login.Error`) that the OAuth completion redirect sets and shows a localized message in the page's alert (`Auth.Login.ExternalError.*`, English and Spanish), where a refused external sign-in used to land on a bare form.

### Fixed

- External sign-in with GitHub creates the account. `OAuthControllerBase` reads the display name from `urn:github:name` before `ClaimTypes.Name`, which GitHub maps to the login handle (never a space, so the split produced an empty last name and every first GitHub sign-up was refused with `User.LastName.Empty`). A missing or single-token name now falls back to the non-empty placeholder "User" for whichever part is absent.
- `TermsAcceptanceGate` keeps its consent dialog open across navigation (`CloseOnNavigation = false`). A list page rewrites its own URL right after it loads, and the dialog provider closed every open dialog on that `LocationChanged`, so consent was skipped for the rest of the session.
- The skip link in `MainLayout` stays on the current page: its href resolves against the current path rather than the base href (which navigated to the home page), the interactive click focuses the main region, and `#main-content` is focusable (`tabindex="-1"`). Nav links show a visible `:focus-visible` outline.
- `BiometricGate` signs out through `IAuthUIService.LogoutAsync`, so the auth state is notified and the read and local caches are cleared; it only cleared the tokens, leaving the UI signed in with the previous session's cached data.
- MAUI capability services keep their null/false contracts on any platform failure: `MauiSpeechToTextService`, `MauiShareService`, `MauiScreenshotService` and `MauiMediaPickerService` catch every non-cancellation exception (they caught a few named types, so anything else surfaced as an unhandled error). Speech recognition starts and stops on the main thread, which Android's recognizer requires.
- `QrCodeImage` shrinks to its container (`max-width: 100%; height: auto`), so a large QR code is no longer clipped on a phone.

## [1.226.0] - 2026-10-04

### Added

- `SpanishAccentTestsBase` (`MMCA.Common.Testing.Architecture`, flat `Bases` namespace): a fitness test that scans every `*.es.resx` under the subclass's `ResourceRoot` (bin, obj, node_modules and .git skipped) and fails on a string value containing a known unaccented spelling ("codigo", "sesion", "aplicacion" and the rest of `UnaccentedWords`), matched as a whole word, listing each hit as `file:key: words`. Override `UnaccentedWords` to extend the list (`[.. base.UnaccentedWords, "x"]`), `AllowedEntries` to accept an intended spelling by its `relative/path.es.resx:Key`, and `MinimumResourceFileCount` (default 1) so a wrong root fails instead of passing on zero files. MMCA.Common runs it over its own `Source/`.

### Fixed

- The server-side `"APIClient"` handler from `AddCommonServerTokenStorage()` (renamed `BrowserOriginHandler`, internal) also forwards the visitor's `User-Agent`, replacing the host's empty one, so a sign-in or registration made on the Blazor Server path records the browser's device on the signed-in devices page instead of "Unrecognized device", matching the cookie-session refresh. A blank user-agent is not forwarded.
- The per-IP registration rate limit trips over the hybrid cache. `LoginProtectionService.CheckRegistrationRateLimitAsync` reads the counter with `ICacheService.GetFromSharedStoreAsync`, since `IncrementAsync` writes the shared store only; it read through `GetAsync`, which `HybridCacheService` answered from a 30-second in-process copy, so the count it saw stayed at its first value and a burst from one IP was never refused. The fail-open behavior on a cache outage is unchanged. The lockout check is unchanged: its flag is written with `SetAsync`, which updates both tiers.
- `DataGridListPageBase` shows "Loading cancelled." only when the cancelled load is still the current one and the page is not disposed. A load superseded by a newer one (a re-sort, a filter change, a search) and a load cut off by leaving the page used to toast it too; a user's Cancel still toasts once.
- The gateway downstream health checks from `AddGatewayDownstreamHealthChecks` stop flapping on an HTTP/1.1 head. Each check is one instance per downstream for the life of the provider (a keyed singleton the registration factory resolves), so the HTTP version latched on the first poll survives to the next; the health-check service rebuilt the check on every poll, so every poll renegotiated. The `gateway-downstream-*` probe clients also drop the resilience handler that `AddServiceDefaults()` puts on every client (`RemoveAllResilienceHandlers`): its retry backoff spent the two-second probe budget on the refused HTTP/2 attempt, so the HTTP/1.1 fallback never ran and a healthy downstream read Unhealthy.
- Spanish role-administration strings (`RoleAdminListResources.es.resx`, `RoleAdminEditResources.es.resx`) and the OAuth unexpected-completion message (`SharedResource.es.resx`) carry their accents; eight values used the unaccented spellings of "codigo", "mas", "aqui", "numero", "estan", "aplicacion", "aun" and "sesion".

## [1.225.0] - 2026-10-03

### Fixed

- `HttpResultExecutor` treats Polly's `ExecutionRejectedException` (so `TimeoutRejectedException` and `BrokenCircuitException`) as a transport fault, exactly like `HttpRequestException`: the UI service returns the `Http.TransportFailure` result instead of throwing, so a gateway outage no longer turns a prerender into a 500. Cancellation of the caller's own token still propagates.
- `LoginProtectionService` fails open when the cache throws (Redis down), as `CacheSettings` promises a cache outage never becomes an error: the lockout and registration-limit checks answer success, and the failed-attempt increment, the reset and the registration count do nothing, each with a Warning log naming the operation (never the email or IP). Sign-in and registration used to fail with a 500. Cancellation of the caller's own token still propagates. The constructor takes a trailing optional `ILogger<LoginProtectionService>` (resolved by DI; existing calls compile unchanged, recompile needed).
- The `/register` duplicate-email alert names the address the server rejected, not the live field, and disappears as soon as the email field no longer equals it; typing the same address back shows nothing until the next submit re-checks it. Editing the field used to print an unchecked address as "already registered".
- Spanish user-administration strings (`UserAdminListResources.es.resx`) carry their accents and opening question marks; seven values used the unaccented spellings of "correo electronico", "administracion", "sesion", "cerrara", "podra", "volvera" and "elimino".
- `SetStoredPermissionsAsync` (the role-administration `PUT`) answers `Authorization.RoleNotFound` for a role outside the role universe (compiled catalog roles, `KnownRoles`, roles with stored grants), the same error `GetRoleAsync` returns, and stores nothing, for an empty and a non-empty list alike. An empty list used to answer 200 for a nonexistent role, and a non-empty one created the typo as a new role.
- `AddCommonServerTokenStorage()` also composes a handler onto the `"APIClient"` pipeline that stamps `X-Forwarded-For` with the visitor's remote IP (the page request during prerender, the circuit's connection afterwards; the same value the cookie-session refresh forwards), replacing any value already on the request. Blazor Server API calls used to carry no client address, so per-IP limits such as the registration rate limit keyed every visitor on the UI host's address. Nothing is sent when no request is in scope; the WebAssembly path is unchanged.

## [1.224.0] - 2026-10-03

### Fixed

- `MMCA.Common.Testing.E2E` handles the opt-in Terms of Service acceptance shipped in 1.223.0, so a consumer that enables it keeps its E2E suite passing. Nothing changes for a consumer that does not.
  - `RegisterPage.TermsCheckbox` targets the required Terms box on `/register`, and `RegisterPage.AcceptTermsIfShownAsync()` ticks it when the page renders it (a single DOM count, no wait). `RegisterPage.RegisterAsync`, `E2ETestBase.RegisterNewUserAsync` and `UserRegistrationTestsBase.Register_WithMismatchedPasswords_ShouldShowError` call it, so the submit button is enabled and a registration through them succeeds (or, in the mismatch test, fails only on the password mismatch).
  - `E2ETestBase.AcceptsTermsAfterSignIn` (virtual, default `false`) and `E2ETestBase.AcceptTermsIfPromptedAsync()`. A consumer whose app renders `TermsAcceptanceGate` overrides the property to return `true`; `LoginAsync` (so also `LoginAsAdminAsync` and `LoginAsUserAsync`) and `RegisterNewUserAsync` then accept the gate's dialog when it opens. The method reads the user's standing itself through the page's request context at `E2ETestBase.TermsAcceptanceProbePath` (virtual, default `/api/Users/me/legal-acceptance`, the same-origin API proxy's default prefix), so an account that is already current adds no wait in any render mode; when that read cannot answer it waits at most 10 seconds for the dialog.

## [1.223.0] - 2026-10-03

### Added

- Opt-in legal documents and Terms of Service acceptance. Nothing changes for a host that configures none of it.
  - `LegalSettings` (`MMCA.Common.UI.Common.Settings`, section `Legal`, bound by `AddUIShared`): optional absolute `TermsUrl`, `PrivacyUrl`, `CodeOfConductUrl` and `DeleteAccountUrl`. Each configured Terms, Privacy or Code of Conduct URL renders a footer link (new tab, through `ExternalLink`); the footer now also renders when only legal links are configured. With `TermsUrl` set, `/register` shows a required "I agree to the Terms of Service and Privacy Policy" checkbox (plus "and to follow the Code of Conduct" when that URL is set) and keeps Create Account disabled until it is ticked. English and Spanish strings.
  - `RegisterRequest` takes a trailing optional `bool AcceptedTerms = false`. The client sends a flag, not a version: the server stamps its own configured version. Existing calls compile unchanged (recompile needed: the constructor signature changed).
  - `LegalAcceptanceOptions` (`MMCA.Common.Application.Auth.Legal`, section `Legal`, `CurrentTermsVersion`) bound by `AddLegalAcceptance(configuration)` (`MMCA.Common.Infrastructure`). `AuthenticationValidators` takes it as a trailing optional constructor argument (resolved by DI; existing calls compile unchanged, recompile needed), so `AuthenticationServiceBase` and the app's subclass gain no constructor dependency; while a version is configured, `RegisterAsync` refuses a request without `AcceptedTerms` with the validation error `Auth.TermsNotAccepted`, and the protected `CurrentTermsVersion` property gives `CreateUser` the version to stamp on the new user.
  - `ILegalAcceptingUser` (`MMCA.Common.Domain.Auth`): `AcceptedTermsVersion`, `TermsAcceptedOn` and `AcceptTerms(version, acceptedOn)` for the app's `User` aggregate.
  - `LegalAcceptanceDTO`, `AcceptLegalTermsRequest`, `LegalAcceptanceRoutes` and `LegalAcceptanceErrorCodes` (`MMCA.Common.Shared.Legal`); `ILegalAcceptanceService` (app-implemented), `LegalAcceptancePolicy` and `LegalAcceptanceErrors` (`MMCA.Common.Application.Auth.Legal`).
  - `LegalAcceptanceControllerBase` (`MMCA.Common.API.Controllers.Legal`): `[Authorize]` `GET` and `POST` `me/legal-acceptance`, served at `Users/me/legal-acceptance` by a subclass routed at `Users`. With no version configured, `GET` answers `IsCurrent = true` without calling the service. `POST` accepts only the configured current version (`Legal.VersionNotCurrent` otherwise), and both answers are re-derived against that version.
  - `TermsAcceptanceGate` (`MMCA.Common.UI.Components.Legal`) and `ILegalAcceptanceUIService` (registered by `AddUIShared`). A host adds the gate through an `IUIModule`'s `LayoutComponentTypes`; for a signed-in user whose accepted version is not current it opens a dialog that cannot be dismissed (Accept, or Sign out), headed "We've updated our terms" after an earlier acceptance and "Please review our terms" otherwise. It reads once per signed-in user and renders nothing on any read failure (404, outage, no configured version).

## [1.222.0] - 2026-10-02

### Fixed

- Revoking a device session that is already revoked answers 404 (`Auth.SessionAlreadyRevoked`) and writes nothing, so the Sessions page shows "That device was already signed out." instead of claiming the click signed it out. It used to answer 204. Sign-out, sign-out everywhere and the session-cap eviction do not use this path and are unchanged.
- `NotificationHubService` keeps reconnecting for as long as it lives: the automatic reconnect schedule never gives up (0, 2, 5, 10 seconds, then every 30 seconds), and a connection that still closes with an error restarts with backoff capped at 30 seconds until it connects, re-joining its channels. A long network drop used to leave live notifications dead until a page reload. `StopAsync` and disposal end every start and restart loop, and once they return none of them connects again until the next `StartAsync`. A negotiate refused with 401 or 403 (an expired session) ends both the automatic reconnect and the restart loop instead of retrying every 30 seconds.
- `DataGridListPageBase` keeps `IsLoading` set until the latest load finishes or the user cancels it. A superseded load whose request ended late cleared it under the newer load, so the Cancel button disappeared and the empty state showed while rows were still loading.
- `DataGridListPageBase.IsLoading` is true while the renderer is not interactive, so a list page's SSR prerender shows the loading state instead of its "No ... found" empty state. The grid fetches from `OnAfterRenderAsync`, which the prerender never reaches, so the prerendered HTML showed the empty state for one to two seconds until the interactive render loaded the rows. Once interactive the flag follows the latest load exactly as before.
- The UI services' retry policy no longer re-sends a POST or PATCH that answered 5xx, 408 or 429 unless the request carries an `Idempotency-Key` (the framework's creates and push sends always do). A retried non-idempotent POST could run twice and could replace the server's real failure with a 429 from a per-resource throttle. GET, HEAD, PUT and DELETE keep their retries.
- An explicit-key insert (`RequestExplicitKeyInsert`) saves its per-table rounds in foreign-key order, principal tables first, using the EF model's foreign keys (self-references ignored, cycles broken deterministically). The rounds followed the change tracker's order, so a dependent table added first violated its foreign key (seen as `FK_CategoryItem_Category_CategoryId` on a Sessionize import into a fresh event).
- `AddChildEntityHandlerBase` answers a save that loses a unique-index race to a concurrent identical add with the aggregate's own duplicate error (the one a sequential second add gets) instead of the generic data-conflict 409. The add is re-run once, unsaved, on an untracked re-read of the stored aggregate, so only a child that the concurrent request actually saved yields the duplicate error; any other unique violation (a key collision, another index) keeps the generic conflict. The framework's unit of work classifies the failure through the registered `IUniqueConstraintViolationDetector`.
- Links, breadcrumbs included, use the active palette's primary colour, so dark mode renders them in #42A5F5 (6.20:1 on the dark background #1A2027) instead of #1565C0 (2.86:1, under the WCAG AA 4.5:1 floor). Light mode is unchanged.
- The fallback authorization policy no longer challenges a request that matched no endpoint and names no web-root file, so a signed-out visitor opening an unknown URL on a Blazor host gets the host's not-found page instead of a redirect to sign-in. Requests that match an endpoint, and unmatched requests for a static file, are authorized exactly as before.

- `E2ETestBase.SignOutAsync` (`MMCA.Common.Testing.E2E`) also treats Chromium's "net::ERR_ABORTED; maybe frame was detached?" as a superseded sign-out navigation and waits once more for `/login`, as it already did for Firefox (`NS_BINDING_ABORTED`) and WebKit ("Navigation canceled by policy check"). After a password change revokes the session, the app's own redirect onto `/login` can overtake the sign-out; the chromium leg of the Store deploy gate failed `ChangePassword_WithValidCurrentPassword_ShouldSucceed` 3/3 on it. A sign-out that never reaches `/login` still fails.
- The `wasm-payload-budget` composite action sorts its largest-files listing into a file before taking the top ten. Piping `sort` into `head` under `set -o pipefail` let `head`'s early exit SIGPIPE the sort ("sort: write error", exit 141), failing the step after a successful publish and before the budget verdict.

## [1.221.0] - 2026-10-02

### Fixed

- The push notification history (`/notifications`) and compose (`/notifications/send`) pages render the shell's Access Denied page for a signed-in account without the `notifications:manage` permission claim, the same gate their navigation entry uses. They used to require sign-in only, so any account could open them by URL and see an empty history plus the API's refusal (the API itself was never open). Nothing renders until the authentication state resolves, so neither page flashes for an authorized account.
- `UserAdminList` hides the Delete button on the operator's own row, as it already hid the lock and role actions: deleting yourself from the administration grid removes the capability to undo it. Self-service deletion stays on the profile page.
- The admin navigation group holding "Push Notifications" is labelled through the resource key `Nav.Group.Notifications` (English "Notifications", Spanish "Notificaciones"). The group used the literal key `Notifications`, which no resource declared, so the menu showed the raw English text in every culture.

## [1.220.0] - 2026-10-02

### Added

- `CrossServiceHostIsolation.IsolateCrossServiceHost<TEntryPoint>()` (`MMCA.Common.Testing.Fixtures`): call it from `ConfigureTestServices` of each host factory a `CrossServiceFixtureBase` subclass boots. It narrows the host's `IEntityConfigurationAssemblyProvider` to the assemblies in the host's own `.deps.json` (plus any it registered through `EntityConfigurationOptions.AdditionalAssemblies`), so each in-process host sees only its own modules and data sources, as in a one-service-per-process deployment.

### Fixed

- Internal commands scheduled inside an `ITransactional` command now wake the internal-command processor once, right after the transaction commits, instead of waiting for the next poll (`InternalCommands:PollingIntervalSeconds`, 60s or more in deployed environments). A rollback, an ambiguous commit or an execution-strategy retry sends no wake. Scheduling outside a transaction is unchanged.
- Cross-service test tier: with several hosts in one process, each host's outbox and internal-command processors drained every host's database, so a row could be dead-lettered as `handler_missing` by a host that does not own its handler. Fixed for any host factory that calls `IsolateCrossServiceHost<TEntryPoint>()` (see Added).
- Freshness-gate action (`.github/actions/freshness-gate`): with `required-jobs` set, the runs are listed without the server-side `status=completed` filter (whose listing served a stale page) and filtered to completed runs client-side, paging until `max-runs` completed runs are found. The first listed run's id and `created_at` go to the step summary and the log, so a stale listing is visible. The pass/fail decision on a correct listing is unchanged.

## [1.219.0] - 2026-10-02

### Added

- `ErrorType.TooManyRequests` and `Error.TooManyRequests(...)` (`MMCA.Common.Shared.Abstractions`): a temporary refusal for too many attempts. It answers HTTP 429 (`ErrorHttpMapping`), maps to gRPC `ResourceExhausted` in both directions, ranks between `Forbidden` and `Conflict` in `ErrorTypeSeverity`, and a 429 Problem Details response reads back as `TooManyRequests` in `ProblemDetailsResultReader`.
- `OptionalEmailAttribute` (`MMCA.Common.UI.Validation`): an optional email field for EditForm models. Null, empty and whitespace pass; any other value must have exactly one `@` that is neither the first nor the last character, the same rule the server's `EmailRules` applies.
- `ViewerTimeZone` (`MMCA.Common.UI.Services.Culture`, registered scoped by `AddUIShared` and by `BunitComponentTestBase`) plus `wwwroot/time-zone.js`: reads the browser's IANA time zone once per scope and converts UTC instants (`DateTimeKind.Utc` or `Unspecified`) to it with `TimeZoneInfo`. Until the zone is known, and when it cannot be read (prerender, no JS, unknown id), it uses UTC.
- `RegisterIntegrationEventConsumer<TEvent>` and `RegisterUpcastedIntegrationEventConsumer<TEvent>` take an optional `Action<IEndpointRegistrationConfigurator>? configureEndpoint`, applied through MassTransit's `Endpoint(...)` to the consumer and to its fault consumer, so a host can give one consumer its own queue without renaming any other. An explicit name bypasses the endpoint name formatter, so it must carry the application prefix itself (SEC-Common-53); the fault consumer gets the same settings with `-fault` appended to an explicit name. Existing calls compile unchanged (recompile needed: the method signatures changed).

### Changed

- Presenting the refresh token of a session that was signed out (one device, sign out everywhere, password change or reset) or evicted by the per-user session cap now fails that request only, with the usual invalid-refresh-token 401, and no longer revokes the account's other live sessions. A token that was already rotated, or a session already flagged as reuse, still revokes every live session (BR-206).
- The login lockout and the change-password lockout (`LoginProtectionService.CheckLockoutAsync`) answer HTTP 429 Too Many Requests instead of 401. The error code `Auth.TooManyAttempts` is unchanged; the error type is now `TooManyRequests`.
- A service that registers no `ISoftDeletedUserValidator` (one that does not host Identity) now reads the soft-deleted user marker and answers 401 when it is set; a cache miss or a cache failure still passes the request through. `SoftDeletedUserCache.MarkerDuration` is 15 minutes (was 30 seconds) so the marker outlives an access token issued before the delete; the Identity host still caches a "not deleted" lookup for 30 seconds.
- The notification inbox, the organizer notification history and the signed-in devices page show times in the viewer's browser time zone, not UTC or the server's zone.
- The Login, Register, Forgot Password and Reset Password models read their validation messages from the shared resources inside each attribute (`ErrorMessageResourceType`), so a field that is touched and left empty shows the localized message instead of the raw `Auth.Field.*` key. `PasswordComplexityAttribute` builds its message with `FormatErrorMessage`, so it honours a resource-backed message too.

### Fixed

- Cookie session refresh: the server-to-server `auth/refresh` call from the UI host carries the browser's `User-Agent` and an `X-Forwarded-For` with the browser's IP, so the rotated session row records the real device and address instead of an empty user agent and the UI host's own address.
- CSV export (`EntityControllerBase.ExportAsync`): an export larger than about 1 KB no longer fails on a host that forbids synchronous I/O (the Kestrel default). Each page is rendered into memory and written to the response with awaited writes only.
- Mobile card view (`DataGridListPageBase.LoadMobileDataAsync`): when loading a later page fails, the cards already loaded, `MobileTotalItems` and `MobileCurrentPage` are kept and `LoadFailed` is set, so the inline error and Retry show below the loaded cards and Retry asks for the same page again. A failure on page 1 still empties the list.
- Data grid (`DataGridListPageBase.LoadServerDataAsync`): overlapping loads end on the newest load's rows and total. A load superseded by a newer one returns the newest load's result instead of an empty page, so a cancelled load that completes last (MudDataGrid applies whichever `ServerData` call finishes last) no longer blanks the grid.

## [1.218.1] - 2026-10-01

### Fixed

- `MMCA.Common.Testing.E2E`: `E2ETestBase.SignOutAsync` also tolerates WebKit's "Navigation canceled by policy check" when the app's redirect to `/login` supersedes the sign-out navigation, as it already did for Firefox's `NS_BINDING_ABORTED`. Since 1.218.0 routes sign-out through the same-origin API proxy, WebKit surfaces the superseded navigation and the shared ProfileManagement sign-out step failed 3/3 on WebKit while chromium and firefox passed. Test-helper only; no runtime change.

## [1.218.0] - 2026-10-01

### Breaking

- **Breaking:** constructor changes on `AuthenticationServiceBase<TUser>` and six infrastructure services, a renamed unit-of-work member, a conditional `IRawSqlQueryExecutor` registration, a SQLite index-filter change, a fail-closed CSV export, `RefreshSession` setters, the bundled Bootstrap CSS removed, two `[EditorRequired]` parameters and two new `ICookieSessionRefresher` members. Map and fix: UPGRADING.md, [1.218.0].
  - `AuthenticationServiceBase<TUser>` takes `(IUnitOfWork, IPasswordHasher, ILoginProtectionService, AuthenticationValidators, IAuthSessionIssuer, ITwoFactorAuthenticator? = null, IOptions<EmailConfirmationSettings>? = null)`. `ITokenService`, `TimeProvider`, `IRefreshSessionStore` and `IOptions<RefreshSessionSettings>` moved to the new `IAuthSessionIssuer` / `AuthSessionIssuer` (`MMCA.Common.Application.Auth.Sessions`, registered scoped by `AddInfrastructure`), which owns refresh-session issue, BR-205 rotation, BR-206 reuse detection, the per-user cap, sign-out, session listing and revoke-by-id. The protected members `TimeProvider`, `RefreshSessions`, `AccessTokenLifetime`, `RefreshTokenLifetime` and `MaxActiveSessionsPerUser` are removed; `TokenService`, `UnitOfWork` and `Repository` stay.
  - `IUnitOfWork.RequestIdentityInsert()` is renamed `RequestExplicitKeyInsert()` (also on `IDbContextFactory` and `DbContextFactory`). No alias.
  - `IRawSqlQueryExecutor` is registered only when the host's default data source is on a relational engine. A Cosmos-default host that injects it fails at container validation instead of throwing `NotSupportedException` on the first statement.
  - SQLite filtered-index predicates quote identifiers with double quotes, matching the SQLite soft-delete filter: the outbox (`ProcessedOn`, `OrderingKey`), internal-command (`ProcessedOn`, `DeadLetteredOn`) and push-notification (`DedupKey`) index filters change from `[Column]` to `"Column"`. A SQLite consumer with migrations sees a model diff.
  - `OutboxProcessor`, `InternalCommandProcessor`, `OutboxCleanupService`, `InternalCommandCleanupService`, `OutboxAdministration` and `InternalCommandAdministration` take the new `FrameworkTableTargets` (registered singleton) in place of `IEntityDataSourceRegistry` + `IDataSourceResolver` + `IOptions<TenancySettings>?`.
  - `EntityControllerBase.ExportAsync` is fail-closed: when `GetReadSpecificationAsync` resolves to null and the controller does not override `AllowUnscopedExport`, the export answers 403 `Export.RowScopeRequired` (`ExportRowScopeRequiredErrorCode`) without querying.
  - `RefreshSession.IpAddress` and `UserAgent` move from `init` to `private set` (both carry `[Pii]`; `RefreshSession` implements `IAnonymizable`).
  - `MMCA.Common.UI` no longer ships `wwwroot/lib/bootstrap`; the CSS-only hamburger class `.navbar-toggler` is renamed `.nav-toggler`.
  - `PageHeader.Title` and `MobileCardList.Items` are `[EditorRequired]` (RZ2012 is an error under `TreatWarningsAsErrors`).
  - `ICookieSessionRefresher` gains `RefreshAsync(HttpContext, CancellationToken)`, a forced refresh that ignores the current access token's expiry, and `ValidateOrRefreshAsync(HttpContext, CancellationToken)`, the validate-or-refresh step; both return a `SessionRefreshOutcome` whose `SessionRefreshStatus` separates `Refreshed`, `Rejected` (no refresh cookie, or the identity endpoint answered 400/401/403) and `Unavailable` (5xx, 429, timeout, network; carries the upstream `Retry-After`). `GetOrRefreshAsync` is unchanged.

### Added

- Opt-in same-origin API proxy for Blazor Web hosts (`MMCA.Common.UI.Web.SameOriginProxy`): `AddCommonSameOriginApiProxy(configuration)` plus `MapCommonSameOriginApiProxy()` serve `/api/**` on the UI host's own origin and forward to the gateway through YARP's `IHttpForwarder`, attaching the bearer from the HttpOnly session cookie server-side, so the browser never holds a usable token. The proxy serves only same-origin browser traffic: a request whose `Origin` is not the host's own origin (scheme, host and port as the app sees them after `UseCommonUiForwardedHeaders`), or whose `Sec-Fetch-Site` is not `same-origin` (`none` allowed on GET/HEAD), is refused 403 before forwarding, a WebSocket upgrade must carry the host's own `Origin`, and `OPTIONS` is answered locally (204, no CORS grant) and never forwarded. Unsafe methods also need `X-CSRF: 1` (403 otherwise); a safe method answered 401 gets one forced refresh and replay; a refresh refused by the identity endpoint clears the cookies and answers 401, while one that could not be decided (5xx, 429, timeout) keeps them and answers 503 with `Retry-After`; login, register and OAuth exchange responses reach the browser with an unsigned claims-only access token (`SessionClaimsToken`) and an empty refresh token; refresh is answered locally and revoke clears the cookies. Opted-in hosts get `SameSite=Strict`, claims-only session cookies (`SessionCookieSettings`) and protected one-minute handoffs for the Blazor Server circuit. `/client-config` adds `api.sameOriginApiEndpoint` (`ApiSettings.SameOriginApiEndpoint`), and the WebAssembly `APIClient`, the notification hub and `ApiFileDownloadButton` target the proxy. Settings section `SameOriginApiProxy` (`PathPrefix` `/api`, `GatewayAddress` defaulting to `Api:ApiEndpoint`, `SessionCookieSameSite` `Strict`, `AdditionalTokenIssuingPaths`, `RefreshPath`, `RevokePath`). Hosts that do not opt in are unchanged.
- `ISessionCookieStore` (`Write`, `Clear`) and `SessionClaimsToken.Create` in `MMCA.Common.API.SessionCookies`.
- `.github/actions/wasm-payload-budget`: composite action that publishes a Blazor WebAssembly head, sums the `*.br` files under `wwwroot/_framework`, writes a step-summary table (total, budget, headroom, ten largest files) and fails over `budget-kb`. Fails closed on a failed publish, a missing `_framework` folder or no `.br` files. No consumer wiring here.
- `IAuthSessionIssuer` / `AuthSessionIssuer` and `FrameworkTableTargets` (see Breaking); `PhysicalDataSource.IsMigrationTarget`, the one migration-target rule shared by `DbContextFactory` and the API startup initializer.
- `PasswordComplexity` (`MMCA.Common.Shared.Auth`): the one Unicode-aware strong-password definition (`\p{Lu}`, `\p{Ll}`, `\p{Nd}`, `[^\p{L}\p{Nd}]`, 8 to 128 characters) that `StrongPasswordRules` and `PasswordComplexityAttribute` both evaluate.
- `LocalizedDataAnnotationsValidator` (`MMCA.Common.UI.Validation`): drop-in for the stock `DataAnnotationsValidator` that resolves model attributes declaring resource keys; the Register, Login, ForgotPassword and ResetPassword forms use it (`Auth.Field.*` keys, Spanish translations added, English wording unchanged).
- `RefreshSession.Anonymize()`: clears `IpAddress` and `UserAgent`, keeps the hashes and the revocation chain; idempotent.
- `EntityControllerBase.AllowUnscopedExport` (virtual, read per request) and `ExportRowScopeRequiredErrorCode`.
- `PRIVACY.md`: what the framework provides and what the consumer owns for personal data; linked from README.md and SECURITY.md.
- `BrandColors`: every hex in `MMCATheme` (light and dark) is a named constant.
- Sample deployment: `samples/deployment/main.bicep` provisions an SLO workbook (`Microsoft.Insights/workbooks`) on the alerts' Log Analytics workspace, one tile per `sloAlertSpecs` entry running that spec's own KQL; OPERATIONS.md points operators at it.
- Weekly load tier: out-of-slnx `Tests/Performance/MMCA.Common.LoadTests` (outbox drain of 10,000 events at >= 500 msg/s, paged queries at 100,000 rows, 50 concurrent paged reads at p95 <= 750 ms) run by `load-tests.yml` on Sunday 04:17 UTC and on `workflow_dispatch`.
- Testing.Architecture: `ObservabilityConventionTestsBase.RequireWorkbook` (default false) with `MonitoringWorkbookOrDashboard_IsProvisioned_WhenRequired`; `ConstructorDependencyCountTestsBase` gains virtual `ScannedServices`, `ScannedControllers`, `ScannedHandlers` and `MeasuredConstructors`. Defaults leave consumer subclasses unchanged.
- Gates in this repository: `FrameworkConstructorDependencyTests` (services ceiling 7 over Application and Infrastructure, positional records excluded), `EntityConventionTests` / `ImmutabilityTests` / `TenantEntityConventionTests` over the framework assemblies, `PiiConventionTests`, `PasswordRuleParityTests`, `EditorRequiredParameterConventionTests`, the workbook requirement on `SampleDeploymentObservabilityTests`, and `DataSourceBranchingFitnessTests`, which fails on a concrete `DataSource` value or engine context type named outside an allow-list of 24 files (ADR-130).

### Changed

- Engine-specific behavior reads the per-engine `IDataSourceEngine` (internal, `DataSourceEngines.For`) instead of branching on the `DataSource` enum or sniffing the EF provider name: resolver, physical sources, include support, tenant sweep targets, context creation, model building, soft-delete filter, conventions, audit row-version stamp, read repository, transactions, migration targets and the startup initializer (ADR-130). The SQL Server identity-insert path is that engine's `IExplicitKeyInsertDialect`.
- Constructor width: `OutboxProcessor` 8 to 6, `InternalCommandProcessor` 8 to 6, `InternalCommandScheduler` 9 to 7 (origin snapshot moved to an internal `InternalCommandOriginCapture`), `OutboxCleanupService` 8 to 6, `InternalCommandAdministration` 8 to 6, `OutboxAdministration` 7 to 5, `InternalCommandCleanupService` 7 to 5, `AuditTrailCleanupJob` 7 to 6, `AuthenticationServiceBase` 10 to 7.
- **Behavior change:** the server and the client form now apply the same password rule. An accented or CJK letter counts as a letter, never as the special character, so a new password whose only special character was a non-ASCII letter is now rejected by both; a non-ASCII uppercase, lowercase or digit now satisfies its class. Existing password hashes are unaffected.
- The per-device sign-out and "Sign out everywhere" on the Sessions page ask for confirmation first; declining revokes nothing.
- NavMenu: the brand row is a plain flex row styled by `NavMenu.razor.css` instead of Bootstrap's `navbar` classes; the CSS-only hamburger shows a focus-visible ring. `app.css` drops the Bootstrap template rules and reads the sidebar background, focus ring, input states and heading colour from the MudBlazor palette variables; the undefined `--mmca-accent` fallback is replaced by `--mmca-primary-light`. The UI.Web Error page uses `MudText`.
- User use-case log messages live on the handler bases that emit them; `UserUseCaseLog` is deleted. Method names, levels and templates are unchanged, so every EventId and EventName is unchanged.
- `build/LocalSource/MMCA.Common.LocalSource.targets` also swaps the `MMCA.Common` metapackage: the `MMCA.Common.*.csproj` glob missed the bare name, so the swap list now has 22 entries.
- CS1591 (missing XML doc) is suppressed per project instead of repo-wide (FR-7 ratchet): each project that still emits it carries its own commented `NoWarn`, so a fully documented project cannot regress.
- Web vitals E2E ceilings tighten to the good band (LCP 2500, FCP 1800, TTFB 800, CLS 0.1, INP 200), and an INP sample within 200 ms is required on `/login`, `/components` and `/grid`.
- SECURITY.md names `AddCommonKeyVaultConfiguration()` and its `KeyVault:Uri` gate in the consumer duties.

### Fixed

- Fixed: `ApiFileDownloadButton` links through the same-origin proxy on the WebAssembly client of an opted-in host. A plain anchor carries cookies but never an `Authorization` header, so the gateway link could not authenticate there; hosts that did not opt in render the same gateway URL as before.
- Fixed: `PasswordComplexityAttribute` no longer throws `NullReferenceException` from the context-free `IsValid(object)` overload.
- Fixed: SQLite `QuoteColumn` quotes identifiers with double quotes, matching its soft-delete filter (see Breaking for the model diff).

### Removed

- `MMCA.Common.UI/wwwroot/lib/bootstrap` (see Breaking).
- `AuthenticationServiceBase` protected members `TimeProvider`, `RefreshSessions`, `AccessTokenLifetime`, `RefreshTokenLifetime`, `MaxActiveSessionsPerUser` (see Breaking).
- `IUnitOfWork.RequestIdentityInsert()` / `IDbContextFactory.RequestIdentityInsert()` (renamed, see Breaking).
- The internal `ApplicationDbContext.SupportsOutbox` (outbox support is the engine's relational capability) and the internal `UserUseCaseLog`. No public API impact.

## [1.217.0] - 2026-10-01

### Breaking

- **Breaking:** `AddCommonOpenApi()` no longer registers an OpenAPI document; the host registers it with its own `services.AddOpenApi()`. Map and fix: UPGRADING.md, [1.217.0].
  - `AddCommonOpenApi()` only configures the documents the host registers: the strongly-typed-identifier schema and parameter transformers (ADR-115, inert without wrappers) and the `ApiParameterDescriptorBackfillProvider` guard. It used to register documents itself through the API-versioning builder (`AddApiVersioning().AddOpenApi()`), and a document registered inside the framework assembly lost the host's XML summaries: the OpenAPI XML-comment source generator attaches them by intercepting the `AddOpenApi` call sites of the host project. That registration also rewrote `info.title` (to `<entry assembly> | v1`) and `info.version` (`1.0.0` to `1.0`), added `enum: ["1.0"]` to every `api-version` header parameter, marked operations of deprecated API versions `deprecated`, and emitted one extra document per discovered API version. With no wrappers, the document is now exactly the one plain `AddOpenApi()` produces.
  - `MapCommonOpenApi()` maps `MapOpenApi().AllowAnonymous()` (no `WithDocumentPerVersion()`, which needs the removed versioned registration) and, outside Production, throws `InvalidOperationException` when no `v1` document is registered, so a host calling only the framework pair fails at startup and at build-time document generation instead of serving nothing. Still mapped outside Production only and anonymous.

### Changed

- `MMCA.Common.API` no longer depends on `Asp.Versioning.OpenApi`: nothing registers versioned OpenAPI documents any more. A consumer that pins it in its own `Directory.Packages.props` can drop the pin.

## [1.216.0] - 2026-09-30

### Breaking

- **Breaking:** required constructor arguments on four DI-resolved types, one security-relevant default, the contract-snapshot format and an analyzer severity. Map and fix: UPGRADING.md, [1.216.0].
  - `TokenService` takes a required `ILogger<TokenService>` (before `jwksSettings`); `PasswordResetTokenService`, `EmailConfirmationTokenService` and `EfInboxStore` take a required `TimeProvider` (last). All four are DI-resolved; only code constructing them by hand changes. The internal `CookieSessionRefresher` takes a `TimeProvider` too (no consumer impact).
  - **Security-relevant default:** `MapCommonOpenApi()` maps the OpenAPI document `AllowAnonymous()` outside Production, as every first-party host already did by hand. A host relying on the fallback authorization policy to keep `/openapi/*` behind a token in Development, Staging or any other non-Production environment now serves it anonymously; Production still maps nothing.
  - The frozen integration-event contract (`IntegrationEventContractTestsBase`) keys an event on its `[EventName]` value when it declares one, and marks a nullable reference annotation (`String?`, `IReadOnlyList<String?>`). Every committed `ExpectedContract` with an `[EventName]` event or a nullable reference member fails until regenerated (`MMCA_CONTRACT_SNAPSHOT_OUT`).
  - Contributors to this repository only: RS0026/RS0027 (multiple public overloads with optional parameters) are errors; the 19 overload members already released carry a targeted `SuppressMessage`.

### Added

- `.github/actions/freshness-gate`: one composite action for the deploy freshness gates ADC and Store each carry four copies of (newest successful run of a workflow, or newest completed run in which named jobs succeeded, in one run or per job; window in days; break-glass with a mandatory justification).
- `.github/actions/nuget-vulnerability-audit` gains optional `framework` (`--framework`) and `no-restore` (`--no-restore`) inputs, so a TFM-scoped MAUI audit can call the shared action; the defaults leave every current caller unchanged.
- `build/LocalSource/MMCA.Common.LocalSource.targets`: the local source-mode package-to-project swap, derived from `Source/**/MMCA.Common.*.csproj` instead of a list each consumer keeps. A consumer imports it with one line (CONTRIBUTING.md, "The swap itself ships from this repo"); it also swaps `MMCA.Common.Testing.Aspire`, which both consumer lists missed.
- `LayoutSettings.HideNotificationPagesWhenUnregistered` (`Layout:HideNotificationPagesWhenUnregistered`, default `false`): a host that never calls `AddNotificationUI()` can answer `/notifications`, `/notifications/inbox` and `/notifications/send` with the not-found page.
- `IntegrationEventContractTestsBase.SnapshotOutputVariable` (`MMCA_CONTRACT_SNAPSHOT_OUT`): set it to a file path and the contract fact writes the live contract there as ready-to-paste literals.
- `OwnershipHelper.RequireResolvableOwner` / `ValidateOwnershipAsync`: the fail-closed "bypass role or resolvable owner claim" gate and the "caller owns this record" check.
- `GrpcWireFormat`: UTC `DateTime` and invariant `decimal` wire strings, with throwing and `Try`/`OrNull` parse variants.
- `InitializeDatabaseUnlessDesignTimeAsync` and `AddCommonHybridCacheWhenRedisConfigured` for the host `Program.cs` boilerplate.
- `PagedReadAll` (moved unchanged from ADC's Conference UI into `MMCA.Common.UI`) and `IdempotentReadRetry.GetAsync` (the `AuthenticatedServiceBase` retry policy, same object, for anonymous read-only lookups).
- `ICacheService.GetFromSharedStoreAsync<T>` (default member: reads through `GetAsync`); `HybridCacheService` overrides it with the local tier disabled for read and write.

### Fixed

- Fixed: the OAuth exchange code, password-reset token, email-confirmation token and the 2FA last-accepted step read through `GetFromSharedStoreAsync`, so a record consumed on one replica can no longer be redeemed from another replica's local cache for 30s.
- Fixed: `ModuleLoader` keeps the loadable types of a `ReflectionTypeLoadException` and logs Error with every loader exception; any other scan failure logs Error, so a module no longer vanishes behind a Warning.
- Fixed: `CosmosDbContext` bypasses certificate validation only for the emulator key AND a loopback endpoint; Gateway mode still follows the key alone.
- Fixed: `StronglyTypedIdTypeConverters.Register` refreshes the cached converter of `Nullable<TId>`, so an optional wrapped identifier bound from a query string no longer answers 500 when anything resolved that converter before registration.
- Fixed: `TokenService.GetPrincipalFromExpiredToken` logs an unexpected failure as one Warning instead of swallowing it.
- Fixed: `DbContextFactory` opens the connection before `SET IDENTITY_INSERT` and closes it only if it opened it, so the SET and the insert share a session.
- Fixed: the Spanish singular `Notif.Send.SentTo.One` carries its accent like its base and `.Other` siblings.
- Fixed: removed a stale `*REMOVED*` entry for the one-argument `OAuthControllerBase.AppleLogin`, which never shipped.

### Changed

- CI and release: the release publish job re-audits vulnerabilities before pack, applies the same 2000-test floor as CI and has a 15-minute timeout (trigger, permissions and file name unchanged); go-sqlcmd is pinned to v1.10.0 with a sha256 check and the SQL image to 2022-CU27-ubuntu-22.04; build-and-test and coverage have timeouts; the Redis (15) and PostgreSQL (7) tiers have exact test floors; a new `sqlserver-integration` job (not yet required) covers identity insert, rowversion conflict and the outbox row in the same save; the Claude workflows check out with `persist-credentials: false`.
- Release step: `build/publicapi/Promote-PublicApi.ps1` moves every `PublicAPI.Unshipped.txt` into `PublicAPI.Shipped.txt` in the last commit before the tag.
- Tests: exhaustiveness pins for the `ErrorType` to HTTP and to gRPC maps, and a convention check that fails on a resource value rendering a count inside a fixed plural sentence (`PluralSentenceResourceTests`).

## [1.215.0] - 2026-09-30

### Fixed

- **Behavior change:** at commit, a transactional unit (`ITransactional` command or `IUnitOfWork.ExecuteInTransactionAsync`) saves any internal-command row scheduled after the handler's last save, so it commits with the aggregate change instead of being silently discarded (the root shape of the 2026-09-30 L109 bug). Any other change still unsaved at that point now throws `InvalidOperationException` and rolls the unit back, where it was silently discarded before. See UPGRADING.
- Fixed: `MobileInfiniteScrollList` renders the inline failure message and its Retry button when the FIRST page fails, instead of the empty state; Retry re-fetches page 1. The first-load toast is gone, because the inline `role="alert"` already announces the failure.
- Fixed: `DeepLinkDispatcher.IsAppRelativeRoute` carries `[NotNullWhen(true)]`, so a caller can pass a route it just checked straight to `Publish` without a separate null check.

## [1.214.0] - 2026-09-30

### Changed

- **Dependencies (latest stable sweep).** Aspire 13.6.0 (every `Aspire.*` package and the
  `Aspire.AppHost.Sdk` of the sample AppHost); Microsoft.Maui.Controls and
  Microsoft.AspNetCore.Components.WebView.Maui 10.0.110; Microsoft.Data.SqlClient and
  .Extensions.Azure 7.1.1; Microsoft.Extensions.Caching.StackExchangeRedis 10.0.12; Grpc.AspNetCore
  and .Server.Reflection 2.84.0; Google.Protobuf 3.36.2; Azure.Storage.Blobs 12.30.0;
  Anthropic 12.52.0; Scalar.AspNetCore 2.17.12; AngleSharp 1.8.3; Plugin.LocalNotification 14.1.2;
  MassTransit, .RabbitMQ and .Azure.ServiceBus.Core 8.5.11 (the newest v8; v9 is commercial and stays held by
  `DependencyVersionTests`). A consumer that pins any of these below the new version gets NU1605
  (package downgrade) on the bump; raise those pins in the same commit as the `MMCA.Common.*` pin.
- **Held on purpose.** SixLabors.ImageSharp stays on 3.1.12 (4.x ships under the commercial Six
  Labors Split License) and Microsoft.OpenApi stays on 2.12.2 (Microsoft.AspNetCore.OpenApi 10.0.x
  requires `[2.12.0, 3.0.0)`, so 3.x cannot resolve beside it). Xamarin.AndroidX.Biometric stays on
  1.1.0.30 and Xamarin.Firebase.Messaging on 124.1.2: their newer builds still pull an AndroidX train
  past the upper bounds of MAUI 10.0.110's .Ktx packages (NU1608 on the android TFM).

## [1.213.1] - 2026-09-30

### Fixed

- Fixed: a filter key the server maps to an expression is applied verbatim again, even when the key also names an entity property. The 1.213.0 casing fix (L45) replaced such an entry with the property name, so a mapped computed member (ADC's Speaker `FullName` -> `(FirstName + " " + LastName)`) reached EF as the unmapped property and the query failed to translate. Only a client key the map does not author is normalized to the declared property name.

## [1.213.0] - 2026-09-30

### Fixed

- **Breaking:** `ChangePasswordHandlerBase` takes a required `ILoginProtectionService` (before `timeProvider`), `ITwoFactorService` gains `VerifyCode(secret, code, out long matchedStep)`, and `PasswordResetTokenService` takes a required `IDistributedLock`. Map and fix: UPGRADING.md, [1.213.0].
- Fixed: a wrong second-factor code at sign-in now counts against the account lockout like a wrong password; a missing code still does not (M105).
- Fixed: an accepted time-based code is remembered per account (`ICacheService`, for the life of the verification window) and a replay inside the window is refused (L56).
- Fixed: change-password counts a wrong current password against a per-account lockout keyed `password-change:{userId}`, checks the lockout before verifying, and resets it on success (M108).
- Fixed: `POST /Auth/register` is `[NonIdempotent]`, so its token pair never enters the 24h replay cache (M137).
- Fixed: password-reset redemption runs under an `IDistributedLock` on the token key, so two concurrent redemptions of one token cannot both succeed (L91).
- Fixed: the global and "UserPolicy" rate-limit partitions key on the subject claim first, then the name claim, so two users sharing a full name no longer share a bucket (M122).
- Fixed: `AddCommonRateLimiting(IConfiguration)` registers `RateLimitingSettings` with `ValidateDataAnnotations().ValidateOnStart()`, so an out-of-range value fails at startup (M124).
- Fixed: a blank `X-Correlation-ID` header is treated as absent and a value over 64 characters is cut to 64, the width of the persisted correlation columns (M121).
- Fixed: `/culture/set` with a non-local `redirectUri` redirects to `/` instead of answering 500 (L63).
- Fixed: the named per-route gateway policies (`MMCA.Common.Gateway`) exempt a request the edge limiter (`AddGatewayRateLimiting`) has validated as a trusted internal caller, so Server-circuit sign-ins no longer share the UI replica's per-IP bucket (M177).
- Documented: `FallbackAuthorizationOptions.ExemptPathPrefixes` is path-based and `AnonymousEndpointTestsBase` is the gate that keeps an undecorated controller from landing under a prefix (L62).
- Fixed: `OutboxProcessor` delivers each row on a fresh tenant scope, so a later row of a shared-target batch no longer runs under the first row's tenant (H36).
- Fixed: a malformed internal-command payload dead-letters its row (`payload_invalid`) instead of escaping and stranding the rest of the claimed batch (M114).
- Fixed: outbox `LastError` is truncated to its 4000-character column, so one long exception message cannot fail the whole batch save (M115).
- Fixed: `InternalCommandProcessor` renews and re-checks its lease before each row of a claimed batch, so a row another replica took over is skipped rather than run twice, and `LeaseSeconds` bounds one handler (M116).
- Fixed: a type-unresolvable outbox row is dead-lettered like an exhausted one (`ProcessedOn` null, `RetryCount = MaxRetries`), so outbox administration lists and replays it and cleanup keeps it for the dead-letter window instead of purging it as delivered (M118).
- Fixed: `ScheduledJobRunner` stamps a completed job's outcome under its own 5-second token, so a graceful stop right after the job returns no longer leaves the schedule unadvanced and the job re-run (M119).
- Fixed: `IInternalCommandScheduler.ScheduleAsync` outside a transaction signals the processor for a future-dated command too, so the smart wait re-arms and the command runs on time (L54).
- Fixed: the push-send `DedupKey` is stored and looked up as a SHA-256 of `{SentByUserId}:{key}`, so two senders reusing one client key no longer suppress each other's sends. A retry that spans the upgrade does not match a row stored under the raw key (M106).
- Fixed: `AddTypedServiceClient` configures its standard resilience handler from `HttpResilienceDefaults` instead of the library defaults (L58).
- Fixed: `JwtForwardingClientInterceptor` forwards the access token saved on the authentication ticket when the inbound request has no `Authorization` header (a SignalR hub token sent as `?access_token=`); a present header still wins (H39).
- Documented: `IHasOrderingKey` notes that a key with `BatchSize` or more pending rows fills the fetch window (L55); `SendPushNotificationHandler` notes that its live legs are at-least-once under an execution-strategy retry (M107); `DeleteUserHandlerBase` describes its marker and `afterCommit` tail as post-save, not post-commit, under an `ITransactional` command (L48).
- **Breaking (C-3):** `ICacheService` gains `TryGetAsync<T>` (a default interface member, so implementations keep compiling) and `MarkAllNotificationsReadHandler` no longer takes an `IQueryableExecutor`. Map and fix: UPGRADING.md, [1.213.0].
- Fixed: stored permission grants are cached under an upper-cased role key, so a role read with different casing than the stored row still finds its grants (M109).
- Fixed: a cached permission-grant snapshot lives three refresh intervals instead of one, so it no longer expires in the gap before the next rebuild and survives two failed reloads before stored grants fail closed (M111).
- Fixed: a concurrent duplicate `IPermissionGrantStore.GrantAsync` that loses the unique-index race answers success and detaches its failed insert instead of throwing (L52).
- Fixed: `SetStoredPermissionsAsync` invalidates the grant snapshot on every exit, so rows already committed before a mid-sequence failure or exception are visible at once (L59).
- Fixed: on PostgreSQL and SQLite the audit interceptor writes a fresh 16-byte `RowVersion` on every insert and update, so optimistic concurrency and If-Match actually detect a concurrent writer there (M113).
- Fixed: keyset paging on PostgreSQL follows its null placement (`ASC NULLS LAST`, `DESC NULLS FIRST`), so a nullable sort key no longer skips the null rows ascending or repeats them descending (M112).
- Fixed: entity configurations see the engine of the model being built (`EntityTypeConfiguration.EffectiveEngine`), and the notification index filters use it, so a PostgreSQL-only host no longer gets bracketed SQL Server filters (M117).
- Fixed: under `DatabaseInitStrategy` "None" a tenant's own copy of a migration-less Cosmos, PostgreSQL or SQLite source is created at startup, as the shared copy already was (M123).
- Fixed: `DbContextFactory` refuses to hand a shared context created before the tenant resolved to a tenant that overrides that source (L53).
- Fixed: `EFRepository.ExecuteUpdateAsync` with no current user stamps `LastModifiedBy` with the system sentinel instead of leaving the previous editor (L51).
- Fixed: `MemoryCacheService` applies `Cache:DefaultDuration` to an entry written without an expiration, like the distributed and hybrid stores (L57).
- Fixed: `ICacheService.GetOrCreateAsync` reads presence through `TryGetAsync`, so a value-type `T` runs the factory on a miss instead of returning `default(T)` (L47).
- Fixed: mark-all-notifications-read is one set-based `ExecuteUpdateAsync` instead of loading and tracking every unread row (L49).
- Fixed: the inbox and notification-history pages tie-break on the id after `CreatedOn`, so equal timestamps cannot repeat or skip rows across pages (L50).
- Fixed: `EntityControllerBase.MaxPageSize` is clamped to the query pipeline's 1000-row ceiling, and the CSV export treats a short page as the last one only when `TotalItemCount` agrees, so `Application:MaxPageSize` above 1000 no longer truncates an export silently (M120).
- Fixed: a string `IN` filter with no usable value is refused as `Filter.Value.Invalid` instead of returning the whole set (L44).
- Fixed: filter keys resolve their property case-insensitively, like the sort column and the field contract, and a flat key is applied under the declared property name (L45).
- Fixed: `DateTime` filter bounds parse as UTC (an offset is honoured and normalized, a bare value is taken as UTC), so the host's time zone no longer shifts which rows match (L46).
- Fixed: the idempotency replay body is serialized with the MVC `JsonOptions` (the host's converters), and `DataExportControllerBase` uses the same options (L60).
- Fixed: `IdempotencyRecord` gains optional `Location` and `ETag`; a replay re-emits both, and a result with no value (`Accepted()`) stores and replays an empty body instead of JSON `null`. Records cached by an earlier version read both as null (L61).
- Fixed: `OperationCanceledExceptionHandler` answers 499 only when the client aborted the request; any other cancellation (a downstream timeout) falls through to the 500 handler and is logged as an error (L64).
- Fixed: gRPC error trailers percent-encode, as UTF-8, every character outside printable ASCII and `%` in the message, source and target, and `ToErrors` decodes them; plain ASCII values are unchanged on the wire (L65).
- Fixed: `DateRange.Overlaps` is inclusive on both ends, like `Contains`, so ranges sharing a boundary day overlap and a single-day range overlaps itself (L89).
- Fixed: the image normalizer decodes only the first frame (`DecoderOptions.MaxFrames = 1`), so a small animated upload cannot expand into one full pixel buffer per frame (L92).
- Fixed: `SetItems` always snapshots the incoming items, so passing the backing collection itself no longer empties it (L42).
- Fixed: `[Pii]` is inherited and `PiiRedactor` walks property overrides, so a derived type overriding a `[Pii]` property without repeating the marker stays redacted (L43).
- Fixed: the audit-trail interceptor detects `[Pii]` through property overrides the same way, so an overriding property without the marker is recorded as the redaction token, never in clear text (L43 sibling).
- **Breaking (C-5):** `ISessionCookieSync.SyncAsync` / `ClearAsync` return `Task<bool>` (true when the cookie jar was updated); `JsFetchSessionCookieSync` follows. A failed cookie write at login now reports `Auth.TokenStorageUnavailable` (M129). `IExternalLinkService.OpenAsync` returns `Task<bool>` (true when the platform reported the URL opened); `BrowserExternalLinkService`, `NullExternalLinkService` and `MauiExternalLinkService` follow, and `BrowserMapNavigationService.OpenAddressAsync` returns the real outcome. In a browser a blocked popup still reports true, because the link opens with `noopener,noreferrer` (L70).
- Added: `IAuthUIService.RevokeAllSessionsAsync` reports the server-side revoke; the Sessions page shows the error and stays put when it fails (M131).
- Added: `IUiReadCache.Generation` and `Set<T>(url, value, generation)` (default-implemented, source-compatible) (L66).
- Added: `AuthDelegatingHandler.SkipBearer` request option (H37).
- Fixed: MAUI token refresh no longer deadlocks re-entering the token storage through the APIClient pipeline (H37).
- Fixed: the notification hub reconnects after SignalR's automatic reconnect gives up (M125).
- Fixed: push notification send carries an Idempotency-Key, so a retried broadcast is not delivered twice (M126).
- Fixed: OAuth completion with a pending attempt and no returned state is refused (M127).
- Fixed: the Blazor circuit transport no longer holds a UI concurrency permit per open circuit (M128).
- Fixed: Enter/Space on a control inside a ClickableCard no longer activates the card (M130).
- Fixed: the client read cache drops a read that raced a write invalidation (L66).
- Fixed: BoundedCircuitHandler no longer releases a permit when a refused circuit closes (L67).
- Fixed: MauiBackNavigationBridge disposes the JS module it imports (L68).
- Fixed: one caller's cancellation no longer faults a shared JS module import (L69).
- Fixed: only one NotificationBell reads the API per push refresh (L71).
- Fixed: BiometricGate precondition read failures fail open before opt-in and closed after it (L72).
- Fixed: negative money displays as -$5.00, not $-5.00 (L73).
- Fixed: NavMenu hides user and admin sections after an in-circuit sign-out (L74).
- Fixed: infinite-scroll lists keep loading when the sentinel stays in view after an append (L75).
- Fixed: `NotificationBell:PollInterval` of zero or less disables periodic polling instead of faulting the circuit (L76).
- Fixed: out-of-range page, page-size and mobile-page URL values fall back to their defaults (L77).
- Documented: `MauiTextToSpeechService` notes its single dispatcher-bound caller assumption (L78).
- Fixed: MAUI push registration passes are serialized, so one device cannot register two installation ids (L79).
- Fixed: the service-default HTTP retry no longer replays POST or PATCH; typed gRPC clients retry only connection failures (L80).
- **Breaking (C-6, test and configuration surface):** see UPGRADING for the M133 snapshot regeneration, the L81 bUnit authorization change, L84 `Requests` snapshots, the L90 `Ai:Timeout` cap and the M135 consequential-marker default.
- Fixed: the frozen integration-event contract spells out generic arguments (`Nullable<Int32>`, `IReadOnlyList<FulfilledLine>`) and pins members of an intermediate consumer base, so a retyped generic argument or an inherited member now fails the snapshot; the snapshot parser treats a multi-argument generic as one member (M133).
- Fixed: `DataResidencyTestsBase` compares region claims as whole tokens, so `westus` no longer matches "West US 2" and `centralus` no longer matches "South Central US"; new `ContainsRegionClaim` helper (M134).
- Fixed: a tool's `mmca.tool.consequential` marker fails closed: a `JsonElement` true, an unparseable string or any unrecognised shape now reads consequential; only a definite false is harmless (M135).
- Fixed: `PiiRedactionGuardrail` redacts tool results, the string arguments of tool calls and reasoning text, not only message text (M136).
- Fixed: `BunitComponentTestBase` uses the real `DefaultAuthorizationService`, so `<AuthorizeView Roles="...">` denies a principal outside the role (L81).
- Fixed: `SqlServerIntegrationTestFixtureBase` composes its connection strings with `SqlConnectionStringBuilder`, so a `*_TEST_SQL_BASE` without a trailing semicolon works (L82).
- Documented: `ClickAndVerifyAsync` notes that an effect slower than `timeout / 3` is re-clicked (L83).
- Fixed: `CapturingHttpMessageHandler` and `ReplayChatClient` record under a lock, so concurrent requests are all captured and counted (L84).
- Fixed: the proto contract parser no longer drops every declaration after a single-line block comment (L85).
- Fixed: the stateful-singleton scan judges paths relative to `Source`, catches a registration wrapped across lines, and fails when it scanned no UI file (L86).
- Fixed: the domain-throw rule no longer flags the compiler's `SwitchExpressionException` default-arm throw (L87).
- Fixed: the ambient-clock rule flags `DateTime.Today` (L88).
- Fixed: the profile E2E base waits for each save's snackbar and re-navigates through `GotoProtectedAsync`, so "persisted after reload" is actually read back from a fresh page; new `NameSavedMessage`/`AddressSavedMessage`/`EmailSavedMessage` overrides (M132).
- Fixed: `Ai:Timeout` above one hour (`AiSettings.MaxTimeout`) fails startup validation instead of throwing on every call; a bare number binds as days (L90).

## [1.212.0] - 2026-09-29

### Added

- **`Telemetry:DisableAspNetCoreMetrics` cost knob (`MMCA.Common.Aspire`, rubric section 31).** Set to
  `true`, it skips `AddAspNetCoreInstrumentation()` and drops every instrument on a meter named
  under `Microsoft.AspNetCore.` (`http.server.*`, `kestrel.*`, `aspnetcore.*`, `signalr.server.*`)
  through a View, so the toggle also holds against the copies the Azure Monitor distro subscribes
  itself. That family was 73% of both production workspaces' ingestion over 2026-09-22..28 and no
  alert reads it (request latency and failures alert off AppRequests traces). Unset keeps the
  instrumentation, so a host that does not opt in sees no change.
- **Live Metrics off switch, pinned by test.** Live Metrics is on by default in the Azure Monitor
  distro and keeps an otherwise idle replica above the Container Apps idle-billing line. The switch
  is the distro's own `AzureMonitor` section (`AzureMonitor__EnableLiveMetrics=false` as an
  environment variable), which `ConfigureOpenTelemetry()` passes through untouched;
  `LiveMetricsConfigurationTests` fails if a distro upgrade stops honoring it.
- **`MmcaGatewayHardeningTestsBase.ActiveHealthChecksExpected` (`MMCA.Common.Testing`).** Virtual,
  default `true` (no change for existing subclasses). A host whose clusters each front one
  platform-balanced address overrides it to `false`: ejecting the only destination can only turn a
  slow request into a 503, and every probe bills an idle downstream replica at the Container Apps
  active rate. When `false`, `EveryCluster_CarriesAnActiveHealthCheckProbingAlive` asserts that no
  cluster carries an enabled active check, so a leftover block still fails the build.

### Changed

- **Dependencies (minor and patch group, #449).** Microsoft.FeatureManagement and .AspNetCore 4.8.0;
  Scalar.AspNetCore 2.17.10; MessagePack 3.1.10; StackExchange.Redis 3.3.1; Anthropic 12.51.0;
  Microsoft.Extensions.AI.OpenAI 10.10.1; Azure.Messaging.ServiceBus 7.21.0; MudBlazor 9.11.0;
  Microsoft.Playwright 1.63.0; Moq 4.21.0; coverlet.collector 10.1.0; Meziantou.Analyzer 3.0.290;
  SonarAnalyzer.CSharp 10.35.0.4138. A consumer that pins MudBlazor, Moq, Microsoft.Playwright or
  Azure.Messaging.ServiceBus below these versions gets NU1605 (package downgrade) on the bump; raise
  those pins in the same commit as the `MMCA.Common.*` pin. Two knock-on effects for consumer tests:
  Moq 4.21 annotates `IInvocation.Arguments` and the `It.Is<It.IsAnyType>` lambda parameter as
  nullable (casts need `!` under `TreatWarningsAsErrors`), and MudBlazor 9.11 reorders rendered
  attributes and renumbers event handlers, so bUnit markup snapshots need a refresh.

## [1.211.0] - 2026-09-25

### Added

- **Shared `/confirm-email` page (`MMCA.Common.UI`, ADR-116).** `Pages/Auth/ConfirmEmail` reads the
  address and single-use token from the URL fragment (then `?email=` / `?token=`), redeems a
  complete link exactly once on arrival, and otherwise lands on manual entry with a resend whose
  notice reads the same whether or not the address holds an account. Its client is a new sibling
  interface, `IEmailConfirmationUIService` (`ConfirmEmailAsync`, `ResendEmailConfirmationAsync`),
  implemented by `EmailConfirmationUIService` with no retry (a retried POST could only spend the
  token twice) and registered by `AddUIShared` beside `IAuthUIService`. Strings live in
  `SharedResource` (English and Spanish); the stable hooks are the `confirm-email-*` `data-testid`s.
  Consumers delete their own page, code-behind and client service when they adopt it, so the route
  exists once.
- **`MapClientConfigEndpoint(Action<ClientConfigBuilder>? extras = null)` (`MMCA.Common.UI.Web`)**
  serves the WebAssembly client's `/client-config` document: anonymous, excluded from the OpenAPI
  description, and fail-closed (a request fails with an exception naming `Api:WasmApiEndpoint`
  instead of serving the service-discovery name). `ClientConfigBuilder.Add(name, value)` adds a
  host's own sections (sign-in provider flags, public contact details).
- **`MmcaClientConfigBootstrap.LoadAsync` and `TokenHydrationWarmup.WarmAsync` (`MMCA.Common.UI`)**,
  the WASM half: a bounded (15 s per attempt) fetch of `client-config` with one retry that returns
  the buffered document for `AddJsonStream`, and an optional fire-and-forget access-token warm-up
  that never faults.
- **`CommonForwardedHeaders.Create(ForwardedHeaders? headers = null)` and
  `UseCommonUiForwardedHeaders()` (`MMCA.Common.API`)**: the framework's forwarded-headers posture
  (For, Proto and Host by default, known-proxy and known-network lists cleared) as one options
  factory, with a UI-host entry point. `MMCA.Common.Gateway` keeps its own dependency-free copy.
- **`DetailPageBase` (`MMCA.Common.UI`, `Pages/Common`)** for inline-edit detail pages: a
  page-scoped `PageToken`, a `LoadGuard` for route-driven reloads, the `IsEditing` / `IsDirty`
  lifecycle (`BeginEdit`, `EndEdit`, `MarkDirty`, `ClearDirty`) and a `virtual Dispose(bool)` hook.
- **`RatingStars` (`MMCA.Common.UI`, `Components/Ratings`)**, a read-only star rating rendered as one
  `role="img"` element (never read-only radio inputs, which axe rejects) with a `double Value`; the
  `data-testid="rating-stars"` and `data-star` hooks are kept.
- **`IDeleteBlobInternalCommand` and `DeleteBlobInternalCommandHandlerBase<TCommand>`
  (`MMCA.Common.Application`, `InternalCommands`)**: an idempotent blob delete for the durable
  internal-command queue. A missing blob completes the row; any other storage failure is returned
  unchanged so the processor retries it. `BlobKind` names the blob in the log lines.
- **`MapCultureEndpoint(bool httpOnly)` (`MMCA.Common.API`)**: a Server-only host can keep the culture
  cookie `HttpOnly`. The parameterless overload is unchanged (non-`HttpOnly`, which the WASM client
  needs).
- **Test bases.** `MMCA.Common.Testing.UI` gains `ConfirmEmailPageTestsBase`,
  `RoleAdminListPageTestsBase<TPage>` and `RoleAdminEditPageTestsBase<TPage>` (namespace
  `MMCA.Common.Testing.UI.Pages`; the package now references `AwesomeAssertions` and
  `xunit.v3.extensibility.core`, as `MMCA.Common.Testing.Architecture` does).
  `MMCA.Common.Testing.E2E` gains the `RoleAdminPage` page object and `E2ETestBase.SeedDarkThemeAsync`
  / `WaitForDarkModeAsync`.

### Changed

- The service pipeline's `ForwardedHeaders` step builds its options from
  `CommonForwardedHeaders.Create()`; the values are unchanged.
- The `nuget-vulnerability-audit` action accepts a `NuGetAuditSuppress` entry written either as
  `Include="GHSA-..."` or as the advisory URL NuGet restore itself honors
  (`Include="https://github.com/advisories/GHSA-..."`), so one entry satisfies both gates. Rationale
  comments still never count.

## [1.210.0] - 2026-09-23

### Added

- **Shared in-memory test fakes (`MMCA.Common.Testing.Support`).** `InMemoryQueryableExecutor` runs a
  queryable with LINQ to Objects so a test drives the real query pipeline, and
  `InMemoryRefreshSessionStore` mirrors the EF store's visibility rules (same instances on every read,
  staged inserts invisible until `SaveChangesAsync`, owner-scoped `FindByIdAsync`, and a
  `RotationOutcome` callback that loses the rotation race on demand). They replace the copies the
  framework and its consumers each kept.
- **Two fitness rules (`MMCA.Common.Testing.Architecture`).** `QueryHandlerReadRepositoryTestsBase`
  fails when an `IQueryHandler` calls `IUnitOfWork.GetRepository` instead of `GetReadRepository`
  (async and lambda bodies included; `AllowedHandlers` is the adoption ratchet).
  `ClockReadTestsBase` fails when Domain or Application code reads `DateTime.UtcNow`,
  `DateTime.Now`, `DateTimeOffset.UtcNow` or `DateTimeOffset.Now`; `AllowedClockReaders` takes a
  type, a namespace prefix or one `Type.Member`, and the framework's `BaseDomainEvent.DateOccurred`
  stamp is always exempt.
- **`E2EPolling.PollUntilAsync` (`MMCA.Common.Testing.E2E`)**, a deadline-bounded poll for
  eventually-consistent end-to-end assertions, the E2E counterpart of `TestPolling`.
- **`TenantDataSourceTargets.CreateTenantScope(target)`** creates a DI scope with the target's tenant
  already set, the step every per-tenant sweep repeated by hand.
- **`PeriodicBackgroundService.LogCycleFailure(exception)`**, a protected virtual hook that lets a
  subclass keep its own error message and event id for a failed cycle.

### Changed

- The outbox, internal-command and refresh-session cleanup services and the permission-grant refresh
  run on `PeriodicBackgroundService` instead of four hand-written loops. First-run timing is
  unchanged (the cleanups wait one full interval, the grant refresh primes immediately) and each keeps
  its own log lines; a disabled service additionally logs the base's one-line
  `{ServiceName} is disabled` notice.
- The notification query handlers (history, unread count, inbox) take `GetReadRepository`.
- The CSV export machinery moved out of `EntityControllerBase` into an internal exporter;
  `ExportAsync`, `GetExportSpecification`, `BuildExportFileName` and `ExportFileNamePrefix` are
  unchanged.
- `OutboxProcessor` and `InternalCommandProcessor` share one internal polling core (startup delay,
  smart wait, per-source drain, jittered retry backoff), and `OutboxSignal` / `InternalCommandSignal`
  one wake-up implementation (#440). Internal only: public surface, log messages, metrics, activity
  names and configuration keys are unchanged.

### Fixed

- **`DataGridListPageBase.LoadMobileDataAsync` no longer strands the card view spinning.** A throwing
  `additionalFilters` callback ran outside the `try`, so `IsLoading` stayed `true`; it now reports
  through the error toast and sets `LoadFailed`, exactly as the paged loader does. The mobile fetch
  also gets the SSR pre-render timeout it was missing. All three loaders share one fetch pipeline.

**Breaking:** removals, tightenings and one namespace move in shipped signatures. Hosts that resolve these types
from DI change nothing; code that constructs them by hand, mocks the removed members or reads the
renamed properties does. See [UPGRADING.md](UPGRADING.md) for the map and the mechanical fix.

- `IUnitOfWork` loses its synchronous members: `Save()`, `BeginTransaction()`, `CommitTransaction()`
  and `RollbackTransaction()`. Use `SaveChangesAsync` and `ExecuteInTransactionAsync`.
  `IDbContextFactory` keeps its synchronous members.
- `ChangePasswordHandlerBase` and `ResetPasswordHandlerBase` require `refreshSessions` (it was an
  optional `IRefreshSessionStore?`), so a successful change or reset always revokes the account's
  live sessions (ADR-097).
- `TimeProvider` is a required constructor parameter (it was `TimeProvider? timeProvider = null`) on
  the types `AddInfrastructure` resolves: `TokenService`, `InProcessEventBus`,
  `DomainEventSaveChangesInterceptor`, `OutboxProcessor`, `OutboxCleanupService`,
  `InternalCommandProcessor`, `InternalCommandCleanupService`, `InternalCommandAdministration` and
  `RefreshSessionCleanupService`.
- `IFileStorageService.UploadAsync(blobName, content, contentType, FileUploadOptions options, ...)`
  is abstract; its default implementation, which dropped the options, is gone.
- `PhysicalDataSource` carries one `MigrationsAssembly` (the third positional parameter) in place
  of `SqlServerMigrationsAssembly`, `SqliteMigrationsAssembly` and `PostgreSQLMigrationsAssembly`.
  The configuration keys are unchanged.
- `PeriodicBackgroundService` moved from `MMCA.Common.Infrastructure.Scheduling` to
  `MMCA.Common.Infrastructure.Hosting.Background`. The persistence sweeps now derive from it, and
  `Scheduling` depends on `Persistence` (the job runner leases its rows in the database), so leaving
  the base in `Scheduling` would have tied the two namespaces into a cycle. The type itself is
  unchanged.

## [1.209.0] - 2026-09-22

### Added

- **Compile-time layer enforcement for consumers.** `MMCA.Common.Shared` now carries
  `buildTransitive/MMCA.Common.Shared.targets`, which NuGet imports into every project that takes any
  `MMCA.Common` package, directly or through a project reference. A project named
  `{App}.{Module}.{Layer}` (suffix `.Shared`, `.Domain`, `.Application`, `.Infrastructure`, `.API` or
  `.UI`) gets the layer boundaries the `MMCA.Common.Testing.Architecture` runtime rules already
  assert, one step earlier: a forbidden `ProjectReference` fails with `MMCA0001` and a forbidden
  `PackageReference` with `MMCA0002` at `ResolveProjectReferences`, on the developer's machine, before
  any test runs. The rules never go beyond the runtime suite (`ArchitectureRules.Purity`, `.Transport`,
  `.Modules`); opt one project out with `<MmcaLayerEnforcement>false</MmcaLayerEnforcement>` next to a
  comment saying why. The `package-consumption` CI job proves the import reaches a package-mode
  consumer with one positive and two negative probes, so a silently missing file cannot pass.
- **Shared supply-chain gates as composite actions.** `.github/actions/nuget-vulnerability-audit`
  (fail-closed, suppress-aware `dotnet list package --vulnerable`) and
  `.github/actions/cyclonedx-sbom` (CycloneDX BOM, failing on zero components) are consumed here by
  local path and by the ADC and Store `deploy.yml` as `ivanball/MMCA.Common/.github/actions/...@main`,
  so each gate has one implementation instead of one drifting copy per repository (ADR-038).
- **Build provenance attestations on releases.** `release.yml` attaches a signed SLSA provenance
  attestation to every published `.nupkg` (`actions/attest-build-provenance`), verifiable with
  `gh attestation verify <file>.nupkg --owner ivanball`. Closes the "not yet signed or attested"
  trade-off recorded in ADR-038.

### Changed

- `CLAUDE.md` moved to `AGENTS.md`, the vendor-neutral agent instruction file; `CLAUDE.md` now
  imports it, so Claude Code reads the same text and other coding agents read it directly.

- **Dependencies (minor and patch group, #435).** OpenTelemetry.Api, .Exporter.InMemory,
  .Exporter.OpenTelemetryProtocol and .Extensions.Hosting 1.19.1; OpenTelemetry.Instrumentation.AspNetCore,
  .Http and .Runtime 1.19.0; Microsoft.Data.SqlClient and .Extensions.Azure 7.1.0; StackExchange.Redis
  3.3.0; Grpc.Net.ClientFactory 2.84.0; System.IdentityModel.Tokens.Jwt 8.23.0; Anthropic 12.49.0;
  MessagePack 3.1.9; AngleSharp 1.8.2; Scalar.AspNetCore 2.17.7; Meziantou.Analyzer 3.0.270. A consumer
  that pins OpenTelemetry.Api, .Exporter.OpenTelemetryProtocol or .Extensions.Hosting, Grpc.Net.ClientFactory
  or System.IdentityModel.Tokens.Jwt below these versions gets NU1605 (package downgrade) on the bump;
  raise those pins in the same commit as the `MMCA.Common.*` pin.

## [1.208.0] - 2026-09-21

### Added

- **`MMCA.Common.AI`: a content policy the feature cannot bypass** (rubric section 16).
  `ContentPolicyGuardrail` (`AddContentPolicyGuardrail(configuration)`) is the second shipped
  guardrail, registered as one singleton under both `IChatGuardrail` and `IChatRequestRedactor`, so
  registering it also satisfies `Ai:RequireGuardrail`. It carries eight built-in prompt-injection
  markers, each anchored on an imperative verb aimed at the model (`ignore previous instructions`,
  `disregard the system prompt`, `you are now a`, `new instructions:`, `reveal your system prompt`,
  `act as unrestricted`, `developer mode`, `do anything now`), matched case-insensitively against
  USER-role content only: a system or assistant message says what it says on purpose. The new
  `Ai:ContentPolicy` section chooses what happens on a match. `InjectionMode` is `Redact` (the
  default: the marker is replaced with `RedactionPlaceholder` and the call proceeds), `Block` (the
  call is refused naming the marker that matched) or `Off`. `AdditionalRequestPatterns` merges an
  application's own regular expressions with the built-in list, and `BlockedResponsePatterns`
  refuses an answer, buffered or streamed, whose text matches one, naming the pattern by index and
  never echoing the text. Every configured pattern is compiled once with a match timeout and is
  validated on start, so one that does not compile fails the deployment naming the offending
  pattern rather than throwing on a user's request.

## [1.207.0] - 2026-09-21

### Added

- **`MMCA.Common.AI.Anthropic` and `MMCA.Common.AI.OpenAI` (NEW packages): the provider is an
  adapter, not a member of the governed package** (rubric section 16, ADR-120). Each ships one
  `IAiProviderFactory` (`MMCA.Common.AI.Providers`) and one registration call
  (`AddAnthropicAiProvider()`, `AddOpenAiProvider()`); `AddMmcaChatClient(configuration)` selects
  the factory whose `Name` matches `Ai:Provider` case-insensitively and validates that match on
  start, so a host naming a provider it never registered fails at boot with the registered names in
  the message. `Ai:Endpoint` (absolute URI, optional) routes either adapter through an AI gateway,
  a regional endpoint or an OpenAI-compatible server. The `provider` tag on every
  `MMCA.Common.AI` instrument now comes from the inner client's `ChatClientMetadata.ProviderName`
  (`anthropic`, `openai`), so a foreign client supplied through the factory overload is metered as
  what it is; the configured name is only the fallback.
- **`MMCA.Common.AI.Testing` (NEW package): a provider-neutral evaluation harness.**
  `ReplayChatClient` replays `ChatResponse` recordings, `RecordedResponses` reads and writes them
  in Microsoft.Extensions.AI's own JSON shape (never a vendor wire format, so a provider swap
  cannot invalidate a corpus), `GoldenReplayTestsBase` runs every golden case through a subclass's
  real code path and fails once naming each failing case, and `PromptContractPinTestsBase` pins
  every `PromptContract` hash to a `prompt-versions.json`, failing on an unrecorded version or a
  prompt edit without a version bump. The framework's own AI test project subclasses both over a
  reference contract and a three-case corpus, so the evaluation gate and the prompt-change protocol
  run on every MMCA.Common pull request.
- **`PromptTaggingChatClient`** (`MMCA.Common.AI.Chat`): composed just inside the OpenTelemetry
  layer, it sets `mmca.prompt.name`, `mmca.prompt.version` and `mmca.prompt.hash` on the pipeline's
  own `gen_ai` span (and only on an activity from the `MMCA.Common.AI` source), so a trace can be
  filtered by prompt exactly as the token counters already can.
- **Guardrails with substance** (`MMCA.Common.AI.Guardrails`): `IChatRequestRedactor` rewrites the
  outgoing messages before any guardrail inspects them (new instances, never the caller's);
  `PiiRedactionGuardrail` (`AddPiiRedactionGuardrail()`) redacts email addresses and phone numbers
  with the same patterns the ADC session scorer used in-class; `IChatGuardrail` gains a default
  `InspectStreamedUpdateAsync`, and `GuardrailChatClient` now inspects every streamed update before
  yielding it, ending the stream with `ChatGuardrailException` on the first block.
- **Tool policy with a confirmation path** (`MMCA.Common.AI.Guardrails`): `IChatToolPolicy`
  authorizes each `AITool` per request; with `Ai:AllowTools` true a tool is offered only when every
  registered policy allows it, and a tool marked `ChatToolPolicy.ConsequentialPropertyKey` also
  needs its name in the request's `ChatToolPolicy.ConfirmedToolsPropertyKey`. No policy registered
  means no tool leaves the boundary.

### Changed

- **`MMCA.Common.AI` takes no vendor SDK.** The `Anthropic` package reference moved to
  `MMCA.Common.AI.Anthropic`; `AiProvider` (the enum) is removed and `AiSettings.Provider` is a
  required string when `Ai:Enabled` is true. `BoundedChatClient` pins the model: every request goes
  out naming `Ai:Model`, and one naming a different model is refused before the provider is called,
  which makes `PromptContract.Model` mean the same thing on an adapter that honors a per-request
  override (Anthropic) and one that binds the model at construction (OpenAI).
  `EnforceAiLayerBoundary` covers every `MMCA.Common.AI.*` project.
- **Two governance defaults are on:** `Ai:RequireGuardrail` (default `true`) makes
  `AddMmcaChatClient` throw at registration when the dependency is enabled with no guardrail or
  redactor registered, and `Ai:AllowTools` true now requires at least one `IChatToolPolicy` or
  registration throws. **Breaking:** the map, the mechanical fix and the `provider` tag casing
  change (`Anthropic` to `anthropic`) are in `UPGRADING.md`.

## [1.206.0] - 2026-09-20

### Added

- **Constructor-dependency ceiling for controllers and handlers**
  (`MMCA.Common.Testing.Architecture`, rubric section 1). `ConstructorDependencyCountTestsBase`
  gains two facts and two abstract ratchets: `Controllers_DoNotExceedConstructorDependencyCeiling`
  over every concrete `ControllerBase` subclass in `Map.Api()` (framework and module API
  assemblies alike) against `MaxControllerConstructorDependencies`, and
  `Handlers_DoNotExceedConstructorDependencyCeiling` over every `ICommandHandler` / `IQueryHandler`
  implementation in `Map.ModuleApplication()` against `MaxHandlerConstructorDependencies`. Until
  now the gate scanned only Application types named `*Service`, so a 14-dependency controller sat
  above a stated ceiling of 9 with a green build. Detection is name-based, so the rule library
  still takes no ASP.NET Core or Application reference. Each ceiling is a ratchet: a consumer sets it
  at its current high-water mark and lowers it deliberately. **Breaking (subclasses only):** both new
  properties are abstract, so every `ConstructorDependencyCountTestsBase` subclass must add them;
  the map is in `UPGRADING.md`.
- **UI-host hardening kit** (`MMCA.Common.UI.Web`, rubric sections 11 and 12).
  `AddUiRateLimiting(configuration)` and `UseUiRateLimiting()` install a per-IP fixed-window limiter
  chained with a replica-wide concurrency ceiling on a Blazor Web host's own public origin (the
  gateway edge limiter never sees that origin), exempting health probes, `/_framework`, `/_content`
  and `/hubs` while metering `/_blazor/negotiate`, with 429 on rejection and an `Enabled` escape
  hatch. `AddBoundedBlazorCircuits()` registers `BoundedCircuitHandler`, a singleton cap on
  concurrently ACTIVE circuits, and `BlazorCircuitLimitExtensions.RetentionFrom(configuration)`
  applies the disconnected-circuit retention to `AddInteractiveServerComponents`, both read from
  the same section so the two numbers cannot drift. Settings bind from `UiRateLimiting` and
  `BlazorCircuitLimits`, the section and key names MMCA.ADC and MMCA.Store already use, so a
  consumer that carried its own copy swaps one `using`, deletes its `Hardening/` folder and changes
  no configuration. Defaults ship tight (300 requests per window, 60 s retention); both first-party
  consumers set every value explicitly.

### Fixed

- **Lookup projection over a value-object property no longer fails with HTTP 500**
  (`MMCA.Common.Infrastructure`, ledger CD-2). `EFReadRepository.GetAllForLookupAsync` appended a
  `ToString()` call to the projection for every non-string name property; EF cannot translate that
  for a value-object property such as `Email`, so the whole query threw `InvalidOperationException`
  on a property `QueryFieldService` had already approved. The string leg is unchanged (server-side
  coalesce, order, TOP). A non-string property is now projected in its own CLR type under the same
  server-side TOP ceiling and formatted in memory, so the ceiling still bounds the read and a
  value-object, enum, int or date name property returns a lookup.
- **One email-identity normalizer** (`MMCA.Common.Infrastructure`). `LoginProtectionService`,
  `PasswordResetTokenService` and `EmailConfirmationTokenService` each carried a byte-identical
  private `NormalizeIdentity`; the shared internal `EmailIdentity.Normalize` replaces the three, so
  the key the lockout, reset and confirmation paths agree on has one definition.

### Changed

- **The four oversized registration files are partial classes by concern** (no API change).
  `MMCA.Common.Infrastructure` `DependencyInjection.cs` (1321 lines), `MMCA.Common.Application`
  `DependencyInjection.cs` (747), `MMCA.Common.API` `WebApplicationBuilderExtensions.cs` (771) and
  `MMCA.Common.Aspire` `Extensions.cs` (735) are each split into one file per concern in the same
  folder (`DependencyInjection.Messaging.cs`, `.Caching.cs`, `.Auth.cs`, `.Jobs.cs`,
  `.Notifications.cs`; `.Crud.cs`, `.ModuleScanning.cs`, `.Extensibility.cs`;
  `.RateLimiting.cs`, `.Authentication.cs`; `Extensions.Telemetry.cs`, `Extensions.Health.cs`).
  Every member keeps its name, signature, accessibility and namespace; the largest resulting file
  is 401 lines.
- **`OutboxProcessor` names its startup delay** (`StartupDelay`, 5 s) the way
  `InternalCommandProcessor` already does. No behavior change.

## [1.205.0] - 2026-09-17

### Added

- **Configurable frame sources for the Blazor CSP: `BlazorCsp:FrameSources`** (`MMCA.Common.UI.Web`).
  `AddCommonBlazorCsp()` now binds the new `BlazorCspSettings` from the `BlazorCsp` section and
  validates it on start. When `FrameSources` lists at least one origin, the policy emits
  `frame-src 'self' <origins>` (canonicalized and de-duplicated) between `connect-src` and `base-uri`,
  so a page can embed a third-party iframe such as a map without loosening `default-src`. Every entry
  must be a bare absolute https origin: a path, query, fragment, user info, wildcard, quote, semicolon,
  comma or whitespace fails the boot with an `OptionsValidationException` naming the entry. With the
  section absent or empty the policy is byte-identical to before, and `frame-ancestors 'none'` is never
  relaxed. The binding reads the container's `IConfiguration`, which every host supplies.

## [1.204.0] - 2026-09-16

### Fixed

- **Entra ID SQL authentication restored under SqlClient 7** (`MMCA.Common.Infrastructure`). The 2026-09-15 dependency sweep pinned `Microsoft.Data.SqlClient` 7.0.3, whose core driver no longer carries the Entra ID providers, so every host connecting with `Authentication=Active Directory Managed Identity` failed at startup with "Cannot find an authentication provider" (the ADC production revisions of 2026-09-16 never became ready and were rolled back). The package now references `Microsoft.Data.SqlClient.Extensions.Azure` at the same version, which registers the providers on load; `SqlClientEntraAuthenticationTests` pins the registration.

## [1.203.0] - 2026-09-15

### Added

- **Broker backpressure settings: `MessageBus:PrefetchCount` and `MessageBus:ConcurrentMessageLimit`**
  (`MMCA.Common.Infrastructure`, rubric section 12). Both are optional `int?` settings on
  `MessageBusSettings` and both are applied to the bus factory configurator before
  `ConfigureEndpoints`, so they reach every receive endpoint on RabbitMQ and on Azure Service Bus
  alike. Left unset (the default) the transport keeps its own defaults, so nothing changes for an
  existing host; a service that needs to cap how much work one burst of events opens at once now sets
  the two keys instead of hand-rolling a MassTransit callback. Values of zero or less are ignored:
  `AddBrokerMessaging` binds the section with `Get<MessageBusSettings>()`, which runs no annotation
  validation, so the range guard lives in the registration code.
- **The unsaved-changes guard is wired into the role editor and the notification compose page**
  (`MMCA.Common.UI`, rubric section 24). `RoleAdminEdit` tracks a permission tick as unsaved state
  until a save lands, and `NotificationSend` treats anything typed into either field as unsaved until
  the send navigates away by itself; both render `UnsavedChangesGuard` bound through the live
  `IsDirtyAccessor`, so browser navigation raises the native prompt and in-app navigation raises the
  confirm dialog. Neither page used to warn at all: leaving discarded the edit silently.
- **`MeasureWebVitalsWithInteractionAsync`** (`MMCA.Common.Testing.E2E`, rubric section 23). The
  sibling of `MeasureWebVitalsAsync` for a page whose interaction is not "type into a placeholder":
  it takes a `Func<IPage, Task>`, drives it after the load, and lets the event-timing observer record
  an INP sample, keeping the load-bearing order (observers installed before the navigation) identical.
  A distinct name rather than an overload, because the optional parameters would make the two
  ambiguous at the call site.
- **Plural-aware resource lookup: `IStringLocalizer.Plural(key, count, args)`**
  (`MMCA.Common.UI`, rubric section 27). A resource file declares two sibling keys beside a base key,
  suffixed `.One` and `.Other`, and the call site asks for the base key plus a count; the resolver
  picks the category and falls back to the base key when the plural sibling is missing, so a resource
  set that has not been split yet keeps rendering its single message instead of leaking a raw key
  name. `SharedResource` splits `Notif.Send.SentTo` accordingly (English and Spanish), and the
  notification compose page uses it, so a send that reached exactly one person no longer says
  "1 recipients". Two categories cover both cultures the framework ships; a language with more CLDR
  categories needs a category selector, which does not change the call site.
- **The AI trace source and meter are exported by default** (`MMCA.Common.Aspire`, rubric section 16).
  `ConfigureOpenTelemetry()` subscribes `MMCA.Common.AI` as a trace source and as a meter, so a host
  that adds the optional AI package gets its spans and its token-spend counters on the same
  dashboards as everything else instead of having to hand-register them. The name is a literal,
  because the layer rules bar a project reference from Aspire to the AI package; subscribing a source
  and a meter nothing publishes to is inert, so a host without the AI package is unaffected.
- **Call-duration histogram `mmca.ai.call.duration`** (`MMCA.Common.AI`, rubric section 16).
  `UsageRecordingChatClient` records end-to-end latency in seconds on every call, tagged with the
  same attribution dimensions as the token counters plus an `outcome` of `success`, `error` or
  `canceled`; the streaming path stops the clock when the stream ends. Microsoft.Extensions.AI's own
  `UseOpenTelemetry` layer already emits `gen_ai.client.operation.duration` on the same meter, and
  this instrument does not replace it: it is the same measurement under `prompt_name`,
  `prompt_version` and `outcome`, which is what lets one query answer "which prompt got slower, and
  how often does it fail". A failed call reports no usage at all, so the histogram is the only place
  it appears.
- **Chat guardrail extension point: `IChatGuardrail`, `GuardrailVerdict`, `GuardrailChatClient`,
  `ChatGuardrailException`** (`MMCA.Common.AI`, rubric section 16, ADR-120). An application
  implements `IChatGuardrail` to inspect outgoing messages and incoming responses and to refuse
  either (`GuardrailVerdict.Allow` / `GuardrailVerdict.Block(reason)`); a block throws
  `ChatGuardrailException` carrying the reason. Every registered guardrail runs and the first block
  stops the call. The framework ships the extension point and **no content policy**: what counts as a
  prompt injection, a leaked secret or a disallowed topic is an application decision. The layer is
  inserted between the bounds and usage recording ONLY when at least one `IChatGuardrail` is
  registered, so a host that adopts none keeps its existing pipeline down to the type the container
  hands back. The streaming path inspects the request only, because buffering a streamed answer to
  inspect it defeats the reason a caller chose streaming.
- **SLO alerts and a paired runbook in the deployment sample** (`samples/deployment`, rubric
  section 13). `main.bicep` now provisions four scheduled-query rules over the Log Analytics
  workspace (`failed-requests` sev 2, `server-response-time` sev 3, `availability` sev 1, and
  `ai-token-spend` sev 3 over the `MMCA.Common.AI` token counters, sized by the new
  `aiTokenAlertThreshold` parameter), wired to the action group when `alertEmail` is set and created
  without notification when it is not. The new `OPERATIONS.md` beside it carries one triage section
  per alert (symptom, first checks, recovery, escalate) plus the two steps for copying the pair into
  a consumer repository. The sample now proves the gate it documents: the framework's own
  architecture tests subclass `ObservabilityConventionTestsBase` over these two files, so an alert
  cannot be added, renamed or re-tiered in the sample without its runbook section moving in the same
  change. The template's thresholds are placeholders, deliberately: an alert that pages on normal
  traffic gets muted, and a muted alert is worse than none.

### Changed

- **The slice-cohesion gate now scans abstract handler and validator bases**
  (`MMCA.Common.Testing.Architecture`, rubric section 5). `HandlersAreCoLocatedWithTheirContracts`
  and `ValidatorsAreCoLocatedWithTheirContracts` read every class in the Application layer instead of
  the concrete ones only, so an abstract `*HandlerBase` declared away from the concrete contract it
  serves is reported like any other stranded handler. That is the shape consumers derive from, so a
  stranded base strands every handler built on it while staying invisible to the gate. Nothing that
  passed before starts failing: a base parameterized over its contract
  (`ICommandHandler<TCommand, ...>`, `IQueryHandler<TQuery, ...>`) has a generic-parameter contract
  and is still exempt, which covers every framework base but the one whose contract is concrete and
  already co-located. No API change.
- **Money renders in the reader's culture** (`MMCA.Common.UI`, rubric section 27).
  `Money.ToDisplayString()` and `IReadOnlyCollection<Money>.ToDisplayRange()` format their amounts
  with `CultureInfo.CurrentCulture` instead of the invariant culture, so a request carrying `es-ES`
  now reads `$1.234,56 USD` where it used to read `$1,234.56 USD`. The currency symbol and the
  trailing code still come from the money itself, so a USD price stays USD in every locale. Both
  methods take an optional `CultureInfo? culture = null` for callers that render off the reader's
  thread (background jobs, exports, tests); left unset it resolves to the current culture, so every
  existing call site compiles and reads exactly as it did. One consumer-side consequence: a test
  asserting `$1,234.56` has to pin `CultureInfo.CurrentCulture` to `en-US` rather than inherit
  whatever the build agent runs under.
- **`MMCA.Common.UI` drops about 1 MB of unreferenced static assets**: a speaker photograph nothing in
  any repo referenced, and the Bootstrap CSS source map, which only the stylesheet's own
  `sourceMappingURL` comment pointed at (that comment is unchanged; a missing map is a silent no-op in
  the browser). The project also excludes `wwwroot/**/*.map` from its content, so a source map cannot
  ride back into the package with a future vendor drop. Every referenced asset is untouched.

### Fixed

- **The Register and Reset Password forms now mirror the server's 128-character password maximum**
  (`MMCA.Common.UI`, rubric section 24). Both models carry `[StringLength(128)]` beside the existing
  complexity rule, matching `CommonValidationRules`' `MaximumLength(128)`. An overlong password used
  to pass every client rule and be refused only by the API, after the round trip.

- **Language switching on MAUI Blazor Hybrid heads no longer sticks to the launch language**
  (`MMCA.Common.UI`, ADR-027 Decision 10). MudBlazor 9.7+ reads its built-in English strings by
  assigning `CultureInfo.CurrentUICulture` (invariant, then the previous value back), and that
  restore writes an `AsyncLocal` culture into the calling context. On a hybrid head the renderer
  dispatches on the main thread, which nothing resets, so the first MudBlazor chrome string a page
  rendered (a pager, a bell badge, a dialog close button) pinned the app: `MauiCultureApplier` set
  the thread defaults and reloaded the WebView, and the pinned `AsyncLocal` still won. Anonymous
  landing pages render little MudBlazor chrome, which is why the symptom surfaced as "switching
  works signed out but not signed in". `AddUIShared` now installs `InvariantMudLocalizationInterceptor`
  through MudBlazor's `AddLocalizationInterceptor`: the same resolution order as the default (English
  or no `MudLocalizer` reads the built-ins, otherwise `MudTranslations` with a built-in fallback),
  reading the built-ins through a `ResourceManager` under an explicit invariant culture instead of a
  culture swap. Web heads are unaffected. A canary test pins the upstream behaviour so the
  replacement can be retired when MudBlazor stops assigning the culture.

## [1.202.0] - 2026-09-13

### Changed

- **`ConnectionStringSettings.CosmosDatabaseName` defaults to `"MMCA"`** instead of the
  consumer-specific `"AtlDevCon"` (`MMCA.Common.Infrastructure`). No consumer sets the key, and no
  consumer runs on Cosmos; a Cosmos host that relied on the old default sets
  `ConnectionStrings:CosmosDatabaseName` (or a per-source
  `DataSources:<Name>:CosmosDatabaseName`) explicitly.
- **Framework XML docs, samples and tests use neutral role names** (`Admin`, `Manager`, `Member`,
  `Guest`) wherever an example role was needed, replacing the borrowed consumer vocabulary from both
  apps (`Organizer`, `Attendee`, `Customer`). Store- and ADC-specific doc examples (a payment-session
  index filter, a landing-page stylesheet name, an external checkout page, a linked profile
  aggregate) are neutral too. The framework ships no role vocabulary of its own, so the examples no
  longer read as one. No API change.
- **`ArchitectureRules.ForbiddenDomainDependencies` no longer bans `"Stripe"` by default**
  (`MMCA.Common.Testing.Architecture`). The default list carries general-purpose frameworks only, not
  one consumer's payment SDK; a consumer that uses Stripe adds it through
  `DomainPurityTestsBase.ExtraForbiddenDomainDependencies`, the extension point already provided for
  repo-specific bans. Every other entry is unchanged, and the member's signature is unchanged.

## [1.201.0] - 2026-09-13

### Added

- **Role administration is complete end to end** (ADR-116; `MMCA.Common.Shared`,
  `MMCA.Common.Application`, `MMCA.Common.Infrastructure`, `MMCA.Common.API`, `MMCA.Common.UI`). The
  opt-in stored permission grants now come with everything an operator screen needs. New
  `IPermissionCatalog` (`Roles` + `Permissions`, sorted ordinally) is the compiled universe a stored
  grant may pick from; `PermissionRegistry` implements it from the very map it authorizes against,
  and `AddAuthorizationPolicies()` / `AddPermissions(...)` register both contracts from that one
  built instance. `IRoleAdministrationService.GetCatalogAsync` and
  `RolesAdminControllerBase.GetCatalogAsync` (`GET Admin/Roles/catalog`) serve it as the new
  `PermissionCatalogResponse`, whose role list is the catalog's roles unioned with
  `Authentication:PermissionGrants:KnownRoles` and every role that already carries a grant;
  `ListRolesAsync` reports that same universe.
- **`AddStoredPermissionGrants(configuration)` now maps the table too.** It registers a model gate
  that `ApplicationDbContext` reads, so the `PermissionGrants` table is applied to the model of the
  one context whose physical source is named by `Authentication:PermissionGrants:DataSourceName`
  (the refresh-session precedent). No consumer calls `ApplyPermissionGrantConfiguration` by hand,
  and a host that never opts in keeps a byte-identical model. `DesignTimeDbContextOptions.EnableStoredPermissionGrants`
  opens the same gate for `dotnet ef` in the Identity database's migrations project.
- **Lockout guard on stored grants.** `SetStoredPermissionsAsync` refuses a set containing
  `AdministrationPermissions.ManageRoles` (`PermissionGrant.ManageRolesMustBeCompiled`) and any
  permission outside the catalog (`PermissionGrant.UnknownPermission`), both as validation failures
  the controller returns as 400. A data edit therefore cannot take over the screen that performs it,
  and a typo cannot become a row no endpoint checks.
- **Role administration UI** (`MMCA.Common.UI`). `AddRoleAdministrationUI()` registers
  `IRoleAdminUIService` / `RoleAdminService` over the `Admin/Roles` endpoints, and two new route-less
  components mirror `UserAdminList`: `RoleAdminList` (one row per role with its compiled and stored
  counts plus an edit link the host builds through `EditHref`) and `RoleAdminEdit` (the catalog
  grouped into `fieldset`/`legend` sections by permission area, compiled permissions ticked and
  disabled, the whole stored set submitted on save). Both take the app's own `IStringLocalizer` as a
  `Localizer` override, ship English and Spanish resources, and leave the route and the authorization
  attribute to the app.
- **Access tokens carry the role's permissions** (`MMCA.Common.Infrastructure`). `TokenService` takes
  the host's `IPermissionRegistry` and emits one `permission` claim
  (`AuthClaimTypes.Permission`) per permission the registry grants the token's role, sorted ordinally
  so the same role always mints the same token shape, and never duplicating a permission the caller
  already supplied through `additionalClaims`. `PermissionAuthorizationHandler` already honored such
  claims; nothing emitted them. A host that declared no grants resolves the unconfigured registry and
  its tokens carry no permission claims, exactly as before.
- **`NavItem.RequiredPermission`** (`MMCA.Common.UI`). A navigation entry can now state the
  capability it needs instead of a role: `NavMenu` keeps the item when the value is null or the
  principal carries a matching `permission` claim (ordinal comparison), which is what the access
  token now supplies. `RequiredRole` and `RequiredClaim` are unchanged and still apply.
- **The CQRS pipeline gate honors permission claims too** (`MMCA.Common.Application`,
  `MMCA.Common.Shared`). `AuthorizationGate` grants an `IRequiresPermission` request when the
  registry grants it for the caller's roles OR the principal carries a matching `permission` claim,
  matching `PermissionAuthorizationHandler`. Both now read the claim through the one new
  `ClaimsPrincipalExtensions.HasPermissionClaim(permission)`, so a stored grant that reaches another
  service only as a token claim is no longer denied in the pipeline while the HTTP policy allows it.

### Changed

- **The framework-owned push-notification nav entry gates on `notifications:manage`**
  (`MMCA.Common.UI`). `NotificationUIModule` asked for a role before; it now asks for
  `NotificationPermissions.Manage`, so which role sees the entry is the host's grant decision, made
  once in its permission registry, rather than a name compiled into the framework.
- **`OwnerOrAdminFilterOptions.BypassRole` is required.** It has no default and is marked
  `[Required]`; `AddAPI` registers the options with `ValidateDataAnnotations()` (deliberately not
  `ValidateOnStart`), so a host that never applies `OwnerOrAdminFilter` is unaffected while a host
  that applies it without naming a bypass role fails on first resolve with the data-annotation
  message instead of silently comparing against a role name the framework invented.

**Breaking:** the framework stops owning application role vocabulary. Role names are the app's, and
nothing in `MMCA.Common` names one any more. See [UPGRADING.md](UPGRADING.md) for the mechanical fix.

- `MMCA.Common.Shared.Auth.RoleNames` is **removed** (with its `Organizer`, `Attendee`,
  `ContentEditor`, `Admin` and `Customer` constants). Each app declares its own role constants in its
  Identity Shared project.
- `TestPrincipal.Organizer()` is replaced by `TestPrincipal.InRole(role)`
  (`MMCA.Common.Testing.UI`): the role is now an argument, because the test package knows no role
  names either.
- `OwnerOrAdminFilterOptions.BypassRole` has no default and must be configured by any host that uses
  `OwnerOrAdminFilter`; `OwnershipHelper.IsAdmin` and both `GetOwnershipSpecification` overloads lost
  their `= "Admin"` parameter default, so every caller passes the configured role.
- `TokenService`'s constructor gained a required `IPermissionRegistry` parameter. This affects only
  code that constructs the service by hand (tests, custom composition); a host resolving
  `ITokenService` from DI needs no change, because `IPermissionRegistry` always has a registration.

## [1.200.0] - 2026-09-13

### Added

- **`Layout:SessionsNavRequiredRole`** (`MMCA.Common.UI`). New optional `LayoutSettings` key: when
  set to a role name (for example `Admin`), the framework-owned "Signed-in devices" link in the
  navigation menu renders only for signed-in users in that role; when unset (the default) every
  signed-in user keeps seeing it, so existing hosts are unchanged. The setting gates the menu entry
  only; the `/profile/sessions` page itself stays available to any signed-in account. First
  consumer: MMCA.ADC, which shows the link to administrators only.

## [1.199.0] - 2026-09-12

### Added

- **Document uploads and download headers for the managed file storage layer** (ADR-045
  extension; `MMCA.Common.Application`, `MMCA.Common.Infrastructure`). `DocumentContentSniffer`
  accepts pdf / pptx / docx / xlsx / zip / txt / md only when the bytes AND the file extension agree
  on an allowed `DocumentFormats` flag, never trusting a declared content type; the Office Open XML
  check enumerates zip entry names only and bails out past 4096 entries. `BlobNames.SanitizeFileName`
  reduces a user-supplied name to a blob-safe segment with the extension preserved.
  `FileUploadOptions` (`Attachment` / `Inline` RFC 6266 disposition with an RFC 5987 `filename*`,
  plus `Cache-Control`) rides a new `IFileStorageService.UploadAsync` overload shipped as a default
  interface member, so every existing implementation and test fake keeps compiling;
  `AzureBlobFileStorageService` stores the headers on the blob and `NullFileStorageService` keeps
  failing with `FileStorage.NotConfigured`. First consumer: MMCA.ADC speaker session assets.

## [1.198.0] - 2026-09-12

### Fixed

- **The shipped duplicate-email registration E2E test follows the v1.196.0 Register page**
  (`MMCA.Common.Testing.E2E`). `UserRegistrationTestsBase.Register_WithDuplicateEmail_ShouldShowError`
  still waited for the generic `.mud-alert-text-error` alert, which the Register page no longer
  renders for an address that already has an account (v1.196.0 made that case a warning alert with
  the sign-in and reset-password links). Every consumer's e2e gate went red on it, which skips
  their deploy. `RegisterPage` gains `EmailAlreadyRegisteredAlert` (the `email-already-registered`
  test id) and the base test asserts that alert, that it names the typed address, and that the
  user stays on `/register`. `ErrorAlert` is unchanged for the other failures.

## [1.197.0] - 2026-09-12

### Added

- **A shared user-administration list, the UI half of ADR-116** (`MMCA.Common.UI`,
  `MMCA.Common.Shared`). `Pages.Administration.UserAdminList<TUser>` is a routeless component an
  app page wraps with its own `@page` and `[Authorize]`: it renders the account roster (search box,
  desktop grid, mobile cards, status chip) with the operator actions the framework's `Admin/Users`
  endpoints expose (lock, unlock, change role, each confirmed) and an optional delete, hides the
  actions on the signed-in operator's own row, and takes the app's extra columns, card lines, role
  vocabulary, detail route and, when the roster lives on the app's own endpoint, a `FetchPage`
  delegate. Any of its strings is overridden by passing the page's own localizer, so an app keeps
  its vocabulary ("Deactivate" rather than "Lock") by resx key alone; English and Spanish ship.
- `MMCA.Common.Shared.Auth.Administration.IUserAdminDTO`, the four-value projection (`UserId`,
  `Email`, `Role`, `IsLocked`) the list reads from an app-owned user DTO.
- `IUserAdminActionsUIService` (lock, unlock, set roles) and `IUserAdminUIService<TUserDto>`
  (paged list, get one) over a sealed `UserAdminService<TUserDto>` HTTP client for `Admin/Users`,
  registered together by `AddUserAdministrationUI<TUserDto>()`.

## [1.196.0] - 2026-09-12

### Added

- `MMCA.Common.Shared.Auth.AuthErrorCodes`, one place to name the authentication error codes a
  caller reacts to rather than only displays. It carries `EmailAlreadyExists`, the code
  `AuthenticationServiceBase` returns from both the up-front registration check and the
  unique-index race recovery, so the UI matches a constant instead of a repeated literal. The code
  and its message are unchanged.

### Fixed

- **Registering with an address that already has an account says so, and offers the way out**
  (`MMCA.Common.UI`). The duplicate-address conflict rendered as a generic red alert carrying the
  server's sentence, which invited the user to retry the form. The Register page now recognises the
  `Auth.EmailAlreadyExists` code and shows a warning alert naming the typed address, with links to
  sign in and to reset the password (`Auth.Register.EmailAlreadyRegistered` /
  `Auth.Register.ResetPassword`, English and Spanish). Every other failure keeps the generic alert.
- **The account section leads the mobile nav menu** (`MMCA.Common.UI`). `NavMenu` renders
  `.nav-auth-section` (the signed-in identity, Signed-in devices and Logout, or Login and Register
  when anonymous) above the module navigation list instead of below it. The section exists below
  1024px only, where the menu is a scrolling column: on a phone a long organizer or admin menu put
  Logout under the browser chrome. The safe-area bottom clearance moves with it, onto the expanded
  `.nav-scrollable`, so the last nav item keeps the same breathing room.

## [1.195.0] - 2026-09-11

### Added

- **The outbox and the broker carry the request context across the hop.** An event delivered by the
  outbox used to arrive one poll cycle later as an anonymous, tenant-less, uncorrelated system call:
  a handler reading `ICurrentUserService` saw nobody, its writes were stamped with the audit
  sentinel, a shared-database host read across tenants, and nothing in the logs joined the delivery
  back to the request that produced it. The deferred-command queue had solved exactly this on its
  own row; the outbox now does it the same way, through the same helper, so the two cannot drift.
  - `OutboxMessage` gains four nullable columns, `TenantId`, `UserId`, `UserRoles` and
    `CorrelationId`, captured when the row is written (the domain-event save interceptor,
    `InProcessEventBus` and `BrokerEventBus`) and restored around its delivery. `FromDomainEvent`
    takes an optional `OutboxOrigin`; the single-argument call is unchanged and stores nulls, which
    is exactly how every row written before this release reads back.
  - `OutboxProcessor` restores each row's context onto the cycle's scope before the row is published
    or dispatched, and overwrites it again for the next row, so one row's identity can never answer
    for another's.
  - `BrokerMessageBus` stamps the ambient context as the `MMCA-Tenant-Id`, `MMCA-User-Id`,
    `MMCA-User-Roles` and `MMCA-Correlation-Id` headers (names in the new public
    `MMCA.Common.Shared.Messaging.MessageHeaders`), and both `IntegrationEventConsumer` and
    `UpcastingIntegrationEventConsumer` restore them onto the consumer scope before they touch the
    inbox, because under database-per-tenant the inbox store's routing is decided by that tenant.
    Only values that are present are written, and an absent header leaves the consumer's defaults
    alone, so an older publisher keeps working.
  - Expand-only schema change (ADR-057): consumers with relational outbox sources need one migration
    adding the four nullable columns. See [UPGRADING.md](UPGRADING.md).

- **The Polly resilience meter is exported.** `AddServiceDefaults()` puts the standard resilience
  handler on every HttpClient and every gRPC typed client (ADR-009), so Polly is the component that
  decides whether an inter-service call is retried, timed out, or refused by an open circuit. None of
  that left the process: `ConfigureOpenTelemetry` subscribed the eight `MMCA.Common.*` meters and
  never the one named `Polly`, so a backend brownout looked, from a dashboard, exactly like latency.
  - `resilience.polly.strategy.events` (tagged `pipeline.name`, `strategy.name`, `event.name`
    (`OnRetry` / `OnCircuitOpened` / `OnCircuitClosed` / `OnTimeout`), `event.severity` and
    `exception.type`) is now always exported. It is the only production signal that a client is
    retrying or that a circuit opened, and it is low volume and low cardinality.
  - Polly's two duration histograms (`resilience.polly.strategy.attempt.duration` and
    `resilience.polly.pipeline.duration`) are dropped by a metrics View unless a host sets
    `Telemetry:EnablePollyDurationMetrics=true` (rubric §31, the same cost-knob shape as
    `Telemetry:DisableHttpClientMetrics`). They are per-bucket streams on a pipeline that runs on
    every outbound call and they re-measure what `http.client.request.duration` already reports, so
    they stay off until someone is actually debugging a retry storm. Anything other than a parseable
    boolean `true` leaves them off.
  - Nothing is required of a consumer: the meter arrives with the next `AddServiceDefaults()` call.

- **Feature flags declare their lifecycle, and a stale toggle fails the build.** ADR-031 recorded
  "the framework provides no expiry or staleness check" as an open trade-off. It is closed.
  `MMCA.Common.Shared.FeatureFlags` adds `[FeatureFlag(FeatureFlagLifetime.Permanent | Temporary)]`
  with `RemoveBy` (ISO `yyyy-MM-dd`, required on a temporary flag and forbidden on a permanent one)
  and `Owner`, plus a public `FeatureFlagRegistry` that reports a host's own flag inventory at
  runtime (field name, flag name, lifetime, removal date, owner) so an administration endpoint does
  not have to re-derive the `*Features` convention.
  - Two fitness rules ship in `MMCA.Common.Testing.Architecture` behind the new
    `FeatureFlagLifecycleTestsBase`: every `public const string` on a static `*Features` class
    declares a lifetime, and no temporary flag is past its `RemoveBy`. The second one IS the
    dead-toggle detector: the red build is what tells you the rollout finished and the losing branch
    is now unreachable code. `Today` is a `protected virtual` property, so a repo can freeze the date
    rather than let the build's clock decide.
  - `NotificationFeatures.PushNotifications` and `PrivacyFeatures.DataExport` are annotated
    `Permanent`. Nothing breaks for a consumer that adopts none of it; see
    [UPGRADING.md](UPGRADING.md) for the two-step opt-in.

### Changed

- **An unhandled exception is logged once, at the boundary.** `LoggingCommandDecorator` and
  `LoggingQueryDecorator` still record the outcome (name, elapsed ms, correlation id, and the
  unchanged `outcome=exception` metric tag), but at **Warning** and without the exception object.
  The boundary that actually handles the exception (`GlobalExceptionHandler` and
  `DbUpdateExceptionHandler`, or `InternalCommandProcessor` for a deferred command) keeps its single
  Error row with the full stack. Every unhandled exception previously produced two Error rows and
  two stacks, which doubled the ingestion cost of the noisiest events in the system and made an
  operator counting Errors count each failure twice. The two lines carry the same correlation id, so
  they still join. Anything alerting on the decorator's Error level should alert on the boundary's
  instead.

- **Breaking (direct callers only): three shipped signatures gained an optional parameter.** The
  context propagation above is source-compatible (every existing call site still compiles unchanged
  and behaves exactly as it did), but the old overloads no longer exist, so a binary compiled against
  1.194.0 and dropped onto these assemblies without recompiling will not bind them. Recompile against
  the new version; there is no code change to make. The three are:
  - `BrokerMessageBus(IPublishEndpoint publishEndpoint)` becomes
    `BrokerMessageBus(IPublishEndpoint publishEndpoint, ICurrentUserService? currentUserService = null,
    ITenantContext? tenantContext = null, ICorrelationContext? correlationContext = null)`. Omitting
    the three stamps no `MMCA-*` headers, which is the old behaviour exactly.
  - `IntegrationEventConsumer<TEvent>(IEnumerable<IIntegrationEventHandler<TEvent>> handlers,
    IInboxStore inbox, ILogger<IntegrationEventConsumer<TEvent>> logger)` becomes the same plus
    `IServiceProvider? serviceProvider = null`. The provider is taken rather than the three services
    because one of them is internal and this consumer is public; omitting it restores nothing, again
    the old behaviour. `UpcastingIntegrationEventConsumer<TEvent>` follows its base.
  - `OutboxMessage.FromDomainEvent(IDomainEvent domainEvent)` becomes
    `FromDomainEvent(IDomainEvent domainEvent, OutboxOrigin origin = default)`. The one-argument call
    stores four nulls, which is exactly how every row written before this release reads back.
  See [UPGRADING.md](UPGRADING.md).

- **SMTP sends are bounded.** `SmtpSettings` gains `TimeoutSeconds` (`[Range(1, 600)]`, default 30),
  applied to the per-send `SmtpClient`. `SmtpEmailSender` had been leaving `SmtpClient.Timeout` at
  the .NET default of 100 seconds, which is longer than any caller in front of it is willing to wait:
  a relay that accepts the TCP connection and then stops answering (a throttling or hung provider)
  held a request thread for the full 100 seconds, one per message in a notification burst. The
  setting is validated with the rest of the `Smtp` section at startup (ADR-070), so a zero or a typo
  is a startup failure rather than either an instant abort or an unbounded wait. A host that
  configures nothing gets 30 seconds; a host that genuinely needs longer sets the key.

## [1.194.0] - 2026-09-11

Two regressions from the 1.193.0 accessibility sweep.

### Changed

- **Breaking (direct callers only): `MudToastService` no longer takes an `IAccessibilityAnnouncer`.**
  The optional second constructor parameter introduced in 1.193.0 is gone, along with the text
  mirroring it drove. The type is `internal` and is resolved through `IToastService`, so a host that
  registers it the normal way (`AddUIShared`) needs no change at all. The mechanical fix for anyone
  who constructed it explicitly is to drop the second argument:
  `new MudToastService(snackbar, announcer)` becomes `new MudToastService(snackbar)`. See
  [UPGRADING.md](UPGRADING.md). `IAccessibilityAnnouncer` is unchanged and stays registered
  (`NullAccessibilityAnnouncer` by default, `BrowserAccessibilityAnnouncer` with the device
  capabilities, `MauiAccessibilityAnnouncer` on MAUI): it remains available to any caller that wants
  to announce something of its own.

### Fixed

- **Toasts are announced by their HOST rather than by a copy of their text.** `MmcaThemeProviders`
  now renders `MudSnackbarProvider` inside a `role="status" aria-live="polite"` element, so a
  snackbar is announced by the act of being inserted into the live region. Mirroring the text
  through `IAccessibilityAnnouncer` (1.193.0) put the same sentence in the DOM twice: the visible
  `.mud-snackbar-content-message` and the visually hidden live region. That read the message twice
  to anyone using a screen reader alongside the visible toast, and it made every Playwright text
  locator in a consumer's E2E suite ambiguous, so an assertion as ordinary as
  `GetByText("Item added to cart!")` failed with a strict-mode violation on two matching elements.
  The wrapper carries no styles and the provider's own container is `position: fixed`, so nothing
  about where a toast appears changes.
- **`AuthorizationTestsBase` locates the Forbidden page heading as a heading.** The shared
  Playwright base looked the denial up with `h1[role='alert']`, which the same sweep had made
  unmatchable: `role="alert"` moved OFF the `h1` in `Forbidden.razor` (an explicit role replaces the
  implicit one, so the page had announced an alert and offered no level-1 heading). The locator is
  now `GetByRole(AriaRole.Heading, Level = 1)`.

## [1.193.0] - 2026-09-11

### Added

- **`ClickableCard`** (`MMCA.Common.UI.Components.Lists`): the card body shared by `MobileCardList`
  and `MobileInfiniteScrollList`. A card wired to a click callback now renders as a real control
  (`tabindex="0"`, `role="button"`, Enter/Space activation); a card with no callback renders exactly
  as before, with no `tabindex` and no `role`, so a read-only list does not fill the tab order.
- **Toasts are announced to screen readers.** MudBlazor's snackbar host emits no `aria-live` region
  of its own, so toasts (push notifications included) previously reached sighted users only. The
  framework now makes the snackbar host itself the live region: `MmcaThemeProviders` renders
  `MudSnackbarProvider` inside a `role="status" aria-live="polite"` element, so an inserted toast is
  announced by being rendered. Nothing is required of the host beyond the provider block it already
  renders. (This release delivered the announcement by mirroring the text through
  `IAccessibilityAnnouncer` instead; that produced a duplicate DOM node and was replaced by the
  live-region host in 1.194.0, described above. The live-region host is the mechanism to build on.)
- **E2E gates**: axe WCAG 2.1 AA scans of the home, 404 and 403 pages and of the mobile hamburger
  menu in its OPEN state (every previous scan ran at 1280px), plus the suite's first
  keyboard-navigation test (Tab reaches the hamburger, Enter opens it, Escape closes it and returns
  focus, and no collapsed nav link is focusable).

### Changed

- **Palette (consumers inherit this).** `PaletteLight.Warning` moves from `#F57F17` to `#A85D00`
  with `WarningContrastText` white: the old amber was 2.65:1 as text or border on the light surface
  and failed AA everywhere `Color.Warning` is a label rather than a fill. The new pair is 4.96:1 on
  Surface, 4.79:1 on Background, and 4.96:1 for its white on-colour text. `PaletteDark` gains
  `SecondaryContrastText` / `TertiaryContrastText` / `InfoContrastText` / `SuccessContrastText` =
  `rgba(0,0,0,0.87)` (white on those lightened accents was 2.36-2.65:1; dark text is 6.96-7.70:1),
  and `PaletteDark.Error` moves from `#EF5350` to `#FF8A80` (3.84:1 to 5.86:1 as text on Surface).
  Both palettes now override `LinesInputs` so outlined field borders clear the 3:1 non-text floor
  with margin: `rgba(0,0,0,0.45)` (3.36:1) light and `rgba(255,255,255,0.5)` (4.59:1) dark.

### Fixed

- **Keyboard**: the collapsed mobile nav menu is `visibility: hidden`, so its links leave the tab
  order below 1024px; Escape closes the menu and returns focus to the hamburger; the hamburger is
  announced as `role="button"` with `aria-expanded` kept in step after enhanced navigation; the
  `#blazor-error-ui` dismiss is a real labelled `<button>`; the app-lock overlay traps focus
  (`MudFocusTrap`) and focuses Unlock; the reconnect dialog focuses Retry/Resume when it offers
  them; and the `h1` focus ring suppressed by the Blazor template default is restored for
  `:focus-visible`.
- **Screen reader**: every framework page carries an `h1` (which is also what
  `FocusOnNavigate Selector="h1"` needs); conditional error alerts on Login, Register,
  ResetPassword, OAuthComplete, `ErrorSummary`, `PageErrorState` and the mobile load-failure row are
  `role="alert"`; `OfflineBanner` is `role="status"`; silent `MudProgressLinear` instances sit in
  labelled `role="status"` live regions; tables and the nav quick-action row carry allowed roles
  with accessible names; and the remaining hardcoded English `aria-label`s are localized through
  `SharedResource`.
- **Contrast**: the reconnect dialog and `#blazor-error-ui` state their text colour instead of
  inheriting a dark-mode one onto a fixed pale ground (1.13-1.15:1 before), the reconnect action
  button moves to `#1565C0` (2.82:1 to 5.75:1), and the valid-field outline moves to `#2E7D32`
  (2.83:1 to 5.13:1).

## [1.192.0] - 2026-09-11

### Added

- **`MMCA.Common.AI` (NEW package): a governed `IChatClient`.** One optional package holding
  everything a language-model dependency needs before it is allowed into an application, built on
  Microsoft.Extensions.AI so the model behind it stays swappable:
  - **`AiSettings`** (section `Ai`): `Enabled` (default `false`), `Provider`, `Model`, `ApiKey`
    (production binds it from Key Vault), `MaxOutputTokens` (default 1024), `Timeout` (default 30s),
    `AllowTools` (default `false`), `EnableCache` (default `false`) and an optional
    `PerCallInputTokenBudget`. Validated on start: `Model` and `ApiKey` are required once `Enabled`
    is true, so a half-configured host fails at boot instead of on a user's request.
  - **`PromptContract`**: a sealed record of `Name`, `Version`, `Model` and `SystemPrompt` with a
    computed SHA-256 `Hash` that normalizes line endings first, so a prompt hashes identically on
    every platform and any change to any component moves the hash. `ToChatOptions()` / `Apply(...)`
    stamp `mmca.prompt.name`, `mmca.prompt.version` and `mmca.prompt.hash` onto the request so
    telemetry can tag by prompt, and a golden-replay evaluation gate can key its recorded answers on
    the hash.
  - **`BoundedChatClient`**: clamps `MaxOutputTokens` down to the configured ceiling, runs the call
    under a token linked to the caller's and cancelled after `Timeout`, strips tools and the tool
    mode while `AllowTools` is false, and refuses a request whose ESTIMATED input exceeds
    `PerCallInputTokenBudget` before it reaches the provider. All four apply to the buffered and the
    streaming path, and the caller's own `ChatOptions` are never mutated. The input estimate uses an
    `IAiTokenEstimator` when the pipeline offers one and one token per four characters otherwise:
    a runaway-input guardrail, never a billing figure.
  - **`AiUsageMeter` + `UsageRecordingChatClient`**: the counters `mmca.ai.input_tokens` and
    `mmca.ai.output_tokens` on the meter `MMCA.Common.AI`, tagged `model`, `prompt_name`,
    `prompt_version` and `provider`, read from the provider-reported `ChatResponse.Usage` (and from
    the `UsageContent` item on the streaming path). The meter is created through `IMeterFactory` and
    never disposed by its holder.
  - **`services.AddMmcaChatClient(configuration)`**: binds and validates the section and, when
    enabled, registers one `IChatClient` built outermost-first as
    `Bounded -> UsageRecording -> [DistributedCache] -> OpenTelemetry -> Logging -> provider`. The
    provider client is Anthropic's official .NET SDK adapted with its own
    `Microsoft.Extensions.AI.AnthropicClientExtensions.AsIChatClient`. Caching is added only when
    `EnableCache` is set AND the host registered an `IDistributedCache`; OpenTelemetry publishes
    under the source `MMCA.Common.AI` and enables sensitive data only in Development (the same gate
    `Persistence:EnableSensitiveDataLogging` uses, failing closed). When `Enabled` is false it
    registers no `IChatClient` at all, so consuming code gates on `GetService<IChatClient>()` rather
    than on a flag. A second overload,
    `AddMmcaChatClient(configuration, Func<IServiceProvider, IChatClient>)`, supplies the innermost
    client for a test or a future provider and is what the Anthropic overload calls.
  - The package takes **no MMCA.Common project reference** (Microsoft.Extensions.AI and Anthropic
    only), and nothing in the framework references it: adopting it is one `PackageReference` and one
    configuration section, and a host that does neither is unaffected.
- **`AiDependencyIsolationTestsBase`** (MMCA.Common.Testing.Architecture): two fitness functions
  holding the model boundary in both directions. No layer outside Infrastructure may name a
  language-model SDK type (`Anthropic.*`, `Microsoft.Extensions.AI*`, `OpenAI.*`, `Azure.AI.*`), and
  no layer outside Infrastructure may reference `MMCA.Common.AI`. `MMCA.Common.LayerEnforcement
  .targets` carries the compile-time half.
- **Automatic EF query tags.** Every statement the repositories generate now names the code path that
  issued it: `spec:<SpecificationName>` from `SpecificationEvaluator`, `keyset:<SortKey>` from the
  seek-paging path, and the ambient use case from the new `QueryTagScope` (an `AsyncLocal` scope the
  logging decorators open), so a statement captured in a query store reads
  `handler:GetActiveSpeakersQuery spec:ActiveSpeakersSpec` instead of being one more anonymous SELECT.
- **Development-only sensitive-data logging.** `Persistence:EnableSensitiveDataLogging` (default
  `false`) asks EF to render parameter values into logs and exception messages, and is honored only
  when `IHostEnvironment.IsDevelopment()` is also true (an unregistered environment counts as not
  Development). Pair it with `Logging:LogLevel:Microsoft.EntityFrameworkCore.Database.Command` set to
  `Information` in `appsettings.Development.json`.
- **`builder.OwnsAddress(...)`** beside `OwnsMoney` in `EntityTypeBuilderExtensions`: maps an
  `Address` value object to the six columns every existing configuration declares by hand
  (`AddressLine1`, `AddressLine2`, `AddressCity`, `AddressState`, `AddressZipCode`,
  `AddressCountry`), with an optional column prefix for a second address on the same owner. Adopting
  it is a zero-diff model change, so no consumer needs a migration.
- **`IntegrationEventPayloadPurityTestsBase`** (MMCA.Common.Testing.Architecture): two fitness
  functions holding the ADR-010 line that integration events are the public contract and domain
  events are not the public API. Every concrete integration event must ship from a `*.Shared`
  assembly, and no property on its wire shape may reach a type declared in a `*.Domain` assembly,
  including through a nested payload record.
- **`IRawSqlQueryExecutor`** (MMCA.Common.Application), the sibling of `IQueryableExecutor` for the
  reads LINQ cannot express (window functions, recursive CTEs, vendor-specific operators). Both entry
  points, `QueryAsync<T>` and `QuerySingleOrDefaultAsync<T>`, take a `FormattableString` and nothing
  else, so a concatenated statement does not compile against them and every interpolation hole reaches
  the server as a command parameter: injection is a compile error rather than a review item, and the
  statement text stays stable so the server keeps its cached plan. `T` may be a scalar or an unmapped
  DTO. The EF implementation is registered scoped beside `IQueryableExecutor` and runs the statement on
  the host's default physical source through the scope's own `IDbContextFactory` context, so it shares
  the caller's connection and any transaction an `ITransactional` command opened. A host whose default
  source is Cosmos DB gets a `NotSupportedException` naming the engine.
- **`RawSqlConventionTestsBase`** (MMCA.Common.Testing.Architecture): bans `FromSqlRaw`,
  `SqlQueryRaw`, `ExecuteSqlRaw` and `ExecuteSqlRawAsync` in module code (the interpolated siblings
  stay allowed), by the same source scan `RawQueryableConventionTestsBase` uses, with the same
  `AllowedFiles` ratchet.
- **`DeleteBehaviorConventionTestsBase`** (MMCA.Common.Testing.Architecture): two fitness functions
  over a finalized EF model. Every foreign key that cascades must carry
  `MMCA:DeleteBehaviorSource = Explicit` (somebody chose it), and every foreign key the convention
  stamped `Convention` must restrict. Subclass it with `dbContext.Model` and point it at a relational
  model.
- **Generated-SQL learning tests for keyset paging** (`KeysetQueryBuilderSqlTests`), pinning the
  `ORDER BY` shape with its identifier tie-break, the forward and backward seek predicates, and the
  parameterization; plus `SpecificationEvaluatorTests` coverage that the collection-include split
  query is applied when a collection navigation is included and not otherwise.

### Changed

- **Breaking (schema): relationships restrict by default.** `RestrictDeleteByDefaultConvention` runs
  at model finalization on every relational engine and sets `DeleteBehavior.Restrict` on every foreign
  key no entity configuration configured, then stamps each foreign key with
  `MMCA:DeleteBehaviorSource` (`Explicit`, `Convention` or `Ownership`) so a finished model can be
  audited. EF's own default is the opposite posture: a required relationship cascades, so deleting a
  parent deletes its children in the database, below the aggregate's invariants, below the soft-delete
  filter and below the domain events the framework raises, without anybody writing that down. Optional
  relationships move too, from `ClientSetNull` (which blanks the column of whichever children happen to
  be loaded and leaves the rest untouched) to `Restrict`. Ownership foreign keys keep their cascade
  untouched, and a behavior anybody configured (fluent `OnDelete` or `[DeleteBehavior]`) is kept
  exactly as configured: the convention supplies a default, it never overrides a decision. **Consumer
  action:** every relational database in every consumer needs one migration (the generated
  `DropForeignKey`/`AddForeignKey` pair per changed relationship, plus the annotation in the model
  snapshot); review each dropped cascade first and opt back into the ones the business wants with
  `.OnDelete(DeleteBehavior.Cascade)` and a one-line reason beside it. Nothing MMCA.Common itself maps
  changes: the framework's own tables (outbox, inbox, internal commands, scheduler, audit trail,
  refresh sessions, permission grants, notifications) declare no relationships between each other, so
  the framework contributes no migration of its own. A no-op for Cosmos DB, which has no foreign key
  constraints to restrict. See [UPGRADING.md](UPGRADING.md).
- **Breaking (model): the internal `ValReturn<T>` keyless entity is gone.** `ApplicationDbContext`
  registered four keyless `ValReturn<bool|int|DateTime|string>` types mapped to no table or view, as
  the landing shape for raw scalar SQL. Nothing in the framework or in any consumer ever queried one,
  and `IRawSqlQueryExecutor` (above) is the supported replacement, so the type and its four
  registrations are removed. **Consumer action:** none at runtime, but the next migration a consumer
  scaffolds will drop the four keyless entity entries from its model snapshot. That is a snapshot-only
  diff with no schema operations: no table, view, column or index existed for them.
- **Keyset cursor boundaries are now query parameters, not inlined literals.** The seek predicate
  built the boundary values with `Expression.Constant`, which every provider translates as a literal,
  so each page of each cursor produced its own statement text: no plan reuse, and a miss in EF's
  compiled-query cache on every page. Values are now lifted the way a captured local is, leaving the
  statement identical across pages.
- **`AddTrustedCallerHeader` composes its handler outermost.** It appended the handler, which put the
  origin gate inside whatever `AddServiceDefaults` had registered. Aspire's service-discovery handler
  rewrites the request authority mid-pipeline, so a host whose `Api:ApiEndpoint` is a discovery name
  (`https+http://gateway`) presented the resolved authority to a gate configured with the unresolved
  one and silently lost the gateway rate-limit exemption. The gate now always judges the authority the
  host configured, independently of registration order. No deployment configures a discovery name
  today, so nothing regressed in practice.

## [1.191.0] - 2026-09-10

### Added

- **The client half of the gateway trusted-caller exemption.**
  `services.AddTrustedCallerHeader(configuration)` (MMCA.Common.UI.Web) presents the deployment's
  trusted-internal-caller secret on a server-rendered host's server-to-server calls, so they take
  the gateway's no-limiter partition instead of collapsing every visitor into one client-IP window.
  The gateway edge limiter already read `GatewayRateLimiting:TrustedCallerHeaderName` and
  `GatewayRateLimiting:TrustedCallerSecret`; the same section now configures both ends, and each
  host stopped needing its own copy of the client side.
- **Narrow by construction.** The public `TrustedCallerHandler` (a `DelegatingHandler` in
  `MMCA.Common.UI.Web.Security`) is composed onto every `HttpClient` the host creates, because the
  call that suffers most from the per-IP collapse is the cookie-session token refresh, whose client
  the framework creates under a name a host has no supported way to reach. Breadth costs nothing
  because the handler stamps only a request whose scheme, host and port match the gateway origin
  (`Api:ApiEndpoint`), as exactly one header value: a client later pointed at a third party cannot
  be handed the bypass by accident.
- **Opt in, and server side only.** With no secret configured (the local and CI default) the call
  registers nothing at all and every request stays rate limited exactly as it is today; the same is
  true when the header name is blank or the API endpoint is not an absolute URI. The secret exempts
  a component the deployment ships, never a visitor's browser, so it must reach the SSR host alone,
  from a secret store or the environment (`GatewayRateLimiting__TrustedCallerSecret`), never a
  checked-in `appsettings` file and never client-side code.
- **Consumer note.** A host that hand-rolled this can delete its local copy and call
  `AddTrustedCallerHeader(builder.Configuration)` instead. MMCA.Store's settings move from its own
  `TrustedCaller:*` section to `GatewayRateLimiting:*` (`TrustedCaller:Secret` becomes
  `GatewayRateLimiting:TrustedCallerSecret`, `TrustedCaller:HeaderName` becomes
  `GatewayRateLimiting:TrustedCallerHeaderName`), which is a deployment-configuration rename:
  the environment variable `TrustedCaller__Secret` becomes
  `GatewayRateLimiting__TrustedCallerSecret`.

## [1.190.0] - 2026-09-10

### Added

- **Strongly typed identifiers, opt in** (ADR-115). `IStronglyTypedId<TSelf, TValue>` in
  `MMCA.Common.Shared.Identifiers` makes a wrapper struct a two-line declaration
  (`public readonly record struct OrderId(int Value) : IStronglyTypedId<OrderId, int>` with
  `public static OrderId From(int value) => new(value);`): the interface supplies
  `IParsable<TSelf>` through default implementations and `StronglyTypedId` carries the parse and
  reflection helpers. `int`, `long`, `Guid` and `string` are supported end to end. The primitive
  identifier aliases stay the default (ADR-048/ADR-085), and no framework or consumer type adopts a
  wrapper.
- **One call is the whole opt-in**: `services.AddStronglyTypedIds(typeof(OrderId).Assembly)` scans
  for declared wrappers, registers a `StronglyTypedIdRegistry`, and registers a
  `StronglyTypedIdTypeConverter<TSelf, TValue>` per wrapper so MVC binds `GET /orders/42` and
  `filters[Id].value=42`. `ApplicationDbContext.ConfigureConventions` turns that registry into a
  pre-convention EF type mapping, so every wrapped property persists as its primitive on SQL Server,
  PostgreSQL, SQLite and Cosmos, and a wrapped `int` key keeps its store-generated strategy.
- **Every boundary is covered**: `StronglyTypedIdJsonConverterFactory` (registered by `AddAPI`)
  serializes a wrapper as the bare primitive; `StronglyTypedIdValueConverter<TSelf, TValue>` plus
  `StronglyTypedIdValueComparer<TSelf>` map it in EF Core; `StronglyTypedIdSchemaTransformer` and
  `StronglyTypedIdParameterTransformer` (registered by `AddCommonOpenApi`) document it as the
  primitive; `QueryFilterService` resolves a filter strategy for a wrapped column with no
  registration call; and `StronglyTypedIdMappings<TSelf, TValue>` gives Mapperly the two conversions
  a primitive-carrying DTO needs, through `[UseStaticMapper]`. Adopting a wrapper is therefore
  neither a wire change nor a migration.
- **A fitness rule holds the shape**: `StronglyTypedIdsAreReadonlyRecordStructs`, exposed by
  `StronglyTypedIdTestsBase`, fails a wrapper that is not a readonly record struct or that carries
  instance state beyond the wrapped value. It passes vacuously in every repo today, by design.
- **PostgreSQL is a first-class engine** (ADR-113). `DataSource.PostgreSQL` joins the engine enum,
  `PostgreSQLDbContext` is its sealed per-engine context (ADR-006), and
  `EntityTypeConfigurationPostgreSQL<TEntity, TIdentifierType>` is the configuration base an entity
  derives from. A host opts in with `ConnectionStrings:PostgreSQLConnectionString` (or
  `DataSources:<Name>:PostgreSQLConnectionString`) plus the optional `PostgreSQLMigrationsAssembly`
  in either section; a PostgreSQL source that names no migrations assembly is created via
  `EnsureCreated` instead of migrated, which is the SQLite rule rather than the SQL Server one.
  `DesignTimeDbContextHelper.CreatePostgreSQL(args, configure)` scaffolds migrations for it, and
  per-tenant routing takes `Tenancy:Tenants:<id>:DataSources:<source>:PostgreSQLConnectionString`.
- **PostgreSQL keeps the SQL Server mapping**: a table per entity inside the module schema and the
  framework's PascalCase identifiers, so moving an entity between the two engines is a
  configuration-base change with no body edits. No `snake_case` convention is imposed; a consumer
  that wants one adds a naming plugin in its own host.
- **Timestamps are UTC by construction.** Every `DateTime` in a PostgreSQL model maps to
  `timestamp with time zone` through `UtcDateTimeConverter`, so an unzoned or local value cannot
  reach Npgsql and throw at save time. The process-wide `Npgsql.EnableLegacyTimestampBehavior`
  switch is deliberately not used.
- **Readiness and AppHost wiring**: `AddInfrastructureHealthChecks()` registers a `postgresql` check
  for every declared PostgreSQL database, and `WithPostgreSQLDataSource(database, logicalName)` in
  `MMCA.Common.Aspire.Hosting` wires a service project to its own `PostgresDatabaseResource`,
  injecting `DataSources__{logicalName}__PostgreSQLConnectionString`.
- **Internal commands: durable deferred work on the outbox's machinery.**
  `IInternalCommandScheduler.ScheduleAsync(command, runAt)` (and a `TimeSpan delay` overload) writes an
  `InternalCommandMessage` row through the caller's own unit of work, so scheduling inside an
  `ITransactional` command commits with the aggregate change and a rollback schedules nothing. Mark a
  command with `IInternalCommand`; it keeps its ordinary `ICommandHandler<TCommand, Result>`.
- `InternalCommandProcessor` (hosted) claims due rows with a lease, executes each in a fresh DI scope by
  resolving the DECORATED handler registration, and applies exponential backoff with jitter before
  dead-lettering. The scheduling user, tenant and correlation id are captured on the row and restored for
  the execution, so an `IRequiresPermission` command runs deferred with the same authorization answer and
  the same audit stamps it would have had inline. `InternalCommandCleanupService` purges on retention.
- `IInternalCommandAdministration` (`CountPendingAsync`, `ListDeadLettersAsync`, `RequeueAsync`,
  `PurgeProcessedAsync`) is the operator surface, mirroring `IOutboxAdministration`.
- Configuration section `InternalCommands`: `Enabled` (default `true`), `BatchSize`, `MaxAttempts`,
  `PollingIntervalSeconds`, `ProcessingDelaySeconds`, `LeaseSeconds`, `RetryBackoffBaseSeconds`,
  `MaxRetryBackoffSeconds`, `RetentionDays`, `DeadLetterRetentionDays`, `CleanupIntervalHours`,
  `DataSource`, `DatabaseName`. Metrics land on the `MMCA.Common.InternalCommands` meter, and the
  `InternalCommandPoll` span is suppressed from telemetry export like the outbox poll.
- **Consumer action: one migration per relational data source.** The `InternalCommands` table is mapped
  into every relational source unconditionally (the outbox's posture, so the `Enabled` flag is never a
  migration). Run `dotnet ef migrations add AddInternalCommands` per source and apply it before upgrading
  a deployed host. Optional `[InternalCommandName("...")]` gives a command a stable stored identity that
  survives a rename, namespace move, or assembly move.
- **Two-factor authentication (TOTP), opt-in.** `AddTwoFactorAuthentication(config)` registers
  `ITwoFactorService` (RFC 6238 secrets, codes, provisioning URIs and hashed single-use recovery
  codes, over `Otp.NET` in Infrastructure only) and `ITwoFactorAuthenticator`, bound from
  `Authentication:TwoFactor` (`Issuer`, `Digits`, `PeriodSeconds`, `VerificationWindowSteps`,
  `RecoveryCodeCount`). The consumer supplies `ITwoFactorStore` over its own `User`, which exposes
  `ITwoFactorUserState`. `AuthenticationServiceBase` takes the authenticator as an OPTIONAL
  constructor argument, answers `Authentication.TwoFactorRequired` when an enrolled account sends no
  code, and stamps the `amr`-style `AuthClaimTypes.MultiFactor` (`mfa`) claim when one verifies;
  `LoginRequest.TwoFactorCode` carries the code. Handler bases:
  `BeginTwoFactorEnrollmentHandlerBase`, `ConfirmTwoFactorEnrollmentHandlerBase`,
  `DisableTwoFactorHandlerBase`, `RegenerateRecoveryCodesHandlerBase`.
- **`IRequiresMfa` marker.** Commands and queries carrying it are denied with
  `Authorization.MultiFactorRequired` unless the principal holds the `mfa` claim, enforced by the
  existing authorization decorators through the new shared `AuthorizationGate`.
- **Email confirmation, opt-in.** `AddEmailConfirmation(config)` registers
  `IEmailConfirmationTokenService` on the password-reset design (hashed at rest, single use, attempt
  cap, per-address throttle), bound from `Authentication:EmailConfirmation` (`ConfirmationUrl`,
  `TokenLifetimeMinutes`, `RequireConfirmedEmail`, default false). Handler bases
  `SendEmailConfirmationHandlerBase` and `ConfirmEmailHandlerBase`; a `User` implementing
  `IEmailConfirmableUser` is refused at sign-in with `Authentication.EmailNotConfirmed` once the flag
  is on. The existing `IEmailSender` is reused; no new mail abstraction ships.
- **Stored permission grants, opt-in.** `AddStoredPermissionGrants(config)` layers a
  `PermissionGrant` table (mapped by `ApplyPermissionGrantConfiguration`) over the compiled
  `IPermissionRegistry` through the `LayeredPermissionRegistry` decorator, with a per-role
  `IMemoryCache` snapshot, explicit `IPermissionGrantCacheInvalidator` invalidation and an interval
  refresh (`Authentication:PermissionGrants:CacheSeconds`, `DataSourceName`, `KnownRoles`). Stored
  grants union with the compiled layer and never deny, so no data edit can remove a compiled-in
  capability. The authorization decorators' contract is unchanged.
- **Administration controller bases, opt-in.** `UsersAdminControllerBase<TUserDto>` (paged list, get,
  lock, unlock, set roles) over a consumer-supplied `IUserAdministrationService<TUserDto>`, and
  `RolesAdminControllerBase` (list roles, get role, set stored permissions) over
  `IRoleAdministrationService`, which `AddStoredPermissionGrants` fills in with a shipped
  implementation. Both are gated on the new `AdministrationPermissions.ManageUsers` /
  `AdministrationPermissions.ManageRoles` constants.
- **New package `MMCA.Common.Testing.Aspire`: AppHost integration testing** (ADR-117). It closes the
  one layer nothing else executes. A solution build never runs an AppHost, and every in-process test
  tier boots hosts directly through `WebApplicationFactory`, bypassing the orchestration, so a
  renamed resource, an unresolvable reference or a `WaitFor` cycle is invisible to the compiler and
  to every other tier.
- `AppHostFixtureBase<TAppHost>` is an xUnit v3 collection fixture that builds the AppHost through
  `DistributedApplicationTestingBuilder`, starts it, and waits for readiness PER RESOURCE inside one
  shared budget: healthy where the resource carries a health check, `Running` where it carries none,
  and a `TimeoutException` naming the resource when the budget runs out. Virtual hooks are
  `ConfigureBuilder`, `ConfigureOptions` (dashboard off, unsecured transport allowed),
  `ResourcesToAwait` (default: every project resource), `Budget` (`AppHostReadinessBudget`, five
  minutes each), `RequiredEnvironment`, and `SuppliesE2eRsaKeys`.
- `AppHostTestBase<TFixture>` adds `CreateHttpClient`, `GetConnectionStringAsync`,
  `CreateBearerToken` (signed with the collection's ephemeral key, reusing `JwtTokenGenerator`), and
  typed assertions for the framework's wiring contracts: `AssertHealthyAsync`, `AssertAliveAsync`,
  `AssertReadyAsync`, `AssertJwksAsync` (at least one RSA key), `AssertH2cAsync` (exact HTTP/2 with
  prior knowledge on the cleartext endpoint) and `AssertDataSourceAsync` (the
  `DataSources__<name>__<Engine>ConnectionString` routing key is present and parses).
- Preconditions are a SKIP with a reason, never a wedge: `AppHostEnvironmentGate` evaluates an opt-in
  variable (`MMCA_APPHOST_TESTS`), `DockerAvailability` and `DeveloperCertificateAvailability`, and
  the fixture reports `IsAvailable` / `SkipReason` for the test class to skip on.
  `EphemeralRsaKeyPair` mints an RS256 keypair into `E2E_JWT_PRIVATE_KEY_PEM` /
  `E2E_JWT_PUBLIC_KEY_PEM` when they are absent, which is the channel `WithE2eRsaKeys()` forwards to
  an Identity resource: without key material such a host answers every request, liveness probe
  included, with a 500 and never turns healthy.
- CI gains an advisory `apphost-testing` job (ubuntu, code-guarded, `continue-on-error`) that runs
  the tier against an in-repo sample AppHost with `MMCA_APPHOST_TESTS=1`. The sample AppHost, its
  sample service and the AppHost-backed test project sit outside `MMCA.Common.slnx`, so the
  solution-wide unit loop neither builds nor discovers them.
- Consumer step: `EFPermissionGrantStore` hard-deletes a revoked grant, and `InternalCommandCleanupService` plus
  `InternalCommandAdministration` purge processed and dead-lettered rows, so a
  consumer that runs the shared `SoftDeleteEnforcementTests` adds those three types to its `AllowedHardDeleteTypes`
  when it takes this release (Common's own allowlist already carries it).

## [1.189.0] - 2026-09-08

### Changed

- Dependency sweep (2026-09-08 NuGet audit): AngleSharp 1.8.0, bunit 2.10.3, Google.Protobuf 3.36.1,
  Grpc.Tools 2.83.0, Meziantou.Analyzer 3.0.228, MAUI 10.0.101, Microsoft.Extensions.Caching.StackExchangeRedis
  10.0.11, MinVer 8.0.0, Scalar.AspNetCore 2.17.3, Testcontainers 4.15.0. Held on purpose: MassTransit 8 (v9 is
  commercial), SixLabors.ImageSharp 3 (v4 keeps the Six Labors Split License), Microsoft.OpenApi 2 (ASP.NET Core
  10 OpenAPI caps it below 3), Xamarin.Firebase.Messaging 124 and Xamarin.AndroidX.Biometric 1.1.0.30 (newer
  bindings lift AndroidX Core past what MAUI 10.0.101 allows, NU1608).

## [1.188.0] - 2026-09-07

### Changed

- **Breaking (behaviour, not compile):** four defaults moved to the secure side. Consumers upgrading
  from 1.187.0 read [UPGRADING.md](UPGRADING.md) section 1.188.0 before deploying: (1) the fallback
  authorization policy is on, so an endpoint or proxied gateway route that declares nothing now
  requires an authenticated caller; (2) client sort, filter and lookup keys resolve against the DTO
  contract and an entity-only name returns 400; (3) `Application:Namespace` prefixes cache keys,
  lock keys, the SignalR backplane channel and the message-bus endpoint prefix when those are unset
  (an existing deployment sets `MessageBus:PreserveDefaultEndpointNames=true` to keep its queue
  names, since the formatter change means no prefix value reproduces the old names);
  (4) `Smtp:EnableSsl` unset means TLS on outside Development. Also: a client-supplied
  `Content-Type: application/grpc` no longer bypasses the global limiter or HTTPS redirection,
  anonymous hub traffic is metered per IP, `/health` and `/health/ready` are cached for
  `HealthChecks:CacheSeconds`, and `DeepLinkDispatcher.Publish` throws on a non-app-relative route.

### Security

- **SEC-Common-01 (Critical): an empty stored password hash no longer verifies against any password.**
  `PasswordHasher.VerifyPassword` rejects credential material it never produced (anything other than a
  64-byte hash over a 32-byte salt), `AuthenticationServiceBase.LoginAsync` refuses password login for
  an account with no stored credential, and `ChangePasswordHandlerBase` refuses to treat such an
  account's current password as provable.
- **SEC-Common-02: changing or resetting a password evicts every live refresh session.**
  `ChangePasswordHandlerBase` and `ResetPasswordHandlerBase` take an optional `IRefreshSessionStore`
  (and `TimeProvider`) and revoke the account's un-revoked sessions after a successful save, so a
  stolen refresh chain dies with the old credential.
- **SEC-Common-05: the login account-state gate runs after the password check.** A caller who cannot
  prove the password gets the generic `Auth.InvalidCredentials` answer whatever the account's state
  is, and a wrong password against a gated account now counts toward the lockout.
- **SEC-Common-16: an endpoint that declares no authorization requires an authenticated caller.**
  `AddAuthorizationPolicies()` registers a fallback authorization policy; framework and static
  surfaces (Blazor framework files and circuit, static asset roots, health probes, well-known
  documents) are exempt by path prefix, and the documented opt-out is
  `AddAuthorizationPolicies(options => options.Enabled = false)`. The framework's own anonymous
  endpoints (`OAuthControllerBase` challenge and completion actions, the credential and landing pages
  in `MMCA.Common.UI`, the Aspire health endpoints) declare `[AllowAnonymous]`.
  **Adopting this is a behaviour change for hosts:** a YARP gateway's public routes need
  `"AuthorizationPolicy": "anonymous"` in route config (proxied routes carry no metadata of their
  own), and any controller or minimal-API endpoint meant to stay public needs `[AllowAnonymous]` /
  `.AllowAnonymous()`. A Blazor page is unaffected at the component level: `AuthorizeRouteView` reads
  attributes and ignores the fallback policy.
- **SEC-Common-17: the output-cache bypass reads roles the way the permission handler does.**
  `ClaimsPrincipalExtensions.GetRoleValues`/`HasRole` is the one role read (`ClaimTypes.Role`,
  `role`, `roles`, case-insensitive), so a privileged caller under an unmapped claim type can no
  longer have an elevated response stored under the shared public cache key.
- **SEC-Common-18: live-channel subscription can be gated.** `NotificationHub` consults an optional
  `IChannelJoinAuthorizer` after the channel-key shape check; a host publishing anything that is not
  public to every signed-in user registers one.
- **SEC-Common-46: the public output-cache key varies by the resolved tenant**, so a multi-tenant host
  cannot serve one tenant's rows to another from a shared entry.
- **SEC-Common-78: login pays the same key-derivation cost whether or not the address has an account**,
  closing the response-time membership oracle.
- **SEC-Common-85: an OAuth completion is bound to the flow this client started.**
  `OAuthFlowStateStore` mints a per-attempt value before the challenge, the challenge and completion
  endpoints round-trip it, and `OAuthComplete` drops a code that arrives without a matching local
  attempt, so a deep-linked completion cannot force sign-in as the attacker's account.
- **SEC-Common-86: offline snapshots do not survive sign-out.** `ILocalCacheStore.ClearAsync()` wipes
  the device-local document cache and `AuthUIService` calls it at logout and when a session can no
  longer be refreshed; `OfflineFirstPageSnapshot` takes an optional user scope folded into its key.
- **SEC-ADC-03: the anonymous-endpoint fitness gate can see undecorated endpoints.**
  `AnonymousEndpointTestsBase` enumerates every concrete controller and routable page that carries no
  authorization attribute at all and asserts it against an allow-list, opt-in per repo via
  `RequireExplicitAuthorizationDecision` (MMCA.Common holds itself to it).
- **SEC-ADC-67: the biometric app lock re-arms on resume.** `IAppLifecycleNotifier` reports the
  background interval and `BiometricGate` re-locks when the app was away longer than `ReLockAfter`
  (30 seconds by default); MAUI heads wire it with `window.AttachMmcaAppLifecycle(services)`.
- **SEC-Store-22: the password-reset link carries its token in the URL fragment**, which browsers never
  send to a server, so a live single-use token stays out of ingress access logs, request telemetry and
  the `Referer` header. `ResetPassword` reads it from `location.hash` and scrubs it, and
  `/reset-password` and `/auth/oauth-complete` answer with `Referrer-Policy: no-referrer` and
  `Cache-Control: no-store`.
- **SEC-Common-24: a lookup projects only fields the response contract declares, and is capped.**
  `EntityQueryService.GetAllForLookupAsync` resolves `nameProperty` through the new
  `LookupNameContract` (defaulting to the DTO's own property names, narrowable with
  `QueryFieldContract.ForNames`) and answers 400 for anything else, and
  `EFReadRepository.GetAllForLookupAsync` applies `EntityQueryPipeline.MaxUnboundedResultLimit`,
  the one read that never entered the pipeline enforcing it.
- **SEC-Common-25 / SEC-ADC-09: dynamic sort columns and filter keys resolve against the response
  contract, not the entity.** `EntityQueryService.FieldContract` defaults to
  `QueryFieldContract.For<TEntityDTO>()` and flows through `EntityQueryParameters` into
  `QueryFieldService.ApplySorting` and `QueryFilterService.ApplyFilters`/`ValidateFilters` (new
  overloads; the existing signatures are unchanged and keep the old behaviour). A key the map does
  not cover must name a contract field, and a dotted path the server did not author is refused, so a
  caller can neither order a public page by a redacted column nor turn a list endpoint into an
  inference oracle over the object graph.
  **Adopting this is a behaviour change:** a client key naming a field only the entity carries now
  answers 400. Add the field to the DTO, map it in `DTOToEntityPropertyMap`, or override
  `FieldContract` (returning `null` restores entity resolution).
- **SEC-Store-13: a navigation path is capped at `QueryFieldContract.MaxNavigationDepth` (3)
  segments**, whoever authored it, so a self-referencing segment repeated hundreds of times cannot
  become that many LEFT JOINs from one anonymous request.
- **SEC-Store-14: the lookup-selector cache is keyed on the property's canonical name and bounded.**
  Every case permutation of a real column used to mint its own never-evicted entry; they now collapse
  onto one, and past 512 entries the selector is built per request.
- **SEC-Common-28: image decoding has a pixel and dimension ceiling.**
  `ImageSharpImageProcessor` reads the header with `Image.IdentifyAsync` and refuses anything past
  `MaxDecodedPixels` (50 MP) or `MaxDecodedDimension` (20000) as `Image.TooLarge`, before the frame
  buffer a decompression bomb declares is ever allocated; the decoded frame is re-checked.
- **SEC-Common-37: a caller-scoped query cache key includes the caller.** `CachingQueryDecorator`
  appends the target user to the key for a query that implements `IUserScopedRequest`, so one
  caller's rows are not served to another from a shared entry; the new `ISharedQueryCache` marker
  opts a genuinely public result back out. The segment is a suffix, so prefix invalidation still
  clears every caller's copy.
- **SEC-Common-44: the gRPC rate-limit and HTTPS-redirect exemptions no longer trust a request
  header.** `IsRateLimitBypassed` keys on gRPC endpoint metadata (produced by routing from the
  server's own `MapGrpcService` registrations), and the HTTPS-redirect skip keys on the negotiated
  protocol via `MiddlewarePipelineBuilder.IsCleartextHttp2`. Stamping
  `Content-Type: application/grpc` on ordinary requests no longer switches off the per-user cap or
  the redirect.
- **SEC-Common-53: shared Redis and broker resources are namespaced per application by default.**
  `ApplicationNamespace.Resolve` derives one namespace from `Application:Namespace`, falling back to
  the host application name, and it now defaults `Cache:KeyPrefix` (and so the distributed-lock
  keyspace), the SignalR Redis backplane `ChannelPrefix` and `MessageBus:EndpointPrefix`.
  **Adopting this changes resource names:** cache keys and lock keys gain a prefix (a cold cache
  after deploy), the backplane moves channel, and unset `EndpointPrefix` now yields prefixed queue
  names. Set `Application:Namespace` explicitly where two hosts of the same application must share a
  keyspace, and drain old broker queues on cutover.
- **SEC-Common-54: SMTP TLS is on by default outside Development.** `SmtpTransportSecurity` resolves
  `EnableSsl` in the `RequireHttpsMetadata` three steps (explicit `Smtp:EnableSsl`, then secure
  outside Development) and logs one startup warning when a deployed host disables it for a
  configured relay, so an adopter who omits the key no longer authenticates in the clear on the path
  that carries password-reset tokens.
- **SEC-Common-71 / SEC-ADC-17: `/health` and `/health/ready` serve a cached report.**
  `CachedHealthReportProvider` runs the dependency probes at most once per
  `HealthChecks:CacheSeconds` (default 5) with single flight, so an anonymous flood on these
  rate-limit-exempt paths costs one probe round per window instead of one per request. `/alive` is
  unchanged and still uncached.
- **SEC-ADC-25: anonymous hub traffic is metered and a hub connection is capped per user.** The
  service-side global limiter partitions anonymous requests to `RateLimiting:HubPathPrefixes`
  (default `/hubs`) per client IP at `AnonymousHubPermitLimit` (default 60/min) instead of exempting
  them, so an edge that bypasses `/hubs` is now covered service-side; `NotificationHub` refuses a
  connection past `PushNotifications:MaxConnectionsPerUser` (default 20).
- **SEC-Common-77: an If-Match precondition is enforced even when only child rows changed.**
  `IWriteRepository.TouchConcurrencyToken` (a default no-op, implemented by `EFRepository`) marks an
  otherwise-`Unchanged` aggregate root as modified under a conditional write, so the save always
  emits a root UPDATE carrying the caller's token and a stale one answers 412 instead of silently
  discarding a concurrent edit.

### Added

- **`DeepLinkDispatcher.Publish` validates the route shape.** Only a single-leading-slash
  app-relative path with no scheme, backslash or control character is accepted, so a hostile explicit
  intent on a native head cannot publish `//attacker.example/p` and have the web view resolve it
  protocol-relative off the app origin. `IsAppRelativeRoute` is public for a head that wants the same
  check earlier.
- **A trusted-internal-caller exemption for the gateway rate limiter.**
  `GatewayRateLimitingSettings.TrustedCallerSecret`/`TrustedCallerHeaderName` generalize the
  synthetic-traffic bypass, so a server-rendered UI host's back-end calls (token refreshes above all)
  are not collapsed into one client-IP partition. Off unless the secret is configured, compared in
  constant time, single-valued header only.
- **`IConcurrencyConflictDetector` and `EfCoreConcurrencyConflictDetector`**, beside
  `IUniqueConstraintViolationDetector`: a handler that claims work by writing a row can recognise
  losing that claim without catching `DbUpdateConcurrencyException` in the Application layer.
  Registered by `AddInfrastructure` with `TryAdd`.

## [1.187.0] - 2026-09-06

### Fixed

- **`MainLayout` clips horizontal page overflow at every width** (`MMCA.Common.UI`). `.page` now
  carries `overflow-x: clip` in its base rule instead of only inside the desktop breakpoint. An
  absolutely positioned descendant parked off-screen to the right (an app's closed temporary
  drawer, 100vw wide on phones) otherwise extends the document's scrollable width, and mobile
  Chrome widens the layout viewport to match while the visual viewport stays at device width, so
  every viewport-fixed element centered with `left: 50%` (the MudBlazor snackbar and dialog
  containers) lands at the right screen edge, clipped. Reproduced and verified against MMCA.Store
  production in Pixel 7 emulation (`window.innerWidth` 824 to 412 with the rule in place).
  `clip`, not `hidden`, so `.page` never becomes a scroll container.

## [1.186.0] - 2026-09-05

### Changed

- **The gRPC typed-client convention now names its patterns.** `AddTypedGrpcClient<TClient>` and the
  `MMCA.Common.Grpc` class-level remarks state that the hand-written adapter over a generated client
  is the consuming module's Anti-Corruption Layer (the only place the peer's wire model is translated
  into the module's own interface contract and domain types, ADR-007), and that lifting a module out
  of the monolith follows the Strangler Fig route (ADR-008): stand the service host up beside the
  monolith, move traffic through the typed client and adapter, retire the in-process path last.
  Documentation only, no behavior change.

### Added

- **`E2ETestBase.SignOutAsync()`** (`MMCA.Common.Testing.E2E`): clicks "Sign out of your account" and
  waits until the browser has landed on `/login`, absorbing Firefox's `NS_BINDING_ABORTED` when the
  logout forceLoad is superseded by the app's own redirect. `ProfileManagementTestsBase` and
  `UserLoginTestsBase` use it; consumer suites with a hand-rolled sign-out-then-login sequence should
  switch to it.

### Fixed

- **Firefox no longer fails the shared change-password and login E2E workflows on sign-out.** Both
  bases waited for `/login` with a single `WaitForURLAsync`, which Firefox rejects with
  `NS_BINDING_ABORTED` when the logout navigation is superseded mid-flight (chromium and webkit
  follow the surviving navigation silently). The wait now goes through `SignOutAsync()` above.
- **The reference deployment sample no longer fails to deploy on a dangling secret reference.**
  `samples/deployment/main.bicep` bound the container env var
  `ConnectionStrings__SQLServerConnectionString` to `secretRef: 'sql-conn'` while declaring no
  `secrets` array and no such Key Vault secret. The template now creates the `sql-conn` Key Vault
  secret from the deployed SQL server, database and admin login, and the Container App declares it as
  a Key Vault reference (`keyVaultUrl` + the app's user-assigned identity), which is what the file
  header promised: runtime secrets in Key Vault, read via the same identity, no plaintext Container
  App secrets.

## [1.185.0] - 2026-09-03

**Breaking:** `DeleteUserHandlerBase<TUser, TCommand>` gained a required `ICacheService` constructor
parameter, in the middle of the existing pair: the signature is now
`(IUnitOfWork unitOfWork, ICacheService cacheService, ILogger logger)`. Every subclass has to inject
`ICacheService` and forward it to the base. See [UPGRADING.md](UPGRADING.md) for the mechanical fix.

### Changed

- **The soft-deleted user marker is written by the shared erasure workflow** (ADR-047). After
  `SaveChangesAsync` succeeds, and before the app's `afterCommit` tail runs,
  `DeleteUserHandlerBase` writes `SoftDeletedUserCache.MarkDeletedAsync(...)` itself, so every app
  gets the identical token-revocation window instead of one app hand-rolling it and another shipping
  none. The write is best effort: a cache fault is caught (bar cancellation) and logged as a warning,
  never turned into a failure the caller would retry against an already-erased account. It runs ahead
  of the app tail deliberately, so unbounded post-commit app work cannot stretch the window in which
  a deleted account's already-issued access token still passes the API middleware check.
- Apps that queued their own marker write on `afterCommit` should delete it; the base now writes it
  first, and a duplicate write only re-stamps the same key.

## [1.184.0] - 2026-09-03

**Breaking:** second feature-by-folder pass (rubric §5), this time over the eight flat public
namespaces the first pass left alone because every consumer imports them. Namespaces follow folders
(IDE0130), so each bucket below was split by concern; no type, member, signature, configuration key,
database object or behavior changed, and the consumer sweep is a mechanical `using` rewrite
(`Tools/Scripts/move-namespace.ps1` in the workspace applied it to ADC, Store and Helpdesk in the same
release). The full old-to-new map with every type, and the fix for a consumer outside the workspace,
is in [UPGRADING.md](UPGRADING.md).

### Changed

- **`MMCA.Common.Application.Interfaces.Infrastructure` dissolved** into `.Persistence`
  (repository, unit of work, query execution, data sources, outbox administration),
  `.Notifications` (push, native push, device registrar, live channel, recipient provider),
  `.Storage` (file storage, image processing), `.Auth` (current user, password hasher, token
  service, soft-deleted user validator) and `.Mail` (`IEmailSender`); the five names are the
  `MMCA.Common.Infrastructure` folders that implement them.
- **`MMCA.Common.Application.Interfaces`** keeps the six cross-cutting contracts (cache,
  correlation, distributed lock, scheduled job, tenant, audit trail reader) and gained `.Events`
  (event bus, upcasters, domain and integration event handlers), `.Mapping` (DTO mapper, projector,
  entity query service, `ICreateRequest`) and `.Navigation`.
- **`MMCA.Common.Application.UseCases`** keeps `CqrsContractInspector` and gained `.Contracts`
  (`ICommand`, `IQuery`, the handler interfaces, `ICommandWithRequest`), `.Markers` (the six
  decorator opt-in interfaces) and `.Crud` (the create, update, delete and child-entity handler
  bases). `UseCases.Decorators` is unchanged.
- **`MMCA.Common.Shared.Auth`** keeps the claim types, role names and `ClaimsPrincipalExtensions`
  and gained `.Requests` (the eight auth request records), `.Responses` and `.Permissions`
  (the permission registry and its builder).
- **`MMCA.Common.Shared.ValueObjects`** keeps `ValueObject` and `Enumeration` and gained
  `.Contact` (`Address`, `Email`, `PhoneNumber` and their invariants), `.Financial` (`Money`,
  `Currency`) and `.Time` (`DateRange`, `DateTimeRange`).
- **`MMCA.Common.API.Startup`** keeps the host and module extensions and gained `.Pipeline`
  (the middleware pipeline builder), `.Endpoints` (app association, JWKS, OIDC discovery, OpenAPI)
  and `.Auth` (JWT authority, insecure-metadata warning filter). Extension-method call sites
  (`MapJwksEndpoint`, ...) surface the move as CS1061, not as a missing type.
- **`MMCA.Common.Testing` dissolved** into `.Fixtures` (SQL Server, Service Bus emulator and
  cross-service fixture bases, `IntegrationTestBase`, `ProductionHostApplicationFactory`),
  `.Conformance` (the eight ADR-058 runtime contract bases) and `.Support` (JWT generator, polling,
  recording forwarder, DI assert, feature-management and rate-limiter test extensions,
  `HandlerTestBase`). `Testing.Builders` is unchanged.
- **`MMCA.Common.Infrastructure.Persistence.Outbox`** keeps `OutboxMessage` and gained
  `.Processing` (processor, finalizer, signal, metrics, event name resolver) and `.Administration`
  (administration, cleanup, disabled notice, `OutboxSettings`).
- `FolderWidthTests` in this repo now exempts only `Application/UseCases/Decorators`, its test
  twin and `Domain/Interfaces` (one concept each); the five other exemptions are gone.

### Added

- `UPGRADING.md` at the repo root: one section per breaking release, newest first, with the
  old-to-new namespace map and the mechanical fix; retro-filled for v1.183.0.

### Consumer action

- Rebuild against the new namespaces: replace each old `using` with its successors listed in
  `UPGRADING.md` (or run the workspace `move-namespace.ps1` map), let IDE0005 drop the extras, then
  add the `using` behind any CS1061 on an extension method. No configuration, database or behavior
  change.

## [1.183.0] - 2026-09-02

**Breaking:** feature-by-folder reorganization of the framework packages (rubric §5). Namespaces
follow folders (IDE0130), so the buckets below were renamed; no type, member or behavior changed, and
the consumer sweep is a mechanical `using` rewrite (`Tools/Scripts/move-namespace.ps1` in the
workspace applied it to ADC, Store and Helpdesk in the same wave).

### Changed

- **`MMCA.Common.Infrastructure.Services` and `.Settings` dissolved** into the features they
  implement or configure: `Messaging` (+ `Messaging.Consumers`), `Notifications.Push`,
  `Notifications.Live`, `Storage`, `Auth`, `Context` (current user, correlation, tenant),
  `Mail`, `Scheduling`, `Caching`, `Persistence` (+ `.DataSources`, `.AuditTrail`, `.Outbox`,
  `.Tenancy`). `NotificationHub` moved from `Infrastructure.Hubs` to `Infrastructure.Notifications`
  (it was one half of a namespace cycle with the senders that use it).
- **`MMCA.Common.UI.Services.Capabilities`** (with its `Browser` and `Fallbacks` sub-namespaces)
  regrouped by capability family: `Accessibility`, `Auth`, `DeviceStatus`, `DeviceStorage`,
  `Geo`, `Interop`, `Media`, `Navigation`, `Notifications`; each family holds the contract, the
  browser implementation and the null fallback together. `MMCA.Common.UI.Maui.Capabilities` mirrors
  the same families.
- **`MMCA.Common.UI.Services`** root grab-bag split into `Services.Api` (the typed HTTP service
  bases and `HttpResultExecutor`), `Services.Culture`, `Services.Preferences`, `Services.Navigation`
  (the public link builder joins it); `ThemeService` joined `MMCA.Common.UI.Theme`.
  `MMCA.Common.UI.Services.Auth` gained `Auth.Tokens` (token storage and refreshers) and `Auth.OAuth`.
- **`MMCA.Common.UI.Components`** split into `Components.PageState`, `Components.Lists`,
  `Components.Sharing`, `Components.Forms`, `Components.Auth`; the theme components joined
  `MMCA.Common.UI.Theme` and the culture components joined `MMCA.Common.UI.Globalization`.
  Consumer `_Imports.razor` files need the new `@using` lines (the script adds them).
- `MMCA.Common.Testing.Architecture` is folder-only reorganized (`Rules/{Topic}/`, `Bases/{Topic}/`);
  its namespace is unchanged, it stays the flat public surface consumers subclass (ADR-015).
- The accepted `MMCA.Common.Infrastructure` namespace cycle allowance names `Messaging` where it
  named the dissolved `Settings` (same three-node component, same edges, see `NamespaceCycleTests`).

### Added

- **Folder-width fitness rule** (`ArchitectureRules.FoldersStayNarrow` + `FolderWidthTestsBase`,
  rubric §5): a folder under `Source/` or `Tests/` holds at most 12 direct code files (a Razor
  component with its code-behind and resx counts once; `Migrations/`, MAUI `Platforms/` and
  `Resources/` are skipped; a repo lists its own documented exemptions). Every repo subclasses it,
  so the layout is a CI merge gate like the other layout rules.

### Consumer action

- Rebuild against the new namespaces: run the workspace `move-namespace.ps1` maps or fix the
  `using` lines the compiler reports. No configuration, database or behavior change.

## [1.182.0] - 2026-09-02

Cost release: health-probe traces stay out of Application Insights / Log Analytics by default. No
consumer action is required at bump time; hosts that want to see their own probe traces set
`Telemetry:FilterProbeTelemetry=false`.

### Added

- **`Telemetry:FilterProbeTelemetry` cost knob** (`MMCA.Common.Aspire`, rubric §31). Keeps
  health-probe traces out of Application Insights / Log Analytics: the ASP.NET Core instrumentation
  refuses inbound `/alive`, `/health` and `/health/*` requests, the HttpClient instrumentation
  refuses outbound calls to the same paths (YARP active health checks and the gateway's
  `DownstreamServiceHealthCheck` probes, which have no request ancestor), and a new
  `ProbeTelemetryFilterProcessor` un-records the dependency spans hanging off a probe request (the
  health check's SQL `SELECT 1`, the Redis PING). Container Apps probes, gateway aggregate probes
  and the availability web test accounted for 100% of the AppRequests rows in both production
  workspaces, and `Telemetry:TracesSampleRatio` does not reduce them. **Defaults to `true`**, unlike
  the metrics knobs: a host that wants to see its own probe traces sets it to `false`. Metrics are
  deliberately untouched, so `http.server.request.duration`, Kestrel and routing instruments keep
  feeding dashboards.
- **`HealthEndpointPaths`** (`MMCA.Common.Aspire`). The `/health`, `/alive` and `/health/ready`
  paths `MapDefaultEndpoints()` maps, plus an `IsProbePath` predicate, declared once so the mapping
  and the probe telemetry filters cannot drift apart.

## [1.181.0] - 2026-09-02

Readiness-safe Redis registration and authoritative metric cost toggles. One consumer action is
REQUIRED at bump time: replace direct `builder.AddRedisDistributedCache("redis")` /
`builder.AddRedisClient("redis")` calls in service hosts with `builder.AddRedisCaching()` (and
`AddRedisOutputCaching()` where a Redis-backed output cache is used). Without that swap the Aspire
integrations keep registering their untagged `StackExchange.Redis` health check, which lands in
`/health/ready` and, under StackExchange.Redis 3.x against Azure Managed Redis, fails every probe
with `This operation is not available unless admin mode is enabled: CLUSTER`, so a new Container
Apps revision never activates while the previous one keeps serving.

### Added

- **`AddRedisCaching` / `AddRedisOutputCaching`** (`MMCA.Common.Aspire`, `RedisCachingExtensions`).
  Framework-owned Redis registration for hosts: wraps Aspire's distributed-cache and client
  integrations with their automatic health checks disabled (they arrive untagged and therefore gate
  readiness) and the output-cache integration alongside. Both are no-ops when the named connection
  string is absent, so a host without Redis is unchanged.

### Changed

- **The `redis` infrastructure health check is PING-only** (`MMCA.Common.Aspire`). It is now a
  Common-owned `RedisPingHealthCheck` (name `redis`, tag `optional`, singleton, resolves the DI
  `IConnectionMultiplexer` or lazily owns one) that issues a single `PING`. Readiness checks are
  PING-class, never admin-class (ADR-025). The `AspNetCore.HealthChecks.Redis` dependency is
  removed; it still arrives transitively through Aspire.

### Fixed

- **`Telemetry:DisableHttpClientMetrics` and `Telemetry:DisableRuntimeMetrics` now hold under the
  Azure Monitor distro** (`MMCA.Common.Aspire`). Skipping the OpenTelemetry instrumentation call was
  not enough because `UseAzureMonitor()` subscribes the `System.Net.Http` meter itself; the toggles
  now also register `MetricStreamConfiguration.Drop` views for `System.Net.Http`,
  `System.Net.NameResolution` and `System.Runtime`, so the instruments are dropped whoever added the
  meter.

## [1.180.0] - 2026-09-01

The edge rate limiter learns to recognize a synthetic capacity proof. Additive: one new optional
configuration section entry, off by default; nothing is required of a consumer at bump time beyond
the pin unless it wants the bypass, in which case it supplies the secret from its secret store.

### Added

- **Secret-gated synthetic-traffic bypass for the edge rate limiter** (`MMCA.Common.Aspire`).
  `GatewayRateLimitingSettings` gains `SyntheticTrafficHeaderName` (default
  `X-Synthetic-Traffic-Key`) and `SyntheticTrafficSecret`; a request presenting that header with
  that secret takes the no-limiter partition on BOTH chained limiters, exactly as a bypassed path
  does. A scheduled capacity proof drives its whole run from ONE runner IP, which the per-IP fixed
  window cannot tell from an unauthenticated flood, so the run measured the limiter instead of the
  system. Off by default: the bypass cannot be claimed while the secret is unset, the comparison is
  constant time over UTF-8 bytes, exactly one header value is accepted, and a configured secret
  shorter than 32 characters fails at registration. Supply it from a secret store or the
  environment (`GatewayRateLimiting__SyntheticTrafficSecret`), never from a checked-in
  `appsettings` file.

## [1.179.0] - 2026-09-01

Bug-hunt remediation (2026-09-01 run): a refresh-token rotation race, a non-atomic push-notification
send, request validators that were silently dropped, and a set of UI, API and test-package defects.
Everything is additive: no signature breaks and no schema changes, so nothing is required of a
consumer at bump time beyond the pin.

### Fixed

- **Concurrent refresh-token rotation is now claimed atomically** (`MMCA.Common.Application`,
  `MMCA.Common.Infrastructure`). Two requests presenting the SAME still-live refresh token each read
  their own un-revoked copy of the session row, so both used to mint a successor and the presented
  row could never fire reuse detection again, leaving one permanently undetected extra session.
  Rotation now runs through the new `IRefreshSessionStore.TryRotateAsync`, which the EF store
  implements as a conditional `UPDATE ... WHERE Id = @id AND RevokedAt IS NULL` plus the successor
  insert in one transaction. The request that loses the claim gets the answer a replay gets: the
  user's whole live family is revoked (BR-206) and the refresh fails with `Auth.InvalidRefreshToken`.
  No schema change and no migration: the row still carries no concurrency token.
- **`SendPushNotificationCommand` is `ITransactional`** (`MMCA.Common.Application`). The handler
  committed the audit row (carrying `DedupKey`) before the per-recipient rows and the sends, so a
  fault in between left a committed row nothing ever delivered, and every retry with that key
  short-circuited on the dedup lookup and reported success forever. The whole sequence is now one
  unit, so a failed attempt rolls back and a retry re-runs the send. The sender calls now run inside
  the transaction.
- **The retry policy disposes every retried HTTP response** (`MMCA.Common.UI`). Polly hands the
  caller only the final outcome, so each intermediate 5xx/408/429 attempt leaked its content buffer
  and kept its connection out of the handler pool until finalization, under exactly the sustained
  backend failure the retries exist to survive. The final response is still the caller's to dispose.
- **`DeepLinkDispatcher.Publish` decides under its lock** (`MMCA.Common.UI`). The handler was read
  outside the lock, so a native callback publishing while a listener was subscribing and draining
  could buffer the route after that drain, stranding it with no future consumer (the warm-boot deep
  link on a MAUI head). The raise-or-buffer decision is now one locked step; the event is still
  invoked outside the lock.
- **The Admin nav section is hidden from anonymous visitors** (`MMCA.Common.UI`). It was gated on
  item count alone, unlike the User section beside it, so a module registering a `Section.Admin`
  `NavItem` without a `RequiredRole` (which defaults to null) disclosed the feature's existence and
  URL. Consumers that already set a role on every admin item see no change.
- **`ApiFileDownloadButton` sanitizes `FileName` before staging** (`MMCA.Common.UI`). The parameter
  went into `Path.Combine(Path.GetTempPath(), FileName)` verbatim, so a rooted value discarded the
  temp root and `..` segments walked out of it: reachable for a consumer that builds the name from
  entity data. Directory segments are now stripped to the bare file name, and an unusable name warns
  without even performing the download.
- **The mobile card fetch no longer overwrites the persisted `RowsPerPage`** (`MMCA.Common.UI`).
  `LoadMobileDataAsync` saved `MobilePageSize` into the state the desktop grid shares, so narrowing
  the viewport replaced a user's 50-rows-per-page choice with 10 on the next visit. It now saves 0,
  which the restore guards skip, exactly as the virtualized path already did.
- **`E2ETestBase` no longer reports success on a silent auth failure**
  (`MMCA.Common.Testing.E2E`). `LoginAsync` and `RegisterNewUserAsync` raced three signals and
  returned normally when ALL of them timed out, which is what a submit that fails with neither a
  navigation nor a rendered error alert looks like (a 500 that renders nothing, a dropped request, a
  JS exception mid-submit). The caller's follow-up interactivity wait was already satisfied by the
  still-rendered auth page, so the helper reported a sign-in that never happened. The four-way
  classification is now explicit (`AuthOutcomeRules.Classify`) and the silent case throws an
  `InvalidOperationException` naming the operation, the budget and the URL. The losing waits are also
  observed, so their timeouts cannot surface as unobserved task exceptions elsewhere in a run.
  **Consumer-visible at bump time:** an E2E suite whose login is genuinely broken but was passing
  silently will turn RED. That is the point, but expect it.
- **`ConfigureTestFeatureFlags` layers onto the host configuration** (`MMCA.Common.Testing`). It
  built a flags-only `IConfiguration` and registered it, and .NET DI hands a non-collection
  dependency the LAST registration, so anything constructed afterwards that injects `IConfiguration`
  directly saw no connection strings, no authentication settings and no data sources, contradicting
  the helper's own docstring. It now chains the host's configuration and adds the flags on top (the
  flags still win). Behind a factory registration of `IConfiguration` there is nothing to read, and
  the flags stand alone exactly as before.
- **Module isolation covers the full internal-layer cross product**
  (`MMCA.Common.Testing.Architecture`). Six rules checked each internal layer against its own layer
  in other modules, plus Domain and Application against another module's Infrastructure. A module's
  Domain reaching another module's Application or Api (and the other unchecked pairs) passed every
  gate: the per-module layer rules forbid only the SAME module's higher layers, and the compile-time
  guard only knows `MMCA.Common.*` references. New `ArchitectureRules.ModuleInternalLayersAreIsolated`
  plus a `ModuleIsolationTestsBase` fact close it. UI is deliberately excluded (a module's UI
  composing another module's UI is intended). **Consumer-visible at bump time:** the new fact runs in
  every repo that subclasses the base; ADC and Store cross-module project references are Shared-only
  today, so it should be green.
- **`ApnsTokenBridge` re-arms its rendezvous per registration attempt** (`MMCA.Common.UI.Maui`). A
  single one-shot `TaskCompletionSource` handed every later caller the first attempt's outcome
  instantly, so after a failed APNs registration the next `GetTokenAsync` re-registered and then
  reported failure without waiting for the callback it had just triggered. `WaitForTokenAsync` now
  completes on the NEXT callback, and `Publish` swaps in the new source before completing the old
  one. Call `WaitForTokenAsync` before asking UIKit to register, as the shipped provider does.
- **`NotificationBell` cannot start a poll loop after disposal** (`MMCA.Common.UI`). Disposal during
  the first unread-count read left it creating a `PeriodicTimer` nothing would dispose and starting a
  loop whose first act was to read an already-disposed `CancellationTokenSource`, faulting a
  discarded task. It re-checks after the await, and the loop also catches `ObjectDisposedException`.
- **`OwnerOrAdminFilter` parses owner ids invariantly** (`MMCA.Common.API`). The route-value and
  bound-argument parses used the host's ambient culture, unlike every other machine-data parse in the
  framework. They now pass `NumberStyles.Integer` and `CultureInfo.InvariantCulture`. The filter
  already failed closed on a non-parse, so this is a convention fix rather than a security fix.
- **`CommandRequestValidator` runs every registered `IValidator<TRequest>`**
  (`MMCA.Common.Application`). It took `FirstOrDefault()`, so a module that authored a validator
  beside a framework-supplied one for the same request type had one of them silently turned into
  dead code, in DI registration order. All of them now run and their failures are unioned, matching
  the policy the command and query decorators already apply to `IValidator<TCommand>` (ADR-014);
  duplicate registrations of one validator class are de-duplicated by runtime type. A module with two
  validators for one request will now surface failures that were previously not reported.

### Added

- **`LatestLoadGuard`** (`MMCA.Common.UI`, `MMCA.Common.UI.Common`). Small disposable helper for
  routed detail pages: `Begin()` cancels the previous load and hands back a token plus a generation,
  and `IsCurrent(generation)` says whether that load's result may still be assigned. Blazor reuses a
  routed component instance across route-parameter changes, so a slow load for one id otherwise
  overwrites the page after a faster load for the next id has rendered. Not thread-safe by contract
  (renderer synchronization context only).
- **`IRefreshSessionStore.TryRotateAsync`** (`MMCA.Common.Application`). Additive interface member
  with a default implementation (revoke, add, save), so an existing custom or test store keeps
  compiling and behaving as it did; the shipped EF store overrides it with the database-arbitrated
  claim described above.

## [1.178.0] - 2026-09-01

Two move-to-Common extractions from the 2026-08-31 drift run: the E2E gateway rate-limit lift both
AppHosts carried inline, and the Azure Service Bus emulator test fixture both consumers hand-copied.
Both are additive, and both stay inert until a consumer opts in. No breaking changes.

### Added

- **`WithE2eGatewayRateLimitLift`** (`MMCA.Common.Aspire.Hosting`). AppHost extension on a
  `ProjectResource` (the gateway) that lifts the edge rate limiter for an E2E run: it reads
  `E2E_LIFT_REGISTRATION_THROTTLE` itself, OR-ed with an optional `alsoLiftWhen` call-site flag for a
  host that implies the lift from another E2E switch of its own, and when triggered sets
  `GatewayRateLimiting__PermitLimit`, `GatewayRateLimiting__GlobalConcurrencyLimit` and
  `MmcaGateway__RateLimiterPolicies__auth-tight__PermitLimit`. Untriggered it returns the builder
  unchanged, so it is a no-op locally and in production, where the gateway keeps the real limits from
  its own `appsettings.json`. The lift exists because a whole E2E suite arrives from ONE loopback
  client IP, which the per-IP fixed window reads as the single-source flood it was built to stop. A
  unit test cross-asserts the emitted keys against `GatewayRateLimitingSettings.SectionName` and
  `GatewaySettings.SectionName`, so a section rename cannot silently orphan the lift. Mirrors the
  shipped `WithE2eRegistrationThrottleLift`, and both lifts now read one shared trigger constant.
- **`ServiceBusEmulatorFixtureBase`** (`MMCA.Common.Testing`). Collection-fixture base for the Azure
  Service Bus emulator broker-parity tier, beside `CrossServiceFixtureBase`. It owns the pinned
  emulator container (`DefaultEmulatorImage` 2.0.1, overridable through a virtual `EmulatorImage`),
  the process-global MassTransit v8 entity-default override the emulator's one-hour TTL quota
  requires, the AMQP and admin-plane (5300) clients with a pure static
  `ComposeAdminConnectionString`, and wall-clock-bounded start and stop phases (virtual
  `ContainerStartTimeout` / `BusStartTimeout` / `BusStopTimeout` with named PHASE 1 / PHASE 2
  `TimeoutException` text, so a hang names its phase instead of being killed at the job timeout with
  its log discarded). Hosting the tier's one bus is opt-in through virtual `ReceiveQueueName` plus
  `ConfigureReceiveEndpoint`, with a `Consumed` bag on the base; the base provisions exactly ONE
  receive endpoint, so each additional contract costs a topic and a subscription rather than another
  queue against an admin plane throttled at roughly one operation per second. The sealed subclass,
  the `[CollectionDefinition]` class, the integration-event contracts and the assertions stay
  app-side. Adds `Testcontainers.ServiceBus`, `Azure.Messaging.ServiceBus` and
  `MassTransit.Azure.ServiceBus.Core` (v8 by policy) to the package, the same Docker-only test-tier
  profile as its existing Testcontainers references.

### Dependencies

- `System.Linq.Dynamic.Core` 1.7.3 -> 1.7.4.
- `Meziantou.Analyzer` 3.0.190 -> 3.0.200; no new finding at error severity, so the shared
  `.editorconfig` baseline is unchanged.
- New test-tier pins for the fixture base above: `Testcontainers.ServiceBus` 4.14.0 and
  `Azure.Messaging.ServiceBus` 7.20.2 (the first line with working emulator admin-plane support).
  `MassTransit.Azure.ServiceBus.Core` reuses the existing 8.5.10 pin.

## [1.177.0] - 2026-08-31

Write-side registration and validation quality-of-life: `AddEntityCrud` now completes the update
command's validator bridge on its own, and the common validation rules gain identifier-field bases,
so consumers stop hand-registering the bridge and stop re-deriving per-app id rule classes. No
breaking changes.

### Added

- **`RequiredIdRules<T, TId>`** (`MMCA.Common.Application`). Reusable rules for a required
  identifier field via `NotEmpty` (rejects zero for an integer key and `Guid.Empty` for a Guid key).
  The field phrase interpolates verbatim into "You must specify {fieldName}", so the caller supplies
  the article and any qualifier ("a Category", "an Event for the Session") and existing consumer
  messages can be preserved byte-exact; optional error code like the other rule classes.
- **`OptionalPositiveIdRules<T, TId>`** (`MMCA.Common.Application`). Reusable rules for an optional
  identifier field: null passes, a supplied value must be positive (`GreaterThan(default)`, which
  FluentValidation skips for null, so no `When` clause and no per-validation compiled selector).

### Changed

- **`AddEntityCrud` registers the update command's validator bridge** (`MMCA.Common.Application`).
  The same `CommandRequestValidator` bridge `AddEntityUpdateVerb` and `AddEntityUpdate` already
  register now also closes over `UpdateEntityCommand<TEntity, TUpdateRequest, TIdentifierType>`
  inside `AddEntityCrud`, so a module's update-request rules run in the validating decorator without
  a hand-registered bridge. `TryAdd` semantics: an explicitly registered `IValidator` for the
  command still wins, so existing hand-registered bridges in consumers are harmless no-ops until
  they are deleted.

## [1.176.0] - 2026-08-31

Local-vs-prod broker parity for consumers: the Aspire AppHost can now provision the Azure Service Bus
emulator as an opt-in local broker, and the MassTransit registration drives it through the same
AzureServiceBus provider path used in production. Plus a client-side absolute-URL validation attribute
and per-module layer-requirement overrides for the architecture-test bases. No breaking changes.

### Added

- **`AddServiceBusEmulatorBroker` + `ServiceBusEmulatorResource`** (`MMCA.Common.Aspire.Hosting`).
  Provisions the official Service Bus emulator container (2.0.1, admin plane on 5300) wired to an
  existing SQL Server resource, exposing an emulator-form connection string
  (`UseDevelopmentEmulator=true`) and the admin-plane endpoint. A new `WithBroker` overload accepts
  the emulator resource and sets `MessageBus__Provider=AzureServiceBus`,
  `MessageBus__ConnectionString`, and `MessageBus__EmulatorAdminEndpoint` on the service; the
  RabbitMQ overload is unchanged.
- **Service Bus emulator support in `AddBrokerMessaging`** (`MMCA.Common.Infrastructure`). When the
  AzureServiceBus connection string carries `UseDevelopmentEmulator=true`, the bus is configured via
  the MassTransit v8 custom-clients `Host` overload (the only v8 path onto the emulator) with an
  admin client built from the new `MessageBusSettings.EmulatorAdminEndpoint`, and the process-global
  transport TTL quotas are lowered once to emulator-accepted values. The real Azure Service Bus path
  is byte-for-byte unchanged.
- **`AbsoluteUrlAttribute`** (`MMCA.Common.UI`). DataAnnotations mirror of the server-side
  `AbsoluteUrlRules` semantics (absolute http/https only, null/empty passes; pair with `[Required]`),
  with resource-key `ErrorMessage` localization like the other model attributes.
- **`ModuleRequiredLayerOverrides`** (`MMCA.Common.Testing.Architecture`).
  `LayerDependencyTestsBase` can now require a different layer set for a named module (a deliberately
  thin module without Domain/Infrastructure/UI assemblies) without weakening the required set for
  every other module; backed by a new three-argument `ArchitectureRules.ModulesDeclareLayers`
  overload. The existing overloads are unchanged.

## [1.175.0] - 2026-08-31

A six-front implementation-lift wave (scorecard categories 8, 19, 23, 25, 26, 34): migrations proven
in CI, cascade soft-delete enforced, a complete default CSP with a nonce path, an explicit client-side
staleness policy, opt-in desktop grid virtualization, and a typed notification deep link. Three
constructor signatures change shape (binary-breaking, source-compatible via optional parameters);
each is listed with the call site a consumer has to touch.

### Changed (breaking)

- **`EntityServiceBase` constructor gains an optional `IUiReadCache? readCache = null`**
  (`MMCA.Common.UI`). Source-compatible (existing subclasses compile unchanged) but binary-breaking:
  recompile during the bump. Passing `null` keeps read behavior byte-identical; passing the
  DI-registered cache opts that service's reads into the staleness policy below. `AuthUIService` and
  `NotificationState` change the same way (`IUiReadCache?` and `TimeProvider?` respectively, both
  optional and defaulted).
- **The default static Content-Security-Policy now carries `script-src` and `style-src`**
  (`MMCA.Common.Aspire`). `SecurityHeadersSettings.ContentSecurityPolicy` defaults to
  `default-src 'self'; script-src 'self' 'wasm-unsafe-eval'; style-src 'self' 'unsafe-inline'; object-src 'none'; base-uri 'self'; form-action 'self'; frame-ancestors 'none'`,
  the strength Blazor and MudBlazor require, so a host on the static default gets a complete policy
  instead of one missing both directives. A host that loads third-party scripts or stylesheets from
  another origin must now name them in a configured policy; everything same-origin keeps working.
- **`BlazorCspPolicyProvider` fails closed on a missing or unparseable API endpoint**
  (`MMCA.Common.UI.Web`). The fallback was `connect-src 'self' https: wss:` in Report-Only mode
  (permissive and unenforced); it is now `connect-src 'self'`, enforced. A misconfigured endpoint
  surfaces as blocked API calls in the browser console instead of a silently unenforced policy; fix
  the `ApiEndpoint`/`WasmApiEndpoint` setting rather than relaxing the policy.
- **`NotificationBell` reads its cadence from configuration** (`MMCA.Common.UI`). The hardcoded 30s
  poll moves to `NotificationBellOptions` (`NotificationBell` section: `PollInterval`,
  `NavigationRefreshMaxAge`, both defaulting to 30s), and navigating no longer refetches the unread
  count unless it is stale by that policy. Defaults preserve today's cadence; hosts tune via config.

### Added

- **Client-side staleness policy** (`MMCA.Common.UI`): `IUiReadCache` (scoped, per circuit) with
  `UiReadCacheOptions` (`UiReadCache` section: `Enabled`, `DefaultTtl` 60s, longest-prefix
  `RoutePrefixTtls`). Keys are the relative URL (path plus full query), the same shape as the server
  output cache's `QueryKeys="*"` (ADR-040), so client and server agree on what "the same read" means.
  Reads through `EntityServiceBase` route via `GetCachedAsync` (successes only, explicit
  `bypassCache` available); writes invalidate their endpoint prefix; logout clears the cache. Opt-in
  per service via the constructor parameter above.
- **Per-request CSP nonce path** (`MMCA.Common.Aspire`): a `{nonce}` placeholder anywhere in a
  configured policy is replaced per request with `'nonce-<base64>'`, and `CspNonce.Get(HttpContext)`
  exposes the value for the host layout to stamp onto its script and style tags. This is the
  supported path off `style-src 'unsafe-inline'` for hosts that can nonce their tags.
- **Cascade soft-delete fitness rule** (`MMCA.Common.Testing.Architecture`):
  `CascadeSoftDeleteConventionTestsBase` fails the build when an aggregate declaring a collection of
  auditable children has no `Delete()` override that cascades (`DeleteChildren` or per-child
  `Delete()`; a bare `base.Delete()` cannot satisfy the rule). Subclass with your map and move each
  reported aggregate to a fix or a justified exemption. Common now also runs the shipped hard-delete
  gate over its own assemblies, so a new framework eraser fails here rather than downstream.
- **Migrations proven in CI**: the `consumer-source-build` job applies MMCA.Helpdesk's real SQL
  Server migrations against an ephemeral SQL Server 2022 container with pinned `dotnet-ef`, and an
  in-repo fixture migration proves the `Migrate`/`None` startup strategies against real migration
  files in the unit tier.
- **Opt-in desktop grid row virtualization** (`MMCA.Common.UI`): override `VirtualizeGrid` on
  `DataGridListPageBase` and bind `Virtualize`/`Height`/`ItemSize`/`VirtualizeServerData` to the new
  `LoadVirtualizedServerDataAsync` funnel (the viewport window maps onto the existing paged API; a
  grid binds `ServerData` or `VirtualizeServerData`, never both). Scroll persistence follows the
  grid's inner container; the pager-restore machinery is inert for virtualized grids. Defaults off;
  existing grids are untouched.
- **Typed notification deep link** (`MMCA.Common.UI`): `/notifications/inbox/{Id:int}` highlights
  and scrolls to one notification (`NotificationRoutePaths.NotificationInboxItem(id)` builds the
  link); a malformed id renders `NotFound` via the route constraint, an absent id degrades to the
  plain inbox. A new navigation-contract fact requires every future route parameter to carry a type
  constraint.

### Fixed

- **`FACTS.md` names both registries**: the generated packages line now reads "Released in lockstep
  to nuget.org and GitHub Packages (dual-registry, ADR-053)", ending a seven-cycle drift between the
  generator prose and the actual release pipeline.

## [1.174.0] - 2026-08-30

Five framework riders feeding the consumer wave: one credential-verification path, one startup-gate
default, the MAUI token pipeline, a testing affordance and a send-page caption. Three of them are
breaking; each is listed below with the exact call site a consumer has to touch.

### Removed (breaking)

- **The legacy HMAC-SHA512 verification branch** (`MMCA.Common.Infrastructure`).
  `PasswordHasher.VerifyPassword` derives every candidate digest with PBKDF2-HMAC-SHA512: the
  128-byte-salt discriminator, the `ComputeLegacyHash` path and the `LegacyHmacSaltSize` constant are
  gone. A credential still stored in the pre-PBKDF2 shape now fails verification instead of
  authenticating through an unsalted single-round digest, so it needs a password reset. Both
  production databases were verified clean (every stored salt is 32 bytes) before the branch was
  removed; a consumer on an older data set should run the same check before taking this version.
  `PasswordHasherSecurityTests` pins the removal with a test asserting a legacy-shaped digest is
  rejected.

### Changed (breaking)

- **`WithH2cHealthCheck` defaults to `/alive`** (`MMCA.Common.Aspire.Hosting`). `DefaultProbePath`
  moves from `/health/ready` to `/alive`, because a startup `WaitFor` gate must probe liveness: a
  readiness endpoint aggregates downstream and warmup checks, so gating startup on it can deadlock the
  dependency graph when the warmup path runs back through the resource that is waiting. An AppHost
  that passes `/alive` explicitly can drop the argument; one that relied on the old default changes
  behavior silently, so check every `WithH2cHealthCheck` call site during the bump. Pass an explicit
  path where a stricter gate is genuinely wanted and no cycle exists.
- **`DirectApiTokenRefresher` takes `ISecureTokenStore`** (`MMCA.Common.UI`). Its second constructor
  parameter changes from `ITokenStorageService` to the new raw-storage interface. Hosts that wire the
  MAUI token pipeline through `AddCommonMauiTokenStorage()` need no change (it registers both halves);
  a host that constructs the refresher by hand, or registers its own storage, supplies an
  `ISecureTokenStore` instead.

### Added

- **`ISecureTokenStore`** (`MMCA.Common.UI`): raw token persistence with no freshness semantics,
  splitting storage from the freshness-checking layer above it. `MauiSecureTokenStore`
  (`MMCA.Common.UI.Maui`) implements it over OS SecureStorage with the same per-call guards the old
  storage type carried, and `AddCommonMauiTokenStorage()` registers it alongside the storage service.
- **`CapturedRequest.Headers`** (`MMCA.Common.Testing.UI`): every request header plus the content
  headers when the request had a body, keyed case-insensitively with multi-values comma-joined, so a
  test can assert `If-Match` or `Content-Type` directly. Additive and non-positional: the record's
  constructor and `Deconstruct` are unchanged, and `Authorization` still works as before.
- **`INotificationScopeProvider.GetCurrentScopeDisplayNameAsync`** (`MMCA.Common.UI`): a default
  interface method returning null, so existing implementations compile untouched. An application that
  scopes its notifications overrides it to name the current scope, and the send page captions the
  auto-applied target ("Targeting: {name}") instead of leaving the operator to infer who a broadcast
  reaches. Same never-throw contract as `GetCurrentScopeKeyAsync`; failing closed here means returning
  null, since a missing caption only hides information while a wrong one would state the wrong
  audience.

### Fixed

- **MAUI reads its access token through an expiry check.** `MauiTokenStorageService` now mirrors
  `WasmTokenStorageService`: a 30-second skew, `JwtTokenInfo.IsFresh`, and a single-flight refresh
  through `ITokenRefresher`, delegating raw reads and writes to `ISecureTokenStore`. It previously
  returned whatever the secure enclave held, so a token that expired while the app was backgrounded
  was handed to the delegating handler, the auth-state provider and SignalR alike, and the resulting
  401 read to the user as a random sign-out. The split also breaks the DI cycle that a freshness check
  would otherwise have introduced: storage depends on the refresher, and the refresher depends on the
  raw store rather than back on storage.

## [1.173.1] - 2026-08-30

### Fixed

- **Filter-built concurrency responses satisfy the problem-details contract.** The 428 (no
  precondition), 400 (malformed If-Match) and exception-path 412 responses from
  `SupportsIfMatchAttribute` are now built through the registered `ProblemDetailsFactory` (stamping
  `traceId`/`requestId` like every other problem response) and carry the standard `errors`
  extension (`Concurrency.PreconditionRequired`, `Concurrency.MalformedIfMatch`,
  `Concurrency.PreconditionFailed`). v1.173.0 answered them with a bare body, which failed the
  consumers' RFC 9457 contract tests.

## [1.173.0] - 2026-08-30

One way to do everything. This release removes the dual code paths that existed only for
compatibility with earlier package versions; supporting older consumers is a non-goal, so each pair
collapses to its single surviving mechanism. The pairs that serve the monolith-versus-extracted-services
choice are untouched by design: both message-bus transports, the per-engine context classes, the
HS256/RS256 signing choice, the outbox toggle and the two-event-paths model all remain.

### Removed (breaking)

- **The concurrency body transport** (`MMCA.Common.Shared` / `Application` / `API` / `UI`). The
  optimistic-concurrency token travels only in the `If-Match` header: a guarded endpoint answers 428
  to a request with no header, 400 to a malformed one and 412 to a stale one. `ConcurrencyTokenRequest`
  is deleted, `IConcurrencyAware.RowVersion` and `UpdateEntityCommand.RowVersion` are non-nullable (no
  token no longer means skip-the-check), both `SetOriginalRowVersion` overloads reject null, and
  `EntityServiceBase.UpdateAsync` sends the header itself (`ConcurrencyTagOf` exposes the current tag).
  `ConcurrencyETag` moved to `MMCA.Common.Shared.Http` so the UI package can format headers.
  `ConcurrencyConventionTestsBase` now asserts the inverse rule: no update request implements
  `IConcurrencyAware`.
- **The pre-registered role policies** (`MMCA.Common.API`). `AuthorizationPolicies` and the four
  fallback policies are gone; `IPermissionRegistry` permission policies are the one authorization
  model. The framework notification endpoints now require the `notifications:manage` permission
  (`NotificationPermissions.Manage`), which a host grants via `AddPermissions(...)`.
- **The settings-interface aliases** (`MMCA.Common.Application` / `Infrastructure`).
  `IApplicationSettings`, `IJwtSettings`, `ISmtpSettings`, `IConnectionStringSettings` and
  `IPushNotificationSettings` are deleted; `IOptions<T>` of the concrete settings class is the one
  resolution surface.
- **The EF-standard factory adapters** (`MMCA.Common.Infrastructure`). The
  `IDbContextFactory<TEngineContext>` registrations, `ApplicationDbContextEFFactory` and the
  per-engine default factories are gone; the framework `IDbContextFactory` (keyed by `DataSourceKey`)
  is the one factory surface, and its `GetDbContext(DataSource)` convenience overload is removed.
- **Members kept only for older callers.** The `[Obsolete]` tuple `FetchPage` on
  `MobileInfiniteScrollList` (use `FetchPageResult`), `ErrorMessages.Success(entityName, action)` and
  `ErrorMessages.ActionError(Exception, string)`, the two-argument caching-decorator constructors, the
  defaulted tenancy parameters on `DbContextFactory`, the string-frozen MAUI barcode-scanner overloads
  (the `Func<string>` forms remain), the five-argument `ModuleLoader.DiscoverAndRegister` and its
  silent AppDomain scan (`moduleAssemblies` is required, and `AddModuleHost` takes the module
  assemblies as its first parameter), the unscoped `IPushDeviceRegistrar.DeleteAsync` (the user-scoped
  overload with its ownership check is the one member), `DataAnnotationsModelValidator.Instance` (the
  localizer is required), the `NavItem` literal-title mode (`TitleResource` is required, positional
  slot 4) and the implicit string conversions on `Email` and `PhoneNumber` (use `.Value`).
- **Config switches whose only purpose was restoring prior behavior.**
  `DatabaseInitStrategy=EnsureCreated` (valid values: `Migrate`, `None`; anything else fails startup),
  `Outbox:TypeAliases` (`[EventName]` is the one stable-identity mechanism),
  `Outbox:PurgeDeadLetters` (dead-letter rows past their retention are always deleted) and
  `MmcaGateway:ForwardHttp2` (the gateway always forwards HTTP/2).
- **Migration-window mechanisms.** `HybridCacheService.RemoveByPrefixAsync` scans only its own `hc:`
  keyspace; `IdempotencyRecord.RequestBodyHash` is required (pre-field cache entries age out); the E2E
  `WaitForBlazorAsync` marker fallback for pages rendered by older UI packages is gone, and the
  `DomainInvariantViolationException` branches in `ErrorMessages` are gone (domain wording routes
  through `Result`).

### Changed

- **`Jwt:SigningAlgorithm` defaults to `RS256`.** Both algorithms remain supported (HS256 is the
  single-process monolith option); a host that wants HS256 sets it explicitly alongside
  `Jwt:SecretForKey`.
- **A `DataSources`-only configuration is self-sufficient.** When the top-level
  `ConnectionStrings:SQLServerConnectionString` is absent and the named `DataSources` entries declare
  exactly one distinct connection per engine, that database seeds `Default`, so framework-owned tables
  route without the legacy key; the plain `ConnectionStrings`-only monolith shape still works
  unchanged. Database health checks enumerate both shapes, deduplicated by connection string, and the
  Aspire `With*DataSource` host extensions no longer inject the `ConnectionStrings__*` twin.
  `AddInfrastructureHealthChecks` takes the single engine-agnostic `requireDatabase` flag.
- **`AuthenticationServiceBase<TUser>` requires `IOptions<RefreshSessionSettings>`** (the null
  fallback to pre-session behavior is gone; `RefreshSessions:Enabled` remains the per-host model
  toggle).
- **`QueryFilterService` fails closed.** A `DTOToEntityPropertyMap` entry whose dotted path cannot be
  walked is a `Filter.Property.NotFound` validation failure instead of a silent string comparison.

## [1.172.0] - 2026-08-30

Completes the generic write-side surface ADR-099 opened. The five shapes that still forced a
hand-written handler (a value derived before the mutation, an idempotent no-op, a fresh-scope retry,
a delete that has to load its children or refuse, a command that carries more than its request) now
sit on the framework bases. Every addition is additive: existing subclasses, commands and appliers
compile and behave exactly as before.

### Added

- **A mutation context on every write handler** (`MMCA.Common.Application`). `MutationContext` is a
  per-command side channel: a typed bag (`Set` / `TryGet` / `GetOrDefault` / `Contains`) for values a
  mutation derives while the aggregate is loaded, plus `SkipSave()`, the idempotent-no-op signal that
  finishes the command successfully with no save, no `LogMutated` and no `OnMutatedAsync`.
  `MutateEntityHandlerCore` threads one instance through `LoadAsync`, `MutateAsync`, `LogMutated` and
  `OnMutatedAsync` as a new overload of each, every one of which forwards to the context-free overload
  by default, so a handler that needs neither never sees it. `MutateAsync(entity, command, token)` is
  now `virtual` rather than `abstract` (a handler overrides exactly one of the two overloads;
  overriding neither throws at the call site), which is the one behavioral note for anyone writing a
  new handler.
- **`MutateEntityPayloadHandlerBase<TCommand, TEntity, TIdentifierType, TResultPayload>`**
  (`MMCA.Common.Application`). The third mutate flavor beside the bare-`Result` and refreshed-DTO
  ones, for a command whose response is a purpose-built envelope rather than the aggregate's DTO. The
  payload is unconstrained and the subclass builds it in
  `BuildResult(entity, command, context)`, reading both the mutated aggregate and whatever the
  mutation wrote into the context, so a pre-mutation value reaches the response without handler
  instance state. It is a sibling type rather than a fourth parameter on the DTO flavor, because
  generic types overload by arity alone.
- **Attempt-scope parity for mutations** (`MMCA.Common.Application`).
  `MutateCoreAsync(attemptUnitOfWork, command, token)` and its context-taking overload mirror the
  create workflow's `CreateCoreAsync`: a handler whose write can lose a unique-key race overrides
  `HandleAsync`, wraps the workflow in a retry loop and runs each attempt against a fresh DI scope's
  unit of work, instead of reimplementing load-stamp-mutate-save around the base.
- **`DeleteEntityHandler` is extensible** (`MMCA.Common.Application`). `HandleAsync` is `virtual`, and
  the workflow is split into `Includes`, `AsTracking`, `LoadAsync`, the Result-returning pre-delete
  hook `OnDeletingAsync` (a refusal stops the delete and the save), `LogDeleted`, `HandlerName` and a
  protected `UnitOfWork`. A subclass declares the child collections the aggregate's `Delete()` cascade
  has to see, or an invariant that spans more than the aggregate. With no `Includes` the handler
  issues the same bare by-id query it always has, so an existing consumer sees no change.
- **Verb-discriminated updates** (`MMCA.Common.Application`).
  `UpdateEntityCommand<TEntity, TUpdateRequest, TIdentifierType, TApplier>` derives from the
  three-parameter command and adds the applier type as a discriminator, so two verbs over one request
  DTO stay two commands with two appliers.
  `UpdateEntityHandler<TEntity, TEntityDTO, TIdentifierType, TUpdateRequest, TApplier>` resolves that
  exact applier, and `AddEntityUpdateVerb<...>()` registers one verb (handler plus validator bridge).
  The wire shape is unchanged: same route, same request DTO.
- **Commands that carry state beside the request** (`MMCA.Common.Application`).
  `UpdateEntityCommand<TEntity, TUpdateRequest, TIdentifierType>` is no longer sealed, so a module can
  derive a positional record adding a route-derived id, a server-decided flag or a second concurrency
  token while inheriting `Id`, `Request`, `RowVersion`, the `ICommandWithRequest` validator bridge and
  the cache prefix. `IEntityUpdateCommandApplier<TEntity, TUpdateRequest, TIdentifierType, TCommand>`
  is the applier that sees the whole command (and the mutation context),
  `UpdateEntityCommandHandler<TCommand, ...>` runs it on the shared workflow, and
  `AddEntityUpdate<TCommand, ...>()` registers the pair. Post-load, pre-mutate work such as
  `SetOriginalRowVersion` on a tracked child row needs no new hook: a subclass overrides `MutateAsync`,
  does its work against `UnitOfWork.GetRepository<...>()` and awaits `base.MutateAsync(...)`, which is
  now documented on `UpdateEntityHandler`.
- **`AddCommandRequestValidator<TCommand, TRequest>()`** (`MMCA.Common.Application`). The explicit
  form of the `ICommandWithRequest` bridge the module scan applies by reflection, for a command the
  scan cannot see because it is a closed generic constructed at registration time. `TryAdd`
  semantics, so an explicit `IValidator<TCommand>` still wins. The two new registration helpers call
  it for the commands they register.

## [1.171.0] - 2026-08-30

Two follow-ups to the 1.170.0 small-app floor: SQLite databases now migrate at startup like SQL
Server ones, and a tenant-less write answers with a client error instead of a 500.

### Changed

- **SQLite sources with a configured migrations assembly migrate at startup.** Migration targets
  are selected by the new `PhysicalDataSource.UsesMigrations` rule: SQL Server always, SQLite only
  when `SqliteMigrationsAssembly` is configured, Cosmos never. `MigrateAsync` and
  `HasPendingMigrationsAsync` share the rule, and database initialization no longer runs
  EnsureCreated ahead of a migrating SQLite source (EnsureCreated-then-Migrate would leave tables
  with no `__EFMigrationsHistory`). A SQLite source without a configured migrations assembly keeps
  the EnsureCreated behavior, and SQL Server single-database monoliths (no `DataSources` entry, so
  no configured assembly) are unchanged. A scaffolded `--database sqlite` application now requires
  `dotnet ef migrations add InitialCreate` before its first run.
- **`CrossTenantWriteException` maps to 400.** A write carrying no tenant, or a foreign tenant, on
  a tenancy-enabled host previously surfaced as an unmapped 500. `GlobalExceptionHandler` now
  answers a `ProblemDetails` 400 titled "Tenant write rejected" with a fixed generic detail; the
  exception's entity and tenant identifiers are logged at Warning and never echoed to the caller.

## [1.170.0] - 2026-08-29

The small-app floor release: the write-side generic CRUD twin, an outbox that resolves from the
messaging mode, SQLite as a runnable engine, and a one-reference metapackage. Existing SQL Server +
broker hosts see no behavior change; hosts on in-process messaging should read the outbox note below.

### Added

- **Generic write-side entity commands** (`MMCA.Common.Application`, `MMCA.Common.API`), completing
  the generic read side that `EntityControllerBase` has carried since ADR-034 (see ADR-099).
  `IEntityUpdateApplier<TEntity, TUpdateRequest, TIdentifierType>` is the per-aggregate contract that
  wraps guarded mutation methods; `UpdateEntityCommand` (an `ICommandWithRequest` +
  `ICacheInvalidating` record) and the generic `UpdateEntityHandler` ride the existing mutate
  workflow (repository via `IUnitOfWork`, `SetOriginalRowVersion` concurrency, events raised only by
  the aggregate). A concrete `CreateEntityHandler` closes `CreateEntityHandlerBase` for aggregates
  that need no hooks, and `AddEntityCrud<...>()` registers the create/update/delete handler set in one
  call. `CrudEntityControllerBase` derives from `AggregateRootEntityControllerBase` and adds an
  idempotent `PUT` with weak-ETag concurrency; it is a new base rather than a change to the shipped
  one, so existing controllers keep their generic arity.
- **`MMCA.Common` metapackage.** One `PackageReference` bundling the Core 6 (`Shared`, `Domain`,
  `Application`, `Infrastructure`, `API`, `Aspire`); UI, Testing, and MAUI packages stay explicit
  references where used (ADR-101). Package count is now 17.
- **SQLite as a runnable engine** (`MMCA.Common.Infrastructure`, `MMCA.Common.Aspire`).
  `DesignTimeDbContextHelper.CreateSqlite` for migrations tooling,
  `DataSourceEntrySettings.SqliteMigrationsAssembly`, and a SQLite health check registered by
  `AddInfrastructureHealthChecks` when a SQLite connection string is configured (new optional
  `requireDatabase` parameter; `requireSqlServer` semantics unchanged).
- **`MessageBus:EnableOutbox`** (`MMCA.Common.Infrastructure`). Nullable, resolved like
  `EnableInbox`: the outbox is on unless the provider is `InProcess`, and either default can be
  overridden explicitly. A broker provider with the outbox explicitly disabled fails at startup. A
  one-shot `OutboxDisabledNoticeService` log line states the resolved posture (ADR-100).

### Changed

- **Hosts on in-process messaging no longer run the durable outbox by default** (ADR-100). Events
  dispatch synchronously in process; the outbox tables remain mapped, so no migration churn. Set
  `MessageBus:EnableOutbox: true` to keep the previous durable behavior on an `InProcess` host.
- **A host starts with any configured database engine.** The `[Required]` annotation on
  `SQLServerConnectionString` is replaced by a validator that accepts a SQL Server, SQLite, or Cosmos
  connection string at the top level or on any `DataSources` entry; a host with no database
  connection anywhere still fails at startup with a message naming both configuration shapes.
- **Framework-owned persistence follows the configured engine** (ADR-018 revision). When a requested
  engine has no connection string anywhere, `DataSourceResolver` routes framework components
  (scheduler, outbox, audit trail, refresh sessions, transactional factory) to the sole configured
  engine, relational preferred. SQL-Server-only and mixed-engine hosts resolve exactly as before.
- **`IntegrationEventContractTestsBase` compares event members as an unordered set**
  (`MMCA.Common.Testing.Architecture`). Member order is not part of a JSON contract; existing
  alphabetical literals keep passing, and scaffolded literals no longer depend on name ordering.

### Fixed

- **Hosts without an Identity module failed every request** with an unresolvable
  `IPermissionRegistry` in the authorization decorator. `AddApplicationDecorators` now `TryAdd`s an
  internal fail-closed registry (permission-gated requests get `Forbidden`, with a one-time warning
  naming `AddAuthorizationPolicies()`); hosts that register a real registry keep it.
- **SQLite-only hosts opened SQL Server connections with empty connection strings** from the
  scheduled-job runner and the transactional factory; both symptoms of the engine routing fixed
  above.

## [1.169.0] - 2026-08-29

Follow-up to the 1.168.0 facade work: the two gaps the downstream migration surfaced. Interactive
snackbars get a contract of their own, and the shipped bUnit base registers the facades so consumer
component tests resolve them without a local workaround.

### Added

- **`IToastService.ShowAction`** (`MMCA.Common.UI`). Raises a toast carrying a button
  (`ShowAction(message, actionText, onAction, severity, requireInteraction)`): the "undo", "view it",
  "retry" shape the facade could not express, so consumers no longer have to drop back to MudBlazor's
  `ISnackbar` to keep an interactive snackbar. `requireInteraction: true` pins the toast open until
  the user dismisses it and renders it filled, the same emphasis convention `ShowPersistent` uses. The
  callback runs outside any render callback, so a caller whose work can fail guards it itself.
- **`AddCommonUiFacades()`** (`MMCA.Common.UI`). The toast/confirm-dialog facade registration pair as
  its own extension, so a test harness can register exactly those two over MudBlazor without the rest
  of the shared-UI surface. `AddUIShared` calls it, so host behaviour is unchanged; TryAdd means a
  host or test that pre-registers a substitute keeps it.

### Changed

- **BREAKING for implementors: `IToastService` gains a member.** `ShowAction` is a new interface
  method, so a type outside the framework that implements `IToastService` must add it. Per the
  [versioning policy](https://ivanball.github.io/docs/guides/common-VERSIONING.html) an
  implementor-breaking interface addition ships as a MINOR release; callers and the framework's own
  Mud-backed implementation are unaffected.
- **`BunitComponentTestBase` registers the UI facades** (`MMCA.Common.Testing.UI`). The shipped base
  now calls `AddCommonUiFacades()` right after `AddMudServices()`, so a consumer component test that
  renders a page injecting `IToastService` / `IAppDialogService` resolves them from the harness.
  Consumer test bases that added the pair locally can drop those registrations.
- **The localized-text fitness rule covers `ShowAction`** (`MMCA.Common.Testing.Architecture`): a
  literal first argument to it fails the gate like every other toast method (ADR-027).

## [1.168.0] - 2026-08-29

Adherence release: the patterns the framework asks consumers to follow are applied to the framework
itself. Entities get real identity equality, integration events get a stable wire name, the two
config-driven knobs that were still hard-coded (cache durations, gRPC circuit breaking) move into
settings, MudBlazor stops leaking through the UI helper surface, and two obsolete/dead surfaces are
deleted rather than carried another cycle.

### Added

- **`BaseEntity<TId>` identity equality.** `Equals`, `GetHashCode` and the `==`/`!=` operators compare
  by concrete type plus assigned `Id`, so the same row loaded through two contexts compares equal
  instead of answering a reference comparison. Transient instances (id still at the type default) are
  equal only to themselves, and the XML docs record the hash-changes-on-save caveat for
  database-generated keys.
- **`[EventName]` attribute.** Declares a stable outbox/inbox identity for an integration event, so
  renaming or moving the CLR type no longer orphans the messages already sitting in a queue or an
  outbox table.
- **`CacheSettings`** (config section `Cache`). Cache durations and the populate-lock timeout come
  from configuration instead of compiled-in constants, so an environment can tune them without a
  release.
- **`GrpcResilienceDefaults`.** Explicit circuit-breaker values for east-west gRPC, named in one
  place rather than inherited from the generic HTTP defaults.
- **`IToastService` / `IAppDialogService`** (`MMCA.Common.UI`). Thin MudBlazor facades, so component
  and helper code depends on the framework's own contracts and a head can substitute its own
  notification and dialog surface.
- **`UseMmcaMauiErrorHandling`** (`MMCA.Common.UI.Maui`). One global exception hook for a MAUI head,
  covering the unhandled-exception paths a hybrid app otherwise loses silently.
- **`EntityPropertySettersAreNonPublic` architecture rule** (`MMCA.Common.Testing.Architecture`),
  wired into `EntityConventionTestsBase`: every public property on a module domain entity must have
  no setter, an `init`-only setter, or a non-public one, so aggregate mutation goes through named
  domain methods (navigations included). Inherited by every consumer repo's entity-convention suite.
- **MassTransit in-memory harness test tier** for the integration-event consumers: a published event
  reaching its handler through a real bus, a handler failure surfacing as the `Fault<TEvent>` the
  fault consumer subscribes to, and a duplicate `MessageId` suppressed by the inbox. In-memory
  transport only, so the suite stays Docker-free.

### Changed

- **BREAKING: `IWriteRepository.Save` / `SaveChangesAsync` removed.** A repository no longer commits;
  the unit of work does. Call sites move to `IUnitOfWork.SaveChangesAsync`, which is what makes one
  command one transaction rather than one save per repository touched.
- **BREAKING: `GatewayDownstreamHealthCheckOptions.ProbeOverHttp2` removed.** The compatibility facade
  obsoleted in 1.167.0 is gone; use `ProbeVersion`, whose `Auto` default negotiates per downstream.
- **BREAKING: the `MMCA.Common.UI` helper surface takes the new facades.**
  `ResultUiExtensions.NotifyOnFailure` and `ListPageActions.DeleteWithConfirmationAsync` accept
  `IToastService` / `IAppDialogService` instead of MudBlazor's `ISnackbar` / `IDialogService`. Callers
  inject the facade (registered alongside the existing MudBlazor services) and pass that.
- **Logging decorator scopes carry `{ModuleName}`.** The command/query logging scope now names the
  owning module, so a log query can separate two modules' handlers without matching type names.

### Fixed

- **No-op `VersionOverride`s removed** from `MMCA.Common.Aspire.Hosting`: the three OpenTelemetry
  references restated the central pin they already resolved to, so the overrides only created a second
  place to forget.
- **CPM and analyzer conventions documented in place.** `Directory.Packages.props` records why
  transitive pinning is deliberately off (a security pin on a transitive package needs BOTH a
  `PackageVersion` entry AND a direct `PackageReference`), and `Directory.Build.props` records why the
  five analyzers ride in as per-project `PackageReference`s rather than CPM `GlobalPackageReference`s.

## [1.167.0] - 2026-08-29

Health-gating and E2E-reliability release closing the wave6 ledger items: Http2-only services become
health-gateable under Aspire, the gateway probe negotiates its protocol on its own, and the E2E
Blazor gate waits for real interactivity instead of a fixed settle.

### Added

- **`WithH2cHealthCheck` AppHost extension** (`MMCA.Common.Aspire.Hosting`). Health-gates a project
  resource whose cleartext endpoint is Kestrel Http2-only (h2c prior knowledge), which Aspire's
  stock `WithHttpHealthCheck` cannot probe (its HTTP/1.1 request answers `HTTP_1_1_REQUIRED`
  forever, wedging every `WaitFor` on the resource). The check GETs the health path over HTTP/2
  exact version against the existing endpoint: no service, Kestrel, or infra change needed. The
  XML docs record why surfacing the `HealthProbe:Port` HTTP/1.1 listener as an Aspire endpoint was
  rejected (explicit listeners override the `ASPNETCORE_URLS` binding locally and collide on the
  fixed cleartext port).
- **`GatewayDownstreamHealthCheckOptions.ProbeVersion`** (`DownstreamProbeVersion.Auto` default).
  The downstream probe tries HTTP/2 exact first, falls back to HTTP/1.1 within the same check on a
  protocol refusal, and latches the winner per downstream for process lifetime, so mixed
  `Http1AndHttp2` cleartext services no longer need a manual opt-out registration.
- **E2E interactivity marker.** `MmcaThemeProviders` stamps `data-mmca-interactive` on the document
  root at its first interactive render (re-stamped across enhanced navigations), giving tests a
  true hydration signal.

### Changed

- **`ProbeOverHttp2` is obsolete** (warning): it remains as a facade over `ProbeVersion`; delete
  per-downstream opt-out registrations and let `Auto` negotiate.
- **`WaitForBlazorAsync` waits for real interactivity.** After the Blazor runtime check it now
  waits up to 3s for the interactivity marker (then settles one animation frame); pages that never
  hydrate, or consumers on an older `MMCA.Common.UI`, fall back to the previous
  two-frames-plus-500ms settle, so nothing hangs and the prerendered-dead-control failure class is
  closed for every consumer suite at once.

## [1.166.0] - 2026-08-28

Hardening release from the 2026-08-28 Medium-literature audit (20 articles cross-checked against the
framework; report in the workspace `Reports/`).

### Added

- **`ContractImplementationTestsBase`.** New opt-in architecture fitness base asserting every class
  implementing a `[ServiceContract]` interface is non-public, so module encapsulation is a build
  gate rather than a convention; `AllowedPublicImplementations` is the escape hatch.
- **`CHANGELOG.md` ships in every package**, and the pack metadata gains `Copyright` and
  `PackageReleaseNotes`.

### Changed

- **BREAKING: write repositories are aggregate-root-only.** `IRepository` and `IWriteRepository`
  (with `EFRepository` and its decorator) are constrained to `AuditableAggregateRootEntity`,
  matching the constraint `IUnitOfWork.GetRepository` always had; the read-side surfaces
  (`IReadRepository`, `IEntityReader`, `IEntityQuerier`) still accept any `AuditableBaseEntity`.
  Code resolving a write repository for a child entity (including test doubles constrained to
  `AuditableBaseEntity`) must widen to the aggregate-root constraint or move to the read side.
- **All registered validators run.** `ValidatingCommandDecorator` and `ValidatingQueryDecorator`
  previously ran only the first `IValidator<T>` DI happened to yield; they now run every registered
  validator and union the failures, so a command carrying both a shared and a specific validator is
  checked by both.
- **Tenant index matches the composed filter.** For entities that are both `ITenantEntity` and
  soft-deletable, the auto-created index is now composite (`TenantId`, `IsDeleted`), matching the
  AND-composed query filters; tenant-only entities keep the single-column index. No consumer ships
  tenant entities yet, so no migration is expected downstream.

### Fixed

- **`MessageBusSettings.EndpointPrefix` is actually applied.** The configured value now prefixes
  kebab-case endpoint names (namespacing queues per service on a shared broker); previously it only
  toggled kebab-casing and the value itself was discarded.

## [1.165.0] - 2026-08-28

Wave 6 extraction release: framework surface hoisted from duplicated ADC/Store/Helpdesk code
(Tier 1 items 6.1-6.7 and Tier 2 items 6.8-6.15 of the extraction plan), all additive and opt-in.

### Added

- **Read-scoping hook on `EntityControllerBase`.** An async `GetReadSpecificationAsync` hook is
  honored by all five read actions (both `GetAll` overloads, lookup, `GetById`, and export), closing
  the unscoped-export hazard class at the base; the sync `GetExportSpecification` folds in as the
  default, and `SetConcurrencyETag` widens to `protected`.
- **CRUD handler bases.** `CreateEntityHandlerBase`, `MutateEntityHandlerCore`/`Base` (Result and
  DTO shapes, with the load / NotFound / `SetOriginalRowVersion` / mutate / save sequence and
  EntityId/RowVersion/include/log extension points), and `AddChildEntityHandlerBase` /
  `RemoveChildEntityHandlerBase` join `DeleteEntityHandler`, collapsing roughly fifty near-identical
  per-app handlers.
- **Persistence read surface.** `IEntityQuerier` gains `FirstOrDefaultAsync` (predicate and
  specification overloads), `CountByAsync`/`SumByAsync` grouped aggregates, and
  `FindIncludingDeletedAsync` (active vs soft-deleted split), with `EFReadRepository` and decorator
  implementations, retiring the materialize-all-then-filter call sites.
- **Unique-constraint violation detection.** `IUniqueConstraintViolationDetector` with a
  `SqlServerUniqueConstraintViolationDetector` (SQL 2601/2627 plus message fallback), registered by
  `AddInfrastructure`.
- **Aggregate child helpers.** `RemoveChildOrNotFound` and `RestoreChild` beside the shipped
  `GetChildOrNotFound`, plus `IReactivatable`.
- **`ScopedIntegrationEventHandlerBase<TEvent>`.** The `CreateAsyncScope` preamble and
  log-and-rethrow envelope (cancellation excluded, mirroring `SafeDomainEventHandler`) hoisted from
  eighteen per-app integration-event handlers; `HandleScopedAsync` and `LogHandlerFailure` are the
  extension points.
- **gRPC Result trailer decoder.** `Metadata.ToErrors()` and `RpcException.ToResult`/`ToResult<T>`,
  the exact inverse of the shipped `ToRpcException` and living in the same file so encoder and
  decoder cannot drift; unstructured RPC failures synthesize a `Grpc.{StatusCode}` error.
- **Opt-in service-host extensions.** `AddCommonSerilog(logFilePath)` (the identical Serilog
  bootstrap all seven consumer hosts repeat, with a post-defaults configure hook) and
  `AddModuleHost()` (settings binding, `ModuleLoader` construction, and a `RegisterModules` method
  group the host drops into its own pipeline call), leaving `Program.cs` orchestration and the
  `AddApplicationDecorators()`-last ordering host-owned.
- **Push device-token providers (MMCA.Common.UI.Maui).** Both halves: the FCM provider plus
  `MauiFirebaseMessagingService` (Android) and the APNs provider plus a now-public
  `ApnsTokenBridge` (iOS/MacCatalyst), registered by `AddMauiPushDeviceTokenProvider()`; AppDelegate
  hooks, manifest/plist entries, and credentials stay app-side. Adds the `Xamarin.Firebase.Messaging`
  dependency to the MAUI package.
- **`MmcaGatewayHardeningTestsBase<TEntryPoint>`** (MMCA.Common.Testing) with eight gateway gates
  (rate-limit window, named policy, bypass paths, correlation-id generation and echo, per-downstream
  readiness, active health-check probes, forwarded-client-IP partitioning) over abstract
  route/limit/downstream inputs, plus a public `RecordingHttpForwarder` and
  `NeutralizeGlobalRateLimiter()`. Adds the `Yarp.ReverseProxy` dependency to Testing.
- **UI component bundle.** `ListPageActions`, `ListNoRecordsContent`, `InfiniteScrollSentinel`,
  `SharePageButton` + `QrCodeButton` over a new `IPublicLinkBuilder` (browser implementation
  registered by default, MAUI implementation via `AddCommonMauiPublicLinkBuilder()`),
  `ApiFileDownloadButton` (the generalized download-from-endpoint button), and
  `OfflineFirstPageSnapshot<TItem>` over `ILocalCacheStore`, all localized en+es and independently
  consumable.
- **Testing bundle.** bUnit `ConfigureDataGridListPageHost()` (encoding the load-bearing
  `SetRendererInfo`-last ordering), `ErrorSummaryMessages()`, a now-public
  `AddDeviceCapabilityDefaults()`, and E2E `SearchAndWaitForRowAsync` (deterministic waits, no
  sleeps), `ConfirmDeleteAsync`, `WaitForGridToSettleAsync`, `MeasureWebVitalsAsync`, and
  `PseudoLocalizationTestsBase`.
- **Leaf additions.** `CommonInvariants` bundle 2 (enum-defined, end-not-before-start, string
  length windows, optional max length, time-zone validity, URL well-formedness, count/uniqueness/
  flag/nullable-int members), an optional `errorCode` parameter on every `CommonValidationRules`
  rule class plus `AbsoluteUrlRules` (rejecting `javascript:`/`data:`/relative values),
  `RequireUserId()` on `ICurrentUserService`, `NotificationScopeKey` (formatter and validation
  pattern in one place, now the `ChannelKeyPattern` default), `AddMailDev()` for AppHosts,
  `GetRequiredJwtAuthority()`, `EvictTagsAsync`/`TryEvictTagsAsync` output-cache params extensions
  (throwing and best-effort variants), and `UseCommonForwardedHeaders()` reachable from the Gateway
  package.

### Changed

- **`CommonValidationRules` rule-class constructors** gained a trailing optional `errorCode`
  parameter: source-compatible for subclasses, binary-breaking for the superseded signatures (the
  PublicAPI log records the removals). Omitting the parameter is behavior-identical to before.

### Dependencies

- Aspire.Hosting (and `.Azure.CosmosDB` / `.RabbitMQ` / `.SqlServer`) 13.5.2 -> 13.5.3.
- `Grpc.AspNetCore` 2.80.0 -> 2.83.0, aligning it with the `Grpc.AspNetCore.Server.Reflection` and
  `Grpc.Net.ClientFactory` pins.
- `Microsoft.FeatureManagement` + `.AspNetCore` 4.6.0 -> 4.7.0. 4.7.0 drops the transitive
  `Microsoft.Bcl.TimeProvider` shim, so the four hosted services that called its
  `TimeProvider.Delay` extension now call the BCL `Task.Delay(TimeSpan, TimeProvider,
  CancellationToken)` overload directly (identical semantics).
- `Meziantou.Analyzer` 3.0.177 -> 3.0.190; new rule MA0219 (language attribute on XML `<c>`
  elements) is set to `none` in the shared `.editorconfig` baseline.
- `Scalar.AspNetCore` 2.17.1 -> 2.17.2.
- `MessagePack` 2.5.302 -> 3.1.8. No framework code uses it: the pin exists to lift the transitive
  the SignalR Redis backplane and Aspire.Hosting pull, and both constrain it with a lower bound
  only.
- `StackExchange.Redis` 2.13.17 -> 3.1.31 (major). The Redis Testcontainers tier passes against a
  real server; two test doubles moved off constructors 3.x deprecates.
- `Microsoft.Data.SqlClient` 6.1.6 -> 7.0.2 in the test-tier pin (`MMCA.Common.Testing` is its only
  direct reference; other projects keep resolving the 6.1.6 EF Core SqlServer floors).
- MAUI train (`MMCA.Common.UI.Maui`): `Microsoft.Maui.Controls` +
  `Microsoft.AspNetCore.Components.WebView.Maui` 10.0.80 -> 10.0.100, `CommunityToolkit.Maui`
  14.2.2 -> 15.0.1 (major), `ZXing.Net.Maui.Controls` 0.10.3 -> 0.10.4. All four TFMs build clean.
- Held at their current versions: `MassTransit` (+ `.RabbitMQ` / `.Azure.ServiceBus.Core`) 8.5.10,
  the standing v8 ceiling because v9 requires a commercial license; `SixLabors.ImageSharp` 3.1.12,
  whose Six Labors Split License is treated as within the same commercial exclusion;
  `Microsoft.OpenApi` 2.12.2, because `Microsoft.AspNetCore.OpenApi` 10.0.11 and
  `Asp.Versioning.OpenApi` 10.2.3 both constrain it below 3.0.0 (NU1608); and the two Android
  bindings `Xamarin.Firebase.Messaging` 124.1.2 and `Xamarin.AndroidX.Biometric` 1.1.0.30, whose
  newer builds resolve AndroidX past the `.Ktx` packages' upper bounds (NU1608).

## [1.164.1] - 2026-08-27

### Fixed

- **`MobileInfiniteScrollList` regained its inline retry affordance under the Result contract.**
  v1.164.0 converted the UI HTTP services to Result-returning, but the infinite-scroll component
  still signaled failure by caught exception, so converted consumers lost the inline
  failure-message-plus-Retry rendering. A new `FetchPageResult` parameter accepts the
  Result-returning fetcher and renders the failure's localized message with a Retry button; the
  tuple-returning `FetchPage` parameter keeps working but is `[Obsolete]`. Exactly one fetcher must
  be supplied (misconfiguration throws at initialization), and cancellation semantics are unchanged.

## [1.164.0] - 2026-08-27

### Added

- **Per-device session management surface.** Issued and rotated refresh sessions now stamp a `sid`
  claim (additive), and `AuthControllerBase` gains `GET my-sessions` plus `POST revoke/{sessionId}`
  backed by `RefreshSessionSummaryResponse`, an ownership-scoped `FindByIdAsync`, and
  `GetSessionsAsync`/`RevokeSessionByIdAsync` on the authentication service, so a user can review
  devices and sign out one of them or everywhere.
- **Refresh-session retention sweep.** `RefreshSessionCleanupService` purges session rows that
  stopped being usable more than `RefreshSessions:RetentionDays` (default 30) ago, gated on
  `RefreshSessions:Enabled`, with the reuse-detection-window trade-off documented on the setting.
- **Shared severity ranking and ProblemDetails reader.** `ErrorTypeSeverity` is hoisted so the HTTP
  and gRPC edges classify multi-error aggregates identically (gRPC no longer picks the first error
  positionally), and `ProblemDetailsResultReader` converts RFC 9457 payloads back into typed `Error`
  lists (`ErrorType` preserved on the MMCA error-array shape; the lossy plain-400 reverse mapping is
  documented), forming the foundation of the UI Result conversion below.
- **Result ergonomics for pages.** `ResultUiExtensions` (`TryGetValue`, `OnFailureSetError`,
  `NotifyOnFailure` with localization, deduplication, and severity ordering, plus `HasErrorType`
  helpers) and a shared deduplicating `ErrorSummary` alert component, so consumer pages convert to
  the Result contract uniformly.
- **Sessions page.** A `/profile/sessions` page (device list with a current-device badge, per-row
  revoke, sign-out-everywhere), its nav entry, and 23 localized keys in en and es, axe-scanned in
  the gallery; `NavigationFlow.md` updated.

### Changed

- **BREAKING: every `MMCA.Common.UI` HTTP-typed-client service returns `Result`/`Result<T>` instead
  of throwing `DomainInvariantViolationException`.** `ServiceExceptionHelper` is deleted;
  `HttpResultExecutor` and `ProblemDetailsResultReader` preserve `ErrorType` end to end, and
  `OperationCanceledException` still propagates for cancellation.
  `EntityServiceBase`/`ChildEntityServiceBase`/`AuthUIService` and the notification services are all
  converted (41 removals and 98 additions in the public API surface). Consumer pages migrate onto
  `ResultUiExtensions`/`ErrorSummary` rather than try/catch blocks.

## [1.163.0] - 2026-08-26

### Added

- **`MMCA.Common.Gateway` package.** The YARP gateway pieces both consumers hand-rolled now ship as
  a package: cluster profile defaults, passive health-check defaults, a route/cluster trace-header
  transform, and per-route rate-limiter policies. Route tables stay app-side by design.
- **Soft-delete completion.** `DeletedOn`/`DeletedBy` audit columns are stamped on the `IsDeleted`
  transition, the unique-index convention now appends the soft-delete clause to hand-authored
  filters instead of skipping them, a `DeleteChildren` cascade helper joins the aggregate base, and
  `SoftDeleteEnforcementTestsBase` adds a hard-delete fitness rule.
- **Result combinators.** `Bind`/`Tap`/`Ensure`/`MatchAsync` with `Task<Result<T>>` overloads and
  implicit conversions, so handler and service code chains Results without ceremony.
- **MudForm validation bridge.** An `IModelValidator`/DataAnnotations adapter for MudBlazor forms
  with localization support (`NotificationSend` converted as the reference page), and the duplicate
  `ApiEndpoint` guard removed.
- **Three new fitness rules** in `MMCA.Common.Testing.Architecture`:
  `DomainEventHandlerSaveTestsBase` (transitive IL call-graph walk proving no `SaveChanges` under an
  `IDomainEventHandler`), `ErrorCatalogTestsBase` (error-code uniqueness plus module prefix), and
  `SortableColumnConventionTestsBase` (no `TemplateColumn` with `Sortable="true"`).

### Changed

- **BREAKING: multi-device refresh sessions.** `IAuthUser` loses
  `RefreshToken`/`RefreshTokenExpiry`/`UpdateRefreshToken`/`RevokeRefreshToken`; refresh tokens now
  live in a per-user `RefreshSessions` table, SHA-256 hashed at rest, with rotation chains
  (`ReplacedByTokenHash`), reuse-detection family revocation, per-device or all-device sign-out, a
  configurable session cap, and IP/UserAgent capture. Mapping is opt-in via
  `ApplyRefreshSessionConfiguration` on the Identity context only. `AuthenticationServiceBase`
  signatures gain `ipAddress`/`userAgent`, the duplicate `user_id` claim is dropped in favor of
  `sub` only (`ClaimsPrincipalExtensions` and `AuthClaimTypes.Subject` added), and RS256 tokens now
  emit the JWKS `kid` header.
- **`ErrorType.Unexpected` maps to 500 on both edges**, and HTTP/gRPC status selection is
  severity-ranked instead of first-error-positional, so a validation error can no longer mask an
  unexpected failure in an aggregate Result.
- **h2c health probes default to HTTP/2 exact** on gateway cluster destinations, with a
  per-downstream opt-out for mixed-protocol services.

### Fixed

- **Mobile nav Logout row clearance.** The `.nav-auth-section` pinned at the bottom of the mobile
  menu had no bottom inset, so the Logout row could land under the bottom browser bar or home
  indicator; it now adds 0.75rem plus `env(safe-area-inset-bottom)`.

### Dependencies

- AngleSharp and 16 other package bumps, plus the analyzers group (3 updates).

## [1.162.0] - 2026-08-24

### Fixed

- **Stale body scroll-lock when the mobile nav closes via a link or the backdrop.** `closeMenu()` in
  the shared `navmenu.js` dispatched a non-bubbling synthetic `change` event, so the document-level
  listener that clears `document.body.style.overflow` never fired: the menu closed visually but the
  page stayed unscrollable. The MAUI `BlazorWebView` head uses the interactive router (no
  `enhancedload` re-sync), so the stale lock persisted until app restart. The synthetic event now
  bubbles (also restoring `aria-expanded`), and `closeMenu()` calls `syncOverflow()` directly.
- **`MauiGeolocationService` rejected Android approximate-only location grants.** MAUI's composite
  `LocationWhenInUse` permission reports a coarse-granted/fine-denied state (Android 12+
  "Approximate") as `Denied` on check and `Restricted` on request, and the service accepted only
  `Granted`, so approximate users silently lost location-based features. The service now treats
  `Granted` or `Restricted` as success on both the check and request paths, and a new Android-only
  coarse-location probe detects an existing approximate grant up front so those users are not
  re-prompted with the precise-upgrade dialog on every read.

## [1.161.0] - 2026-08-23

### Added

- **Sign in with Apple external login provider.** Apple joins Google and GitHub in the external
  OAuth pipeline, gated on `OAuth:Apple:ClientId` like the other providers. Apple issues no static
  client secret, so the handler mints a short-lived ES256 client-secret JWT from
  `OAuth:Apple:TeamId`, `OAuth:Apple:KeyId`, and `OAuth:Apple:PrivateKeyPem` (the .p8 content); the
  middleware handles Apple's cross-site form-post callback at `/auth/callback/apple`, and the
  single-use-code exchange flow is unchanged, so tokens never ride a redirect URL.
  `OAuthControllerBase` gains the `GET auth/oauth/apple` challenge endpoint, `IOAuthUISettings`
  gains `AppleEnabled` (default false, so existing consumers are untouched), and the shared login
  page renders the Apple button first among the social buttons (App Store guideline 4.8 requires an
  equivalent privacy-preserving option wherever third-party login is offered, and the Apple HIG asks
  for at least equal prominence), localized in en and es.

## [1.160.0] - 2026-08-22

### Added

- **Forgot-password / reset-password vertical (opt-in).** A complete account-recovery flow ships
  across the stack: `ForgotPasswordRequest` / `ResetPasswordRequest` wire contracts with framework
  validators, `ForgotPasswordHandlerBase<TUser, TCommand>` and
  `ResetPasswordHandlerBase<TUser, TCommand>` mirroring the ChangePassword vertical,
  `IPasswordResetTokenService` backed by `ICacheService` (256-bit single-use tokens hashed at rest,
  configurable TTL, bounded validation attempts, per-email request throttling via the new
  `PasswordReset` settings section), and `PasswordResetAuthControllerBase<TForgot, TReset>` exposing
  `POST forgot-password` (always 202 for well-formed input, so responses never disclose whether an
  account exists) and `POST reset-password`, both anonymous, idempotent, and behind the `auth-ip`
  rate-limit policy. The reset email is composed by overridable `ComposeSubject` / `ComposeBody` /
  `ComposeResetLink` hooks and carries both a prefilled reset link and the raw token for manual
  entry; with no `PasswordReset:ResetUrl` configured the email degrades to token-only. Apps opt in
  with two thin command records, two handler subclasses, and a sealed controller routed at `Auth`.
- **Shared password-recovery UI and E2E coverage.** `MMCA.Common.UI` adds `/forgot-password` and
  `/reset-password` pages (query-string prefill, existing password-complexity validation, an
  always-confirm submit state on the request page) plus a "Forgot password?" link on the login page,
  with new `IAuthUIService.RequestPasswordResetAsync` / `ResetPasswordAsync` members and localized
  en/es resources. `MMCA.Common.Testing.E2E` adds `ForgotPasswordPage` / `ResetPasswordPage` page
  objects and `PasswordResetTestsBase` (navigation, anti-enumeration confirmation, client
  validation, and WCAG 2.1 AA scans of both pages).

## [1.159.0] - 2026-08-22

### Added

- **Event upcaster registration extension point (ADR-010, ADR-090).** The consumer-side half of the
  event-schema versioning policy now ships as a mechanism instead of a convention:
  `IEventUpcaster<TSource, TTarget>` (a pure payload mapping from a retired integration-event
  contract to its successor) plus `services.AddEventUpcaster<TSource, TTarget, TUpcaster>()`.
  Upcasters accumulate across modules into an `IEventUpcasterRegistry` that follows chains
  (V1 to V2 to V3) to the terminal contract and preserves `MessageId` and `DateOccurred` across
  every hop, so inbox deduplication keys stay stable by construction. Misconfiguration (duplicate
  source types, self-maps, cycles) fails at host startup with the offending types named, not on the
  first message.
- **Both delivery paths honor registered upcasters.** In-process (monolith) dispatch upcasts inside
  `DomainEventDispatcher` before selecting integration handlers, which also covers outbox rows
  written before an upgrade. Broker hosts drain a retired contract with
  `RegisterUpcastedIntegrationEventConsumer<TOld>()`, a dedicated MassTransit consumer that upcasts
  to the terminal type and dispatches its handlers; handlers are written once, against the newest
  contract only.
- **Two new event fitness functions** in `MMCA.Common.Testing.Architecture`, inherited automatically
  by every `EventConventionTestsBase` subclass: no two upcasters may share a source type, and an
  upcaster's target must declare a strictly higher `SchemaVersion` than its source.
- **`AnonymousEndpointTestsBase` (MMCA.Common.Testing.Architecture).** An anonymous-endpoint fitness
  function: it scans MVC controllers and routable Blazor components by full-name reflection (no
  ASP.NET reference) and fails on any `[AllowAnonymous]` missing from the subclass's explicit
  allow-list, on a stale allow-list entry, and on an empty scan. Subclass it per repo with
  `TargetAssemblies`, `AllowedAnonymousEndpoints`, and a `MinimumScannedTypes` floor. Minimal-API
  `.AllowAnonymous()` is endpoint metadata rather than an attribute, so it stays out of reach and is
  documented as such.
- **Executable security invariants for the auth and CORS registrations.** New tests run the real
  registration code and assert the produced options: RS256 stays pinned on the forwarded JWT bearer
  path, the permissive CORS policy never supports credentials, the credentialed policy never widens
  to any origin (service host and gateway alike) and fails closed with no configured origins, and
  `RsaJwksProvider` publishes only public RSA parameters even when handed a private-key PEM.

### Changed

- **BREAKING: `AddForwardedJwtBearer` is secure by default and takes the host's configuration and
  environment.** The signature moves from
  `AddForwardedJwtBearer(string authority, string audience, bool requireHttpsMetadata = false)` to
  `AddForwardedJwtBearer(string authority, string audience, IConfiguration configuration, IHostEnvironment environment, bool? requireHttpsMetadata = null)`.
  `RequireHttpsMetadata` now resolves in three steps: the explicit argument, then the new
  `WebApplicationBuilderExtensions.RequireHttpsMetadataConfigKey`
  (`Authentication:JwtBearer:RequireHttpsMetadata`), then `true` everywhere except Development. The
  old bare `false` default applied in production too. Call sites pass
  `builder.Configuration, builder.Environment`; a deployment whose authority is genuinely plain HTTP
  (an internal-ingress `h2c` service URL) sets the configuration key to `false`, which is honored and
  logged once at startup by an internal `IStartupFilter` naming the key. The previous
  `(string authority, string audience, bool requireHttpsMetadata = false)` overload is retained for
  one release as a transitional bridge with its historical behavior, so consumer `main` branches
  keep compiling against framework source while their call sites migrate; it is deleted once the
  consumer sweep lands.

## [1.158.0] - 2026-08-21

### Added

- **Named-step HTTP edge pipeline.** The shared middleware pipeline that `UseCommonMiddlewarePipeline()`
  applies is now modeled as an ordered list of named steps rather than a straight-line method body:
  `MiddlewarePipelineStepNames` (one constant per step), `MiddlewarePipelineStep` (name plus the
  delegate that registers the step), and `MiddlewarePipelineBuilder` (`CreateDefault()` seeding the
  18 framework steps, `StepNames`, and `Build()`). The order is data now, so it can be asserted
  without starting a host.
- **Scoped extension point: `UseCommonMiddlewarePipeline(Action<MiddlewarePipelineBuilder> configure)`.**
  A host can `InsertBefore`, `InsertAfter`, `Replace`, or `Remove` steps by name instead of the
  previous all-or-nothing choice between the framework pipeline and composing its own. Unknown
  anchors and duplicate step names throw `ArgumentException`.
- **Startup-validated invariants.** `Build()` runs before any step is applied and throws
  `InvalidOperationException` naming the violated invariant when the pre-forwarded capture is not
  immediately before `UseForwardedHeaders`, authentication is not immediately before tenant
  resolution, authentication does not precede the rate limiter (ADR-019), or forwarded headers do
  not precede the HTTPS redirect. An invariant binds only when both of the steps it names are
  present, so removing a whole capability stays legal.
- **`MiddlewarePipelineOrderTestsBase` (MMCA.Common.Testing).** The edge counterpart of
  `DecoratorPipelineOrderTestsBase`: two facts that assert the step order matches the documented one
  and that `Build()` raises no invariant. Subclass it with an empty body for a host on the default
  pipeline, or override `Configure`/`ExpectedStepNames` for a host that customizes it. No database
  and no `WebApplication`, so it runs in the fast unit tier.

### Changed

- `MMCA.Common.Testing` now depends on `MMCA.Common.API` (same lockstep version) so the new test base
  can see the pipeline builder.
- `UseCommonMiddlewarePipeline()` keeps its signature and behavior exactly: it delegates to the
  validated default step list, applying the same middleware in the same order under the same
  conditionals. No host code changes.

> **Consumer versions skipped deliberately (historical note).** MMCA.ADC, MMCA.Store and MMCA.Helpdesk went from
> 1.127.0 straight to 1.131.0 on 2026-07-28. They never pinned 1.128.0, 1.129.0 or 1.130.0, and that
> is intentional, not drift. 1.128.0 was distribution-only (assemblies byte-identical to 1.127.0), so
> sweeping it alone would have cost two production deploys for no behavioural change; 1.129.0 and
> 1.130.0 were superseded within the same day by 1.131.0, which the consumers took in one pass per
> ADR-016. An audit that reports the consumers as "several versions behind" for that window is
> reading history, not a gap.

## [1.157.0] - 2026-08-20

Notification UI reliability release: fixes the bell badge and Notifications inbox going stale
until logout/login in consumer apps.

### Fixed

- **Poller slot leak in `NotificationState`.** `TryRegisterPoller` incremented an internal counter
  unconditionally while `NotificationBell` unregistered only when it held the active slot. Hosts
  rendering more than one bell (desktop app bar plus mobile nav) inside an `AuthorizeView` leaked
  one registration per authentication-state rebuild (every access-token refresh), after which no
  bell instance polled again for the life of the circuit: no initial unread-count fetch, no 30s
  poll, no navigation refresh. The counter is replaced by an owner-based slot; the bell always
  unregisters on dispose, and surviving bells take over polling when the active one goes away.
- **401 on the unread-count fetch no longer collapses to 0.** `NotificationInboxService` mapped any
  non-success response, including 401 from a stale in-memory token, to a count of 0, wiping the
  badge right after a push had optimistically incremented it. Both inbox reads now force one token
  refresh and replay on 401; a still-failing count reports unknown (`null`) and the bell leaves the
  badge untouched instead of zeroing it.
- **Push-triggered inbox refresh no longer dropped.** `NotificationInbox` discarded a refresh
  request that arrived while a load was in flight; it now queues exactly one trailing reload.

### Changed

- `INotificationInboxUIService.GetUnreadCountAsync` returns `Task<int?>` (null means unknown, never
  0 on failure). `NotificationState.TryRegisterPoller`/`UnregisterPoller` now take the registering
  owner, and `NotificationState` raises `OnPollerSlotFreed` when the polling slot frees up.
  `AuthenticatedServiceBase` gains a protected `CreateClientWithToken(string)` helper; its
  constructor is unchanged.

## [1.156.0] - 2026-08-20

Maintenance only: synced the out-of-slnx `MMCA.Common.UI.Maui` `packages.lock.json` with the
current pins. No source or behavioral changes.

## [1.155.0] - 2026-08-19

Shared UI theme refresh: the framework look-and-feel that every consumer app inherits is
professionalized in one pass. Purely visual; no palette color values, layout structure, or
component semantics changed.

### Added

- **Self-hosted Inter web font.** The theme has always named Inter first in its font stack but no
  web font was ever loaded, so every app silently fell back to Segoe UI/Arial. `MMCA.Common.UI`
  now vendors the Inter woff2 files (weights 400, 500, 600, 700, 800, latin subset, SIL OFL 1.1
  notice included) under `wwwroot/fonts/` and declares them with `font-display: swap`. Served
  same-origin via `_content/MMCA.Common.UI/`, so the existing `font-src 'self'` CSP already
  permits them. Consumers can preload the critical weights from their host page.
- **Theme override extension point.** `MmcaThemeProviders` gains an optional `Theme` parameter
  (defaults to `MMCATheme.Instance`), so an app can supply a derived `MudTheme` without forking
  the providers component. Non-breaking.
- **Brand logo slot.** `LayoutSettings.BrandLogoUrl` (default empty); when set, `NavMenu` renders
  a decorative logo image beside the brand text.
- **Section primitives** in `app.css`: `.mmca-eyebrow` (uppercase, letter-spaced section label),
  `.mmca-stat-tile` (large numeral + small label stat block), and refined
  `.mmca-section-heading` spacing. New `--mmca-primary-light` token mirrors
  `BrandColors.PrimaryLight` (`BrandColorTokenTests` extended to pin the sync).

### Changed

- **Typography scale** (`MMCATheme`): h1/h2 weight 800 and h3/h4 weight 700 with slightly
  negative tracking and tightened line heights; h5/h6 weight 600; buttons move to sentence case
  (`TextTransform: none`) at weight 600. Consumer-visible on purpose: apps whose styling assumed
  uppercase button labels should spot-check at pin-bump time. All hand-tuned palette contrast
  fixes are untouched and no palette color value changed.
- **Layout chrome polish**: hairline borders on the app bar and sidebar (rendered as box-shadows
  so layout metrics are byte-identical), a rounded active-item pill with brand accent bar in the
  nav, refined nav section-label, user-identity, and footer typography. The structural
  sticky-sidebar rules, hamburger mechanism, and notification-badge positioning are untouched.
- **Shared primitive polish**: `EmptyState`, `PageHeader`, `PageLoadingState`, and
  `PageErrorState` get spacing/typography refinements; semantics, ARIA roles, and `PageHeader`'s
  `h1` emission are unchanged. Markup snapshot baselines regenerated.

## [1.154.0] - 2026-08-18

The Section B application-wave framework halves: a gateway edge kit, an idempotency-intent
convention gate, an HTTP ETag/If-Match concurrency surface, cross-service output-cache eviction,
a best-effort dispatch helper, and a proto contract gate. Consumers move from 1.152.0 directly to
this version; 1.153.0 was never pinned by any consumer (same deliberate-skip pattern as
1.128-1.130, recorded under Unreleased).

### Added

- **Gateway edge kit (ADR-088).** New `MMCA.Common.Aspire` Gateway namespace for YARP hosts that
  reference only the Aspire package: a context-free correlation middleware (ensures and echoes
  `X-Correlation-ID`, so downstream services' `CorrelationIdMiddleware` joins one trace),
  `AddGatewayRateLimiting` (per-client-IP fixed window that includes anonymous traffic, chained
  with a global concurrency cap; `GatewayRateLimiting` settings section with configurable bypass
  prefixes; health endpoints and `/.well-known` always bypassed; unknown IP fails open; in-memory
  per replica by design), and `AddGatewayDownstreamHealthChecks` (per-service `/alive` probes on
  the Ready tag so `/health/ready` reflects downstream reachability while the ACA `/alive` probe
  stays process-local).
- **Idempotency-intent convention (ADR-017 revision).** `[NonIdempotent(justification)]` marks a
  POST as deliberately outside the idempotency-key contract, and the new
  `IdempotencyConventionTestsBase` fitness base fails any `[HttpPost]` action declaring neither
  `[Idempotent]` nor `[NonIdempotent]` (inherit-aware). `AuthControllerBase.Register` is now
  `[Idempotent]`; Login/Refresh/Revoke and OAuth exchange are declared `[NonIdempotent]` because
  token issuance must never be replay-cached. The idempotency filter's no-op-without-a-key
  behavior is pinned by tests, so adopting `[Idempotent]` broadly is client-compatible.
- **ETag / If-Match concurrency surface (ADR-035 revision).** `EntityControllerBase.GetByIdAsync`
  emits a weak ETag from the DTO's RowVersion; the new `[SupportsIfMatch]` action filter parses
  `If-Match` into request models implementing the existing `IConcurrencyAware` contract (body
  value wins when both are present) and rewrites header-sourced concurrency conflicts to 412
  Precondition Failed while body-sourced round-trips keep their 409 semantics.
- **Cross-service output-cache eviction (ADR-026/077 revision).** `OutputCacheEvictionRequested`
  (the framework's first shipped integration event; frozen wire shape) plus an API-side handler
  that evicts each tag best-effort (`cache.eviction.failed` on the new `MMCA.Common.OutputCache`
  meter) and `RegisterOutputCacheEvictionConsumer` / `AddOutputCacheEvictionHandler` wiring, so a
  mutation in one service can evict another service's output cache through the standard outbox,
  broker and inbox path.
- **Best-effort dispatch helper.** `BestEffort.ExecuteAsync(operation, logger, action, ct)` wraps
  fire-and-forget side effects: non-cancellation failures are logged once and counted
  (`besteffort.dispatch.failed`, tag `operation`, new `MMCA.Common.BestEffort` meter);
  cancellation always propagates. Replaces hand-rolled catch-all blocks at call sites.
- **Proto contract gate.** `ProtoContractTestsBase` pins a repo's `.proto` surface (package,
  services, rpcs, messages, fields with numbers, enums) against a frozen list, closing the gap
  where only integration-event payloads were contract-gated. Consumer-facing; the framework
  ships no protos.

## [1.153.0] - 2026-08-18

The Section A architecture wave: broker poison-message handling, pipeline authorization and
timeout policies, specification-driven queries with projection pushdown, keyset pagination, and
three new build gates (namespace cycles, CancellationToken declarations, public API surface).
ADRs 085-087 plus revisions to 009/014/015/019/021/031/048/054/055 document the wave.

### Added

- **Second-level broker redelivery and fault observability (ADR-087).** A message that exhausts
  `UseMessageRetry` is now rescheduled per `MessageBus:RedeliveryIntervalsSeconds` (default
  60/600/3600) before dead-lettering: always on for Azure Service Bus (native scheduling), opt-in
  via `MessageBus:EnableDelayedRedelivery` on RabbitMQ (requires the delayed-message-exchange
  plugin, which the Aspire dev container does not ship). `RegisterIntegrationEventConsumer` also
  registers a `FaultIntegrationEventConsumer<TEvent>` (opt out per event with its
  `registerFaultConsumer` parameter) that turns an otherwise silent `_error`-queue row into one
  structured Error log plus a `broker.fault.count` metric on the new `MMCA.Common.Broker` meter.
- **Circuit breaker on the outbox broker publish (ADR-009 revision).** The outbox processor's
  `IMessageBus.PublishAsync` call now runs under a Polly circuit breaker
  (`BrokerResilienceDefaults`: 0.5 failure ratio, 10 minimum throughput, 30s sampling, 15s break),
  so a dead broker sheds load fast instead of stacking publish timeouts; open-circuit failures
  follow the normal re-lease path and increment `broker.circuit.open.count`. A per-query database
  breaker was evaluated and rejected this wave; EF's retrying execution strategy remains the DB
  posture.
- **Authorization and Timeout decorators in the CQRS pipeline (ADR-014 revision).** Commands and
  queries implementing `IRequiresPermission` are checked against
  `IPermissionRegistry.HasPermission` with `ICurrentUserService.Roles`; a denial short-circuits
  with a Forbidden error and increments `cqrs.authorization.denied.count`, and the decorator sits
  outside caching so a denied query never reads or populates the cache. `IHasTimeout` requests run
  under a linked token cancelled after their budget; expiry returns a `Request.TimedOut` failure
  and increments `cqrs.timeout.count` while caller cancellation still propagates. New order:
  FeatureGate, Authorization, Logging, Caching, Validating, Timeout, Transactional.
- **Rate limiting settings, sliding window, and a distributed option (ADR-019 revision).**
  `RateLimitingSettings` (section `RateLimiting`) now backs `AddCommonRateLimiting` with an
  `Algorithm` choice (fixed or sliding window), and `Distributed=true` with a registered
  `IConnectionMultiplexer` moves the global and `UserPolicy` partitions onto a Redis-backed
  fixed-window limiter (INCR plus EXPIRE, fail-open on Redis unavailability); `auth-ip` stays
  in-process by design. Existing signatures delegate unchanged.
- **Feature-flag targeting (ADR-031 revision).** `CurrentUserTargetingContextAccessor` is
  registered via `WithTargeting`, so the built-in Targeting and Percentage filters now work
  through the existing `IFeatureGated` pipeline with no decorator change: percentage and
  group-targeted rollouts become a pure configuration exercise.
- **Specification-driven repository reads with projection pushdown (ADR-055 revision).**
  `QuerySpecification` adds ordering, string includes (with the collection split-query
  auto-switch), paging, and tracking control on top of the criteria-only base;
  `And`/`Or`/`Not` now compose by parameter substitution with per-instance caching and gain
  fluent extension forms. `IEntityQuerier` gains `ListAsync` (entity and projected overloads),
  `CountAsync` and `AnyAsync` by specification, and `IEntityQueryService` accepts
  `ISpecification` everywhere. An optional `IEntityDTOProjector` lets the generic read path
  project to DTOs in SQL instead of materializing full entities (PushNotification ships the
  reference projector with a value-equivalence test against the instance mapper).
- **Keyset pagination and deterministic paged ordering.** `GetPageByCursorAsync` pages by an
  opaque, versioned base64url cursor of (sort value, id) with `Result`-based validation of
  malformed cursors and unknown sort columns. Offset paging is now deterministic: an unsorted
  paged read orders by Id and every caller sort gains an Id tie-break.
- **Three new build gates (ADR-015 revision).** A namespace dependency-cycle fitness rule
  (signature-level, SCC-based, with a justified-allowance hook; one pre-existing Infrastructure
  cycle is exempted with per-edge rationale), a trailing-`CancellationToken` declaration rule for
  public async methods in Application and Infrastructure, and
  `Microsoft.CodeAnalysis.PublicApiAnalyzers` on every in-slnx Source project with committed
  `PublicAPI.Shipped.txt` baselines, so an accidental public-API break now fails the local build
  instead of first surfacing in the consumer canary.

### Changed

- **Inbox stays opt-in but is loudly off (ADR-021 revision).** A broker-connected host running
  without `MessageBus:EnableInbox=true` now logs a startup warning naming the duplicate-side-effect
  risk. Enabling the inbox needs no schema work on a migrated relational host (the
  `InboxMessages` table is part of the shared model; Cosmos hosts skip it).
- **Dependency refresh.** xunit.v3 4.0.0 and Testcontainers 4.14.0 (testing group), plus the
  August minor/patch group (EF Core and ASP.NET 10.0.11, dotnet/extensions 10.9.0, Meziantou
  3.0.163, Playwright 1.62.0 and more). Consumers were pre-aligned on 2026-08-18 so the version
  sweep resolves a coherent graph.

### Known consumer-sweep notes

- Consumer `DecoratorPipelineOrderTests` subclasses need `ICurrentUserService` and
  `IPermissionRegistry` test doubles once they take this version (the new decorators are in the
  default expected lists).
- A literal `CountAsync(null)` call is now ambiguous between the predicate and specification
  overloads and needs a cast.

## [1.152.0] - 2026-08-14

The 2026-08-14 bug-hunt remediation wave (this entry was added retroactively on 2026-08-18; the
tag predates it). Twenty-three defects from the full 35-unit sweep fixed in one pass (Common
#245), spanning paging, filtering, and handler edge cases; `GetProjectedAsync` gained an
`ignoreQueryFilters` parameter, a defaulted-parameter-before-CancellationToken change that
required a positional-caller and Moq sweep in consumers. Two reported findings were refuted with
evidence rather than changed. Details: `Reports/BugHunt.md` ledger (workspace) and the consumer
bump PRs ADC #122 / Store #88.

## [1.151.0] - 2026-08-14

The ADR-078 recorded follow-up: owner-scoped CSV exports and formatter hardening.

### Added

- **Row scoping for the generic CSV export.** `EntityControllerBase.GetExportSpecification()` is a
  new `protected virtual` hook whose result is applied to every page `GET {controller}/export`
  streams, through the specification parameter `IEntityQueryService.GetAllAsync` already carries for
  authorization filtering (no Application-layer change). It returns null by default, so a controller
  that overrides nothing queries unscoped and produces the byte-identical file 1.150.0 produced. A
  controller whose list endpoints row-scope reads should override it with the same specification,
  and can then relax the privileged-role gate it put on `/export` as the 1.150.0 interim mitigation:
  with the specification in force it is the query, not the role, that keeps one caller out of
  another caller's rows, so an owner can export their own data again.

### Fixed

- **CSV export omits columns it cannot render faithfully.** Binary properties (`byte[]` and
  `ReadOnlyMemory<byte>`, which covers the ubiquitous `rowVersion` concurrency token) and
  collection-typed properties used to fill every cell with a type name (`System.Byte[]`, the
  internal materialized-list type) even though the export deliberately queries with
  `includeChildren: false`. They now produce no column at all, in both the reflection column path
  and the shaped `fields=` path. Value objects and other class-typed properties are untouched and
  still render through their invariant `ToString`. A `fields=` request that names a dropped property
  now fails with the same `Error.InvalidEntityField` validation failure the JSON endpoints return
  for an unknown field, before a byte of body is written, rather than silently returning a file
  missing a column the caller asked for.

## [1.150.0] - 2026-08-14

The enterprise capability wave: eight opt-in features in one release. Everything below is inert
until a host calls the matching registration extension, so upgrading the pins alone changes no
behavior.

### Added

- **Multi-tenancy (shared-schema + database-per-tenant).** `ITenantEntity` entities gain a named
  `"Tenant"` EF query filter composing with the existing `"SoftDelete"` filter (one cached model
  serves every tenant; the tenant value is a query parameter). `TenantResolutionMiddleware`
  resolves claim-then-header per `Tenancy` settings (fail-closed `RequireTenant` default),
  `TenantSaveChangesInterceptor` stamps `TenantId` on insert and throws `CrossTenantWriteException`
  on cross-tenant writes, and per-tenant `DataSources` overrides route a tenant onto its own
  database through the same `DataSourceKey` (outbox drained per `(source, tenant)` pair; startup
  migrations get a per-tenant pass). A null tenant is the system context and sees all rows.
  Opt in with `AddMultiTenancy(configuration)`.
- **Recurring job scheduler.** `IScheduledJob` (cron via Cronos, UTC) over a `ScheduledJobs` store
  in the Default relational source, claim-leased by `ScheduledJobRunner` so exactly one replica
  runs a due job; missed occurrences run once then advance. Config cron overrides win over code
  defaults; OTel meter `MMCA.Common.Scheduler`. Opt in with `AddScheduledJobs(configuration)` +
  `AddScheduledJob<TJob>()`.
- **Audit trail.** `IAuditedEntity` aggregates get field-level change history
  (`AuditTrailEntries`, one row per changed property, written in the same transaction as the data;
  `[Pii]` values are stored as `[REDACTED]` on both sides). Retention ships as the first framework
  scheduled job (`audit-trail-cleanup`). Minimal `IAuditTrailReader` read surface. Opt in with
  `AddAuditTrail(configuration)`.
- **Data-subject export (DSAR).** `ExportUserDataHandlerBase<TUser, TQuery>` hoists the
  ADC/Store export idiom (ownership gate, best-effort `IUserDataExportSection` fan-out that
  degrades a failing section to `Available = false`), with a `UserDataExportDTO` wire envelope in
  Shared and an abstract `DataExportControllerBase` (authorized, gated by the new
  `Privacy.DataExport` feature flag) for hosts that want the JSON download surface.
- **CSV export on the generic entity controllers.** `GET {controller}/export` streams RFC 4180
  CSV (UTF-8 BOM, ISO 8601 invariant dates, columns matching the JSON field names) through the
  existing query pipeline, honoring `fields`, `filters` and sorting, capped by
  `ApplicationSettings.MaxExportRows` (default 100000) with an `X-Export-Row-Limit` header and a
  trailing truncation marker. A distinct route by design: the public output-cache policy does not
  vary by `Accept`.
- **`Enumeration<TEnumeration>` smart-enum base** in `Shared/ValueObjects` (closed sets with
  behavior: `FromValue`/`FromName` returning `Result<T>`, frozen lookups, name-based JSON via
  `EnumerationJsonConverterFactory` registered in `AddAPI`, EF `EnumerationValueConverter` pair).
- **Azure Key Vault configuration provider.** `AddCommonKeyVaultConfiguration()` (Aspire package)
  wires `KeyVault:Uri` into the configuration pipeline via `DefaultAzureCredential`; no-op when
  the key is absent, optional reload interval, requires the Key Vault Secrets User role the
  deployment sample already grants.
- **HybridCache substrate (opt-in).** `AddCommonHybridCache()` swaps `ICacheService` to a
  HybridCache-backed implementation (L1 + L2, stampede protection) under a disjoint
  `hc:` keyspace so the old and new serialization formats can never cross-read; counters bypass
  the local cache to keep L2-only semantics. `ICacheService` gains a non-breaking
  `GetOrCreateAsync` default member. The default path without the call is unchanged.

### Changed

- **`IPhysicalDbContextFactory` gained an abstract member** `Create(DataSourceKey, PhysicalDataSource)`
  (per-tenant routing). Custom implementors must add it; the framework implementation and all
  shipped call sites are updated.
- **Repository `ignoreQueryFilters: true` now means "include soft-deleted rows" only**: the
  tenant filter survives via the named-filter overload, so an admin read can no longer silently
  cross tenants. Callers of EF's own parameterless `IgnoreQueryFilters()` on raw `Table` surfaces
  still bypass every filter; prefer the repository parameter.
- New pins: `Cronos` 0.13.0, `Microsoft.Extensions.Caching.Hybrid` 10.8.0 (10.9.0 skews shared
  Microsoft.Extensions transitives to 10.0.11), `Azure.Extensions.AspNetCore.Configuration.Secrets`
  1.5.1.

## [1.149.0] - 2026-08-13

A single-fix release: the scoped bulk mark-read introduced in 1.148.0 never persisted its marks.

### Fixed

- **Scoped mark-all-read silently no-oped.** `MarkAllNotificationsReadHandler`'s scoped branch
  joined the tracked `UserNotification` query with `PushNotification`'s no-tracking source, and an
  `AsNoTracking` call anywhere in a composed EF query switches the whole query to no-tracking, so
  the loaded rows were never tracked and `SaveChangesAsync` persisted nothing (the endpoint still
  returned 204). The scoped branch now joins the tracked `Table`; the `select un` projection
  materializes only `UserNotification`, so no `PushNotification` instances are tracked. Caught by
  MMCA.ADC's integration tier; new SQLite-backed regression tests in Infrastructure.Tests run the
  real handler against real change tracking and fail under the old code. Unscoped reads and the
  read-only scoped queries (inbox, unread count) were unaffected.

## [1.148.0] - 2026-08-13

Event-scoped notifications and palette-aware shared section styles.

### Added

- **Notification scope keys.** `PushNotification` gained an optional opaque `ScopeKey` (max 128,
  e.g. `event:2`) so a consuming app can scope the notification inbox, the unread badge and bulk
  mark-read to its current context. `SendPushNotificationRequest` and `PushNotificationDTO` carry
  the key as init properties (no constructor break); the inbox, unread-count and read-all endpoints
  accept an optional `scope` query parameter. Semantics: an absent scope keeps every query
  byte-identical to the legacy shape (the unread-count and mark-all-read paths only join
  `PushNotification` when a scope is supplied, so they never inherit its soft-delete filter); a
  supplied scope selects rows whose key is null or matches. Scope is a view filter, not a security
  boundary.
- **`INotificationScopeProvider` in `MMCA.Common.UI`**: resolves the app's current scope key.
  `AddNotificationUI()` registers a null-returning default via `TryAddScoped`, so apps that never
  register a provider (Store, Helpdesk) are byte-for-byte unaffected. `PushNotificationService`
  stamps the current scope onto unscoped sends and `NotificationInboxService` threads it through
  every scoped read, so what gets sent and what gets shown always resolve to one scope.

### Fixed

- **Shared section styles now follow the theme.** `.mmca-section-heading .mud-icon` and
  `.mmca-section-description` in `app.css` used hardcoded black values that vanished (watermark) or
  failed contrast (description text) on the dark palette; both now derive from the MudBlazor
  palette variables, with the `-light` heading variant keeping its white ink on dark bands.

## [1.147.0] - 2026-08-13

A single-fix release: the MAUI barcode-scan surface now follows the in-app language.

### Added

- **`UseCommonBarcodeScanner(Func<string> cancelText, Func<string> cameraDescription)` overload in
  `MMCA.Common.UI.Maui`**: the localization-correct way to wire the camera scanner. Both delegates
  are invoked once per scan, when the modal page is built, so the scan surface follows the user's
  in-app language choice. `MauiBarcodeScannerService` gained the matching
  `(Func<string>, Func<string>)` constructor.

### Fixed

- **The MAUI scan page no longer ignores the in-app language.** `UseCommonBarcodeScanner` resolved
  its cancel label and camera description at `MauiAppBuilder` time, which runs before
  `MauiCultureInitializer` restores the persisted culture (ADR-027), so the modal rendered in the
  DEVICE language for the life of the process even after the user switched language in the app.
  Both strings now resolve per scan through the new delegate overload. The existing string overload
  keeps working unchanged (it wraps the values as `() => value`), so no consumer has to move; its
  XML doc now states plainly that those values are fixed at startup and points heads with a language
  switcher at the delegate overload. This removes the limitation recorded in ADR-071.

## [1.146.0] - 2026-08-12

A single-fix release so the OpenAPI guard ships in the same consumer sweep as 1.145.0 (which was
tagged hours earlier and is superseded by this version in every consumer pin).

### Fixed

- **URL-segment-versioned routes no longer fail OpenAPI document generation.** A route such as
  `[Route("api/v{version:apiVersion}/orders")]` turned `GET /openapi/{documentName}.json` into a
  500: MVC leaves `ApiParameterDescription.ParameterDescriptor` null for a route token with no
  matching action parameter, and `Asp.Versioning.OpenApi` 10.2.1 dereferences it without a null
  check inside `XmlCommentsTransformer`. `AddCommonApiVersioning()` and `AddCommonOpenApi()` now
  register `ApiParameterDescriptorBackfillProvider`, an `IApiDescriptionProvider` that runs last and
  fills a placeholder descriptor wherever one is missing. This closes the 1.144.0 known issue below.
  The guard is deliberately general: an unbound `{tenant}` or `{region}` token fails identically,
  because it is the token being unbound, not the versioning, that produces the null. Existing
  descriptors are never replaced, so the guard goes inert once the upstream null check lands and can
  then be removed without a behavior change. No consumer action is required, and header-versioned
  hosts (the entire current consumer surface) are unaffected either way.

## [1.145.0] - 2026-08-12

A feature release adding a shared QR-code display component and a device barcode-scanning
capability to the UI packages, plus a security pin lifting a vulnerable transitive dependency.

### Added

- **`QrCodeImage` component in `MMCA.Common.UI`**: renders a QR code for a given `Payload` as an
  inline base64 data URI (QRCoder `PngByteQRCode`, managed path only). Required `AltText` parameter
  keeps consumers accessible by default; `PixelsPerModule`, `ErrorCorrection`
  (new `QrErrorCorrectionLevel` enum, default Medium) and `Class` cover sizing and styling. Blank
  payloads render nothing; the bitmap is re-encoded only when a bitmap-affecting parameter changes.
- **`IBarcodeScannerService` device capability in `MMCA.Common.UI`** (`bool IsSupported`,
  `Task<string?> ScanAsync(CancellationToken)`; never throws, `null` means cancelled, denied or
  unsupported), with a `NullBarcodeScannerService` fallback registered by
  `AddDeviceCapabilityDefaults()` beside the existing media-picker capability.
- **MAUI implementation in `MMCA.Common.UI.Maui`**: `UseCommonBarcodeScanner(cancelText,
  cameraDescription)` opts a head in (wraps ZXing's `UseBarcodeReader()` and overrides the null
  registration); `MauiBarcodeScannerService` pushes a modal scan page (2D formats) whose decode,
  cancel, back-gesture and token-cancellation paths all resolve exactly once. Supported on Android
  and iOS; other targets keep the null fallback.

### Dependencies

- New: `QRCoder` 1.8.0 (MIT) in `MMCA.Common.UI`; `ZXing.Net.Maui.Controls` 0.10.3 (MIT) in
  `MMCA.Common.UI.Maui`.
- **Security**: direct `SSH.NET` 2026.0.0 pin in `MMCA.Common.Testing` (and the Redis test tier)
  to lift the vulnerable transitive brought in by Testcontainers
  ([GHSA-q939-rpr3-3284](https://github.com/advisories/GHSA-q939-rpr3-3284), high severity,
  ScpClient recursive-download path traversal). CPM does not pin transitives, hence the direct
  reference; no MMCA code uses SSH.NET.

## [1.144.0] - 2026-08-11

A dependency-refresh release driven by the August Dependabot sweep, plus the framework changes the
Asp.Versioning 10.2 analyzers required. No consumer code changes are needed for header-versioned v1
APIs (the entire current consumer surface): the served OpenAPI path stays `/openapi/v1.json`.

### Changed

- **`AddCommonOpenApi()` now registers OpenAPI through the API-versioning builder**
  (`AddApiVersioning().AddOpenApi()`), and **`MapCommonOpenApi()` serves one document per discovered
  API version** via `MapOpenApi().WithDocumentPerVersion()`. For today's v1-only hosts the output is
  unchanged (`/openapi/v1.json`, name derived from the `'v'VVV` group-name format); once a host
  introduces v2.0 it gets its own `/openapi/v2.json` instead of bleeding into the v1 document. This
  adopts the guidance behind the new AV0029/AV0030 analyzers.
- **`AddCommonApiVersioning()` no longer restates inherited defaults**: the explicit 1.0
  `DefaultApiVersion` (already the framework default, AV0011) and the API-explorer copies of
  `DefaultApiVersion`/`AssumeDefaultVersionWhenUnspecified` (inherited from the versioning options,
  AV0024) are removed. Runtime behavior is identical.
- **New `MMCA.Common.API` dependency: `Asp.Versioning.OpenApi` 10.2.1**, which supplies the
  versioning-aware OpenAPI registration and the per-version document convention.

### Dependencies

- Asp.Versioning.Mvc / Asp.Versioning.Mvc.ApiExplorer 10.0.1 to 10.2.1 (ships new AV-prefixed
  Roslyn analyzers; consumers that reference these packages directly and pin them centrally must
  bump to 10.2.1 to avoid an NU1605 downgrade, and may see new AV diagnostics in their own hosts).
- MudBlazor 9.7.0 to 9.8.0 (consumers referencing MudBlazor directly must pin at least 9.8.0).
- AngleSharp 1.7.0 to 1.7.1, Scalar.AspNetCore 2.16.17 to 2.16.18.
- Analyzers: Meziantou.Analyzer 3.0.141, Roslynator.Analyzers 4.16.0, SonarAnalyzer.CSharp 10.32.0.

### Known issues

- Upstream Asp.Versioning 10.2.1 throws a `NullReferenceException` in its XML-comments OpenAPI
  transformer when a route uses URL-segment versioning (`v{version:apiVersion}`), returning 500 from
  the document endpoint. No MMCA consumer uses URL-segment versioning (all versioning is
  header-based), so nothing is affected today; tracked as a consumer-facing caveat until fixed
  upstream.

## [1.143.0] - 2026-08-07

A governance and documentation release: no behavioral changes, and the shipped assemblies are
functionally identical to 1.142.0 (only an XML documentation line differs). Consumers take it as a
routine lockstep sweep (ADR-016).

### Changed

- **Namespace-matches-folder is now build-enforced repo-wide (IDE0130 at warning).** The shared
  analyzer baseline promotes `dotnet_style_namespace_match_folder` from suggestion to warning, so
  under `TreatWarningsAsErrors` a stale namespace after a file move fails the build. The deliberate
  flat-namespace surfaces (`Testing.Architecture` bases, `Testing.UI` infrastructure,
  `MMCA.Common.Aspire` DataProtection extensions, the API.Tests convention fake) are documented
  exceptions; their public namespaces are unchanged.
- **`OutboxSettings` retry-backoff XML documentation now mentions the retry jitter**, so the
  IntelliSense contract matches the processor's actual delay behavior.

## [1.142.0] - 2026-08-05

The Low-severity closure release: the bug-hunt ledger's entire remaining Common Low tail (L2-L5,
L8-L11, L14-L17), each adversarially re-verified against source before its fix. Nothing here is
breaking and no consumer migration is needed, but three items change observable behavior (see
Changed).

### Changed

- **`GetByIdAsync(id)` now respects the soft-delete filter (L4).** The id-only overload used
  `FindAsync`, which returns tracked soft-deleted entities and bypasses the global query filter. It
  now issues the same filtered query as the includes overload while staying tracked (the generic
  delete/update handlers depend on tracking); a soft-deleted id returns null.
- **A corrupt `Result<T>` payload now throws instead of deserializing as a fake success (L17).**
  JSON carrying neither `value` nor `errors` (truncated write, partial cache corruption, `{}`)
  produced `Result.Success(default)`. The generic converter now throws `JsonException`; the
  non-generic `Result` still round-trips `{}` as success by design.
- **Money display is currency-aware (L5, L14).** `ToDisplayString` rendered `$` for every currency;
  it now maps the currency to its symbol. `ToDisplayRange` computed one min/max across
  mixed-currency collections under the first item's code; it now renders one range per currency.

### Fixed

- **In-flight reads can no longer re-cache data a write just invalidated (L2).** A read racing the
  post-commit eviction could store the stale value it had already fetched. Post-commit invalidation
  now fires a second, delayed eviction to close the window; the cache service being a singleton
  makes the detached follow-up safe.
- **A transient JWKS key-build failure is no longer cached for the process lifetime (L3).** The
  provider's `Lazy<JsonWebKeySet>` used the default mode, which permanently caches a factory
  exception; `PublicationOnly` lets a later call retry.
- **`EfInboxStore` detaches the losing entry after a duplicate-key insert (L8).** The abandoned
  `Added` entity previously stayed tracked and failed every later `SaveChangesAsync` on that scope.
- **Auth-claim parsing is culture-invariant (L9).** `CurrentUserService` read numeric claims with
  the current culture while `TokenService` writes them invariantly; on some host cultures a valid
  claim silently parsed to null.
- **Int filters parse invariantly like their sibling strategies (L10).** `IntFilterStrategy` was
  the one strategy tracking the request culture; a failed parse fell through to an unfiltered query.
- **`NotificationHubService.StartAsync` is single-flight (L11).** Concurrent first starts could
  each build and start a hub connection, orphaning one (leaked socket, duplicate registrations).
  Disposal stays non-blocking and idempotent.
- **Warm-up port resolution survives a trailing slash (L15).** The `ASPNETCORE_URLS` fallback now
  selects the cleartext entry from a semicolon list and trims a trailing `/` before parsing the
  port, so self-HTTP warm-up no longer silently falls back to the default port.
- **The MAUI media picker no longer leaks a file stream on a pre-cancelled pick (L16).** The
  cancellation check now runs before the file is opened.

## [1.141.0] - 2026-08-04

A bug-hunt closure release: ten verified defects across Shared, Application, Infrastructure, API, UI
and MAUI, each reproduced against source before the fix. No public API changed and nothing here is
breaking, but one item changes a generated index and therefore needs a consumer migration (see
below).

### Fixed

- **Sub-1 page numbers no longer 500 the notification reads (H19).** Both notification handlers
  passed the raw `PageNumber` into `PaginationMetadata`, which throws on a negative, even though
  `PagingMath` had already floored the page to 1 for the query itself. The metadata page is now
  floored the same way, matching `EntityQueryService`.
- **A failed notification-hub connect no longer disables the hub for the process lifetime (H20).**
  `NotificationHubService` left the connection field populated after a terminal connect failure, so
  every later `StartAsync` no-opped at the null guard. Automatic reconnect only covers drops after a
  successful start, so live notifications never recovered. A connection that never started is now
  cleared and disposed.
- **Deleting an aggregate invalidates its cached reads (M50).** `DeleteEntityCommand` implemented no
  cache contract, leaving every cached read of a deleted aggregate stale. It now implements
  `ICacheInvalidating` against the aggregate-prefix convention consumers already key under; an empty
  prefix opts out.
- **`BETWEEN` rejects malformed ranges (M51).** The operator validated through `ParseList`, which
  drops unparseable and empty segments, so `5,abc,10` and `5,,10` passed as two-bound ranges and the
  strategy applied bounds the caller never asked for. Exactly two parseable segments are now
  required.
- **Cookie session refresh no longer serializes every user behind one lock (M52).**
  `CookieSessionRefresher` held a single process-wide semaphore across the outbound refresh call, so
  unrelated users' cold navigations queued behind whichever refresh was in flight. The lock is now
  striped by refresh token via `KeyedSemaphoreStripe`.
- **Concurrent token hydration stops losing a token (M53).** Both token storage services used an
  unguarded `??=` for single-flight hydration; on a genuinely multi-threaded Blazor Server circuit
  the later of two hydrates overwrote the other's token. The slot is now taken under a `Lock` and
  each caller clears only its own task.
- **A notification arriving after teardown no longer throws back at the hub (M54).** The
  `NotificationListener` callback dispatched a render unguarded, so an event delivered after the
  component was disposed surfaced inside the hub service's receive handler. It now carries the same
  `ObjectDisposedException` / `InvalidOperationException` guard as its sibling components.
- **MAUI token writes are ordered so a partial failure stays recoverable (M55).**
  `MauiTokenStorageService` wrote the access token before the refresh token with no rollback, so a
  failed refresh write left a new access token paired with a stale refresh token whose refresh path
  was already dead. Refresh is written first and a failed access write drops both. H14 semantics are
  unchanged.
- **`PaginationMetadata` cannot be constructed invalid (M56).** Validation lived only in the
  constructor, so object initializers, `with` expressions and System.Text.Json could each build a
  negative instance. The properties are now semi-auto and validate in `init`. The `init` accessors
  are deliberate: the record has two explicit constructors and no `[JsonConstructor]`, so
  deserialization runs through the parameterless constructor plus init setters, and removing them
  would produce all-zero metadata in every client reading a paged response.
- **Soft-deleted push notifications release their dedup slot (M58).**
  `PushNotificationConfiguration` declared its unique dedup index with a hand-authored filter, and
  `SoftDeleteUniqueIndexConvention` deliberately leaves hand-authored filters alone, so this was the
  one unique index on a soft-deletable entity without the `IsDeleted = 0` predicate. A soft-deleted
  notification therefore occupied its dedup key forever and every later send under that key was
  rejected by an index the application could not see. The index now opts in through
  `HasSoftDeleteFilter(additionalFilter: "[DedupKey] IS NOT NULL")`, the shared predicate builder the
  convention itself uses, which reads the column name from the model and the identifier quoting from
  the engine instead of hard-coding SQL Server syntax.

### Consumer action required

M58 changes a generated index, so consumers that map `PushNotification` need an EF migration in the
same sweep that takes this version. It is index-only (drop and recreate with the composed filter);
there is no table or column change and no data movement.

## [1.140.0] - 2026-08-04

A dependency-refresh release (Dependabot group #199, 16 minor/patch updates). No API or behavior
change. Notables: MassTransit 8.5.5 to 8.5.10 (stays on the v8 line per the license pin),
Grpc 2.80 to 2.83, bunit 2.8.6 to 2.9.0 and AngleSharp 1.6 to 1.7 (test tier),
Testcontainers.MsSql/RabbitMq 4.8 to 4.13, Microsoft.Data.SqlClient 6.1.1 to 6.1.6,
Asp.Versioning 10.0.1, System.IdentityModel.Tokens.Jwt 8.22.0, Scalar 2.16.17, and both analyzer
packages (Meziantou 3.0.138, Sonar 10.31) with zero new findings at error severity. Consumers must
align their own pins for the packages Common exposes without PrivateAssets (bunit, Grpc pair,
Asp.Versioning, IdentityModel, Scalar) in the same sweep to avoid NU1605.

## [1.139.0] - 2026-08-04

A one-item contract-honesty release.

### Removed (breaking)

- **`IEntityQueryService.GetAllForLookupAsync` loses its `orderBy` parameter.** The parameter was
  accepted and silently dropped since introduction: the repository contract has no ordering hook and
  the EF implementation always orders lookups by the projected display name, so every caller got
  name ordering regardless. No consumer passes the argument; the observable behavior of every lookup
  endpoint is unchanged. The compile-time break is confined to test mocks that enumerated the old
  five-argument signature (both apps' fixes ride this sweep). The interface remarks now document the
  fixed name ordering; if entity-level lookup ordering ever becomes a real requirement, the path is
  widening the repository contract, not restoring a decorative parameter. Repository-level
  `GetAllAsync` ordering is unaffected.

## [1.138.0] - 2026-08-03

The Wave 5 move-to-Common extraction (workspace extraction plan, wave 5): everything the
2026-08-03 cross-repo scan confirmed as duplicated between MMCA.ADC and MMCA.Store moves into the
framework, plus the long-deferred Identity use-case bases (plan items 3.2/3.3/3.4). Every addition
is additive: no existing public member changed, no EF schema change (the `OwnsMoney` and converter
swaps are proven facet-identical to the hand-rolled consumer blocks), and consumers keep their
error codes, routes, and behaviors byte-for-byte except where a change is called out below.

### Added

- **Kestrel endpoint extension** (`ConfigureEndpointsWithHealthProbe`, MMCA.Common.Aspire): the
  h2c-with-HTTP/1.1-health-probe listener profile previously copy-pasted across five service
  hosts, parameterized by `HttpProtocols` so mixed-protocol hosts are the same call.
- **`SelfHttpWarmupTaskBase`** (MMCA.Common.Aspire): the self-HTTP warm-up skeleton (server-started
  wait, port resolution, non-fatal error handling) shared by six service hosts; subclasses supply
  only `Name`, `WarmupPaths`, and optional HTTP-version/success-semantics overrides.
- **`WithE2eRegistrationThrottleLift`** (MMCA.Common.Aspire.Hosting): the E2E registration-throttle
  lift both AppHosts carried inline.
- **EF persistence helpers** (MMCA.Common.Infrastructure): `EmailValueConverter` /
  `PhoneNumberValueConverter` (plus nullable variants), the `OwnsMoney(...)` owned-type extension
  (including the `NoCurrency` materialization sentinel), and `HasSoftDeleteFilter` for hand-authored
  non-unique indexes (the sibling of `SoftDeleteUniqueIndexConvention`).
- **`IdentityModuleDbSeederBase<TUser>`** + `SeedAccount` (MMCA.Common.Infrastructure): the
  per-account seed idiom with app-supplied account lists, user factory, and an opt-in seed gate.
- **`CommonInvariants`** gains `EnsurePreferredCultureIsValid`, `EnsurePreferredThemeIsValid`,
  `EnsureMoneyIsNotNegative`, `EnsureIntIsPositive`, and `EnsureCollectionIsNotEmpty<T>`.
- **`OwnedByUserSpecification<TEntity, TId>`** (MMCA.Common.Domain): "owned by user" filtering over
  the audit `CreatedBy` column.
- **Identity contracts** (MMCA.Common.Domain): `IPasswordChangeableUser`, `IUserPreferences`, and
  `IErasableUser` (interface-dispatched delete, so aggregates that shadow `Delete()` stay correct).
- **Users use-case handler bases** (MMCA.Common.Application, plan item 3.2): ChangePassword,
  ChangePreferences, GetPreferences (read-repository path), and DeleteUser (virtual
  before/after-delete hooks plus a post-commit work queue), with `UserOwnershipRule` and the
  generic `SoftDeletedUserValidator<TUser>` (3.3), and shared `ChangePreferencesRequest` /
  `UserPreferencesResponse` / `GetUserPreferencesQuery` payload types (MMCA.Common.Shared).
- **`UserAccountAuthControllerBase`** (MMCA.Common.API): the password/preferences endpoints as a
  subclass of the unchanged `AuthControllerBase`; app commands stay app-side via factory hooks.
- **Testing**: `JwtTokenGenerator.ConfigureInProcessTokenValidation` (in-process JWT validation for
  cross-service tiers; adds the JwtBearer package dependency), `CrossServiceFixtureBase` +
  `TestPolling` (the multi-host Testcontainers SQL/RabbitMQ scaffold; adds Testcontainers.MsSql and
  Testcontainers.RabbitMq, test tier only), `DependencyInjectionAssert`,
  `ModuleConformanceTestsBase<TModule>` (Testing.Architecture), and `WebVitalsBudget` with
  `AssertWithinBudget` (Testing.E2E).
- **UI**: `AddUIModule<TModule>` module-registration extension. **UI.Maui** becomes the hybrid host
  layer: `MainPageBase` (back-navigation + JSRuntime dispatch glue), the hardened
  `MauiTokenStorageService` (degrades gracefully on OS keystore invalidation) with
  `AddCommonMauiTokenStorage()`, and the `NativeThemeSync` component.

### Fixed

- **`EntityQueryService.GetAllForLookupAsync` now forwards its `where` predicate** to the
  repository; previously the parameter was accepted and silently dropped, forcing consumers to
  hand-roll lookup readers.

### Changed

- **MMCA.Common.UI.Maui packaging**: the project moves to the Razor SDK to compile its new
  component; the WebView.Maui reference excludes build assets so consuming MAUI Blazor heads keep
  sole ownership of the static-web-asset pipeline. No consumer-visible API change.
- **Log text standardization**: the Users handler bases and warm-up base emit standardized message
  templates (for example "User {UserId} password changed"); levels and semantics are unchanged, but
  generator-assigned EventIds move to the shared holders, so telemetry keyed on EventId (rather
  than message text) needs re-pinning.

## [1.137.0] - 2026-08-03

A production-hardening release closing the high and medium impact gaps from the 2026-08-03
production-patterns audit: durable DataProtection for multi-replica hosts, request-body
fingerprinting and fail-open degradation for idempotency, cache-outage resilience, a governed SQL
command timeout, client-side idempotency keys, retry jitter, and outbox/cache/idempotency metrics.
Everything is additive or config-gated except the one signature change called out under Changed.

### Added

- **`AddCommonDataProtection()`** (MMCA.Common.Aspire): shared DataProtection key ring with Azure
  Blob persistence and optional Key Vault at-rest key encryption. Config-gated on
  `DataProtection:BlobStorageUri` so local dev keeps framework defaults; multi-replica hosts doing
  cookie or antiforgery crypto stop minting per-replica ephemeral key rings.
- **Idempotency request fingerprint**: `IdempotencyFilter` stores a SHA-256 hash of the request body
  and answers **422 Unprocessable Entity** when an `Idempotency-Key` is reused with a different
  payload (409 keeps meaning "original still in flight"). Records cached by earlier versions carry
  no hash and still replay unchanged.
- **Idempotency observability**: structured logging plus the new `MMCA.Common.Idempotency` meter
  (`idempotency.replayed`, `idempotency.conflict` tagged by kind, `idempotency.degraded`).
- **Outbox metrics** on the existing `MMCA.Common.Outbox` meter: `outbox.processed.count`,
  `outbox.dispatch.lag` (OccurredOn to ProcessedOn, seconds), and an `outbox.pending.depth` gauge.
- **Query-cache metrics**: `cqrs.query.cache.hit` / `cqrs.query.cache.miss` on the CQRS meter.
- **`Persistence:CommandTimeoutSeconds`** (default 30): a governed, overridable SQL command timeout
  applied by `SQLServerDbContext`.
- **Client-side idempotency keys**: new shared `IdempotencyHeaders` constant;
  `EntityServiceBase.AddAsync` now emits a stable `Idempotency-Key` reused across every retry
  attempt, and `AuthenticatedServiceBase.NewIdempotencyKey()` serves hand-rolled services.
- **`SoftDeletedUserCache`** helper: single home for the `user:deleted:{id}` marker key shape, so
  identity modules can write the marker through on delete instead of relying on an eviction whose
  prefix never matched.
- **Push send dedup**: optional `DedupKey` on `SendPushNotificationCommand` and `PushNotification`
  backed by a filtered unique index; a replay returns the original notification instead of sending
  twice. `NotificationsController.SendAsync` is now `[Idempotent]` and maps the client key into the
  command.

### Changed

- **Cache reads fail open.** `CachingQueryDecorator`, `IdempotencyFilter`, and
  `SoftDeletedUserMiddleware` now treat cache faults as misses (logged and counted) instead of
  failing the request: a Redis outage degrades to uncached reads and unguarded writes rather than
  500s on every authenticated request. The soft-delete check falls back to the validator query and
  only then proceeds open; 15-minute access tokens bound the exposure.
- **UI retry policy**: exponential backoff gains jitter, 408 and 429 are retried, 501 and 505 are
  not, and the policy honors the caller's `CancellationToken`; the outbox retry backoff gains
  jitter in the same pass.
- **Shared `APIClient` timeout**: the UI-layer HTTP client is bounded at
  `HttpResilienceDefaults.TotalRequestTimeout` (90s) instead of the 100s framework default.
- **Breaking (direct callers only)**: `SoftDeletedUserMiddleware.InvokeAsync` gained an `ILogger`
  parameter. Convention-activated middleware usage (every known consumer) is unaffected.

### Security

- **`System.Security.Cryptography.Xml` lifted to 10.0.10.** The DataProtection package chain pulls
  10.0.7 (five high advisories); projects with the AspNetCore framework reference prune it, but
  Aspire AppHosts resolve it as a real package. MMCA.Common.Aspire now references the patched
  version directly (pruning disabled for the project so the pin reaches the nuspec and package-mode
  consumers inherit it).

## [1.136.0] - 2026-08-03

A shared-layout fix release: the desktop sidebar now stays pinned while the page scrolls,
and the signed-in user name no longer renders twice on a phone. Both are pure UI changes in
MMCA.Common.UI; consumers pick them up with the pin bump and no code change.

### Fixed

- **The desktop sidebar stays pinned while the page scrolls.** It is exactly one viewport tall and
  relies on `position: sticky`, so on any page taller than the screen its background stopped one
  viewport down and the page background showed beside the content. Sticky resolves against the
  nearest ancestor scroll container, and two rules were creating dead ones that never scroll:
  `html, body { overflow-y: auto }` in `app.css`, and `.page { overflow-x: hidden }` in
  `MainLayout.razor.css` (a non-visible `overflow-x` forces the computed `overflow-y` from
  `visible` to `auto`). The first is removed; the second is now `clip`, which bounds horizontal
  overflow without establishing a scrollport. Consumers get the fix with no code change.

### Changed

- **The signed-in user name no longer repeats on the mobile top row.** `NavMenu`'s
  `.toprow-user-name` span is removed. That row only ever renders below 1024px, which is exactly
  where the hamburger menu's `.nav-auth-section` already shows the name above Logout, so it was
  always a duplicate and it competed for room on the narrowest row in the layout. On a phone the
  name is now visible after opening the menu rather than always on screen; hosts wanting an
  always-visible indicator should add an avatar or account icon via their app-bar components.

## [1.135.0] - 2026-08-01

The BugHunt remediation release: 24 verified defects fixed across persistence, event delivery,
the API boundary, shared contracts, and the query/caching/UI pipeline (workspace BugHunt ledger
M1-M14, M29-M39). Every finding was adversarially re-verified against source before its fix was
implemented. Four changes are behavioral and called out explicitly below.

### Changed (behavioral)

- **`SafeDomainEventHandler` now rethrows instead of swallowing.** The class always promised that a
  failed handler would be retried via the outbox, but the swallow meant the dispatch pipeline marked
  the rows processed and the work was lost permanently. Failures now propagate (log-and-rethrow
  filter; `OperationCanceledException` passes through unlogged), so the outbox retry and dead-letter
  paths engage. Consequence on the interceptor path: one rethrowing handler skips the processed
  stamp for that save's entire local batch, so every local event in it redelivers. Delivery is
  at-least-once; subclasses must tolerate repeats, including repeats of sibling events. No shipped
  consumer subclasses this type today.
- **Malformed money payloads fail fast.** The Shared `CurrencyJsonConverter` rejects non-string
  JSON tokens with a `JsonException` (parity with the API-layer converter), and `Money`'s
  `[JsonConstructor]` throws `ArgumentNullException` on a null currency instead of materializing an
  instance that fails later in `Add`/`IsZero`. "No currency" is expressed by the `Currency.None`
  sentinel, never null; EF value converters in consumers must materialize the sentinel for
  empty or unknown stored codes (MMCA.Store already does as of its 2026-08-01 deploy).
- **Direct repository saves stamp the acting user.** `EFRepository.Save()`/`SaveChangesAsync()`
  route through the `ApplicationDbContext` user-id overloads, so audit columns record the real
  actor instead of the system sentinel. No production caller exists today; the change protects
  future direct-save callers.
- **Sort validation accepts mapped DTO names, and pagination metadata is corrected.** Sort-column
  validation now consults `DTOToEntityPropertyMap` first (parity with filter validation), so mapped
  names that previously returned 400 validate and sort. Pagination metadata is built through the
  validating constructor with floors applied: `pageSize=0` no longer reports `PageSize=0` for a
  one-row fetch, the offset-overflow sentinel reports the clamped page size, and an unpaginated
  read of more than the 1000-row materialization cap now reports the 1000 actually returned rather
  than the total.

### Added

- **`IDistributedLock`** (Application) with a Redis implementation (`SET NX PX`, owner-token Lua
  release) and an exact-key in-process fallback, registered like the cache with an optional
  `IConnectionMultiplexer`. The idempotency filter uses it to close the cross-replica
  double-execution window; when the lock is held elsewhere it waits, replays the holder's stored
  response, and only conflicts when nothing was stored. Hosts without Redis keep prior behavior.
- **`TransactionCommitAmbiguousException`**: a transient failure during the commit phase no longer
  re-enters the execution-strategy delegate (which could duplicate a commit that actually landed);
  it surfaces as this wrapper with the original as inner. Recovery is the API's `[Idempotent]`
  replay. The multi-source sequential-commit case is documented as a known limitation.
- **User-scoped push-device deletion**: `IPushDeviceRegistrar.DeleteAsync(userId, installationId, ...)`
  (default interface implementation keeps external implementors compiling). The devices endpoint
  verifies installation ownership via the `user:{userId}` tag and returns 204 for unknown and
  not-owned ids alike, so deletion is no longer possible with a leaked installation id and the
  response shape leaks no existence information.
- **`TryParse<TIdentifier>` companion** to the deliberately coercing `Parse`, for callers that must
  distinguish malformed input from legitimate defaults (bool/enum route values especially).

### Fixed

- **Persistence**: the bounded multi-pass save loop throws (naming the dirty contexts) instead of
  silently dropping changes materialized after the third pass; domain-event capture skips exactly
  the entries the identity-insert path temporarily hides as Unchanged, so their events dispatch
  with the round that actually inserts the rows (events raised on genuinely Unchanged aggregates
  keep dispatching).
- **Event delivery**: a graceful shutdown mid-batch best-effort persists the in-memory processed
  stamps (bounded 5s token, never masks the cancellation), closing the 300s lease-expiry
  redelivery window; `BrokerEventBus` batch publish stages all rows in one save with one signal.
- **Background services**: every warmup task is bounded (120s), so a hanging dependency lands on
  the log-and-continue path instead of keeping `/health/ready` closed and the replica out of
  rotation indefinitely.
- **API boundary**: the idempotency filter stores and replays body-less 2xx responses (204) without
  stamping a content type; a registration losing the unique-index race now surfaces
  `Auth.EmailAlreadyExists` instead of a generic conflict; a `ResultFailureException` with no
  errors surfaces its message as the gRPC detail while preserving `StatusCode.Internal` in all
  four call shapes.
- **Caching**: prefix eviction scans every non-replica Redis server with per-server error
  tolerance and deletes per key (a cross-slot multi-key `DEL` throws on the production OSS-cluster
  topology); `MemoryCacheService` serializes set/remove/prefix-remove per key and scopes eviction
  callbacks to their own entry token, closing a race that left live entries invisible to prefix
  invalidation; the client-keyed projection and accessor caches are capped at 512 entries each,
  with past-cap requests computed per request (projection is skipped rather than compiled per
  request).
- **CQRS decorators**: the FeatureGate/Validating decorators build their failure factories lazily,
  so a handler whose result type is not `Result`/`Result<T>` resolves instead of dying with
  `TypeInitializationException` at first resolve.
- **UI**: `MobileInfiniteScrollList.ResetAsync` cancels the in-flight fetch and a generation
  counter discards stale appends and duplicate page fetches; `ThemeToggle` and
  `MmcaThemeProviders` guard their theme-change rerenders against disposal.

## [1.133.0] - 2026-07-30

### Fixed

- **Changing the language on a MAUI Blazor Hybrid head now takes effect immediately.** 1.132.0 fixed
  the switcher navigating to a server endpoint no hybrid head hosts, but the language still did not
  change: it only appeared after the next cold start, and only if the process was genuinely killed
  rather than swiped away.

  `CultureInfo.CurrentCulture` and `CurrentUICulture` are backed by an `AsyncLocal`, so the value flows
  with the `ExecutionContext` and is restored every time that context is re-entered, taking precedence
  over `DefaultThreadCurrentUICulture`. `MauiCultureInitializer` runs inside `MauiAppBuilder.Build()`,
  before any window exists, so the context it wrote to is the ancestor of every later dispatch,
  including the Blazor renderer's. A switch could then set the thread defaults and force-load the
  WebView, and the re-attach would re-enter the startup context, restore the launch culture, and render
  the old language for the rest of the session.

  `MauiCultureStore.ApplyToProcess` now sets the thread defaults and nothing else. With no code path
  assigning `Current*`, no thread or context materializes a culture of its own, so the defaults govern
  everywhere and a switch lands across the whole app at once. Web heads were never affected: request
  localization sets the culture per request, inside each request's own context, so nothing long-lived
  is pinned. Verified on an Android emulator, switching live with no process restart.

- **The mobile top-row actions no longer overlap the hamburger.** `.toprow-actions` carried
  `min-width: 0` plus the default `flex-shrink: 1`, so the `width: 100%` brand container squeezed it
  below its own content width. Its contents are `nowrap` with `overflow: visible`, so they spilled into
  the `4.5rem` that `.top-row` reserves for the absolutely positioned `.navbar-toggler`.

  Signed out, the spill was small enough to clip only the theme toggle. Signed in there are two more
  items, so it grew large enough to hide the user name behind the hamburger almost entirely.
  `flex: 0 0 auto` pins the group to its content width and lets the brand give way instead, which is
  what `.top-row .container-fluid` (`min-width: 0`) and `.navbar-brand` (`text-overflow: ellipsis`)
  were already set up to do. This was never MAUI-specific: every phone-width web render had it.

- **Preference writes no longer spend a 401 per theme or culture toggle on a rejected session.** The
  write is best-effort, so the response was never inspected and a 401 does not throw. The only guard
  was that the token be non-empty, which an expired token passes, and the shared auth handler neither
  refreshes nor retries. A session the API had stopped accepting therefore cost one silent failed
  request per toggle, with no user-visible symptom, which at low traffic is enough on its own to trip a
  failed-request alert rule.

  `ApiUserPreferenceWriter` now skips the call when the token is not usable (reusing the freshness
  check token storage already applies before re-acquiring), and skips it when the current token is one
  the API has already rejected. It remembers the rejected token rather than latching a flag, so a fresh
  sign-in resumes writing with no reset step. `ApiUserPreferenceReader` gets the freshness guard for
  the same reason. Nothing changes for the user: the choice is applied and persisted locally before the
  write, and the caller could never observe the failure.

## [1.132.0] - 2026-07-29

### Fixed

- **Switching language now works on MAUI Blazor Hybrid heads.** The culture switcher navigated to
  `/culture/set`, a server endpoint mapped by `MapCultureEndpoint()`. A hybrid head hosts no ASP.NET
  pipeline, so the Blazor `Router` resolved that path instead, matched no page, and rendered the
  not-found page: on Android, picking Spanish answered "Page Not Found" and dropped the user off the
  page they were on. The same call sits on the login path, so signing in with a stored `es` preference
  on a device running in English landed on the not-found page instead of the destination.

  Culture application is now behind `ICultureApplier`. `AddUIShared` keeps the web behaviour as the
  default (`EndpointCultureApplier`, the same endpoint round trip, unchanged for web heads);
  `MMCA.Common.UI.Maui` supplies `MauiCultureApplier`, which switches the process culture, persists the
  choice to device preferences, and reloads the WebView so the tree re-renders under the new culture.
  `MauiCultureInitializer` restores the persisted culture during `MauiAppBuilder.Build()`, so the
  choice survives an app restart and the first render is already correct. Both are wired by
  `UseMauiDeviceCapabilities()`, so hybrid heads need no code change; `UseMauiCulture()` is separately
  callable for a head that composes its own registrations.

  `<html lang>` now follows the active culture on every head. A Blazor Web head emits it server-side
  from `CurrentCulture`, but a hybrid head serves a static `index.html` that cannot be templated, so it
  kept declaring the hardcoded language after a switch and misreported the page language to assistive
  technology (WCAG 3.1.1). The new non-visual `DocumentLanguage` component, rendered once by
  `MainLayout`, sets it on first interactive render; it is a no-op on web heads, where the server
  already emitted the same value. Note that no automated gate catches this class of defect: axe checks
  that `lang` is present and well-formed, never that it is correct.

  `SupportedCultures.ResolveClosest` is new: it resolves an arbitrary culture name to the closest
  allowlisted one (exact match, then language, then the default), so a hybrid head starting from a
  device locale of `es-MX` gets `es` rather than falling back to English. Web heads already got this
  from request localization's `Accept-Language` matching; this keeps the two paths from drifting.

## [1.131.0] - 2026-07-28

### Fixed

- **Optional infrastructure health checks no longer gate readiness.** The Redis and RabbitMQ checks
  registered by `AddInfrastructureHealthChecks` are now tagged `optional` and excluded from
  `/health/ready`; they still report on `/health`.

  This made the method unsafe to adopt. `/health/ready` includes every check not tagged `live`, so a
  host calling `AddInfrastructureHealthChecks` had its readiness gated on Redis. Both consumer apps
  degrade gracefully without Redis (`DistributedCacheService` falls back to `MemoryCacheService`), so
  a cache blip would have taken EVERY replica out of rotation simultaneously and converted a partial
  degradation into a total outage. The database check stays untagged and still gates readiness, which
  is correct: a host that cannot reach its own database cannot serve correct responses.

  New public `HealthCheckTags` (`Live` / `Ready` / `Optional`) replaces the magic strings and
  documents the distinction. Tag a check `Optional` when the app has a working fallback; leave it
  untagged only when the app genuinely cannot serve without it.

## [1.130.0] - 2026-07-28

### Changed

- **`AuthControllerBase` now applies the anti-spray throttle by default.** `LoginAsync` and
  `RegisterAsync` carry `[EnableRateLimiting(RateLimitPolicyAuthIp)]`, so every consumer inheriting
  the base gets per-IP protection on its anonymous credential endpoints without opting in.

  This closes the half-measure in 1.129.0: that release lifted the *policy* into the framework but
  left each app to *attach* it, and an app that simply inherited these actions (MMCA.Store) silently
  had no spray protection at all. The global limiter deliberately no-ops for anonymous traffic and
  account lockout is per-email, so a spray (one password, many emails) from one source was
  unthrottled there.

  `RefreshAsync` is deliberately NOT throttled: refresh is automatic and periodic, and Blazor Server
  issues it server-side, so every Server-circuit user shares the UI host's IP. A per-IP window would
  throttle ordinary token renewal for everyone behind that host. A test asserts that absence so a
  later "consistency" change has to argue with it.

  **Consumer note:** a host inheriting `AuthControllerBase` must call `AddCommonRateLimiting()`, or
  it fails at startup on an unregistered policy. All current consumers already do. Consumers that
  already attach the attribute on their own overrides (MMCA.ADC) are unaffected; the explicit
  attribute is redundant but harmless.

## [1.129.0] - 2026-07-28

Extraction wave from the 2026-07-27 drift analysis: reusable infrastructure that had been duplicated
across MMCA.ADC and MMCA.Store moves into the framework. Consumers adopt during the version sweep.

### BREAKING

- **`MMCA.Common.API`: `AddCommonRateLimiting` now registers an `"auth-ip"` policy.** A consumer that
  already registers a policy of that name must DELETE its own registration when bumping, because
  `RateLimiterOptions.AddPolicy` throws on a duplicate name and the host will fail at startup.
  MMCA.ADC is the only consumer in that position today.

  ```csharp
  // Before (per-consumer, in the Identity service host):
  var authIpPermitLimit = builder.Configuration.GetValue("RateLimiting:AuthIp:PermitLimit", 30);
  services.AddRateLimiter(options => options.AddPolicy("auth-ip", httpContext => { /* ... */ }));

  // After: delete the block above. The policy ships with AddCommonRateLimiting; tune it there.
  services.AddCommonRateLimiting(authIpPermitLimit: 30);

  // Endpoints reference the shared constant instead of the string literal:
  [EnableRateLimiting(WebApplicationBuilderExtensions.RateLimitPolicyAuthIp)]
  ```

### Added

- **`MMCA.Common.API`: per-IP anonymous authentication throttle** (`RateLimitPolicyAuthIp`,
  `authIpPermitLimit` defaulting to 30 req/min). The global limiter deliberately no-ops for anonymous
  traffic and account lockout is per-email, so a password spray from one source was otherwise
  unthrottled. Fails OPEN on an unattributable client IP, so the in-process TestServer (where
  `RemoteIpAddress` is null) is never throttled.
- **`MMCA.Common.Aspire`: SQL Server readiness check** in `AddInfrastructureHealthChecks`, with an
  opt-in `requireSqlServer` fail-fast. The asymmetry with the silently-skipping Redis and RabbitMQ
  branches is deliberate: an optional cache may legitimately be absent, a service database may not.
  Adds `AspNetCore.HealthChecks.SqlServer` 9.0.0, matching the Redis/RabbitMQ sibling version.
- **`MMCA.Common.Testing.Architecture`: `ObservabilityConventionTestsBase`**, the SLO alert-to-runbook
  pairing gate. Reads the embedded `infra.main.bicep` / `infra.OPERATIONS.md` from the DERIVED type's
  assembly via a virtual `ResourceAssembly`, so a subclass needs no extra wiring.
- **`MMCA.Common.Testing`: `GracefulShutdownTestsBase<TEntryPoint>` and
  `ProductionHostApplicationFactory<TEntryPoint>`.** The factory pins the environment to `Production`
  (exercising the realistic CORS/HSTS branches a default Development boot skips) and captures the
  started `IHost` so the shutdown test can drive `StopAsync` directly.

## [1.128.0] - 2026-07-25

Distribution release. **No source changes: the compiled assemblies are identical to 1.127.0.** What
changes is where the packages are published, how the release authenticates, and what the package
listing looks like. **No consumer action is required**, and bumping to this version is optional for
anyone already on 1.127.0.

### Added

- **The packages are published to nuget.org.** Until now they went only to GitHub Packages, whose
  NuGet registry requires a personal access token with `read:packages` **even for public packages**
  (only its Container registry allows anonymous pulls). The consequence was that
  `dotnet add package MMCA.Common.API`, the line printed in the README, in the getting-started
  guide, and throughout the article series, failed for everyone outside the owning account: a 401,
  not a package. A nuget.org search for `MMCA.Common` returned no hits at all. Both registries now
  receive every release from the same tag and the same pack step, so they cannot drift in content.
  GitHub Packages is retained as a mirror, not deprecated. See ADR-053.

- **Package listing metadata**, which is the entire first impression for anyone arriving from search
  rather than from the docs: `PackageProjectUrl`, `PackageIcon` (a new 128px brand mark packed once
  for all packages), and `PackageTags`, all set once in `Directory.Build.props`. The repository
  README was already packed into every package and now serves as the listing page.

### Changed

- **Release authentication is keyless.** Both publishing jobs request a GitHub OIDC token
  (`permissions: id-token: write`) and exchange it through `NuGet/login@v1` for an API key valid for
  one hour, immediately before the push. No long-lived credential exists in the repository, so there
  is nothing to leak and nothing to rotate; a stored key would have carried a 365-day maximum
  lifetime and failed the release on expiry. The exchange is authorized by a policy on nuget.org
  pinned to the permanent GitHub ids of the owner, the repository, and **this workflow file**, which
  is what defeats a delete-and-recreate resurrection attack. The trade-off is that the workflow file
  name is now load-bearing: renaming or splitting `release.yml` breaks publishing until the policy
  is updated. nuget.org itself now marks API keys "Not recommended" for automated publishing.

- **The README is rewritten as the package listing page it actually is.** It ships inside every
  package, so it now leads with what the framework is and why it exists, the install line, the
  fifteen-minute path through MMCA.Helpdesk, and links to the reference library, the ADR index, the
  scorecard, and the article series. Relative links became absolute, because relative links do not
  resolve on nuget.org. Drops a stale ADR range and a path that has not existed since the ADRs moved
  to the Website repository.

- **The em dashes are gone from all fifteen package `Description` values.** That text is the listing
  copy on nuget.org, and em dashes are banned across this workspace.

## [1.127.0] - 2026-07-25

Performance release from a second evidence-led pass over the framework's read, save and background
paths. No breaking changes and no public API changes: every item is a cost reduction or a fix to
something that was measurably doing more work than it needed to. Two items change what reaches the
database (emitted SQL, and two new indexes), so read the migration note below before sweeping.

**Consumer action required:** the two new outbox/inbox indexes need one EF migration per consumer
service database. Nothing else in this release touches a consumer.

### Fixed

- **Dynamic-LINQ filter values were inlined into SQL as literals instead of parameters.**
  Every filter strategy and the dynamic sort called System.Linq.Dynamic.Core with the default
  `ParsingConfig`, which leaves `UseParameterizedNamesInDynamicQuery` off, so each `@0` argument
  became a `ConstantExpression` and EF inlined it. A filtered read emitted
  `WHERE [Name] = 'Widget'` rather than `WHERE [Name] = @p`. Every distinct filter value therefore
  produced distinct SQL text: a SQL Server plan-cache entry per value, no plan reuse across them,
  and a miss in EF's compiled-query cache on every request, on the hottest read path in every
  consumer. A single shared parameterizing config is now threaded through all 58 dynamic-LINQ call
  sites. Two requests filtering the same property with different values now produce byte-identical
  SQL. New `ToQueryString` assertions pin this; nothing in the suite inspected emitted SQL before,
  which is why it went unnoticed.

- **The outbox signal accumulated one wake-up per save instead of one per batch.**
  `OutboxSignal` used `new SemaphoreSlim(0)`, whose maxCount is `int.MaxValue`, so the
  `SemaphoreFullException` catch at the release site was unreachable and permits piled up. After a
  burst of N event-raising saves the processor woke N times, and each surplus cycle issued a
  candidate-fetch query per relational data source that returned nothing. Capped at one permit,
  which the existing catch already anticipated: one batch drains everything.

- **Both retention sweeps ran unindexed.**
  `IX_OutboxMessages_Pending` is filtered `WHERE [ProcessedOn] IS NULL`, which excludes exactly the
  rows `OutboxCleanupService` looks for, so the six-hourly processed sweep scanned the largest
  partition of the table; the inbox purge filtered `ProcessedOn` against a table indexed only on
  `MessageId`. Adds `IX_OutboxMessages_Processed` (filtered `IS NOT NULL`) and
  `IX_InboxMessages_ProcessedOn`. The pending index also gains `RetryCount` and `LockedUntil` as
  included columns, since the poll filters on both and every candidate row was costing a key lookup.

- **Change detection ran three times per save.**
  `ChangeTracker.Entries<T>()` triggers a full `DetectChanges` on every call and memoizes nothing.
  The audit interceptor and the domain-event interceptor each scan the tracker from `SavingChanges`,
  and EF detects again before building the save, so a save paid three O(tracked entities x
  properties) snapshot comparisons where one suffices. `ApplicationDbContext` now detects once up
  front and suppresses automatic detection for the rest of the save, restoring the caller's setting
  afterwards. Safe because the interceptors write through `entry.Property(...).CurrentValue` and
  `Add`, both of which take effect without detection.

- **The by-id fast path was unreachable for any entity declaring a navigation.**
  Introduced in v1.119.0, it required zero includes, but the REST by-id action defaults
  `includeFKs` to true. Those reads fell back to the dynamic-filter pipeline and emitted
  `SELECT TOP(1000) ... WHERE Id = @p` with a client-side `FirstOrDefault`, where a keyed `TOP 1`
  would do. Supported includes are now passed into the repository's include overload, which applies
  the same `Include` calls and auto-applies `AsSplitQuery` for child collections. Cross-source
  ("unsupported") includes still take the pipeline, since only its navigation populator can
  batch-load across physical sources.

### Changed

- **Per-request allocations on the query pipeline and the decorator pipeline.**
  `LoggingQueryDecorator` allocated a dictionary and boxed scope state on every query at every log
  level, including when logging was disabled; it now uses `LoggerMessage.DefineScope` like the
  command decorator already did, and both time with `Stopwatch.GetTimestamp` rather than allocating
  a `Stopwatch`. `QueryFieldService` rebuilt its `MemberInit` projection tree per request; the
  projection and the shaping-accessor subset are now cached per entity type and normalized field
  set. `RepositoryFactory` reflected over constructors on every repository resolution and now caches
  a compiled `ObjectFactory` per closed type. `EntityDataSourceRegistry.GetPhysicalSourcesInUse`
  re-projected over every registered entity on each call (both background services call it every
  poll) and is now precomputed on the snapshot.

- **`ExistsAsync` no longer applies the Cosmos `COUNT` workaround to every provider.**
  It branches on provider, so everything except Cosmos gets `AnyAsync` and short-circuits at the
  first match instead of reading every matching row.

### Added

- **Regression coverage for the paths this release touches.** `QueryParameterizationTests`
  (emitted-SQL assertions, including the plan-reuse invariant stated directly),
  `SaveChangeDetectionTests` (exactly one detection pass per save, plus that suppression costs no
  behaviour), `OutboxSignalTests`, and five `[MemoryDiagnoser]` benchmarks over `ApplyFilters`,
  `ApplySorting` and `ShapeCollectionData` with allocation ceilings committed to
  `perf-baseline.json`, so the per-request parse and shaping cost cannot grow unnoticed.

## [1.126.0] - 2026-07-25

Hardening release from a read of the framework's request and background paths. No breaking changes:
every item is a behavioural fix or a bound on something previously unbounded. The two settings
additions have defaults that preserve existing behaviour except where that behaviour was the bug.

### Fixed
- **The dynamic-filter property cache grew without bound from the query string.**
  `QueryFilterService` memoized failed lookups as well as successful ones in a `static`,
  never-evicted dictionary keyed by names taken straight from `?filters[X].operator=...`. Any caller
  could grow it for the life of the process, one nonexistent filter name at a time, while each
  request came back as a well-formed 400 that showed nothing in error metrics. Only resolved lookups
  are cached now; a miss costs a reflection lookup instead. `QueryFilterModelBinder` gained a
  per-request cap of 50 distinct filters to bound that cost (surplus entries are dropped, not
  rejected, since they were never valid filters).

- **Paginating the notification inbox and history overflowed to a negative `OFFSET`.**
  Both handlers derived `(PageNumber - 1) * PageSize` in 32-bit, which wraps negative for page
  numbers near `int.MaxValue`. SQL Server rejects a negative `OFFSET` outright rather than treating
  it as zero, so the request became a 500 instead of the empty page that page genuinely holds.
  `EntityQueryPipeline` had already solved this in 64-bit; the arithmetic now lives once in
  `PagingMath.Clamp` and all three call sites use it. It also floors the page size, which the
  `[Range]` attributes at the API boundary enforce but a direct handler caller does not inherit.

- **A nested transaction threw instead of joining the ambient one.**
  `DbContextFactory.BeginTransaction` began a transaction on every cached context unconditionally,
  while `CommitTransaction` and `RollbackTransaction` both skipped contexts without one. An
  `ITransactional` command whose handler also called `ExecuteInTransactionAsync` therefore hit
  `InvalidOperationException` from EF. `ExecuteInTransactionAsync` is now re-entrant: an inner call
  joins the ambient transaction and returns directly, and begin, commit, rollback and the
  deferred-event flush belong to the outermost call alone. Note that simply skipping the second
  begin would have been worse than the exception: the inner commit would then make the outer scope's
  earlier work durable ahead of its own decision, turning nesting into a silent partial commit.

- **A failed outbox message was retried on the lease, not on a schedule.**
  `OutboxProcessor` incremented `RetryCount` on failure but left the row's claim in place, and the
  poll skips leased rows, so a failure was retried only after the full `Outbox:LeaseSeconds` (300s by
  default) regardless of `PollingIntervalSeconds` or an explicit signal. The retry cadence was an
  accident of the lease rather than a decision. Failures now re-lease for an explicit exponential
  backoff, `Outbox:RetryBackoffBaseSeconds` (default 10) doubling per attempt, capped at the lease.

- **Nested filter paths ignored the type they pointed at.**
  Every dotted path (`Category.Name`) was routed to the string strategy regardless of its leaf type,
  so a nested non-string leaf passed validation for a string-only operator such as `IS EMPTY` and
  then failed inside Dynamic LINQ at query-build time: a 500 for what is really a bad request. The
  leaf type is now resolved by walking the path, identically in `ApplyFilters` and `ValidateFilters`.
  A path that cannot be walked keeps the previous string behaviour, so nothing that works today
  starts failing.

- **The `async void` capability listeners could take the host down.**
  `DeepLinkListener`, `PushRegistrationListener` and `OfflineBanner` caught only
  `ObjectDisposedException` and `InvalidOperationException`. Anything else escaped onto the thread
  pool with no caller to observe it: process termination under MAUI, an unobserved exception outside
  the circuit's error handling under Blazor Server. `PushRegistrationService.RegisterAsync` reaches
  the network and a platform token provider, so it was the likeliest to throw something else. All
  three now log exhaustively.

### Added
- `Outbox:RetryBackoffBaseSeconds` (default 10, capped at `LeaseSeconds`): the base of the
  exponential backoff applied to a failed outbox message before it is retried.
- A Docker-gated Redis integration tier (`Tests/Core/MMCA.Common.Infrastructure.Redis.Tests`, outside
  the `.slnx`, its own CI job) exercising `DistributedCacheService` against a real Redis. This is the
  tier that would have caught the 1.125.0 counter regression fixed in 1.125.2: the unit tests mock
  `IDistributedCache`, so they assert the calls made and never the storage format Redis ends up
  holding, and a counter written as a string and read back as a hash round-trips perfectly against a
  mock. It covers the counter round-trip, TTL application, concurrent increments, and prefix
  eviction over a live `SCAN`.

### Changed
- The `LoginProtectionService` comments no longer claim the attempt counters are incremented
  atomically. They have not been since 1.125.2 traded atomicity for readability, and they now name
  the residual weakness plainly: concurrent guesses can undercount, so a burst can stay under
  `MaxFailedAttempts`, while sequential guessing still trips the lockout. Closing that gap needs
  either a Lua script against the hash layout or moving counters off `IDistributedCache`.

## [1.125.2] - 2026-07-24

Patch fixing a regression introduced by `ICacheService.IncrementAsync` in 1.125.0.
**Consumers must take this instead of 1.125.0 or 1.125.1.** Those two versions break registration
and login on any host backed by Redis.

### Fixed
- **The Redis `INCR` fast path wrote a value its own reader could not parse.**
  `DistributedCacheService.IncrementAsync` used `StringIncrementAsync`, which writes a Redis
  **string**, while `StackExchangeRedisCache` stores every entry as a Redis **hash** (`absexp` /
  `sldexp` / `data`, read back with `HMGET`). The first increment created a string at the counter's
  key; the next read of that key failed with `WRONGTYPE`, which surfaced as a 500 on the endpoint
  owning the counter. In practice that is **registration** (`CheckRegistrationRateLimitAsync` reads
  the per-IP counter before every sign-up) and the ADR-029 **login lockout** counters. A host using
  the in-memory cache was unaffected, which is why the framework's own tests and CI stayed green;
  MMCA.ADC's end-to-end suite caught it, failing every registration after the first.

  `IncrementAsync` now goes through `IDistributedCache` for both the read and the write, so the
  counter is stored the same way it is read. It is therefore a read-modify-write again and can
  undercount under genuinely concurrent increments; for a brute-force counter a rare lost increment
  is a much smaller problem than the counter being unreadable. Restoring atomicity means either
  running the whole update as one Lua script against the hash layout, or moving counters out of
  `IDistributedCache` so both sides speak Redis strings.

## [1.125.1] - 2026-07-24

Patch fixing a regression introduced by the `ICurrentUserService.Roles` addition in 1.125.0.
**Consumers should take this instead of 1.125.0.**

### Fixed
- **`Roles` and `IsInRole` broke against implementations that do not expose a full principal.** The
  new `Roles` default interface member read role claims off `User` and nothing else. Two problems
  follow from it being a *default interface member*, which runs against every implementation rather
  than only the `CurrentUserService` shipped here:
  - It dereferenced `User` unguarded. The shipped implementation never returns null (it falls back to
    an empty `ClaimsPrincipal`), but a mocked `ICurrentUserService` returns null for an unconfigured
    reference property, so an `IsInRole` check became a `NullReferenceException`.
  - It ignored `Role`, which is also part of this interface. An implementation that populates `Role`
    but not a full principal reported *no* roles, silently turning an authorization check into a
    denial.

  `User` is now null-guarded, and `Roles` falls back to `Role` when the principal yields no role
  claims. Claims still win when present, so a multi-role principal is read in full. Caught by
  MMCA.ADC's suite on the 1.125.0 bump (38 failures, then 7 after the null guard alone); with this
  fix its 2227 tests pass with no consumer change.

## [1.125.0] - 2026-07-24

Correctness release from a review of the MMCA.Common and MMCA.ADC codebases, plus additive feature
work extracted from the MMCA.Store Sales consistency-guards PR (Store #39). No public API is removed,
but **three fixes change behavior at the API edge** and are called out under Changed below: the
ownership filter now denies by default, unparseable filter values are rejected instead of ignored,
and only successful responses are cached for idempotent replay.

### Security
- **Login lockout could be bypassed by changing an email's capitalization (ADR-029).**
  `LoginProtectionService` built its `login:lockout:` and `login:attempts:` keys from the raw request
  string while the user lookup resolved through the `Email` value object (trim + lowercase), so
  `User@x.com`, `user@x.com`, and a padded variant targeted one account but got three independent
  counters and lockouts: cycling capitalization reset the exponential backoff indefinitely. Keys now
  route through the same normalization, with a trim-and-lowercase fallback for malformed addresses
  (which never match a user but still increment a counter).
- **Idempotency keys were global, so one caller's response could be replayed to another (ADR-017).**
  The cache key was `idempotency:{client-supplied header}` and nothing else, so two callers choosing
  the same value shared an entry and one user's serialized response body was served to the other;
  with services sharing a cache instance the collision also crossed endpoints and services. The key
  is now `SHA-256(subject | method | route template | client key)`, where subject is the `user_id`
  claim or `anon:{remote address}`.
- **The ownership filter failed open (ADR-033).** `OwnerOrAdminFilter` called `next()` whenever the
  owner parameter could not be resolved (absent, non-int, or inside a bound model), so it silently
  stopped guarding any action whose parameter was optional or non-integer. It now denies by default;
  see Changed.

### Fixed
- **Domain events raised by an in-process handler were silently discarded (ADR-003).** The post-dispatch
  cleanup cleared each aggregate's event list wholesale, which also wiped anything a handler raised on
  that same aggregate during dispatch: those events arrived after the capture and were removed before
  any later capture could see them, so they never dispatched and never reached the outbox. Capture now
  snapshots each aggregate's events and removes exactly those, via the new
  `IAggregateRoot.RemoveDomainEvents`.
- **An execution-strategy retry duplicated inserts and outbox rows (ADR-003).**
  `ExecuteInTransactionAsync` re-runs its delegate against the same cached `DbContext` instances, so
  entities added by a failed attempt were still `Added` and were inserted again, and because capture
  runs on every `SavingChanges` pass while events are cleared only after a successful save, each
  attempt appended another outbox row per event: one transient SQL failure published every integration
  event twice. Retries now reset the change tracker, and an abandoned capture's staged rows are
  discarded.
- **A save could throw "Collection was modified".** `DbContextFactory` enumerated its context
  dictionary while each save dispatched domain events in-process; a handler reaching a
  not-yet-materialized data source calls `GetDbContext`, which writes into that dictionary mid-loop.
  Every enumeration now works from a snapshot, and `SaveChangesAsync` re-loops (bounded) so a context
  materialized during the save is still saved rather than skipped.
- **Prefix cache invalidation could miss a live entry (ADR-026).** `MemoryCacheService` removed a key
  from its tracking table on *every* eviction reason, but `IMemoryCache` queues post-eviction callbacks
  to the thread pool, so overwriting a live key could delete the tracking record for the entry that
  just replaced it. The entry stayed cached but invisible to `RemoveByPrefixAsync`, clearable only by
  its TTL. The callback now skips `EvictionReason.Replaced`.
- **A renamed filter property was validated and then silently dropped (ADR-034).** `ApplyFilters` fell
  back to the DTO property name while `ValidateFilters` fell back to the mapped entity name, so a plain
  `DTOToEntityPropertyMap` rename passed validation and was then skipped, returning an *unfiltered*
  result set with a 200. Both now share one resolver.
- **Pagination edges.** A page number near `int.MaxValue` overflowed the checked 32-bit Skip offset into
  a 500 instead of the empty page it describes (now 64-bit and range-checked); an unpaginated read
  reported the 1000-row safety cap as `TotalItemCount`, claiming the set was exactly that size (now
  counts only when the materialized rows reach the cap); and `PaginationMetadata.PageSize` reported the
  requested size rather than the clamped one the pipeline applied.
- **`IsInRole` saw only the first role claim.** It compared against `ICurrentUserService.Role`, so a
  principal holding several roles failed the check for all but whichever was listed first. Latent while
  tokens carry one role, and it would have surfaced as a silent authorization denial. Added
  `ICurrentUserService.Roles` (default interface member) and redefined `IsInRole` over it.
- **The outbox processor burned retries on shutdown (ADR-003).** Its general `catch` also caught the
  cancellation raised at host shutdown, incrementing `RetryCount` and stamping `LastError` on the whole
  remainder of the batch, so a graceful restart could dead-letter messages never actually attempted.
- **The keyed by-id fast path was unreachable (ADR-034).** `IsPrimaryKeyOnlyLookup` treated `includeFKs`
  as disqualifying while `EntityControllerBase.GetByIdAsync` defaults it to `true`, so every REST by-id
  read fell through to the dynamic-filter pipeline (parsed string predicate, `TOP 1000`, client-side
  `FirstOrDefault`) where a keyed `TOP 1 WHERE Id = @id` would do.
- **The query-cache lock table could grow without bound.** Its comment claimed it was bounded by the set
  of distinct cache keys, which holds only for parameterless keys; any `CacheKey` embedding a user id or
  filter value grew it indefinitely. Both it and the idempotency lock now use the new striped lock.

### Added
- **`KeyedSemaphoreStripe` (Shared).** Fixed-width per-key lock. Replaces the one-semaphore-per-key
  dictionary, which forced a choice between two defects: removing the entry when the last holder
  releases lets one caller wait on a semaphore no longer in the table while a second creates a fresh one
  (both then execute, defeating the lock), and never removing it grows the table without bound.
- **`[AllowMissingOwner]` (API).** Explicit opt-out from the ownership filter's deny-by-default, for
  actions guarded another way (a row-scoping specification, or their own policy). The attribute is an
  assertion, so each application site must name the guard that replaces the check.
- **`ICacheService.IncrementAsync`.** Default interface member (no implementer breaks) with a Redis
  `INCR` override, for counters whose read-modify-write could lose concurrent increments.
- **`IFilterStrategy.CanParseValue`.** Default interface member returning `true`, implemented by the six
  value-type strategies, so custom strategies are unaffected until they opt in.
- **`Cache:KeyPrefix` (`CacheKeyPrefixOptions`).** Optional namespace for services sharing one cache
  instance. Deliberately applied inside `DistributedCacheService` rather than through
  `RedisCacheOptions.InstanceName`, which sits below this abstraction where `RemoveByPrefixAsync`'s SCAN
  cannot see it and would silently evict nothing.
- **`IWriteRepository.ExecuteUpdateAsync` set-based conditional update (Application + Infrastructure).**
  Symmetric counterpart to `ExecuteDeleteAsync`: one atomic `UPDATE ... SET ... WHERE ...` through the
  repository abstraction, intended for contention-proof conditional updates (stock decrements, quota
  claims) where zero rows affected means the guard did not hold and the database arbitrates races. The
  SET clause is described through the new EF-free `IUpdatePropertySetter<TEntity>` builder (fixed
  values or expressions over the current row), translated to EF Core `SetPropertyCalls` by the new
  `UpdatePropertySetterBuilder`. Global query filters (soft delete) apply to the WHERE; domain events
  are bypassed (as with `ExecuteDeleteAsync`); `LastModifiedOn`/`LastModifiedBy` are stamped
  automatically (TimeProvider clock + `ICurrentUserService` when available) unless set explicitly.
- **`ConcurrencyTokenRequest` (Shared).** Reusable request body for lifecycle/state-transition
  endpoints whose only payload is the ADR-035 optimistic-concurrency token: bind as an optional body
  (`EmptyBodyBehavior.Allow`) so body-less callers skip the stale-view check. Replaces per-app copies
  (Store's `OrderTransitionRequest`, ADC's lifecycle equivalents) at the next consumer sweep.
- **`PeriodicBackgroundService` (Infrastructure).** Base class for fixed-interval background sweeps:
  enablement gate, TimeProvider-driven startup delay + interval waits (deterministic in tests via
  `FakeTimeProvider`), and a failing cycle that is logged without killing the loop. For reconciliation
  and cleanup work (e.g. Store's stuck-payment sweep); deliberately not used by the signal-driven
  outbox processor.

### Changed
Three edge-visible behavior changes. Each replaces a fail-open default; review consumer endpoints
against them.

- **The ownership filter denies by default (ADR-033).** An action guarded by
  `[ServiceFilter(typeof(OwnerOrAdminFilter))]` whose owner parameter cannot be resolved is now
  rejected instead of allowed through. Because the filter is usually applied at controller level, this
  covers every action on that controller, including ones inherited from the entity controller bases.
  Audit them and mark the ones guarded another way with `[AllowMissingOwner]`.
- **An unparseable filter value is a 400 (ADR-034).** `?filter=id:equals:abc` previously returned the
  whole (capped) result set because the strategy could not parse the value and silently applied no
  predicate. Validation now rejects it with `Filter.Value.Invalid`.
- **Only 2xx responses are cached for idempotent replay (ADR-017).** Any `ObjectResult` used to be
  cached, including ProblemDetails failures, so a client retrying after a transient 500 kept receiving
  that 500 for the full 24-hour window instead of the retry executing.

### Notes
`IAggregateRoot` gains `RemoveDomainEvents`. The only implementer across all four repos is
`AuditableAggregateRootEntity`, so every aggregate inherits it and no consumer change is required.

### Added
- **`IWriteRepository.ExecuteUpdateAsync` set-based conditional update (Application + Infrastructure).**
  Symmetric counterpart to `ExecuteDeleteAsync`: one atomic `UPDATE ... SET ... WHERE ...` through the
  repository abstraction, intended for contention-proof conditional updates (stock decrements, quota
  claims) where zero rows affected means the guard did not hold and the database arbitrates races. The
  SET clause is described through the new EF-free `IUpdatePropertySetter<TEntity>` builder (fixed
  values or expressions over the current row), translated to EF Core `SetPropertyCalls` by the new
  `UpdatePropertySetterBuilder`. Global query filters (soft delete) apply to the WHERE; domain events
  are bypassed (as with `ExecuteDeleteAsync`); `LastModifiedOn`/`LastModifiedBy` are stamped
  automatically (TimeProvider clock + `ICurrentUserService` when available) unless set explicitly.
- **`ConcurrencyTokenRequest` (Shared).** Reusable request body for lifecycle/state-transition
  endpoints whose only payload is the ADR-035 optimistic-concurrency token: bind as an optional body
  (`EmptyBodyBehavior.Allow`) so body-less callers skip the stale-view check. Replaces per-app copies
  (Store's `OrderTransitionRequest`, ADC's lifecycle equivalents) at the next consumer sweep.
- **`PeriodicBackgroundService` (Infrastructure).** Base class for fixed-interval background sweeps:
  enablement gate, TimeProvider-driven startup delay + interval waits (deterministic in tests via
  `FakeTimeProvider`), and a failing cycle that is logged without killing the loop. For reconciliation
  and cleanup work (e.g. Store's stuck-payment sweep); deliberately not used by the signal-driven
  outbox processor.

## [1.124.0] - 2026-07-23

Maintenance release strengthening the architecture-test rule library. No breaking changes and no
public API removed; all existing factories in Common and the consumers already comply.

### Added
- **`DomainFactoriesReturnResult` fitness function (`MMCA.Common.Testing.Architecture`).**
  Generalizes the previously aggregate-only `Result<T>`-factory check to every `Create` factory on
  domain entities and value objects across the Domain and Shared layers, so a future factory that
  returns a bare value object or entity (bypassing invariant checks) fails the build. Wired into
  both `AggregateConventionTestsBase` and `EntityConventionTestsBase`, so Store, ADC, and Helpdesk
  inherit the rule through their existing subclasses (fitness methods 91 -> 93).

## [1.123.0] - 2026-07-22

Maintenance release removing a redundant integration-event publish abstraction. **Breaking:** the
`IIntegrationEventPublisher` interface and its `IntegrationEventPublisher` adapter are removed;
callers inject `IEventBus` directly. No runtime behavior changes.

### Removed
- **`IIntegrationEventPublisher` (Application) and `IntegrationEventPublisher` (Infrastructure).** The
  adapter delegated every call straight to `IEventBus.PublishAsync`, whose single-event overload has
  an identical signature, so it carried no behavior the interface below it did not already provide.
  Callers that injected `IIntegrationEventPublisher` now inject `IEventBus` directly (same
  outbox-persist-then-dispatch in the monolith, same broker swap via `AddBrokerMessaging`). Removing
  the adapter is the first step of the longer consolidation onto `IMessageBus` as the single outbox
  transport (see the events/outbox onboarding chapter).

## [1.122.0] - 2026-07-22

Feature release completing the dynamic-filter operator matrix, hardening pagination, and making
distributed cache invalidation observable. No breaking changes and no public API removed; every
existing filter, query, and cache behavior is preserved.

### Added
- **Dynamic-filter operator matrix completed.** `IS EMPTY` / `IS NOT EMPTY` null checks now work on
  `bool?`, `int?`, `decimal?`, and `Guid?` columns (previously only `DateTime?` could be filtered
  for null); `IN` is now supported by the decimal and DateTime strategies (parity with the existing
  int/Guid/string `IN`); and an inclusive `BETWEEN` range (`"min,max"`) is supported by the int,
  decimal, DateTime, and long strategies.
- **`LongFilterStrategy`.** `long` / `long?` properties are now registered in `QueryFilterService`
  by default (equality, comparison, `IN`, `BETWEEN`, and null checks). A `long`-keyed entity
  previously failed filter validation with "No filter strategy registered".

### Changed
- **Pagination backstop in `EntityQueryPipeline`.** The pipeline now clamps a request's page size to
  the framework ceiling (`MaxUnboundedResultLimit`) in both paginated paths, as defense in depth.
  The API-boundary `ApplicationSettings.MaxPageSize` clamp is unchanged; this guard means a direct
  Application-layer caller (a gRPC handler or cross-module call) that bypasses that boundary can no
  longer request an unbounded page.

### Fixed
- **Silent no-op cache invalidation is now observable.** When `DistributedCacheService` has no
  `IConnectionMultiplexer` (e.g. a SQL-Server-backed `IDistributedCache`, or Redis registered
  without a client), prefix eviction was a silent no-op. It now logs a warning (once for the
  steady-state missing-multiplexer case, every time for the anomalous no-server case) so a
  TTL-only-invalidation deployment is visible rather than invisible.
- **`MemoryCacheService.GetAsync<T>` no longer throws on a type-mismatched key.** A key reused under
  a different `T` now returns a clean cache miss instead of an `InvalidCastException`.

## [1.121.0] - 2026-07-21

Maintenance release: the C# 14 extension-block migration, the shared analyzer baseline with the
ConfigureAwait gate (ADR-049), and the 2026-07-20 NuGet audit sweep (SQLite advisory resolved, so
consumers can drop their matching suppressions at this pin sweep). No breaking changes and no
public API changes (the extension-block migration preserves the lowered static surface).

### Security
- **SQLite advisory GHSA-2m69-gcr7-jv3q (CVE-2025-6965) resolved.** `SQLitePCLRaw.bundle_e_sqlite3`
  now ships the patched native SQLite (pinned at 2.1.12, then bumped to 3.0.4) and is referenced
  directly by `MMCA.Common.Infrastructure` (same pattern as the MessagePack pin) so the fix flows
  to consumers through the published package graph. The `NuGetAuditSuppress` entry was removed and
  the accepted-advisory list is now empty (ADR-038 updated);
  `dotnet list --vulnerable --include-transitive` reports zero rows. Consumers can drop their own
  suppressions for this advisory when they take this version.

### Changed
- **C# 14 extension-block migration complete.** The 15 remaining classic `this T` extension classes
  (~40 methods) moved to `extension(T)` blocks, finishing the adoption started in the DI
  registration files. Methods stay methods, so the lowered static surface and binary compatibility
  with consumers are unchanged; internal `RuleHelpers` parameterless helpers became extension
  properties.
- **Shared analyzer baseline + ConfigureAwait gate (ADR-049).** `.editorconfig` restructured into a
  SHARED ANALYZER BASELINE region plus repo-specific deltas (workspace drift guard:
  `Tools/Scripts/compare-analyzer-config.ps1`); IDE0005 and S125 promoted to warning, CA1031 to
  suggestion; scoped per-glob rules replace repeated inline suppressions. CA2007 is now enforced
  for `Source/**` (UI component packages excluded): packaged non-UI code awaits with
  `ConfigureAwait(false)` (324-site sweep).
- **Dependency refresh (2026-07-20 audit + dependabot).** EF Core 10.0.10, OpenTelemetry 1.17,
  Azure.Identity 1.21, BenchmarkDotNet 0.15.8, MudBlazor 9.7, Microsoft.OpenApi 2.11.0,
  SQLitePCLRaw 3.0.4, Scalar.AspNetCore 2.16.16, Meziantou.Analyzer 3.0.124, plus other approved
  servicing bumps; MassTransit stays pinned to v8 by policy. CI: actions/setup-dotnet 5 -> 6;
  dependabot no longer rebases open PRs and ignores Microsoft.OpenApi majors.
- **Documentation library centralized in the Website repo.** ADRs, the rubric, scorecards,
  backlogs, and the narrative guides are canonical under `Website/docs-src/` (published at
  `https://ivanball.github.io/docs/`); `FACTS.md`, `CHANGELOG.md`, `SECURITY.md`,
  `NavigationFlow.md`, `CONTRIBUTING.md`, and the deployment sample doc stay in this repo.

## [1.120.0] - 2026-07-19

Correctness release from the 2026-07-19 full review: the event/transaction core, outbox
scale-out safety, and the previously-untested guarantees. Behavior changes below are
deliberate fixes; consumers must add one EF migration (two new nullable outbox columns and
filtered unique indexes) when adopting.

### Changed (behavior)
- **Transactional commands roll back on business failure** (`ITransactional` + a returned
  failed `Result`): previously the transaction committed, leaving partial writes when a
  handler saved and then failed a later invariant (ADR-014 revision).
- **In-process domain event dispatch is deferred until after commit** and dropped on
  rollback, so handler side effects never act on state that can still roll back and
  execution-strategy retries cannot double-dispatch.
- **Integration events raised via `AddDomainEvent` now route through the outbox to
  `IMessageBus`** (broker-correct); previously they were dispatched in-process and marked
  processed, silently never reaching the wire in extracted deployments (ADR-003 revision).
- **Sync `SaveChanges` is now symmetric**: captured events are cleared (previously a later
  async save re-captured them into duplicate outbox rows) and the audit user id is stamped.
- **Unique indexes on soft-deletable entities exclude deleted rows** via a new
  model-finalizing convention, so a soft-deleted row no longer blocks re-creating the same
  record; hand-authored index filters win. Consumers get index-altering migrations.
- **`QueryFieldService.ApplySorting` treats the DTO map plus real entity properties as a
  strict allowlist**: client-supplied sort strings can no longer reach Dynamic LINQ as
  nested paths or expressions.
- **`Result.Failure` with an empty error collection now throws `ArgumentException`**
  instead of fabricating a success carrying a null value.

### Added
- **Outbox lease/claim** (`OutboxMessage.LockedUntil` and `LockToken`, `Outbox:LeaseSeconds`):
  concurrent processor replicas can never double-dispatch; `minReplicas: 1` is now a cost
  choice, not a correctness requirement (ADR-030 note). Retry exhaustion emits an Error log
  and the `outbox.dead_letter.count` metric with `reason=retries_exhausted`;
  `Outbox:DeadLetterRetentionDays` keeps failed payloads longer than processed rows.
  `OutboxProcessor` accepts an injectable `TimeProvider`.
- **`ModuleLoader`**: explicit-assemblies `DiscoverAndRegister` overload (the AppDomain scan
  misses not-yet-loaded assemblies) and `ValidateRemoteDependencies(IServiceProvider)`, a
  startup check that every `RemoteDependencies` declaration actually resolves.
- **`MMCA.Common.Testing`**: `HandlerTestBase<THandler>` (the UnitOfWork/repository mock
  scaffold consumers copy-pasted per handler test) and `DecoratorPipelineOrderTestsBase`
  (asserts the ADR-014 nesting from a real built container). The package now depends on
  `MMCA.Common.Application` and Moq.
- **`MMCA.Common.Testing.Architecture`**: layer-map completeness facts on
  `LayerDependencyTestsBase` (a repo whose map omits a layer no longer passes vacuously);
  governance interfaces matched by full name; opt-in `HandlerResultConventionTestsBase`
  (handlers' `TResult` must be a `Result`) and `RawQueryableConventionTestsBase`
  (ban `IRepository.Table*` in Application code, with an allowlist ratchet).
- **`DataGridListPageBase.LoadFailed`**: pages can render a real inline error state instead
  of the indistinguishable "no records" empty state after a failed fetch.

### Fixed
- `SET IDENTITY_INSERT` is wrapped in try/finally: a failed save can no longer leave the
  flag on the pooled connection or strand hidden entities in the Unchanged state.
- Audit `CurrentSaveUserId` resets after every save, so an internal follow-up save cannot
  stamp rows with the previous caller's identity.
- Cache-stampede per-key lock no longer eagerly removes semaphores (a race could let two
  concurrent executions through); cross-instance protection documented as best-effort.

### CI
- New `package-consumption` job packs every package to a local feed and builds a throwaway
  consumer against the nupkgs, catching pack breaks and package-mode-only failures before a
  release. `--minimum-expected-tests` raised 1 to 2000; the GHSA suppression grep is scoped
  to actual `NuGetAuditSuppress` lines; the webkit pseudo-locale sentinel has a bounded
  in-test retry. Four Testing packages had their blanket NoWarn lists pruned (dead-code
  detectors re-enabled). Outbox tests run on `FakeTimeProvider` (Infrastructure test tier
  ~11s to ~3s).

## [1.118.0] - 2026-07-17

FinOps cost-knob release plus a dependency and analyzer refresh. No breaking changes and no API
changes; the two new telemetry knobs are opt-in (unset preserves current behavior).

### Added (2026-07-13 FinOps §31: metric-family cost knobs)
- **`Telemetry:DisableHttpClientMetrics` / `Telemetry:DisableRuntimeMetrics`** (`MMCA.Common.Aspire`,
  `ConfigureOpenTelemetry`, rubric §31): two opt-in boolean knobs that drop the two highest-volume,
  lowest-value OpenTelemetry metric families from export (HttpClient connection/request metrics and the
  .NET runtime `dotnet.*` metrics). On a low-traffic multi-service deployment these are ~85% of the
  `AppMetrics` data points and carry no end-user-visible signal; dropping them cut total Log Analytics
  ingestion ~70% on the MMCA apps. Unset (default) keeps both, so there is no behavior change for a host
  that does not opt in, and anything but a boolean `true` keeps the family (a typo cannot silently blind
  it). Server-side RED metrics (`http.server.*` / `aspnetcore.*` / `kestrel.*`) and `AppDependencies`
  traces are untouched. See `COST.md`.

### Security
- **AngleSharp pinned to 1.5.0 (CVE-2026-54570 / GHSA-pgww-w46g-26qg).** bUnit floors the transitive
  AngleSharp at 1.4.0, which carries a Moderate mXSS advisory (MathML `annotation-xml` handling). The two
  bUnit-referencing projects (`MMCA.Common.Testing.UI`, `MMCA.Common.UI.Tests`) now take a direct
  reference to the patched 1.5.0. Test-tier only; no production runtime surface.

### Changed
- **Dependency and analyzer refresh.** SixLabors.ImageSharp 3.1.11 -> 3.1.12, Meziantou.Analyzer
  and SonarAnalyzer.CSharp, OpenTelemetry.Api and OpenTelemetry.Instrumentation.Runtime, plus the CI
  action pins (checkout, upload-artifact, download-artifact). No public API changes.
- **ADR and scorecard refresh.** update-adrs drift fixes (ADR-036, ADR-041, ADR-042, ADR-045) and the
  twentieth-wave ArchitectureScorecard re-score with backlog reconciliation.

## [1.117.0] - 2026-07-16

Scorecard-uplift wave release: four new CI enforcement gates, the child-entity optimistic-concurrency
overload (ADR-035 amendment), and the Secondary brand-token single-sourcing. No breaking changes;
one behavior change consumers should note (the notification routes now carry `[Authorize]`).

### Added
- **Child-entity `SetOriginalRowVersion` overload (ADR-035 amendment, rubric §8).** New
  `MMCA.Common.Domain.Interfaces.IRowVersioned` (implemented by `AuditableBaseEntity<TId>`) lets
  `IWriteRepository.SetOriginalRowVersion(IRowVersioned childEntity, byte[]? rowVersion)` stamp a
  tracked CHILD entity's original concurrency token (e.g. a `ProductVariant` under a `Product`),
  with the same null-or-empty no-op contract as the aggregate-typed overload. Update handlers that
  mutate children through the aggregate's repository call it per child after loading.
- **Secondary brand tokens (rubric §20).** `BrandColors` gains `Secondary`/`SecondaryDark`/
  `SecondaryLight` (values unchanged: the palette previously hard-coded the same hex), `app.css`
  gains `--mmca-secondary`/`--mmca-secondary-dark`, both `MMCATheme` palettes source from the
  constants, and `BrandColorTokenTests` guards the new tokens plus palette sourcing.
- **`NavigationContractTests` (rubric §25).** Arch-tier drift gate asserting `NavigationFlow.md`'s
  routes/auth table matches the `RouteAttribute`/`AuthorizeAttribute` reality of `MMCA.Common.UI`
  (set-equality both ways, auth-posture consistency, non-vacuity floor).
- **Latency-regression gate (rubric §12).** The `performance-smoke` CI job now measures
  (`--job Short`, JSON export) and a new dependency-free `build/perfgate` verifier fails it against
  the committed `Tests/Performance/perf-baseline.json` (deterministic allocation ceilings + a
  1000x compiled-expression-cache ratio floor).
- **`sample-deployment-validate` CI job (rubric §17).** Compiles both `samples/deployment` Bicep
  templates on every push/PR so the reference IaC cannot rot silently.

### Changed
- **The notification routes are now guarded (rubric §25).** `/notifications`,
  `/notifications/inbox`, and `/notifications/send` carry `@attribute [Authorize]`, matching the
  documented contract (previously the routes were open and only the APIs enforced auth); an
  anonymous visit now redirects to `/login`. The send page's role/claim gate remains
  consumer-declared (NavItem filter) plus server-side API authorization.
- **The `/counter` template-leftover page was removed** (routable but unreferenced and
  undocumented), along with its orphaned resx pairs.
- **CI gates promoted to required (rubric §22/§33):** the webkit `ui-e2e` leg (11 consecutive green
  main runs) and the `consumer-source-build` Helpdesk canary (9 consecutive green runs) lost their
  `continue-on-error` and joined branch protection.
- **The Store-specific `.cart-drawer` responsive width tiers left `app.css`** (consumer CSS does
  not belong in the framework stylesheet); MMCA.Store carries the identical rules in its own CSS
  from this version's pin sweep.

## [1.116.0] - 2026-07-15

_No entries were recorded at release time; see the git tag for this release's changes._

## [1.115.0] - 2026-07-11

### Added (2026-07-11 remediation wave 1: §18/§19 fitness gates, dark-mode a11y gate, gallery vitals)
- **`UIArchitectureConventionTestsBase`** (`MMCA.Common.Testing.Architecture`, rubric §18): file-scan
  fitness base enforcing the container/presentational split mechanically: every `*.razor.cs` under
  `Source/` stays within a 400-line cap, and every `.razor` file keeps its inline `@code` block within
  120 lines (substantial logic belongs in the code-behind partial). Extension points: `MaxCodeBehindLines`,
  `MaxInlineCodeLines`, `MinimumCodeBehindFiles` (non-vacuity guard), `ExcludedPathFragments`.
  Subclassed in-repo as `UIArchitectureConventionTests`.
- **`StateManagementConventionTestsBase`** (`MMCA.Common.Testing.Architecture`, rubric §19): fitness
  base failing the build on any mutable static field or settable static property in a repo's
  `Layer.Ui` assemblies (the Blazor Server cross-circuit state-leak shape; compiler-generated members
  excluded, deliberate exceptions recorded via `AllowedStaticMembers`), plus a source scan forbidding
  singleton registration of stateful UI services (`*StateService`/`*StateContainer`). Subclassed
  in-repo as `StateManagementConventionTests` (one recorded exception: the `ErrorMessages._localizer`
  write-once wiring extension point).
- **Dark-mode axe gate** (`DarkModeE2ETests`, rubric §20/§21): the gallery Login + Components pages are
  re-scanned with the dark palette active (seeded via the `mmca_theme` cookie) inside the blocking
  chromium `ui-e2e` job, closing the tracked dark-palette contrast item.
- **Gallery Core Web Vitals budgets** (`WebVitalsE2ETests`, rubric §23): LCP/TTFB/CLS measured on the
  gallery Login + Components pages with the shipped `WebVitalsCollector` and asserted against budgets
  in the blocking chromium `ui-e2e` job, so shared-chrome front-end performance is measured and
  enforced, not assumed.

### Changed (2026-07-11 remediation wave 1)
- **Dark palette WCAG AA contrast fix** (`MMCATheme.PaletteDark`): `PrimaryContrastText` and
  `ErrorContrastText` are now dark (`rgba(0,0,0,0.87)`), the Material dark-theme treatment for the
  lightened `Primary` (#42A5F5) and `Error` (#EF5350) shades. The filled-primary button label
  (was ~2.65:1) and the filled error-alert message text (was ~3.5:1) now pass the 4.5:1 floor. Filled
  primary/error surfaces render dark-on-color instead of white-on-color in dark mode.
- **`MobileInfiniteScrollList` and `NotificationBell` split to code-behind partials** (§18 conformance;
  markup and behavior unchanged, render-snapshot and bUnit suites green). `NotificationBell`'s event
  handlers dropped `async void` for explicit fire-and-forget discards and its `Dispose` adopted the
  standard `Dispose(bool)` pattern.

## [1.114.0] - 2026-07-11

### Added (2026-07-11 move-to-Common extraction wave, E1-E12 of `Docs/Planning/DriftAnalysis-plan.md` 2026-07-11)
- **`RouteAuthorizationTestsBase`** (`MMCA.Common.Testing.Architecture`): reflection fitness base
  asserting every governed routable Blazor page carries the required role, with extension points
  `TargetAssembly` / `RequiredRole` / `IsGovernedPage(Type)` / `MinimumGovernedPages` and a
  non-vacuity guard; replaces five hand-rolled per-repo copies. Attribute detection is
  full-name-based, preserving the package's zero-ASP.NET-reference design.
- **Contract-test bases** (`MMCA.Common.Testing`): `ServiceInfoVersioningContractTestsBase<T>`
  (the whole /ServiceInfo v1/v2 + version-headers body), `OpenApiContractTestsBase<T>`
  (document served + well-formed 3.x, extension points `MinimumPathCount` / `CorePublicResources`), and
  `ProblemDetailsContractTestsBase<T>` (RFC 9457 shape probes + the shared
  `AssertProblemDetailsShapeAsync` helper); app-specific 409 facts stay app-side.
- **UI HTTP-service test harness** (`MMCA.Common.Testing.UI`): `CapturingHttpMessageHandler`
  (responder-delegate AND route-registration modes, 404 default), `CapturedRequest`,
  `UiHttpServiceHarness` + `FreshApiClientFactory` (fresh "APIClient" per call),
  `StubTokenStorageService` (swappable `AccessTokenProvider`), and static `HttpTestDoubles`
  helpers; replaces four hand-rolled per-repo doubles sets.
- **`ClickAndWaitForUrlAsync`** (`MMCA.Common.Testing.E2E` `PageExtensions`): URL-navigation twin
  of `ClickAndVerifyAsync` (click + URL wait + reclick belt), lifted from Store's
  row-navigation helper.
- **`ImageContentSniffer`** (`MMCA.Common.Application`): dependency-free magic-byte jpeg/png/webp
  allowlist beside `IImageProcessor` (ADR-045); app-side size limits and error codes stay
  app-side.
- **`MapAppAssociationEndpoints` + `AppAssociationOptions`** (`MMCA.Common.API`): config-driven
  `/.well-known/assetlinks.json` and `/apple-app-site-association` mappers (ADR-043) beside the
  JWKS/OIDC mappers; the per-app applinks component list is passed via options.
- **`WithE2eRsaKeys`** (`MMCA.Common.Aspire.Hosting`): opt-in AppHost extension forwarding the
  E2E ephemeral RS256 keypair env vars onto the Identity resource, replacing the identical
  inline blocks in both consumer AppHosts.
- **`IFormFactor` concretes**: `WebFormFactor` (`MMCA.Common.UI.Web`, + `AddCommonWebFormFactor()`),
  `WasmFormFactor` (`MMCA.Common.UI`, + `AddWasmFormFactor()`), `MauiFormFactor`
  (`MMCA.Common.UI.Maui`, + `AddMauiFormFactor()`); replaces six per-host copies.
- **`BiometricGate`** (`MMCA.Common.UI` `Components/Capabilities`): the app-lock overlay component
  with its en/es resx pair (de-branded strings), plus `DevicePreferenceKeys.AppLockEnabled`
  (`"applock.enabled"`; consumers migrating from an app-prefixed key need a one-time app-side
  preference migration).
- **`MmcaThemeProviders`** (`MMCA.Common.UI`): the four Mud providers + the ADR-028 Day/Dark
  lifecycle in one component; `MainLayout` now renders it instead of carrying the inline block.

## [1.113.0] - 2026-07-11

### Added (2026-07-11 managed file storage + avatars, [ADR-045](https://ivanball.github.io/docs/adr/045-managed-file-storage-and-avatars.html))
- **`IFileStorageService`** with unconfigured Null default and `AzureBlobFileStorageService`
  swapped in by `AddAzureBlobFileStorage(configuration)` when the `FileStorage` section is
  complete (`ContainerName` + `ServiceUri` for DefaultAzureCredential auth or
  `ConnectionString` for local Azurite). New pins: `Azure.Storage.Blobs`, `Azure.Identity`.
- **`IImageProcessor`** with `ImageSharpImageProcessor` (always registered): decodes untrusted
  uploads, bakes in EXIF orientation, center-crops to an exact square, strips ALL metadata
  (EXIF GPS is PII), and re-encodes as JPEG so only pixels survive; undecodable content is a
  validation failure. New pin: `SixLabors.ImageSharp` (Six Labors Split License; Apache 2.0
  terms apply to this project's use).
- **`IMediaPickerService` UI capability** (ADR-042 pattern) with `MauiMediaPickerService` in
  UI.Maui (photo pick/capture, permission flow encapsulated, cancelled/denied returns null);
  web heads keep the Null default and render an `InputFile` instead.

### Added (2026-07-11 native push delivery, [ADR-044](https://ivanball.github.io/docs/adr/044-native-push-delivery.html))
- **Native push pipeline (third notification channel)**: `INativePushSender` +
  `IPushDeviceRegistrar` Application abstractions with inert Null defaults, Azure Notification
  Hubs implementations (installation model, `user:{id}` tags, FCM v1 + APNs payloads, tag
  expressions OR-chunked at the hub's 20-tag cap) swapped in by
  `AddNativePushNotifications(configuration)` only when the `NativePush` section is enabled and
  complete. `SendPushNotificationHandler` gains the OS-level leg after the SignalR attempt,
  best-effort and non-fatal (new constructor parameter; DI-resolved, so hosts are unaffected).
  New `DevicesController` (PUT/DELETE `/Notifications/Devices`, any authenticated user,
  feature-gated with `Notification.PushNotifications`) ships through the existing
  `AddNotificationControllers` application part. New pin: `Microsoft.Azure.NotificationHubs`.
- **Client-side push registration capability** (ADR-042 pattern): `IPushRegistrationService` +
  `IPushDeviceTokenProvider` contracts with inert defaults in `MMCA.Common.UI`;
  `MauiPushRegistrationService` in UI.Maui (stable installation id in device preferences,
  registration synced over the API client); `PushRegistrationListener` component re-registers
  on auth-state changes; `AuthUIService.LogoutAsync` unregisters the device BEFORE clearing
  tokens (`AuthUIService` gains a constructor parameter; DI-resolved). Everything stays inert
  until the app registers a credentialed token provider (Firebase / APNs).

## [1.112.1] - 2026-07-10

### Fixed (2026-07-10 v1.112.1 OAuth allowlist null-section regression)
- **`OAuthControllerBase` no longer throws when `IConfiguration.GetSection` returns null**
  (loose configuration test doubles in consumer suites; surfaced by ADC's
  `OAuthControllerTests` failing the v1.112.0 sweep CI). A null/missing
  `OAuth:AllowedReturnUrlSchemes` section now means "empty allowlist" (the exact pre-ADR-043
  behavior); pinned by a Common-side regression test using a mocked configuration.

## [1.112.0] - 2026-07-10

### Added (2026-07-10 device-capability layer, [ADR-042](https://ivanball.github.io/docs/adr/042-device-capability-abstraction.html) / [ADR-043](https://ivanball.github.io/docs/adr/043-mobile-deep-links-and-native-oauth-callback.html))
- **`MMCA.Common.UI.Maui` (NEW, fifteenth package)**: native device-capability implementations for
  MAUI Blazor Hybrid heads over MAUI Essentials + Plugin.LocalNotification (connectivity, battery,
  share sheet, clipboard, haptics/vibration, maps launch, geolocation, system-browser links,
  text-to-speech, screen-reader announce, local notifications with tap-to-deep-link, screenshot,
  device preferences, offline JSON cache). Register with `builder.UseMauiDeviceCapabilities()`
  AFTER `AddUIShared`. The package multi-targets the four MAUI TFMs, lives outside
  `MMCA.Common.slnx`, and is built/packed by dedicated windows CI jobs (`build-maui`,
  `publish-maui`); its layer boundary (UI + Shared only) is compile-time enforced.
- **Device-capability contracts + safe defaults in `MMCA.Common.UI`**
  (`Services/Capabilities`, ADR-042): 18 per-capability interfaces with null/neutral fallbacks
  TryAdd-registered by `AddUIShared`, plus `AddBrowserDeviceCapabilities()` overrides for web heads
  (`navigator.share`/clipboard/onLine watching, aria-live announcements, localStorage preferences
  and cache via the new `capabilities-interop.js`; all prerender-safe). New shared components:
  `DeepLinkListener` (native route requests -> Blazor navigation, cold-start buffered),
  `ExternalLink` (replaces raw `target="_blank"`, which dead-ends inside a BlazorWebView), and
  `OfflineBanner` (localized en-US + es).
- **Native OAuth callback allowlist** (`OAuth:AllowedReturnUrlSchemes`, ADR-043):
  `OAuthControllerBase.CompleteAsync` can redirect the single-use completion code (and completion
  errors) to an allow-listed custom scheme (e.g. `atldevcon://oauth-complete`) so a MAUI head's
  `WebAuthenticator` flow can capture it. http(s) never matches (no open redirect); the default
  empty list preserves the previous behavior exactly.
- **`IcsCalendarBuilder` + `IcsEvent`** (MMCA.Common.Shared, `Calendars/`): dependency-free
  RFC 5545 writer (UTC-only timestamps, TEXT escaping, CRLF + 75-octet folding that never splits a
  multi-byte character, deterministic via caller-supplied DTSTAMP) for the upcoming
  add-to-calendar endpoints.

## [1.111.0] - 2026-07-10

### Fixed (2026-07-10 output-cache policy regressions, [ADR-040](https://ivanball.github.io/docs/adr/040-authenticated-output-caching-for-public-reads.html))
- **`PublicEndpointOutputCachePolicy` now varies the cache key by every query-string parameter**
  (`CacheVaryByRules.QueryKeys = "*"`, the same rule as the built-in default policy). The v1.110.0
  policy replaced the whole default-policy chain, so it silently dropped query variance: every
  search, paging, filter, and field-projection variant of a path shared ONE cache entry, serving
  whichever response populated first (surfaced as ADC/Store integration + E2E gate failures on
  the v1.110.0 sweep deploys, e.g. a no-ids `variant-lookup` returning another test's cached
  non-empty payload and grid reads returning wrong pages).

### Added (2026-07-10 output-cache bypass roles)
- **`AddPublicEndpointPolicy(name, expiration, bypassRoles, tags)` overload** (and the matching
  `PublicEndpointOutputCachePolicy(expiration, bypassRoles, tags)` constructor): callers in a
  bypass role skip the output cache entirely (no lookup, no storage) and always read fresh. Use
  for `[AllowAnonymous]` endpoints whose payload is identical for every caller EXCEPT a privileged
  role receiving an elevated payload (e.g. ADC organizers see unpublished events per BR-108).
  Without this, an elevated response could be cached and served verbatim to anonymous callers.

## [1.110.0] - 2026-07-10

### Changed (2026-07-10 notification inbox live refresh)
- **`NotificationInbox` reloads on real-time push**: the inbox page now subscribes to
  `NotificationState.OnRefreshRequested` (the same signal `NotificationListener` raises on every
  SignalR `ReceiveNotification`) and reloads its current page, so an open inbox shows a new
  notification without navigation. Previously a push only produced a toast and a bell-badge bump.
  Overlapping refreshes coalesce (a push arriving mid-load is skipped; the next push or
  navigation reconciles).

### Added (2026-07-10 runtime performance wave, [ADR-040](https://ivanball.github.io/docs/adr/040-authenticated-output-caching-for-public-reads.html))
- **`PublicEndpointOutputCachePolicy` + `OutputCacheOptions.AddPublicEndpointPolicy(name, expiration, tags)`**
  (MMCA.Common.API): output-cache policy for `[AllowAnonymous]`, user-independent GET endpoints
  that caches despite an `Authorization` header. The UI attaches a Bearer token to every request,
  so the built-in default policy served logged-in users a 0% cache hit rate and every public read
  landed on the database; see ADR-040 for the strict apply-only-to-identity-independent contract.
- **`HttpResilienceDefaults`** (MMCA.Common.Shared.Resilience): single source of truth for the
  outbound-HTTP resilience and socket-handler values shared by `MMCA.Common.Aspire` and
  `MMCA.Common.Grpc` (the two hand-mirrored copies had drifted). MMCA.Common.Aspire now
  references MMCA.Common.Shared.

### Changed (2026-07-10 runtime performance wave)
- **BREAKING: `IEntityQueryService` shaped payloads widened from `ExpandoObject` to `object`**
  (`GetAllAsync` returns `Result<PagedCollectionResult<object>>`, `GetByIdAsync` returns
  `Result<object>`). When no `fields` subset is requested (the overwhelming majority of list/read
  traffic), the typed DTOs are now returned as-is instead of being reshaped into one
  `ExpandoObject` per row (per-row allocation + boxing + slower dictionary serialization on 100%
  of list GETs). Explicit `fields` selections still shape. The wire format is unchanged (same
  camelCase JSON); consumers only need mechanical retyping where they name the old generic
  (typically controller-test mocks). Note: DTO `[JsonPropertyName]`/`[JsonIgnore]` attributes are
  now honored on unshaped responses (the Expando path ignored them); no shipped DTO relied on that.
- **Outbox mark-processed is set-based and fully async**: after in-process dispatch,
  `DomainEventSaveChangesInterceptor` (and `InProcessEventBus`) stamp `ProcessedOn` with one
  `ExecuteUpdateAsync` instead of a nested synchronous `SaveChanges()`. This removes a blocking
  thread-pool DB round trip (plus a full re-entrant interceptor pipeline) from every
  event-raising command in every consumer. `InProcessEventBus` batch publishes now persist all
  events in ONE save and dispatch in one call (previously 2 round trips per event); a dispatch
  failure leaves the whole batch for the outbox processor (at-least-once, inbox dedup unchanged).
- **`Result` success path is allocation-free**: the error list is lazily allocated (every Result
  previously allocated a `List<Error>` even on success) and `Result.Success()` returns a shared
  instance. **`Result`/`Result<T>` are now JSON round-trippable** via an attribute-applied
  converter factory (`{"value": ..., "errors": [...]}` shape): required by the distributed query
  cache, where a Redis hit previously could not rehydrate (internal ctors, get-only `Value`) and
  the in-memory fallback masked it.
- **`CachingQueryDecorator` gained stampede protection**: per-cache-key double-check locking (the
  `IdempotencyFilter` pattern) so concurrent misses on a hot expired key run the handler once.
- **`DistributedCacheService`**: prefix invalidation now deletes keys in batches of 512 (one
  Redis round trip per batch instead of one per key, sequential, on the request thread);
  serialization uses `SerializeToUtf8Bytes` (drops a full buffer copy per cache write).
- **Retry ownership bounded**: the standard resilience handler applied to every factory client by
  `AddServiceDefaults()` now retries ONCE (was 3): the UI service base classes own user-facing
  retries, and stacked budgets amplified a backend brownout up to 16x. `AddTypedGrpcClient`'s
  resilience options now mirror the Aspire defaults exactly (they had silently drifted to the
  10s/30s library defaults) and its `SocketsHttpHandler` regains `PooledConnectionLifetime` +
  keep-alive pings (gRPC connections were never recycled, pinning stale ACA replicas after scale
  events).
- **`EFReadRepository.ApplyIncludes` opts into split query when any string include targets a
  collection navigation** (cached reflection walk), mirroring the query pipeline's heuristic:
  sibling collection includes on the direct repository path multiplied rows via JOIN products.
- **`LoggingCommandDecorator`**: the started line dropped to Debug (the completion line already
  carries name + duration; two Information rows per command doubled ingestion) and the logging
  scope is source-generated (`LoggerMessage.DefineScope`) instead of a per-command dictionary.
- **Reflection off hot paths**: `DomainEventDispatcher` caches the closed handler type beside the
  compiled invoker (no `MakeGenericType` per dispatch); `ResultFailureFactory` compiles the
  generic failure constructor once per closed type (no `MethodInfo.Invoke` per short-circuit);
  `OutboxMessage.DeserializeEvent` caches `Type.GetType` lookups and now deserializes with the
  same cycle-ignoring options used to serialize; `EFRepository.UpdateAsync` uses the tracker's
  O(1) `LocalView.FindEntry` instead of scanning the local view.
- **Gzip response compression level moved from `SmallestSize` to `Fastest`** (Brotli already
  `Fastest`): dynamic API payloads on fractional vCPUs.

## [1.109.0] - 2026-07-10

### Changed (2026-07-09 domain rejection messages in error toasts, [ADR-027](https://ivanball.github.io/docs/adr/027-multi-locale-i18n.html) Decision 9 carve-out)
- **`ErrorMessages.LoadError/SaveError/DeleteError` surface a `DomainInvariantViolationException`
  message verbatim** in place of the generic "Error loading/saving/deleting {0}." template, and the
  new **`ErrorMessages.ActionError(ex, localizedFallback)`** does the same for pages whose fallback
  is a whole-sentence snackbar key of their own resource pair. `ServiceExceptionHelper` mints that
  exception type exclusively from the API's Problem Details errors, whose text is curated domain
  wording already localized server-side to the request culture (Accept-Language via
  `CultureDelegatingHandler`), so users now see the actual business rule that rejected an action
  ("This action is only available while the event is live.") instead of a generic failure toast.
  Behavior change, not a breaking one: no signatures moved, and every other exception type still
  gets the generic localized message (raw exception text is still never shown, ADR-027 Decision 9).

## [1.108.0] - 2026-07-09

### Added (2026-07-09 live channels, [ADR-039](https://ivanball.github.io/docs/adr/039-live-channel-push.html))
- **Ephemeral live channel events over the existing notification hub**: `NotificationHub` gains its
  first client-invokable methods, `JoinChannel` / `LeaveChannel` (SignalR group membership; channel
  keys validated against the new `PushNotificationSettings.ChannelKeyPattern`, default
  `^(event|session):[0-9]+$`, invalid keys rejected with `HubException`), plus a
  `ReceiveChannelEvent` client method. A new `ILiveChannelPublisher` abstraction (Application,
  beside `IPushNotificationSender`) publishes `(channelKey, eventName, payloadJson)` to a channel;
  `SignalRLiveChannelPublisher` delivers via group send, and the no-op `NullLiveChannelPublisher`
  is the default registration, swapped by `AddPushNotifications()` (the ADR-024 pattern).
  `NotificationHubService` (UI) gains `JoinChannelAsync` / `LeaveChannelAsync` and multicast
  `OnChannelEvent` subscriptions on the existing connection, and re-joins tracked channels
  automatically after an automatic reconnect (SignalR group membership does not survive one).
  Fully additive: the `IPushNotificationSettings` interface and all existing notification
  behavior are unchanged.

## [1.107.0] - 2026-07-07

_No entries were recorded at release time; see the git tag for this release's changes._

## [1.106.0] - 2026-07-05

### Fixed (2026-07-05 defect-fix wave C-1..C-5)
- **`LoginProtectionService` lockout backoff no longer overflows on deep failure counts** (C-1,
  security): the shift exponent is clamped to 30, so 31 or more excess failed attempts keep the
  `MaxLockoutSeconds` cap instead of computing a negative or wrapped-back-to-seconds lockout TTL
  (C# masks int shift counts to 5 bits).
- **`OAuthControllerBase.CompleteAsync` no longer throws when the ticket has no returnUrl** (C-2):
  an external-login ticket whose `AuthenticationProperties` omits the `returnUrl` item now completes
  with the `/` fallback instead of failing the whole OAuth flow with `KeyNotFoundException`.
- **Query metrics no longer count business failures as completed** (C-3): `LoggingQueryDecorator`
  inspects the returned `Result` the same way the command decorator does, so `cqrs.query.duration`
  records `outcome=failed` for `Result.IsFailure` (and logs a warning with the error summary)
  instead of conflating failures with successes.
- **`ChildEntityServiceBase` now attaches the JWT Bearer token to its requests** (C-4,
  **consumer-breaking**): it derives from `AuthenticatedServiceBase` and its constructor now
  requires an `ITokenStorageService` between the `IHttpClientFactory` and the endpoint, which
  subclasses must pass through. Previously every join-entity POST/DELETE was sent anonymously and
  failed against `[Authorize]` endpoints; consumer subclasses must add the parameter in the same
  release sweep.
- **`EntityServiceBase.GetAllForLookupAsync` escapes `nameProperty`** (C-5): a space, ampersand, or
  other reserved character in the lookup property name is now percent-encoded (the same treatment
  the paged path gives its sort/filter parameters) instead of corrupting the query string.

### Changed (2026-07-05 TimeProvider extension points C-6/C-7)
- **`OutboxCleanupService` gains an optional trailing `TimeProvider` constructor parameter** (C-6,
  non-breaking, defaults to `TimeProvider.System`): the hour-scale sweep interval and the retention
  cutoff run on the injectable clock, making the purge sweep deterministically unit-testable with
  `FakeTimeProvider` (which the new sweep tests do).
- **`SessionCookieAuthenticationHandler` checks JWT expiry against the handler's `TimeProvider`**
  (C-7) instead of `DateTime.UtcNow`; no constructor change (set `options.TimeProvider` in tests
  for a deterministic clock).

## [1.105.2] - 2026-07-04

_No entries were recorded at release time; see the git tag for this release's changes._

## [1.105.1] - 2026-07-04

_No entries were recorded at release time; see the git tag for this release's changes._

## [1.105.0] - 2026-07-04

### Added (2026-07-04 user-preferences E2E base, §14/§27/§28)
- **`UserPreferencesTestsBase`** (`MMCA.Common.Testing.E2E`, `Workflows.Preferences`): three
  self-contained facts consumers inherit with a one-line subclass: Spanish culture switch with
  cookie persistence across reload (probed via the shared /login "Welcome Back" heading), dark-mode
  toggle asserting the emitted `--mud-palette-background` variable flips to the PaletteDark value
  and persists across reload, and a 390px-viewport fact pinning the v1.103.0 mobile top-row
  controls in real apps (not just the gallery). No app-specific overrides needed.

## [1.104.2] - 2026-07-04

### Fixed (2026-07-04 logout-then-login race, remaining site)
- **`ProfileManagementTestsBase.ChangePassword_WithValidCurrentPassword_ShouldSucceed` is now
  navigation-safe**: it waited on `LoadState.Load` after the sign-out click (already fired for the
  current document), so the re-login raced the in-flight logout forceLoad and died with
  `net::ERR_ABORTED` / "interrupted by another navigation" on contended runners (deterministic on
  Store's v1.104.1 e2e-gate). Now waits for the `/login` URL, the same fix v1.103.1 applied to
  `UserLoginTestsBase`; this was the one remaining sign-out-then-login site on the racy pattern.

## [1.104.1] - 2026-07-04

### Fixed (2026-07-04 warning-chip contrast, §20/§22)
- **Filled Warning components now meet WCAG 2.1 AA in both palettes** (`MMCATheme`): MudBlazor's
  default white contrast text is ~2.65:1 on the light palette's `#F57F17` (and ~2.0:1 on the dark
  palette's `#FFA726`); `WarningContrastText` is now dark in both palettes (~7.9:1 / ~10.8:1, the
  standard Material treatment on amber). Latent until Store's new Buy Now E2E put a "Pending
  Payment" chip on the gated admin-order-list axe scan. Visual change: warning chips/buttons
  render dark-on-amber instead of white-on-amber.

## [1.104.0] - 2026-07-04

### Added (2026-07-04 E2E authorization depth, §14)
- **`AuthorizationTestsBase.AdminPaths` + `RegisteredUser_AdminPages_ShouldBeForbidden`**
  (`MMCA.Common.Testing.E2E`): consumers declare their admin-only routes and the shared base verifies a
  freshly-registered regular user gets the shared Forbidden page ("Access Denied") on each: the
  escalation direction the anonymous-redirect test cannot cover. Empty default keeps apps without an
  admin surface passing unchanged.

### Changed (2026-07-04 E2E authorization depth, §14)
- **`ProfileManagementTestsBase.ChangeEmail_ShouldUpdateEmail` no longer probes the DOM** to decide
  whether email change exists (that made it pass vacuously on apps whose profile page has no email
  section). It is now gated by the new `ProfileSupportsEmailChange` opt-in (default false); a consumer
  that opts in gets a loud failure when the email field goes missing. No consumer opts in today, so
  observed behavior is unchanged: the test's silence is now declared instead of accidental.

## [1.103.1] - 2026-07-04

_No entries were recorded at release time; see the git tag for this release's changes._

## [1.103.0] - 2026-07-04

### Fixed (2026-07-04 mobile parity)
- **Culture + theme controls are now reachable on phones (§22 / ADR-027/028).** The shared layout
  hides the whole `MudAppBar` below 1024px, and the `CultureSwitcher`/`ThemeToggle` lived only there,
  so no phone user (anonymous or signed-in) could switch language or theme. `NavMenu`'s mobile
  top-row now renders both controls unconditionally (module app-bar components and the user name
  stay auth-gated); existing top-row CSS handles compact sizing, white icons, and the desktop hide,
  so nothing renders twice. Pinned by `MobileTopRowE2ETests` (phone + desktop viewports) in the
  required chromium `ui-e2e` job.

## [1.102.0] - 2026-07-04

i18n completion train (ADR-027 amended 2026-07-03, §27): every remaining user-visible literal in the
shared UI is externalized, MudBlazor chrome localizes, and two new gates keep it that way.
**Consumer-breaking on purpose:** `ErrorMessages.Success(entity, action)` is now `[Obsolete]`
(a warning, which consumer `TreatWarningsAsErrors` promotes to a build error), forcing the same-pass
sweep to whole-sentence page resource keys per ADR-016's lockstep rule.

### Added (2026-07-03 i18n completion)
- **`ResxMudLocalizer` + `MudTranslations.{resx,es.resx}`** (`MMCA.Common.UI`): MudBlazor built-in
  component text (data-grid pager and filter menus, pickers, table editing, pagination, close buttons)
  now follows the active culture; all built-in keys of the pinned MudBlazor version ship en + es.
  Registered in `AddUIShared` via `TryAddTransient<MudLocalizer, ResxMudLocalizer>` (guarded by a DI
  resolution test).
- **`LocalizedTextConventionTestsBase` + `ArchitectureRules.UserVisibleTextIsLocalized`**
  (`MMCA.Common.Testing.Architecture`, now 78 methods / 25 bases): fails the build on hard-coded
  snackbar literals, literal page `Title` properties, literal `<PageTitle>` markup, literal breadcrumb
  labels, and `NavItem` rows without a `TitleResource`; per-line `i18n: allow` marker for deliberate
  literals (brand names). Subclass in every repo.
- **Pseudo-localization CI gate** (`PseudoLocalizationE2ETests`, required chromium `ui-e2e` job): the
  gallery renders `/login`, `/register`, `/components` under `qps-Ploc` and asserts the bracket
  sentinel appears and no horizontal overflow occurs under the ~40% expansion (rubric §27 layout
  tolerance); an `en-US` leak-guard asserts the sentinel never ships to a real locale.
- **`NavItem.TitleResource`** (optional, defaulted): when set, the shared `NavMenu` resolves
  `Title`/`Group` as resource keys per circuit so module nav menus follow the culture; literal-titled
  items render unchanged.
- **Fully localized shared chrome** (`SharedResource.{resx,es.resx}`, 136 keys): NavMenu, Login,
  Register, OAuthComplete, Forbidden, NotFound, Home fallback, Counter, the notification pages
  (titles, breadcrumbs, table headers, status chips, form labels), ReconnectModal, EmptyState,
  PageErrorState, PageLoadingState, DeleteConfirmation, UnsavedChangesGuard, MobileCardList,
  MobileInfiniteScrollList, and the `UI.Web` SSR Error page.

### Changed (2026-07-03 i18n completion)
- **`Common.Error.Load/Save/Delete` resource values no longer append raw `ex.Message`** (neither
  localizable nor safe to surface); method signatures are unchanged, extra format args are ignored.
- **Component parameter defaults localize** (`UnsavedChangesGuard`, `PageLoadingState`, `EmptyState`,
  `PageErrorState`, `DeleteConfirmation`, `MobileCardList`, `MobileInfiniteScrollList`): the affected
  string parameters are now nullable with localized fallbacks; explicit consumer values still win.
- **The shared Register page subtitle is generic** ("Create your account to get started"): the
  previous literal was ADC-conference copy leaking into every consumer of the shared page.
- **`LocalizationResourceTests` (Common) sets `MinimumBaseResources = 3`** so the completeness gate
  can no longer pass vacuously.

### Deprecated (2026-07-03 i18n completion)
- **`ErrorMessages.Success(entity, action)`**: composed sentences cannot be translated (Spanish gender
  agreement breaks). Use a whole-sentence key in the page's own resource pair, e.g.
  `Snackbar.Add(L["Snackbar.Created"], ...)`.

## [1.101.0] - 2026-07-03

_No entries were recorded at release time; see the git tag for this release's changes._

## [1.100.0] - 2026-07-02

_No entries were recorded at release time; see the git tag for this release's changes._

## [1.99.0] - 2026-07-02

_No entries were recorded at release time; see the git tag for this release's changes._

## [1.98.0] - 2026-07-01

_No entries were recorded at release time; see the git tag for this release's changes._

## [1.97.0] - 2026-07-01

_No entries were recorded at release time; see the git tag for this release's changes._

## [1.96.0] - 2026-07-01

_No entries were recorded at release time; see the git tag for this release's changes._

## [1.95.0] - 2026-07-01

_No entries were recorded at release time; see the git tag for this release's changes._

## [1.94.0] - 2026-06-30

_No entries were recorded at release time; see the git tag for this release's changes._

## [1.93.0] - 2026-06-30

_No entries were recorded at release time; see the git tag for this release's changes._

## [1.92.0] - 2026-06-29

_No entries were recorded at release time; see the git tag for this release's changes._

## [1.91.0] - 2026-06-29

_No entries were recorded at release time; see the git tag for this release's changes._

## [1.90.0] - 2026-06-28

_No entries were recorded at release time; see the git tag for this release's changes._

## [1.89.0] - 2026-06-28

_No entries were recorded at release time; see the git tag for this release's changes._

## [1.88.0] - 2026-06-28

_No entries were recorded at release time; see the git tag for this release's changes._

## [1.87.0] - 2026-06-28

_No entries were recorded at release time; see the git tag for this release's changes._

## [1.86.0] - 2026-06-27

Internationalization (ADR-027) + Day/Dark theme mode (ADR-028), plus maturity-axis remediation (§29, §30)
and DDD fitness hardening (§4). No breaking changes (the static `ErrorMessages` signatures are preserved).

### Added
- **Multi-locale i18n (ADR-027, supersedes ADR-011).** Framework now supports `en-US` + Spanish (`es`):
  - **Edge error localization keyed by `Error.Code`.** `IErrorLocalizer` (`MMCA.Common.API/Localization`)
    translates the human-readable message at the HTTP edge (`ErrorHttpMapping.BuildErrorsExtension`,
    applied in `ApiControllerBase.HandleFailure` + `UnhandledResultFailureFilter`), falling back to the
    English `Error.Message` for any unmapped code; the ProblemDetails `title` and the `Code`/`Source`/
    `Target` stay verbatim. Common ships `ErrorResources.{resx,es.resx}`; modules add their own via
    `AddErrorResources<TResource>()`. Wired automatically by `AddAPI` (`AddErrorLocalization`).
  - **Request localization + culture switch.** `UseCommonRequestLocalization()` (in the shared service
    pipeline) and `MapCultureEndpoint()` (`GET /culture/set`) plus a `SupportedCultures` allowlist
    (`MMCA.Common.Shared`). UI: `AddUIShared` registers `AddLocalization()` + a `CultureDelegatingHandler`
    that forwards the active culture as `Accept-Language`; a `CultureSwitcher` component; and
    `MmcaCultureBootstrap.SetBrowserCultureAsync` for the WASM `.Client` to match SSR (no locale flash).
  - **Localized shared chrome.** `MainLayout`, `ErrorMessages`, and `DataGridListPageBase` snackbars now
    resolve from `SharedResource.{resx,es.resx}` via `IStringLocalizer`.
- **Day/Dark theme mode (ADR-028).** `MudThemeProvider` is now bound (`@bind-IsDarkMode`) to the existing
  `MMCATheme.PaletteDark`; a `ThemeService` persists the choice to a cookie + localStorage (default = OS
  `prefers-color-scheme`) and a `ThemeToggle` ships in the shared app bar beside the culture switcher.
- **In-repo restore-drill smoke (§29).** `DatabaseRestoreDrillTests`
  (`Tests/Core/MMCA.Common.Infrastructure.Tests/Resilience/`) exercises the full recovery procedure —
  seed → backup → simulated catastrophic data loss → restore → verify zero data loss, timing the RTO —
  against an ephemeral SQLite database via the SQLite online-backup API. The framework now demonstrates
  the restore *procedure* centrally instead of only inheriting it downstream; `RESILIENCE.md` records the
  baseline.
- **Non-vacuous PII erasure-contract fitness (§30).** `PiiErasureContractFitnessTests` forces a
  representative `[Pii]`-carrying data subject through `PiiRedactor` (masking + no clear-text leak) and
  `IAnonymizable` (idempotent in-place erasure), proving the three §30 mechanisms compose end to end —
  closing the "no fitness function forces a type through the redactor" gap (ADR-005).
- **Aggregate private-constructor fitness rule (§4).** `AggregateConventionTestsBase` now also asserts
  Domain-layer aggregate roots expose no public constructor (construction goes through the static
  `Create(...)` Result-factory) via `ArchitectureRules.DomainAggregateRootsHaveNoPublicConstructors` —
  the minimal-base counterpart to the module-scoped rule, so the framework's own aggregates are covered
  (now 71 fitness methods / 18 bases).

## [1.85.0] - 2026-06-27

Under-8 Implementation remediation: every architecture-scorecard category scored Implementation < 8
is lifted with shipped, tested evidence (reference samples + real code levers). No breaking changes.

### Added
- **Slice-cohesion fitness function (§5).** `SliceCohesionTestsBase` + `ArchitectureRules.Slices`
  in `MMCA.Common.Testing.Architecture` (now 70 methods / 18 bases) — fails the build if a
  use-case slice's handler/validator is stranded from its same-assembly command/query contract.
  Re-run as a thin subclass in every repo.
- **OTel trace sampler knob (§31).** `Telemetry:TracesSampleRatio` (a value in `(0,1)`) installs a
  `ParentBasedSampler(TraceIdRatioBasedSampler)` in `AddServiceDefaults`; unset = sample everything.
  The biggest lever on trace-ingestion cost.
- **In-shell 403 page (§25).** `Pages/Forbidden.razor` rendered for the authenticated-but-unauthorized
  route branch (was a bare alert), plus `NavigationFlow.md` documenting the Common UI route/role model.
- **Reference deployment sample (§17).** `samples/deployment/{foundation,main}.bicep` (Container Apps
  + ACR-via-managed-identity + Key Vault + SQL + cost tags + budget) + `DEPLOYMENT.md` (OIDC + UAMI
  bootstrap + smoke-gate/auto-rollback).
- **`RESILIENCE.md` (§29)** — baseline SLO/error-budget template + restore-drill runbook reference;
  the warm-up readiness subsystem is now unit-tested.
- **BenchmarkDotNet smoke harness (§12)** — `Tests/Performance/MMCA.Common.Benchmarks` (outside the
  `.slnx`); hot-path spec efficiency is now measured, not assumed.

### Changed
- **Register/Login use `EditForm` + DataAnnotations field-level validation (§24)** — errors are tied
  to the offending input (`ValidationMessage`) with the summary kept for form-level/server errors.
- **Outbox per-message "dispatched" log moved Information → Debug (§31)** — the highest-volume log
  line in steady state; failures stay loud (dead-letter = Error, retry = Warning).
- **`COST.md`** gains cost-attribution-tag + cost-guard-workflow samples and documents the sampler knob.

## [1.84.0] - 2026-06-27

PII log/telemetry redaction (§30). No breaking changes.

### Added
- **`PiiRedactor` (§30).** `Domain/Privacy/PiiRedactor.cs` masks every `[Pii]`-marked member (shallow,
  value-erasing `[REDACTED]` token, per-type reflection cache) before an entity carrying personal data
  reaches a structured log or telemetry attribute — the redaction half of the `[Pii]` contract (ADR-005),
  complementing the `IAnonymizable` erasure extension point. Covered by `PiiRedactorTests` (incl. "never emits the
  clear-text PII values").

## [1.83.0] - 2026-06-26

Governance + front-end security hardening. No breaking changes.

### Added
- **ADR-023 — centralized security-response headers (§26).** Documents the hardened security-headers
  middleware + pluggable `ICspPolicyProvider` CSP extension point (`AddCommonSecurityHeaders`), replacing per-host
  hand-rolled headers.
- **Source-generated, CI-gated `FACTS.md` (§34).** `build/facts` computes version / package-count /
  ADR-range / fitness counts from source; the `build-and-test` job runs it with `--check` and fails the
  build on drift, so the framework facts are a computed-and-gated artifact rather than hand-maintained prose.
- **Canonical two-axis `ArchitectureScorecard.md` (§34).** The rubric (`ArchitectureEvaluationCriteria.md`)
  and scorecard are version-controlled in-repo (mirroring the ADR governance pattern).

## [1.82.0] - 2026-06-26

Governance + supply-chain + E2E-stability hardening. No breaking changes.

### Security
- **RS256 pinned on the JWKS-forwarded auth path.** `ValidAlgorithms = [RsaSha256]` on the
  forwarded-JWT (JWKS discovery) validation path in `MMCA.Common.API` — defense-in-depth against an
  algorithm-confusion swap, matching the existing in-process pin.

### Added
- **ADRs 020-022** — 020 (permission-based authorization), 021 (consumer inbox idempotency),
  022 (browser session-cookie auth); the committed ADR set is now 001-022.

### Fixed
- **Lock drift.** Pinned the transitive `Deque.AxeCore.Commons` to 4.12.0 in
  `MMCA.Common.Testing.E2E` so a stale-cache restore no longer drifts it to 4.7.2 and dirties the lock.

### Internal
- **E2E register/login de-flake (R11).** `RegisterNewUserAsync`/`LoginAsync` now give the success
  signal a grace window (`E2ETestConfiguration.AuthGraceTimeout`, default 15s, `E2E_AUTH_GRACE`) when a
  transient error alert flashes during the success-path `forceLoad` — only a persistent error is a real
  failure. Detection-only (cannot break auth), unlike the reverted WASM-forcing.

## [1.81.0] - 2026-06-26

Post-v1.80.0 polish: an opt-in OpenAPI UI, FinOps documentation, and test-coverage hardening for the
v1.80.0 rate-limiter and `TimeProvider` extension points. Additive — no breaking changes and no consumer behavior
change beyond the new opt-in helper.

### Added
- **Scalar API-reference UI helper (opt-in, §9).** `MapCommonScalarUi()` (`MMCA.Common.API`) renders the
  generated OpenAPI document as an interactive reference at `/scalar/{documentName}`, **outside Production
  only**. Opt-in (a host calls it explicitly); assets are served by the bundled `Scalar.AspNetCore` package
  (no external CDN). Pairs with `AddCommonOpenApi()` / `MapCommonOpenApi()`. Internal services behind the
  Gateway need not call it — it's for hosts run standalone where a rendered reference helps.
- **`COST.md` (FinOps notes, §31)** — consolidates the framework's cost-relevant defaults (telemetry
  poll-span filtering, outbox poll/retention tuning) and the right-sizing / attribution / surge-revert
  levers consumers set downstream.
- **ADR-019 (layered rate limiting)** documents the authenticated-only global limiter (shipped earlier),
  bringing the committed ADR set to **001-019**; the CHANGELOG was also backfilled for 1.72.0-1.80.0.

### Changed
- **`MMCA.Common.API` takes a new dependency on `Scalar.AspNetCore`** (MIT) for the optional UI helper
  above. Consumers referencing `MMCA.Common.API` pull it transitively; it has no runtime effect unless
  `MapCommonScalarUi()` is called.

### Internal
- Rate-limiter exemption/partition helpers are now `internal` (via `InternalsVisibleTo`) and unit-tested
  (`RateLimitPartitionTests` — bypass paths, anonymous-vs-authenticated, per-user partition-key fallback).
- The two notification read-handler tests now assert the stamped read-time against a fixed `TimeProvider`.
- `BaseDomainEvent.DateOccurred`'s creation-time default is documented as a deliberate occurrence-time
  choice (event-sourcing / audit semantics), not changed.

## [1.80.0] - 2026-06-25

Opt-in permission-based authorization plus `TimeProvider` adoption on the time-sensitive paths.

### Added
- **Permission-based authorization (opt-in).** `IPermissionRegistry` + `PermissionRegistryBuilder`
  (`MMCA.Common.Shared`) declare role→permission grants; `[HasPermission("x")]` (`MMCA.Common.API`)
  resolves an on-demand `perm:x` policy via `PermissionPolicyProvider`, and
  `PermissionAuthorizationHandler` grants access when the caller carries an explicit `permission`
  claim or holds a role the registry grants it. Wired through `AddAuthorizationPolicies` +
  `AddPermissions(...)`. **Backward-compatible** — the existing named role policies are untouched and
  the mechanism is inert until a host calls `AddPermissions`. It is RBAC with a role→permission
  capability indirection (policy-based, not resource/attribute-based).
- **`RoleNames.ContentEditor`** — a granular conference-content role consumers can grant a permission
  subset (used by ADC).
- **ADR-019 (layered rate limiting)** documents the always-on, authenticated-only global limiter
  (`AddCommonRateLimiting`): infrastructure traffic (`/health`, `/alive`, `/.well-known/*`,
  `application/grpc`) and anonymous requests are exempt; authenticated callers are capped per principal.
  The limiter code itself is pre-existing — this release adds the decision record. ADRs 017/018 are
  also now committed (idempotency, polyglot persistence).

### Changed
- **`TimeProvider` adoption.** `TokenService` (token `iat`/`nbf`/`exp`) and the notification read
  handlers now derive time from an injected `TimeProvider` instead of `DateTime.UtcNow`;
  `UserNotification.MarkAsRead(DateTime readOnUtc)` takes an explicit UTC timestamp, keeping the
  aggregate free of ambient clock access. Non-breaking — `TimeProvider.System` is the default.

## [1.79.0] - 2026-06-24

Polyglot-persistence ergonomics: moving an entity between data-source engines becomes a minimal,
build-guarded change (ADR-006).

### Added
- **Unified entity configuration base.** `EntityTypeConfiguration<TEntity, TIdentifierType>`
  (`MMCA.Common.Infrastructure`) declares an entity's target engine via a `[UseDataSource]` attribute
  and applies the matching table/container/key conventions. `EntityTypeConfigurationSQLServer`,
  `…Sqlite`, and `…Cosmos` are now thin attribute-carrying shims over it, so changing an entity's engine
  is a one-token base-class (or attribute) change with no configuration-body edits.
- **Cosmos / SQLite AppHost wiring.** `WithCosmosDataSource(...)` and `WithSqliteDataSource(...)`
  Aspire.Hosting extensions (alongside the SQL Server helper) for routing a module to a polyglot data
  source.
- **Cross-source specification helper.** `CrossSourceSpecification.BuildAsync(...)` plus
  `InlineSpecification` build a translatable `localPredicate AND foreignKey IN (resolved keys)` filter
  for a dependent entity whose principal lives in a different physical data source — where a navigation
  join is not translatable (e.g. a Cosmos dependent and a SQL Server principal).
- **Specification fitness rule (opt-in).** `ArchitectureRules.SpecificationsDoNotNavigateToOtherEntities`
  + `SpecificationConventionTestsBase` (`MMCA.Common.Testing.Architecture`) fail the build when a
  specification's `Criteria` navigates to another entity — a latent cross-source hazard in a
  database-per-service / polyglot setup. Polyglot-capable repos opt in; single-engine repos need not.

### Changed
- **(Breaking)** Renamed the Aspire.Hosting extension `WithDataSource` → **`WithSQLServerDataSource`**
  for `With*DataSource` naming consistency with the new Cosmos/SQLite helpers. Consumers update their
  AppHost calls to `service.WithSQLServerDataSource(db, "Module")`.

### Fixed
- **Cosmos config-body portability.** `CrossDataSourceDegradeConvention` no longer adds a compensating
  index when degrading a cross-source foreign key in a **Cosmos** context — the Cosmos provider rejects
  index definitions, so the re-added index previously failed model validation. A configuration body that
  keeps a cross-source relationship (or a filtered index) is now portable to Cosmos unchanged.
- **SQLite schema under the `"Migrate"` strategy.** `DatabaseInitializationExtensions` now
  `EnsureCreated`s SQLite sources (which have no EF migrations) up front, independent of the
  SQL-Server-oriented strategy; previously a SQLite source in use was never created under `"Migrate"`
  (or `"None"`) and the first repository call failed.
- **Cosmos container naming.** `EntityTypeConfigurationCosmos` derives the container from the module
  namespace segment preceding `Domain` (the same rule as the SQL schema / logical database name); it
  previously looked for a `Modules` segment that the actual namespaces do not contain, falling back to a
  per-type container.

## [1.78.0] - 2026-06-23

### Changed
- Upgraded NuGet dependencies to their latest stable versions (held packages — MassTransit v8,
  `Microsoft.VisualStudio.Threading.Analyzers`, `StackExchange.Redis`, `MessagePack` — excluded per
  the semver-major Dependabot ignores and the MassTransit-v8 license pin).

### Added
- **`GETTING-STARTED.md`** — a 9-phase framework-adoption guide (solution plumbing → a module vertical
  slice → Aspire host → architecture-fitness map → a worked module extraction), with MMCA.Helpdesk as
  its runnable companion.

## [1.77.0] - 2026-06-22

### Added
- **ADRs 013-016** — Result pattern (013), CQRS decorator pipeline (014), architecture fitness
  functions (015), lockstep versioning + MassTransit-v8 pin (016) — documenting patterns that
  previously lived only in code. Docs-only release.

## [1.76.0] - 2026-06-22

### Changed
- Documentation alignment with the workspace `Docs/` folder reorganization. Docs-only release.

## [1.75.0] - 2026-06-21

### Changed
- Drift-reduction housekeeping (D5/D22/D29/D30): consolidated the exception-handler tests, lifted the
  shared E2E scan helpers, documented the MassTransit-pin boundary (enforced only in MMCA.Common; ADC
  and Store inherit it transitively), and reconciled ADR-012.
- README now links the architecture scorecard + ADRs and lists all 13 packages.

## [1.74.0] - 2026-06-21

### Changed
- **Promoted shared cross-cutting infrastructure up into MMCA.Common** (drift-reduction P4) so the
  consumer apps inherit it instead of carrying parallel copies.

## [1.73.0] - 2026-06-21

### Added
- **`MMCA.Common.Testing.Architecture`** package (the **13th**) — define-once architecture fitness
  functions: an `IArchitectureMap`-parameterized NetArchTest rule library + abstract test bases, so
  MMCA.Common, Store, and ADC run the *same* rules as thin subclasses rather than parallel copies
  (ADR-015).

### Fixed
- Reverted the v1.72.0 "force WASM interactivity before auth submit" E2E change (it caused a CI
  regression); fixed a CI-only IDE0370 null-forgiving analyzer error in the new arch-test package.

## [1.72.0] - 2026-06-20

### Added
- **Resilience fault-injection test** (`ResilienceCircuitBreakerFaultInjectionTests`) that trips a Polly
  circuit breaker and asserts short-circuiting, plus an outbox/inbox dedup test (tests only).

## [1.71.0] - 2026-06-19

### Added
- **Broker retry policy.** `AddBrokerMessaging` now configures `UseMessageRetry` (exponential backoff)
  on both the RabbitMQ and Azure Service Bus transports. Tunable via new `MessageBus:RetryLimit`,
  `MessageBus:RetryMinIntervalSeconds`, and `MessageBus:RetryMaxIntervalSeconds` settings.
- **`IAnonymizable`** erasure extension point (`MMCA.Common.Domain`) for reconciling soft-delete with
  data-subject erasure requests. See ADR-005.
- **`OutboxCleanupService`** background service that purges processed outbox rows. New settings
  `Outbox:RetentionDays` (default 7) and `Outbox:CleanupIntervalHours` (default 6).
- **bUnit** component-test harness for the shared Blazor UI primitives.
- **`MMCA.Common.Testing.UI`** package — shared bUnit component-test infrastructure: a unified
  MudBlazor/auth-aware test base (`BunitComponentTestBase`), a dialog/popover/snackbar provider
  harness, and interaction helpers. Consumed by downstream apps so component tests stop duplicating
  the bUnit/auth setup. This brings the published set to **twelve** packages.
- **Outbox dead-letter metric** is now exported (`AddMeter("MMCA.Common.Outbox")`).
- Supply-chain hardening: NuGet lock files, package source mapping, dependency vulnerability
  auditing, an SBOM at release, and Dependabot.
- `SECURITY.md`, `VERSIONING.md`, and a published breaking-change policy.

### Changed
- **(Behavior)** Processed outbox rows are now purged after `Outbox:RetentionDays` (default **7 days**).
  Previously they were retained indefinitely. Set `Outbox:RetentionDays = 0` to restore the old behavior.

### Fixed
- `IntegrationEventConsumer` no longer claims (in a comment/log) a retry policy that was never
  configured — a real retry policy is now applied (see Added).

### Security
- Dependency vulnerability audit is enforced in CI (`dotnet list package --vulnerable`), and
  `nuget.config` restricts each package to its expected source via `packageSourceMapping`.

## [1.70.0] - 2026-06-19

### Fixed
- **R24 §8** — paginated list reads with a collection include returned empty child collections (e.g.
  `GET /Sessions?includeChildren` came back with empty `sessionSpeakers` while by-id reads populated
  them). `EntityQueryPipeline` now forces `AsSplitQuery` when a child-collection navigation is included,
  so `Skip`/`Take` pagination no longer truncates child rows. Adds `IQueryableExecutor.AsSplitQuery`
  (EF bridge guarded by `IsEfQuery` for in-memory queries) + unit tests.

## [1.69.0] - 2026-06-19

### Added
- **Integration-event schema versioning** (R17, ADR-010). `BaseIntegrationEvent` exposes a
  `virtual int SchemaVersion` (default `1`, serialized with the payload) so cross-service consumers
  have an explicit version signal; a fitness test asserts every concrete `IIntegrationEvent` declares
  it. Non-breaking — existing events stay at version 1; breaking event changes use a new event type +
  upcaster (see ADR-010).
- **OpenAPI generation helpers** (R8). `AddCommonOpenApi()` / `MapCommonOpenApi()` (the latter
  Production-guarded) in `MMCA.Common.API`, so service hosts expose `/openapi/v1.json` consistently.
  Adds a dependency on `Microsoft.AspNetCore.OpenApi`.

### Changed
- **(Security, behavior)** The default Content-Security-Policy (`MMCA.Common.Aspire` SecurityHeaders,
  R18) is hardened from `frame-ancestors 'none'` to
  `default-src 'self'; object-src 'none'; base-uri 'self'; form-action 'self'; frame-ancestors 'none'`.
  It omits `script-src`/`style-src`, so HTML/Blazor hosts (which register their own `ICspPolicyProvider`)
  are unaffected; API/Gateway hosts using the default get the stricter baseline.

### Fixed
- Corrected stale comments implying auth tokens live in browser `localStorage` (R18) — access tokens
  are held in-memory; the refresh token is in an HttpOnly cookie.
- **CI:** the dependency-audit gate now honors `NuGetAuditSuppress` (it previously re-flagged accepted,
  unpatched advisories and reddened every run); the coverage floor gates the unit tier with generated
  code excluded; and the release SBOM step is now a hard gate.

---

<!--
Release process: tag `vMAJOR.MINOR.PATCH` on `main`; MinVer + the release workflow pack and push.
Move the relevant Unreleased entries under a new `## [x.y.z] - YYYY-MM-DD` heading at release time.
-->

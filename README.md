# MMCA: Modular Monolith Clean Architecture

[![NuGet](https://img.shields.io/nuget/v/MMCA.Common.API.svg?label=nuget)](https://www.nuget.org/packages/MMCA.Common.API)
[![Downloads](https://img.shields.io/nuget/dt/MMCA.Common.API.svg)](https://www.nuget.org/packages/MMCA.Common.API)
[![CI](https://github.com/ivanball/MMCA.Common/actions/workflows/ci.yml/badge.svg)](https://github.com/ivanball/MMCA.Common/actions/workflows/ci.yml)
[![License: Apache 2.0](https://img.shields.io/badge/license-Apache--2.0-blue.svg)](https://github.com/ivanball/MMCA.Common/blob/main/LICENSE)

A .NET 10 and .NET 11 framework for building a modular monolith you can extract services out of later, without a rewrite.

[**Cleavestack**](https://cleavestack.com/) is the commercial home of MMCA: build as one, ship as many.

## Why it exists

Most teams face the same fork: start as a monolith and pay for it when you need to scale a piece of it, or start with microservices and pay for it immediately. MMCA takes the first path and removes the later cost. Modules are discovered and registered in dependency order, each owns its own database from day one, a transactional outbox is one setting away (and on by default with a message broker), and application code talks to abstractions (`IMessageBus`, `INavigationPopulator`, repositories) while transport choices stay at the edges. Lifting a module into its own gRPC service changes hosting and configuration, not your handlers.

What comes in the box:

- **DDD + CQRS** with rich aggregates, static factories returning `Result<T>`, and a decorator pipeline (feature gate, authorization, logging, opt-in caching, validation, timeout, transactions) that wraps every handler without touching one.
- **The Result railway** instead of exceptions for expected failures, mapped consistently to HTTP Problem Details (RFC 9457) and gRPC status.
- **Transactional outbox**, on by default with a message broker and opt-in for an in-process monolith: persisted atomically with your data, drained per data source, at-least-once, with OpenTelemetry metrics.
- **Database-per-module** over one context class per engine, with cross-database relationships loaded by registered batch loaders; a missing one stops the host at startup instead of failing at run time.
- **Auth at the edge**: JWKS cross-service validation with no shared token-signing secret, permission-based authorization, rotating refresh tokens, idempotency keys, and rate limiting.
- **Architecture that fails the build**: a compile-time layer guard plus a shared architecture rule library read straight from the compiled assemblies, re-run identically in every consuming repo (counts in [FACTS.md](https://github.com/ivanball/MMCA.Common/blob/main/FACTS.md)).

The framework is not a demo. It runs two production applications (a conference platform and an e-commerce store) plus a minimal reference app, and it is graded against a published 34-category rubric with the gaps left visible.

## Install

```bash
dotnet add package MMCA.Common.API
```

Each package transitively includes the layers below it (`API -> Infrastructure -> Application -> Domain -> Shared`), so one reference is usually enough to start. Requires **.NET 10 or .NET 11** (every package carries both).

## Try it with two commands

Scaffold a complete solution on the framework, no cloning and no credentials:

```bash
dotnet new install MMCA.Templates
dotnet new mmca-app -n Contoso.Support --module Orders --aggregate Order
```

That is a warning-free build under all five analyzers and a passing test run including the architecture-fitness rules, with no database needed. [**Getting Started**](https://ivanball.github.io/docs/guides/common-GETTING-STARTED.html) takes it from there to a running, migrated app in six steps.

[**MMCA.Helpdesk**](https://github.com/ivanball/MMCA.Helpdesk) is the runnable seed the template is generated from: one `Tickets` module exercised end to end through all five layers, monolith-first, with the extraction path already in place. Clone it, run `dotnet run --project Source/Hosting/MMCA.Helpdesk.AppHost`, and read [Building by Hand](https://ivanball.github.io/docs/guides/common-BUILD-BY-HAND.html) alongside it: every phase of that walkthrough maps to real code in that repo.

## Documentation

The full reference library is published at **<https://ivanball.github.io/docs/>**:

- **[Architecture Decision Records](https://ivanball.github.io/docs/adr/)**: the context, decision, and trade-offs behind the cross-cutting patterns. That index owns the canonical count and range.
- **[Getting Started](https://ivanball.github.io/docs/guides/common-GETTING-STARTED.html)**: standing up a new application from the `MMCA.Templates` scaffold, in six steps. [Templates](https://ivanball.github.io/docs/guides/common-TEMPLATES.html) documents every parameter of the templates.
- **[Building by Hand](https://ivanball.github.io/docs/guides/common-BUILD-BY-HAND.html)**: the same solution phase by phase (build plumbing, a module vertical slice, the Aspire host, the fitness map, and a worked service extraction), for retrofitting an existing solution or understanding what the scaffold generated.
- **[Onboarding guide](https://ivanball.github.io/docs/onboarding/)**: a chapter-per-subsystem walkthrough of every first-party type.
- **[Architecture scorecard](https://ivanball.github.io/docs/governance/common-ArchitectureScorecard.html)**: the framework graded against the 34-category rubric, with every score citing the code that earns it.
- **[Article series](https://ivanball.github.io/writing.html)**: long-form deep dives on the patterns above, each one grounded in this source.
- **[PRIVACY.md](PRIVACY.md)**: the privacy and data-protection building blocks the framework provides, and what the consuming application owns.

## Packages

Every package ships at the same version and is bumped in lockstep (ADR-016). The authoritative list lives in [FACTS.md](https://github.com/ivanball/MMCA.Common/blob/main/FACTS.md).

| Package | Description |
|---|---|
| `MMCA.Common` | Metapackage: one reference that brings the six core packages (Shared, Domain, Application, Infrastructure, API, Aspire) |
| `MMCA.Common.Shared` | Result pattern, value objects, error handling, DTOs |
| `MMCA.Common.Domain` | DDD base entities, aggregate roots, domain events, specifications |
| `MMCA.Common.Application` | CQRS handlers, decorator pipeline, module system, query service, `IMessageBus` |
| `MMCA.Common.Infrastructure` | EF Core multi-DB, repositories, UoW, caching, JWT, JWKS, outbox, message bus, SignalR |
| `MMCA.Common.Passkeys` | Opt-in passkey (WebAuthn) sign-in and second factor; off unless `AddPasskeys` is called and `Passkeys:Enabled` is true |
| `MMCA.Common.AI` | Governed, provider-agnostic `IChatClient` (Microsoft.Extensions.AI): versioned prompt contracts with a stable hash, per-call output-token / timeout / model bounds, a tool policy with a confirmation path, request redaction and guardrails, a content policy (injection markers, response patterns), token-usage metrics and prompt-tagged traces. Optional; nothing else references it, and it names no vendor |
| `MMCA.Common.AI.Anthropic` | The Anthropic provider for `MMCA.Common.AI`: one `IAiProviderFactory` over the official Anthropic .NET SDK, selected by `Ai:Provider=Anthropic` |
| `MMCA.Common.AI.OpenAI` | The OpenAI provider for `MMCA.Common.AI`: one `IAiProviderFactory` over the official OpenAI .NET SDK (Microsoft.Extensions.AI.OpenAI), selected by `Ai:Provider=OpenAI`, pointable at any OpenAI-compatible endpoint |
| `MMCA.Common.API` | Base controllers, middleware, idempotency, error-to-HTTP mapping, JWKS endpoint |
| `MMCA.Common.Mcp` | Opt-in Model Context Protocol endpoint over a host's read-only tools (the official MCP C# SDK, stateless streamable HTTP): per-tool enable, `perm:` permission and per-minute limit, the `mcp` rate-limit policy, and a startup refusal of hidden text in any tool, parameter or server description. Off unless `Mcp:Enabled` is true; the only package that references the MCP SDK |
| `MMCA.Common.ServiceHost` | The composed service-host start-up: `AddMmcaServiceHost` registers the shared service list (endpoints with the health-probe listener, Serilog, service defaults, Redis caching, the module host, health checks, CORS, versioning, rate limiting, output cache, compression, the OpenAPI 3.1 pin, JWT validation, infrastructure, API, the application pipeline and gRPC defaults) in one order, and `UseMmcaServiceHostAsync` initializes the database and maps the shared endpoints. The host keeps its own `builder.Services.AddOpenApi()` call, since controller summaries come from the host project's XML comments. Cloud-neutral: vendor calls arrive as callbacks |
| `MMCA.Common.Grpc` | gRPC server defaults, Result to RpcException mapping, JWT-forwarding client interceptor, typed gRPC clients behind an Anti-Corruption Layer adapter |
| `MMCA.Common.Gateway` | YARP gateway building blocks: shared cluster request profiles, route and cluster trace headers, named per-route rate-limiter policies, and passive health-check defaults |
| `MMCA.Common.UI` | Blazor shared components, auth state, MudBlazor theme |
| `MMCA.Common.UI.Web` | Blazor Web (Server + WASM) UI host helpers built on `MMCA.Common.UI` |
| `MMCA.Common.UI.Maui` | .NET MAUI UI head (the one MAUI-TFM package; built and packed by dedicated windows jobs, outside `MMCA.Common.slnx`, ADR-042) |
| `MMCA.Common.Aspire` | Service defaults, OpenTelemetry, health checks, Polly resilience |
| `MMCA.Common.Aspire.Hosting` | Aspire AppHost extensions: RabbitMQ broker, JWKS service discovery, gRPC project wiring |
| `MMCA.Common.Azure` | The Microsoft Azure adapter: Azure Blob file storage, Notification Hubs native push, the Azure Service Bus transport and the Entra SQL authentication provider, plus everything in `MMCA.Common.Azure.Startup` (referenced). Each capability is one registration call; the core packages reference no cloud SDK apart from the Cosmos DB engine provider |
| `MMCA.Common.Azure.Startup` | The Azure start-up adapter: Key Vault configuration, the Azure Monitor exporter and the Blob + Key Vault DataProtection key ring (namespace `MMCA.Common.Azure`), with no persistence or messaging dependency, for a gateway or any host that needs only start-up wiring |
| `MMCA.Common.Aws` | The AWS adapter: S3-compatible file storage (Amazon S3, Cloudflare R2, MinIO, the GCS XML API), the Amazon SQS/SNS broker transport, Secrets Manager configuration, the S3 DataProtection key ring, SNS native push and RDS IAM authentication for PostgreSQL |
| `MMCA.Common.Gcp` | The Google Cloud adapter: Google Cloud Storage file storage, Secret Manager configuration, the Cloud Storage DataProtection key ring with optional Cloud KMS, FCM native push over a Firestore installation registry, Cloud SQL IAM authentication for PostgreSQL and the Telemetry (OTLP) API exporter for traces and logs |
| `MMCA.Common.Testing` | Integration test base, JWT generator, fixtures |
| `MMCA.Common.Testing.Azure` | The Azure Service Bus emulator broker-parity fixture base (Testcontainers + a host on the native Service Bus transport) |
| `MMCA.Common.Testing.Aspire` | AppHost integration testing on `Aspire.Hosting.Testing`: collection fixture with per-resource readiness waits, a precondition gate, and typed health/JWKS/h2c/data-source assertions |
| `MMCA.Common.Testing.E2E` | Playwright E2E infrastructure: browser fixtures, Blazor nav helpers, Identity page objects |
| `MMCA.Common.Testing.UI` | bUnit component-test base, MudBlazor provider harness, interaction helpers, and the navigation fitness bases (`NavigationContractTestsBase`, `NavItemGuardContractTestsBase`) |
| `MMCA.Common.AI.Testing` | Provider-neutral evaluation harness for `MMCA.Common.AI`: a `ReplayChatClient` over recorded `ChatResponse` JSON, `GoldenReplayTestsBase` and `PromptContractPinTestsBase`, so a golden-replay gate and a prompt-change protocol run in a consumer's CI |
| `MMCA.Common.Testing.Architecture` | `IArchitectureMap` + reusable metadata-based architecture rule library + abstract test bases (consumed by each repo's `*.Architecture.Tests`) |

Packages are published to **nuget.org** and mirrored to GitHub Packages (ADR-053).

## Built on it

- **[MMCA.Helpdesk](https://github.com/ivanball/MMCA.Helpdesk)**: the minimal reference app and the companion to Getting Started.
- Two production applications (conference platform, e-commerce store) track the framework in lockstep and are the source of the case-study material in the docs.

## Upgrading

Breaking changes ship as MINOR bumps ([policy](https://ivanball.github.io/docs/guides/common-VERSIONING.html)). Read [CHANGELOG.md](CHANGELOG.md) before every bump; [UPGRADING.md](UPGRADING.md) keeps the old-to-new map and the mechanical fix for every release that broke a consumer.

## Contributing

`main` is protected: branch, open a pull request, let the required checks go green, then squash-merge. See [CONTRIBUTING.md](https://github.com/ivanball/MMCA.Common/blob/main/CONTRIBUTING.md) for the exact checks and [CLAUDE.md](https://github.com/ivanball/MMCA.Common/blob/main/CLAUDE.md) for package layout and layer dependency rules.

## License

Apache License 2.0, see [LICENSE](https://github.com/ivanball/MMCA.Common/blob/main/LICENSE). The license includes an express patent grant from contributors to users.

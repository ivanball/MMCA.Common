# MMCA.Common.UI — Navigation & Information Architecture

> The shared Blazor UI surface that `MMCA.Common.UI` ships to every consumer app (Login, Register,
> the signed-in devices page, the notifications inbox/history, and the app-shell error pages). Consumer apps (MMCA.ADC,
> MMCA.Store) add their own module pages on top of this and document their per-actor flows in their
> own `NavigationFlow.md`; this file is the source of truth for the framework-provided routes and the
> role/claim model that gates them (rubric §25). It must match `Source/Presentation/MMCA.Common.UI`.

## Routes shipped by the framework

| Route | Page | Auth | Notes |
|-------|------|------|-------|
| `/` | `Home` | Anonymous | Landing; consumer apps usually override. |
| `/login` | `Auth/Login` | Anonymous | Accepts `?returnUrl=` (sanitized via `ReturnUrlProtector`). Arriving from `/register` with an address that already has an account prefills it from history state and offers Reset password; that button and the "Forgot your password?" link are hidden when `SignIn:OfferPasswordReset` is `false` (default `true`); offers "Email me a sign-in link" when `SignIn:OfferSignInLink` is set. When the API answers that the account needs its second factor, the page keeps the credentials read-only and asks for the code (or a recovery code); a refusal for an unconfirmed address offers to resend the confirmation link. Accepts `?reason=two-factor-enabled` / `?reason=two-factor-required` from `/profile/two-factor`, each showing its notice. |
| `/register` | `Auth/Register` | Anonymous | Client + server validation parity (EditForm). An address that already has an account navigates to `/login` with the address in history state, never the URL. Behind the email gate (the API answers 202, no session) the form is replaced by a "check your email" state with a resend and a "go to sign in" that hands the address over the same way. |
| `/forgot-password` | `Auth/ForgotPassword` | Anonymous | Requests a reset email; always shows the same confirmation (anti-enumeration). Prefills an address handed over in history state. |
| `/reset-password` | `Auth/ResetPassword` | Anonymous | Accepts `?email=` and `?token=` prefill; the token stays editable for manual entry. |
| `/confirm-email` | `Auth/ConfirmEmail` | Anonymous | Email-confirmation landing (ADR-116). Reads `email` and `token` from the URL fragment (then `?email=` / `?token=`), redeems a complete link once on arrival, and falls back to manual entry plus a resend that answers the same way whether or not the address holds an account. |
| `/auth/oauth-complete` | `Auth/OAuthComplete` | Anonymous | External-login callback landing: exchanges the single-use code for the session and goes to `?returnUrl=`. When the API answers that the account needs its second factor, the page asks for the code (or a recovery code) and keeps the step, with the message, after a wrong code, a lockout or a failed call; an attempt that ended offers the way back to `/login`. Nothing of the step goes into the address. |
| `/auth/sign-in-link` | `Auth/SignInLinks/SignInLink` | Anonymous | Sign-in-link landing (ADR-116). Reads `email` and `token` from the URL fragment only, redeems on a tap of Continue (never on arrival, so a mail scanner cannot spend the token), then lands on `SignIn:SignInLinkLandingPath`; an incomplete or refused link offers a fresh one. |
| `/notifications` | `Notifications/NotificationList` | Authenticated | Push-notification history. Route carries `[Authorize]`. |
| `/notifications/inbox` | `Notifications/NotificationInbox` | Authenticated | Per-user durable inbox (paged). Route carries `[Authorize]`. |
| `/notifications/inbox/{Id:int}` | `Notifications/NotificationInbox` | Authenticated | Typed deep link to one notification: highlights it and scrolls it into view. The `:int` constraint is the validation boundary (a malformed id renders `NotFound`); an id that is valid but absent from the loaded page degrades silently to the plain inbox. Route carries `[Authorize]`. |
| `/notifications/send` | `Notifications/NotificationSend` | Authenticated | Admin/sender surface. Route carries `[Authorize]`; the sender role/claim gate is consumer-declared (NavItem filter) and enforced server-side by the send API. |
| `/profile/sessions` | `Auth/Sessions` | Authenticated | Signed-in devices: one row per live refresh session, with a per-device sign-out and a sign-out-everywhere. Route carries `[Authorize]`; reachable from the shared nav menu's account section. |
| `/profile/two-factor` | `Auth/TwoFactor/TwoFactorAccount` | Authenticated | The account's own two-factor authentication (ADR-116): status, set up (QR code, text key, a code to confirm), recovery codes shown once, new recovery codes, turn off. Exists only in a host that called `AddTwoFactorUI()`; elsewhere the router answers it with `NotFound` (404) and no nav item or listener is registered. Route carries a policy with `[Authorize]` semantics that lets a hidden page fall through to the 404. Accepts `?required=true&returnUrl=`, which the layout listener sends when the API refuses a session for want of a second factor. Confirming enrollment signs out and opens `/login?reason=two-factor-enabled`. |
| `/not-found` | `NotFound` | Any | 404 within the app shell (`Router.NotFoundPage`). |
| `/forbidden` | `Forbidden` | Any | 403 within the app shell (see below); rendered for authenticated-but-unauthorized hits via `AuthorizeRouteView`, but the route itself is open (a direct anonymous visit just shows the 403 page). |

The table covers `MMCA.Common.UI` only. `MMCA.Common.UI.Web`'s `/Error` page is a server-rendered
host page (the ASP.NET exception-handler landing, no interactive render mode), so it is deliberately
outside this contract and outside the drift gate's reflection anchor.

## Guards & wayfinding (the §25 contract)

- **Typed route parameters, not free-form strings.** Every route parameter carries a type constraint
  (`/notifications/inbox/{Id:int}`), so validation happens at the router: a malformed id never
  reaches a page and renders `NotFound` instead of failing somewhere downstream. A deep link whose id
  is well-formed but not present (a later page, a deleted row, another user's notification) degrades
  to the plain page silently, because the user cannot act on a toast about it. Build these links from
  the `*RoutePaths` helpers, never by string concatenation, so the URL always matches the
  constraint.
- **Route-level authorization, not UI hiding.** `Routes.razor` wraps routing in
  `AuthorizeRouteView`. Hiding a nav item is convenience only; the route itself is the boundary, and
  the API re-validates server-side (ADR-022/ADR-004) — UI hiding is never the security control.
- **404 and 403 are both handled in the app shell.** Unknown routes render `NotFound`
  (`Router.NotFoundPage`). An *unauthenticated* hit on a protected route redirects to `/login` with
  the original path captured as `returnUrl` (`RedirectToLogin` → `ReturnUrlProtector.Sanitize`, which
  blocks open-redirects). An *authenticated-but-unauthorized* hit renders the dedicated `Forbidden`
  (403) page in-shell — not a bare alert — so the user gets a real wayfinding affordance.
- **Role/claim-filtered navigation.** `NavItem(RequiredRole?, RequiredClaim?)` declares the gate;
  `NavMenu.razor` filters items by `_user.IsInRole(RequiredRole)` and
  `_user.HasClaim(c => c.Type == RequiredClaim)`, so a menu item never shows for a principal who
  cannot use the route (and the route stays guarded even if reached directly).
- **Focus management on navigation.** `FocusOnNavigate Selector="h1"` moves focus to the page
  heading on every route change (a11y, ties to §21). Error pages expose an `h1` heading.
- **State on navigation.** List pages preserve query/filter/page state via
  `ListPageQueryStateService` + `PersistentComponentState`; in-progress edits are protected by
  `UnsavedChangesGuard` (ties to §24).

## Anonymous → authenticated flow

```mermaid
flowchart TD
    A[Anonymous visitor] -->|hits protected route| B{Authenticated?}
    B -- no --> C[RedirectToLogin: /login?returnUrl=...]
    C --> D[Login or Register]
    D -->|success| E[Redirect to sanitized returnUrl]
    D -->|forgot password| J[Request a reset: /forgot-password]
    J -->|always confirms, email sent only if the account exists| K[Set a new password: /reset-password]
    K -->|password reset| C
    D -->|register with a taken address| C
    D -->|email me a sign-in link| M[Sign-in link: /auth/sign-in-link]
    M -->|Continue| E
    B -- yes --> F{Authorized for route?}
    F -- yes --> G[Render page in MainLayout]
    F -- no --> H[/forbidden — 403 in app shell/]
    A -->|unknown URL| I[/not-found — 404 in app shell/]
```

## Authenticated wayfinding

```mermaid
flowchart LR
    H[Home /] --> N[Notifications history /notifications]
    H --> X[Inbox /notifications/inbox]
    H --> D[Signed-in devices /profile/sessions]
    N -->|admin/sender role or claim| S[Send /notifications/send]
    X -->|mark read / mark all read| X
    D -->|sign out one device| D
    D -->|sign out everywhere| L[Login /login]
    subgraph Shell error states
      F[/forbidden 403/]
      NF[/not-found 404/]
    end
```

- **Three sign-out paths, and they differ.** The everyday Logout in the menu revokes only this
  device's session (`POST auth/revoke/current`, named by the access token's `sid`) and signs out
  locally; the account stays signed in on its other devices. A row's button on `/profile/sessions`
  revokes one OTHER session (`POST auth/revoke/{sessionId}`) and leaves this device signed in; the
  page-level button is the account-wide `POST auth/revoke`, which also ends the caller's own session,
  so it is followed by the local sign-out and a redirect to `/login`. The current device's row
  therefore offers no revoke button at all: revoking it from a row would leave the app on a dead
  session until the access token expired.

## Role/claim model

- **Roles** gate coarse capability (`NavItem.RequiredRole`); the framework ships the named role
  policies, and consumers may layer the opt-in permission capability (ADR-020,
  `[HasPermission("x")]`) for finer grants.
- **Claims** gate per-actor surfaces that are not a role (`NavItem.RequiredClaim`) — e.g. a consumer
  app expressing "is a speaker" as a claim rather than a role.
- The same gate is evaluated in two places that must agree: `NavMenu` (visibility) and
  `AuthorizeRouteView` (enforcement). They read the same `RequiredRole`/`RequiredClaim`, so the menu
  and the route boundary cannot drift.

using MMCA.Common.Testing.Conformance;

namespace MMCA.Common.UI.E2E.Tests.Lifetime;

/// <summary>
/// Graceful-shutdown gate for the UI gallery host (rubric section 29), the shared test body ADC's UI
/// and Gateway hosts run. The gallery composes the framework's Blazor Web pieces (interactive server
/// circuits, the notification hub listener, the service worker endpoints) over stub backends, so a
/// framework hosted service that refuses to drain fails here, in Common's own CI, before a consumer's
/// rolling deploy wedges on it. It boots Production-pinned through the default
/// <c>ProductionHostApplicationFactory</c>: the gallery needs no database, and its in-memory
/// <c>Api:ApiEndpoint</c> satisfies the settings validation. No browser is involved.
/// </summary>
public sealed class GalleryGracefulShutdownTests : GracefulShutdownTestsBase<Program>;

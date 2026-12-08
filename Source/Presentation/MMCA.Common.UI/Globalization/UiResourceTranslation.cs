namespace MMCA.Common.UI.Globalization;

/// <summary>
/// One registration of a host's translations for a framework UI resource (ADR-027): the
/// <see cref="Translations"/> resource type carries <c>.&lt;culture&gt;.resx</c> siblings keyed like
/// <see cref="FrameworkResource"/>, for a culture the host adds through configuration. Registered by
/// <c>AddUiResourceTranslations&lt;TFrameworkResource, TTranslations&gt;()</c>.
/// </summary>
/// <param name="FrameworkResource">The framework resource anchor, such as <c>SharedResource</c> or <c>MudTranslations</c>.</param>
/// <param name="Translations">The host's resource anchor whose culture siblings translate it.</param>
public sealed record UiResourceTranslation(Type FrameworkResource, Type Translations);

using MMCA.Common.AI.Chat;

namespace MMCA.Common.AI.Guardrails;

/// <summary>
/// Marks a guardrail or redactor as one that removes personal data before the provider sees it,
/// which is what <see cref="AiSettings.RequirePiiRedaction"/> asks an enabled host to register.
/// <para>
/// A marker rather than a member, for the same reason <see cref="IPromptInjectionGuardrail"/> is one:
/// every <see cref="IChatRequestRedactor"/> rewrites requests, and only its author knows whether
/// personal data is what it takes out. <see cref="ContentPolicyGuardrail"/> is a redactor that
/// defends against injected instructions, so it does not carry this marker.
/// </para>
/// </summary>
/// <remarks>
/// It is read from the implementation type of an <see cref="IChatGuardrail"/> or
/// <see cref="IChatRequestRedactor"/> registration, before <c>AddMmcaChatClient</c>. Registering a type
/// under this interface alone does nothing. <see cref="PiiRedactionGuardrail"/> is the one this
/// framework ships.
/// </remarks>
public interface IPiiRedactor;

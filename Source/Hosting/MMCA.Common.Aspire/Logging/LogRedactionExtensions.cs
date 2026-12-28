using Microsoft.Extensions.Compliance.Redaction;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MMCA.Common.Logging;

namespace MMCA.Common.Aspire.Logging;

/// <summary>
/// Turns on log redaction for classified data, the half of the <c>[Pii]</c> marker that protects
/// logs: <c>MMCA.Common.Domain</c>'s <c>PiiAttribute</c> is a <c>DataClassificationAttribute</c>, so a
/// marked property logged through a source-generated logger arrives as a classified tag, and this
/// wiring erases its value before any provider (console, Serilog, OpenTelemetry) sees it.
/// </summary>
/// <remarks>
/// <para>
/// <b>Erasing, never hashing.</b> Every classification without a host-registered redactor falls
/// back to <see cref="ErasingRedactor"/>, which writes nothing in place of the value. A hashing
/// redactor would keep values correlatable across log lines and needs a managed key; a host that
/// wants that registers it for the classification itself with its own
/// <c>AddRedaction(r =&gt; r.SetRedactor&lt;TRedactor&gt;(...))</c> call, which composes with this one.
/// </para>
/// <para>
/// <b>Coverage is source-generated logging only.</b> The classification is read at compile time by
/// the extended logging generator (<c>Microsoft.Extensions.Telemetry.Abstractions</c>, referenced
/// directly by the project declaring the <c>[LoggerMessage]</c> method), for a member of an object
/// logged with <c>[LogProperties]</c> or a parameter carrying a classification attribute. A value
/// passed to an ad-hoc <c>logger.Log*</c> call, destructured by a logging library, interpolated into
/// the message or serialized by hand carries no classification and is written as it is.
/// </para>
/// <para>
/// <b>Database errors are covered separately.</b> A database quotes the refused value in the text of an
/// error, which no classification reaches, so the same call also puts the filter in front that withholds
/// those values (<c>ValueWithholdingLoggerFactory</c>), whoever logs the exception.
/// </para>
/// </remarks>
internal static class LogRedactionExtensions
{
    /// <summary>
    /// Enables redaction on the host's logging pipeline (the extended logger factory) and registers
    /// the redactor provider with <see cref="ErasingRedactor"/> as the fallback for every
    /// classification.
    /// </summary>
    /// <param name="builder">The host application builder.</param>
    internal static void AddClassifiedLogRedaction(this IHostApplicationBuilder builder)
    {
        builder.Logging.EnableRedaction();
        builder.Services.AddRedaction(static redaction => redaction.SetFallbackRedactor<ErasingRedactor>());

        // Last: EnableRedaction registers a logger factory of its own, and this wraps the last one.
        builder.Services.AddValueWithholding();
    }
}

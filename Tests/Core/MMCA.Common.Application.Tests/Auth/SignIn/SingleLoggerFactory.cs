using Microsoft.Extensions.Logging;

namespace MMCA.Common.Application.Tests.Auth.SignIn;

/// <summary>
/// A logger factory that hands out one given logger for every category, so a test can capture what
/// the authentication service writes through <c>AuthenticationValidators.Logger</c>.
/// </summary>
/// <param name="logger">The logger every category resolves to.</param>
internal sealed class SingleLoggerFactory(ILogger logger) : ILoggerFactory
{
    /// <summary>Gets the categories requested, in order.</summary>
    public List<string> Categories { get; } = [];

    public ILogger CreateLogger(string categoryName)
    {
        Categories.Add(categoryName);
        return logger;
    }

    public void AddProvider(ILoggerProvider provider)
    {
        // Nothing to add: the one logger is fixed.
    }

    public void Dispose()
    {
        // Owns nothing.
    }
}

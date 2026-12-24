using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace MMCA.Common.Infrastructure.Persistence.DbContexts;

/// <content>Gives the classes that coordinate contexts a logger.</content>
public abstract partial class ApplicationDbContext
{
    /// <summary>
    /// The logger a coordinating class writes with, from the services this context was built with. One
    /// that writes nothing when they hold no logging, as in a bare test provider.
    /// </summary>
    /// <typeparam name="TCategory">The class that writes.</typeparam>
    internal ILogger<TCategory> CreateLogger<TCategory>() =>
        serviceProvider.GetService<ILogger<TCategory>>() ?? NullLogger<TCategory>.Instance;
}

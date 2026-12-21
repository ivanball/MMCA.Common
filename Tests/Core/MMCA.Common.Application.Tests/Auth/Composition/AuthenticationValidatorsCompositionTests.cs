using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.Auth;
using MMCA.Common.Application.Interfaces.Infrastructure.Auth;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Testing.Support;
using Moq;

namespace MMCA.Common.Application.Tests.Auth.Composition;

/// <summary>
/// Pins that the framework supplies the <see cref="AuthenticationValidators"/> bundle every
/// <see cref="AuthenticationServiceBase{TUser}"/> subclass takes: a host that registers its own
/// authentication service (and the collaborators that service names) but never registers the bundle
/// still resolves the service, instead of failing on the first sign-in or registration request.
/// </summary>
public sealed class AuthenticationValidatorsCompositionTests
{
    [Fact]
    public void AHostThatNeverRegistersTheBundle_ResolvesItsAuthenticationService()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOptions();

        // The framework's application layer, as every host adds it.
        services.AddApplication();

        // The app's own registrations: its service and what that service's constructor names,
        // and nothing for AuthenticationValidators.
        services.AddSingleton(new Mock<IUnitOfWork>().Object);
        services.AddSingleton(new Mock<ITokenService>().Object);
        services.AddSingleton(new Mock<IPasswordHasher>().Object);
        services.AddSingleton(new Mock<ILoginProtectionService>().Object);
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IRefreshSessionStore>(new InMemoryRefreshSessionStore());
        services.AddSingleton(Options.Create(new RefreshSessionSettings()));
        services.AddScoped<IAuthenticationService, TermsAwareAuthenticationService>();

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        var act = () => scope.ServiceProvider.GetRequiredService<IAuthenticationService>();

        act.Should().NotThrow("the framework registers the validators bundle, so the app need not")
            .Subject.Should().BeOfType<TermsAwareAuthenticationService>();
    }
}

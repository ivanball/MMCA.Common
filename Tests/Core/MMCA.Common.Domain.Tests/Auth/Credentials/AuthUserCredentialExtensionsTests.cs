using AwesomeAssertions;
using MMCA.Common.Domain.Auth;
using MMCA.Common.Domain.Auth.Credentials;

namespace MMCA.Common.Domain.Tests.Auth.Credentials;

/// <summary>
/// The public stored-password check answers exactly as the framework's internal definition: hash
/// AND salt present.
/// </summary>
public sealed class AuthUserCredentialExtensionsTests
{
    [Theory]
    [InlineData(32, 16, true)]
    [InlineData(0, 0, false)]
    [InlineData(32, 0, false)]
    [InlineData(0, 16, false)]
    public void HasStoredPassword_RequiresBothHashAndSalt(int hashLength, int saltLength, bool expected)
    {
        var user = new FakeAuthUser(new byte[hashLength], new byte[saltLength]);

        user.HasStoredPassword().Should().Be(expected);
    }

    [Fact]
    public void HasStoredPassword_NullUser_Throws()
    {
        IAuthUser? user = null;

        var act = () => user!.HasStoredPassword();

        act.Should().Throw<ArgumentNullException>();
    }

    private sealed class FakeAuthUser(byte[] passwordHash, byte[] passwordSalt) : IAuthUser
    {
        public byte[] PasswordHash { get; } = passwordHash;

        public byte[] PasswordSalt { get; } = passwordSalt;
    }
}

using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MMCA.Common.Application.Auth;
using MMCA.Common.Application.Auth.EmailConfirmation;
using MMCA.Common.Application.Auth.SignInLinks;
using MMCA.Common.Application.Interfaces.Infrastructure.Auth;
using MMCA.Common.Application.Interfaces.Infrastructure.Persistence;
using MMCA.Common.Application.UseCases.Contracts;
using MMCA.Common.Application.Users.UseCases.EmailConfirmation;
using MMCA.Common.Application.Users.UseCases.ResetPassword;
using MMCA.Common.Application.Users.UseCases.SignInLinks;
using MMCA.Common.Domain.Auth;
using MMCA.Common.Domain.Auth.Credentials;
using MMCA.Common.Domain.Entities;
using MMCA.Common.Domain.Interfaces;
using MMCA.Common.Infrastructure.Persistence.Configuration.EntityTypeConfiguration;
using MMCA.Common.Infrastructure.Persistence.Conversions;
using MMCA.Common.Shared.Abstractions;
using MMCA.Common.Shared.Auth.Requests;
using MMCA.Common.Shared.ValueObjects.Contact;

namespace MMCA.Common.Infrastructure.Tests.Auth.CrossTenant;

/// <summary>A tenant-owned account, as an app with tenants declares its <c>User</c>.</summary>
public sealed class CrossTenantUser : AuditableAggregateRootEntity<UserIdentifierType>,
    ITenantEntity, IPasswordChangeableUser, IPasswordClearableUser, IEmailConfirmableUser, IEmailIdentifiedUser
{
    public string TenantId { get; set; } = string.Empty;

    public Email Email { get; set; } = null!;

    public byte[] PasswordHash { get; set; } = [];

    public byte[] PasswordSalt { get; set; } = [];

    public bool IsEmailConfirmed { get; set; }

    public Result ChangePassword(byte[] newPasswordHash, byte[] newPasswordSalt)
    {
        PasswordHash = newPasswordHash;
        PasswordSalt = newPasswordSalt;
        return Result.Success();
    }

    public Result ClearPassword() => ChangePassword([], []);

    public Result ConfirmEmail()
    {
        IsEmailConfirmed = true;
        return Result.Success();
    }
}

/// <summary>The database numbers the accounts, so two tenant databases both start at 1.</summary>
[UseDatabase("Default")]
internal sealed class CrossTenantUserConfiguration : EntityTypeConfigurationSqlite<CrossTenantUser, UserIdentifierType>
{
    public override void Configure(EntityTypeBuilder<CrossTenantUser> builder)
    {
        base.Configure(builder);
        builder.Property(u => u.Id).ValueGeneratedOnAdd();
        builder.Property(u => u.Email).HasConversion(new EmailValueConverter());
    }
}

public sealed record CrossTenantResetCommand(ResetPasswordRequest Request) : ICommandWithRequest<ResetPasswordRequest>;

public sealed record CrossTenantConfirmCommand(ConfirmEmailRequest Request) : ICommandWithRequest<ConfirmEmailRequest>;

public sealed record CrossTenantRedeemCommand(RedeemSignInLinkRequest Request) : IRedeemSignInLinkCommand
{
    public string? IpAddress => null;

    public string? UserAgent => null;
}

public sealed class CrossTenantResetHandler(
    IUnitOfWork unitOfWork,
    IPasswordHasher passwordHasher,
    IPasswordResetTokenService tokenService,
    ILoginProtectionService loginProtection,
    IRefreshSessionStore refreshSessions)
    : ResetPasswordHandlerBase<CrossTenantUser, CrossTenantResetCommand>(
        unitOfWork, passwordHasher, tokenService, loginProtection, NullLogger.Instance, refreshSessions);

public sealed class CrossTenantConfirmHandler(
    IUnitOfWork unitOfWork,
    IEmailConfirmationTokenService tokenService,
    ICurrentUserService currentUser,
    IAccountClaimService accountClaims)
    : ConfirmEmailHandlerBase<CrossTenantUser, CrossTenantConfirmCommand>(
        unitOfWork, tokenService, NullLogger.Instance, currentUser, accountClaims);

/// <summary>An app that creates the account of an invited address.</summary>
public sealed class CrossTenantRedeemHandler(
    IUnitOfWork unitOfWork,
    ISignInLinkTokenService tokenService,
    IAuthenticationService authenticationService,
    IOptions<SignInLinkSettings> settings)
    : RedeemSignInLinkHandlerBase<CrossTenantUser, CrossTenantRedeemCommand>(
        unitOfWork, tokenService, authenticationService, settings, NullLogger.Instance)
{
    protected override Result<CrossTenantUser> ProvisionUser(Email email, SignInLinkProfile profile, RedeemSignInLinkRequest request) =>
        Result.Success(new CrossTenantUser { Id = 0, Email = email });
}

using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using Goldmark.Api.Audit;
using Goldmark.Api.Data;
using Goldmark.Api.Hosting;
using Goldmark.Api.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace Goldmark.Api.Auth;

/// <summary>
/// The signed-in person's own two-factor page (DEC-038 item 9): status, new recovery codes, and a new
/// authenticator. Each action is confirmed with the password and a current code (a recovery code is
/// accepted for a new authenticator, when the old phone is gone); wrong answers count toward lockout,
/// as at sign-in. Two-factor cannot be turned off. Also the person's own password change (DEC-042).
/// </summary>
internal static class AccountEndpoints
{
    public static RouteGroupBuilder MapAccountEndpoints(this RouteGroupBuilder api)
    {
        var account = api.MapGroup("/account/two-factor");

        api.MapGet("/account/two-factor", StatusAsync)
            .RequireAccess(AccessPolicy.SignedIn)
            .WithDisplayName("Account: two-factor status")
            .WithName("getTwoFactorStatus")
            .Produces<TwoFactorStatus>();

        account.MapPost("/recovery-codes", NewRecoveryCodesAsync)
            .RequireAccess(AccessPolicy.SignedIn)
            .RequireRateLimiting(RateLimits.Credentials)
            .WithDisplayName("Account: new recovery codes")
            .WithName("newRecoveryCodes")
            .Produces<NewRecoveryCodes>()
            .Explain("Confirmed with the password and an authenticator code. The new codes replace the old ones and are shown this once.");

        account.MapPost("/authenticator", StartNewAuthenticatorAsync)
            .RequireAccess(AccessPolicy.SignedIn)
            .RequireRateLimiting(RateLimits.Credentials)
            .WithDisplayName("Account: start a new authenticator")
            .WithName("startNewAuthenticator")
            .Produces<NewAuthenticatorStarted>()
            .Explain("Confirmed with the password and an authenticator code or a recovery code; starts the enrolment cookie, whose " +
                "authenticator steps (POST /api/v1/enrolment/authenticator) come next.");

        account.MapPost("/authenticator/verify", VerifyNewAuthenticatorAsync)
            .RequireAccess(AccessPolicy.SignedIn)
            .RequireRateLimiting(RateLimits.Credentials)
            .WithDisplayName("Account: verify the new authenticator")
            .WithName("verifyNewAuthenticator")
            .Produces<AuthenticatorChanged>()
            .Problems(StatusCodes.Status409Conflict)
            .Explain("Installs the new authenticator; every other session ends.");

        api.MapPost("/account/password", ChangePasswordAsync)
            .RequireAccess(AccessPolicy.SignedIn)
            .RequireRateLimiting(RateLimits.Credentials)
            .WithDisplayName("Account: change password")
            .WithName("changePassword")
            .Produces<PasswordChanged>()
            .Explain("Every other session ends; this one continues.");

        return account;
    }

    /// <summary>The password, and an authenticator code or else a recovery code (where a recovery code is accepted).</summary>
    internal sealed record ConfirmRequest(string? Password, string? Code = null, string? RecoveryCode = null);

    internal sealed record ChangePasswordRequest(string? CurrentPassword, string? NewPassword);

    /// <summary>Whether two-factor is set up, since when, and how many of the recovery codes are left.</summary>
    internal sealed record TwoFactorStatus(bool Enabled, DateTime? SetUpAt, int RecoveryCodesRemaining, int RecoveryCodesTotal);

    /// <summary>The new recovery codes, shown only this once.</summary>
    internal sealed record NewRecoveryCodes(IReadOnlyList<string> RecoveryCodes);

    /// <summary>Confirmed: the new authenticator's steps come next.</summary>
    internal sealed record NewAuthenticatorStarted([property: AllowedValues("authenticator")] string Next);

    /// <summary>The new authenticator is installed; the session continues as this person.</summary>
    internal sealed record AuthenticatorChanged(AuthEndpoints.SessionUser User);

    /// <summary>The password is changed; how many other sessions ended.</summary>
    internal sealed record PasswordChanged(int OtherSessionsEnded);

    /// <summary>
    /// The person's own password change (ASVS 5.0 6.2.2 and 6.2.3; DEC-042): the current password (a wrong
    /// one counts toward lockout, as at sign-in) and a new one that meets the policy. Every other session
    /// ends; this one continues with the new security stamp, in the same transaction.
    /// </summary>
    private static async Task<IResult> ChangePasswordAsync(ChangePasswordRequest request, HttpContext context, GoldmarkUserManager users,
        DbSession db, AuditTrail audit, IOptions<AuthOptions> options)
    {
        var user = await SignedInUserAsync(context, users);
        if (context.User.FindFirstValue(GoldmarkClaims.Session) is not { } session)
        {
            return ApiProblems.Problem(StatusCodes.Status401Unauthorized, "session-expired", "Your session expired. Sign in again.");
        }

        return await db.InTransactionAsync(async () =>
        {
            if (await users.IsLockedOutAsync(user))
            {
                return AuthEndpoints.Locked(options.Value);
            }

            if (!await users.CheckPasswordAsync(user, request.CurrentPassword ?? ""))
            {
                return await AuthEndpoints.FailAsync(users, audit, user, "password", options.Value,
                    () => ApiProblems.Field("currentPassword", "PasswordIncorrect"), AuditActor.User(user.Id), AuditActions.ConfirmationFailed);
            }

            var newPassword = request.NewPassword ?? "";
            var policy = await users.CheckPasswordPolicyAsync(user, newPassword);
            if (!policy.Succeeded)
            {
                return ApiProblems.Validation(policy);
            }

            await users.ResetAccessFailedCountAsync(user);
            if (!(await users.SetPasswordHashAsync(user, users.PasswordHasher.HashPassword(user, newPassword))).Succeeded)
            {
                throw new InvalidOperationException("The account changed meanwhile.");
            }

            var ended = await SessionTicketStore.EndOthersAsync(db, user.Id, session);
            await audit.WriteAsync(AuditActions.PasswordChanged, "User", user.Id, new { otherSessionsEnded = ended });
            // The new security stamp goes into this session's stored ticket in the same transaction, so it stays valid.
            await context.SignInAsync(AuthSchemes.Session, AuthSetup.StoredSessionPrincipal(user),
                new AuthenticationProperties { IsPersistent = false, AllowRefresh = false });
            return Results.Ok(new PasswordChanged(ended));
        });
    }

    private static async Task<IResult> StatusAsync(HttpContext context, GoldmarkUserManager users)
    {
        var user = await SignedInUserAsync(context, users);
        return Results.Ok(new TwoFactorStatus(user.HasAuthenticator, user.AuthenticatorSetUpAt, await users.CountRecoveryCodesAsync(user),
            EnrolmentEndpoints.RecoveryCodeCount));
    }

    private static async Task<IResult> NewRecoveryCodesAsync(ConfirmRequest request, HttpContext context, GoldmarkUserManager users,
        DbSession db, AuditTrail audit, IOptions<AuthOptions> options)
    {
        var user = await SignedInUserAsync(context, users);
        return await db.InTransactionAsync(async () =>
        {
            if (await ConfirmAsync(request with { RecoveryCode = null }, user, users, audit, options.Value) is { } refused)
            {
                return refused;
            }

            var codes = await users.GenerateNewTwoFactorRecoveryCodesAsync(user, EnrolmentEndpoints.RecoveryCodeCount)
                ?? throw new InvalidOperationException("No recovery codes.");
            await audit.WriteAsync(AuditActions.RecoveryCodesRegenerated, "User", user.Id);
            return Results.Ok(new NewRecoveryCodes([.. codes]));
        });
    }

    /// <summary>Confirms the person, then starts an enrolment for the new authenticator (see EnrolmentEndpoints).</summary>
    private static async Task<IResult> StartNewAuthenticatorAsync(ConfirmRequest request, HttpContext context, GoldmarkUserManager users,
        DbSession db, AuditTrail audit, IOptions<AuthOptions> options)
    {
        var user = await SignedInUserAsync(context, users);
        var refused = await db.InTransactionAsync<IResult?>(async () =>
        {
            if (await ConfirmAsync(request, user, users, audit, options.Value) is { } refusal)
            {
                return refusal;
            }

            // In the transaction that redeemed the code: a spent code always has its audit row.
            if (UsesRecoveryCode(request))
            {
                await audit.WriteAsync(AuditActions.RecoveryCodeUsed, "User", user.Id, new { remaining = await users.CountRecoveryCodesAsync(user) });
            }

            return null;
        });
        if (refused is not null)
        {
            return refused;
        }

        await new EnrolmentState(EnrolmentKind.ChangeAuthenticator, user.Id, SecurityStamp: user.SecurityStamp, PasswordVerified: true)
            .SaveAsync(context);
        return Results.Ok(new NewAuthenticatorStarted("authenticator"));
    }

    /// <summary>
    /// Verifies a code from the new authenticator (set up through the enrolment steps) and installs it:
    /// the old authenticator stops working and every other session ends; this one continues (DEC-038
    /// item 9; ASVS 5.0 V7.4.3).
    /// </summary>
    private static async Task<IResult> VerifyNewAuthenticatorAsync(EnrolmentEndpoints.CodeRequest request, HttpContext context,
        GoldmarkUserManager users, SetupState setup, LinkStore links, DbSession db, AuditTrail audit, TimeProvider time)
    {
        var enrolment = await context.AuthenticateAsync(AuthSchemes.Enrolment);
        var current = enrolment.Succeeded ? await EnrolmentEndpoints.ResolveAsync(enrolment.Principal, users, setup, links) : null;
        if (current is not { State: { Kind: EnrolmentKind.ChangeAuthenticator, AuthenticatorKey: { } key }, User: { } user }
            || user.Id != context.User.UserId() || context.User.FindFirstValue(GoldmarkClaims.Session) is not { } session)
        {
            return ApiProblems.Problem(StatusCodes.Status409Conflict, "enrolment-expired", "Start again: confirm with your password and a code.");
        }

        if (Totp.Match(Base32.Decode(key), request.Code ?? "", time.GetUtcNow()) is not { } step)
        {
            return ApiProblems.Problem(StatusCodes.Status400BadRequest, "invalid-code", "That code didn't work. Codes change every 30 seconds.");
        }

        await db.InTransactionAsync(async () =>
        {
            if (!(await users.SetAuthenticatorAsync(user, key, step)).Succeeded)
            {
                throw new InvalidOperationException("The account changed meanwhile.");
            }

            await SessionTicketStore.EndOthersAsync(db, user.Id, session);
            await audit.WriteAsync(AuditActions.AuthenticatorChanged, "User", user.Id);
            // The new security stamp goes into this session's stored ticket in the same transaction, so it stays valid.
            await context.SignInAsync(AuthSchemes.Session, AuthSetup.StoredSessionPrincipal(user),
                new AuthenticationProperties { IsPersistent = false, AllowRefresh = false });
            return true;
        });

        await EnrolmentState.EndAsync(context);
        return Results.Ok(new AuthenticatorChanged(AuthEndpoints.Describe(AuthSetup.SessionPrincipal(user, await users.GetRolesAsync(user)))!));
    }

    /// <summary>
    /// Checks the password and a current code (or recovery code); null when both are right. Failures
    /// count toward lockout and are audited, in the caller's transaction.
    /// </summary>
    private static async Task<IResult?> ConfirmAsync(ConfirmRequest request, GoldmarkUser user, GoldmarkUserManager users,
        AuditTrail audit, AuthOptions options)
    {
        if (await users.IsLockedOutAsync(user))
        {
            return AuthEndpoints.Locked(options);
        }

        if (!await users.CheckPasswordAsync(user, request.Password ?? ""))
        {
            return await AuthEndpoints.FailAsync(users, audit, user, "password", options, () => ApiProblems.Field("password", "PasswordIncorrect"),
                AuditActor.User(user.Id), AuditActions.ConfirmationFailed);
        }

        var usesRecoveryCode = UsesRecoveryCode(request);
        var accepted = usesRecoveryCode
            ? (await users.RedeemTwoFactorRecoveryCodeAsync(user, request.RecoveryCode!)).Succeeded
            : await users.VerifyTwoFactorTokenAsync(user, users.Options.Tokens.AuthenticatorTokenProvider, request.Code ?? "");
        if (!accepted)
        {
            return await AuthEndpoints.FailAsync(users, audit, user, usesRecoveryCode ? "recovery-code" : "authenticator-code", options,
                () => ApiProblems.Field(usesRecoveryCode ? "recoveryCode" : "code", "CodeIncorrect"), AuditActor.User(user.Id), AuditActions.ConfirmationFailed);
        }

        await users.ResetAccessFailedCountAsync(user);
        return null;
    }

    /// <summary>A recovery code is checked only when no 6-digit code was given.</summary>
    private static bool UsesRecoveryCode(ConfirmRequest request) =>
        string.IsNullOrEmpty(request.Code) && !string.IsNullOrEmpty(request.RecoveryCode);

    /// <summary>The session's person; the session check has already made sure they exist and may sign in.</summary>
    private static async Task<GoldmarkUser> SignedInUserAsync(HttpContext context, GoldmarkUserManager users) =>
        await users.FindByIdAsync(context.User.UserId()!.Value.ToString("D"))
            ?? throw new InvalidOperationException("The signed-in person no longer exists.");
}

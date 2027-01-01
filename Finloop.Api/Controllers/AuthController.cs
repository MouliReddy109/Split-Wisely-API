using Asp.Versioning;
using Finloop.Application.Common;
using Finloop.Application.DTOs;
using Finloop.Application.Interfaces;
using Finloop.Application.Mapping;
using Finloop.Domain.Entities;
using Finloop.Domain.Exceptions;
using Finloop.Infrastructure.Persistence;
using Finloop.Infrastructure.Services;
using FluentValidation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace Finloop.Api.Controllers;

[ApiController]
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/[controller]")]
public class AuthController : ControllerBase
{
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly RoleManager<ApplicationRole> _roleManager;
    private readonly SignInManager<ApplicationUser> _signInManager;
    private readonly IJwtTokenService _jwtService;
    private readonly IRefreshTokenService _refreshService;
    private readonly IOtpService _otpService;
    private readonly IEmailService _emailService;
    private readonly ICurrentUserService _currentUser;
    private readonly AppDbContext _db;
    private readonly IValidator<RegisterRequest> _registerValidator;

    public AuthController(
        UserManager<ApplicationUser> userManager, RoleManager<ApplicationRole> roleManager, SignInManager<ApplicationUser> signInManager,
        IJwtTokenService jwtService, IRefreshTokenService refreshService, IOtpService otpService,
        IEmailService emailService, ICurrentUserService currentUser, AppDbContext db,
        IValidator<RegisterRequest> registerValidator)
    {
        _userManager = userManager; _roleManager = roleManager; _signInManager = signInManager; _jwtService = jwtService;
        _refreshService = refreshService; _otpService = otpService; _emailService = emailService;
        _currentUser = currentUser; _db = db; _registerValidator = registerValidator;
    }

    [HttpPost("register")]
    [EnableRateLimiting("auth-strict")]
    public async Task<ActionResult<ApiResponse<AuthTokensDto>>> Register(RegisterRequest req)
    {
        var validation = await _registerValidator.ValidateAsync(req);
        if (!validation.IsValid)
            return BadRequest(ApiResponse<AuthTokensDto>.Fail("Validation failed", validation.ToDictionary()));

        var email = req.Email.Trim().ToLowerInvariant();
        var normalizedPhone = UsersController.NormalizePhoneE164(req.Phone);
        var last10 = UsersController.ExtractLast10Digits(normalizedPhone);

        var existingByEmail = await _userManager.FindByEmailAsync(email);
        if (existingByEmail != null && existingByEmail.IsRegistered)
        {
            // If an already-registered user opens an SMS/WhatsApp invite link, merge the invited placeholder into their existing account
            if (!string.IsNullOrWhiteSpace(req.InviteToken))
            {
                var tokenTrimmed = req.InviteToken.Trim();
                var invitedPlaceholder = await _db.Users.FirstOrDefaultAsync(u =>
                    !u.IsRegistered &&
                    u.InviteToken == tokenTrimmed &&
                    (u.InviteTokenExpiresAt == null || u.InviteTokenExpiresAt > DateTime.UtcNow));

                if (invitedPlaceholder != null && invitedPlaceholder.Id != existingByEmail.Id)
                {
                    if (string.IsNullOrWhiteSpace(existingByEmail.PhoneNumber) && !string.IsNullOrWhiteSpace(invitedPlaceholder.PhoneNumber))
                        existingByEmail.PhoneNumber = invitedPlaceholder.PhoneNumber;

                    var placeholderMemberships = await _db.GroupMembers.Where(gm => gm.UserId == invitedPlaceholder.Id).ToListAsync();
                    foreach (var gm in placeholderMemberships)
                    {
                        var alreadyMember = await _db.GroupMembers.AnyAsync(x => x.GroupId == gm.GroupId && x.UserId == existingByEmail.Id);
                        if (!alreadyMember)
                            _db.GroupMembers.Add(new GroupMember { GroupId = gm.GroupId, UserId = existingByEmail.Id, Role = gm.Role, JoinedAt = gm.JoinedAt });
                        _db.GroupMembers.Remove(gm);
                    }

                    var placeholderSplits = await _db.ExpenseSplits.Where(es => es.UserId == invitedPlaceholder.Id).ToListAsync();
                    foreach (var split in placeholderSplits)
                        split.UserId = existingByEmail.Id;

                    invitedPlaceholder.IsDeleted = true;
                    invitedPlaceholder.InviteToken = null;
                    invitedPlaceholder.InviteTokenExpiresAt = null;
                    await _db.SaveChangesAsync();
                    await _userManager.UpdateAsync(existingByEmail);

                    return Ok(ApiResponse<AuthTokensDto>.Ok(await BuildAuthResponseAsync(existingByEmail, "Invite Claim Merge"), "Invite linked to your existing account."));
                }
            }

            throw new ConflictException("An account with this email already exists.");
        }

        if (last10.Length == 10 && await _db.Users.AnyAsync(u => u.IsRegistered && u.PhoneNumber != null && u.PhoneNumber.EndsWith(last10)))
            throw new ConflictException("An account with this phone number already exists.");

        // Claim an existing invited placeholder account by InviteToken, email, or phone number
        ApplicationUser? placeholder = null;
        if (!string.IsNullOrWhiteSpace(req.InviteToken))
        {
            var tokenTrimmed = req.InviteToken.Trim();
            placeholder = await _db.Users.FirstOrDefaultAsync(u =>
                !u.IsRegistered &&
                u.InviteToken == tokenTrimmed &&
                (u.InviteTokenExpiresAt == null || u.InviteTokenExpiresAt > DateTime.UtcNow));
        }

        placeholder ??= existingByEmail is { IsRegistered: false } ? existingByEmail : null;

        if (placeholder == null && last10.Length == 10)
        {
            placeholder = await _db.Users.FirstOrDefaultAsync(u =>
                !u.IsRegistered && u.PhoneNumber != null && u.PhoneNumber.EndsWith(last10));
        }

        Guid? validReferredByUserId = null;
        if (!string.IsNullOrWhiteSpace(req.ReferralCode))
        {
            var normalizedCode = req.ReferralCode.Trim().ToUpperInvariant();
            var referrerId = await _db.Users
                .AsNoTracking()
                .Where(u => u.ReferralCode == normalizedCode && u.IsRegistered && !u.IsDeleted)
                .Select(u => (Guid?)u.Id)
                .FirstOrDefaultAsync();
            if (referrerId.HasValue && referrerId.Value != Guid.Empty)
                validReferredByUserId = referrerId.Value;
        }
        else if (req.ReferredByUserId.HasValue && req.ReferredByUserId.Value != Guid.Empty)
        {
            var referrerExists = await _db.Users
                .AsNoTracking()
                .AnyAsync(u => u.Id == req.ReferredByUserId.Value && u.IsRegistered && !u.IsDeleted);
            if (referrerExists)
                validReferredByUserId = req.ReferredByUserId.Value;
        }

        ApplicationUser user;
        if (placeholder != null)
        {
            user = placeholder;
            user.UserName = email;
            user.NormalizedUserName = email.ToUpperInvariant();
            user.Email = email;
            user.NormalizedEmail = email.ToUpperInvariant();
            user.FullName = req.FullName.Trim();
            user.DefaultCurrency = req.DefaultCurrency.ToUpperInvariant();
            if (!string.IsNullOrWhiteSpace(normalizedPhone)) user.PhoneNumber = normalizedPhone;
            user.IsActive = true;
            user.IsRegistered = true;
            user.InviteToken = null;
            user.InviteTokenExpiresAt = null;
            user.UpdatedAt = DateTime.UtcNow;

            var passResult = await _userManager.AddPasswordAsync(user, req.Password);
            if (!passResult.Succeeded)
                return BadRequest(ApiResponse<AuthTokensDto>.Fail(string.Join("; ", passResult.Errors.Select(e => e.Description))));

            if (validReferredByUserId.HasValue && validReferredByUserId.Value != user.Id && !user.ReferredByUserId.HasValue)
                user.ReferredByUserId = validReferredByUserId.Value;

            await _userManager.UpdateAsync(user);
            await EnsureUserRoleAssignedAsync(user);
        }
        else
        {
            user = new ApplicationUser
            {
                UserName = email, Email = email, PhoneNumber = normalizedPhone,
                FullName = req.FullName.Trim(), DefaultCurrency = req.DefaultCurrency.ToUpperInvariant(),
                IsActive = true, IsRegistered = true,
                ReferredByUserId = validReferredByUserId
            };

            var result = await _userManager.CreateAsync(user, req.Password);
            if (!result.Succeeded)
                return BadRequest(ApiResponse<AuthTokensDto>.Fail(string.Join("; ", result.Errors.Select(e => e.Description))));

            await EnsureUserRoleAssignedAsync(user);
        }

        var otp = await _otpService.GenerateAsync(user.Id, "EmailVerification", TimeSpan.FromHours(2));
        var verificationLink = BuildEncryptedVerifyLink(email, otp);
        try
        {
            await _emailService.SendEmailVerificationAsync(email, user.FullName, otp, verificationLink);
        }
        catch
        {
            // Non-fatal if SMTP is unconfigured
        }

        return Ok(ApiResponse<AuthTokensDto>.Ok(await BuildAuthResponseAsync(user, "Initial Registration"), "Registration successful. Please verify your email."));
    }

    [HttpPost("login")]
    [EnableRateLimiting("auth-strict")]
    public async Task<ActionResult<ApiResponse<object>>> Login(LoginRequest req)
    {
        var email = req.Email.Trim().ToLowerInvariant();
        var user = await _userManager.FindByEmailAsync(email);

        if (user == null || !user.IsActive || user.IsDeleted || !user.IsRegistered)
        {
            await LogAttemptAsync(email, user?.Id, false, "User not found or inactive");
            throw new UnauthorizedAppException("Invalid email or password.");
        }

        if (!await _userManager.HasPasswordAsync(user))
        {
            await LogAttemptAsync(email, user.Id, false, "Google SSO account attempted password login");
            throw new BusinessRuleException("This account uses Google Sign-In. Please tap Continue with Google.");
        }

        var check = await _signInManager.CheckPasswordSignInAsync(user, req.Password, lockoutOnFailure: true);
        if (check.IsLockedOut)
        {
            await LogAttemptAsync(email, user.Id, false, "Account locked out");
            throw new BusinessRuleException("Account temporarily locked due to multiple failed login attempts.", "ACCOUNT_LOCKED");
        }
        if (!check.Succeeded)
        {
            await LogAttemptAsync(email, user.Id, false, "Wrong password");
            throw new UnauthorizedAppException("Invalid email or password.");
        }

        if (user.MustChangePassword)
        {
            await LogAttemptAsync(email, user.Id, true, "Password change required on first login");
            return Ok(ApiResponse<object>.Ok(
                new { requiresPasswordChange = true, email = user.Email },
                "Please set a new password to complete your first sign-in."));
        }

        await LogAttemptAsync(email, user.Id, true, null);
        return Ok(ApiResponse<object>.Ok(await BuildAuthResponseAsync(user, req.DeviceInfo ?? _currentUser.UserAgent), "Login successful"));
    }

    public record CompleteFirstLoginRequest(string Email, string CurrentPassword, string NewPassword, string? DeviceInfo = null);

    [HttpPost("complete-first-login")]
    [EnableRateLimiting("auth-strict")]
    public async Task<ActionResult<ApiResponse<AuthTokensDto>>> CompleteFirstLogin(CompleteFirstLoginRequest req)
    {
        var email = (req.Email ?? string.Empty).Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(req.CurrentPassword) || string.IsNullOrWhiteSpace(req.NewPassword))
            throw new BusinessRuleException("Email, temporary password, and new password are required.");
        if (req.CurrentPassword == req.NewPassword)
            throw new BusinessRuleException("Your new password must be different from the temporary password.");

        var user = await _userManager.FindByEmailAsync(email);
        if (user == null || !user.IsActive || user.IsDeleted || !user.IsRegistered)
            throw new UnauthorizedAppException("Invalid email or password.");

        var check = await _signInManager.CheckPasswordSignInAsync(user, req.CurrentPassword, lockoutOnFailure: true);
        if (check.IsLockedOut)
            throw new BusinessRuleException("Account temporarily locked due to multiple failed login attempts.", "ACCOUNT_LOCKED");
        if (!check.Succeeded)
            throw new UnauthorizedAppException("Invalid temporary password.");

        var changeRes = await _userManager.ChangePasswordAsync(user, req.CurrentPassword, req.NewPassword);
        if (!changeRes.Succeeded)
        {
            var err = string.Join(" ", changeRes.Errors.Select(e => e.Description));
            throw new BusinessRuleException(string.IsNullOrWhiteSpace(err) ? "Could not update password." : err);
        }

        user.MustChangePassword = false;
        await _userManager.UpdateAsync(user);
        await LogAttemptAsync(email, user.Id, true, "Completed first-login password change");

        return Ok(ApiResponse<AuthTokensDto>.Ok(
            await BuildAuthResponseAsync(user, req.DeviceInfo ?? _currentUser.UserAgent),
            "Password updated. Welcome!"));
    }

    [HttpPost("refresh")]
    [EnableRateLimiting("auth-strict")]
    public async Task<ActionResult<ApiResponse<AuthTokensDto>>> Refresh(RefreshTokenRequest req)
    {
        var (user, newRawRefresh, newEntity) = await _refreshService.RotateAsync(
            req.RefreshToken, req.DeviceInfo ?? _currentUser.UserAgent, _currentUser.IpAddress);
        var (accessToken, accessExp) = await _jwtService.GenerateAccessTokenAsync(user);
        return Ok(ApiResponse<AuthTokensDto>.Ok(
            new AuthTokensDto(accessToken, accessExp, newRawRefresh, newEntity.ExpiresAt, await BuildUserProfileAsync(user)), "Token rotated"));
    }

    [Authorize]
    [HttpPost("logout")]
    public async Task<ActionResult<ApiResponse<object>>> Logout(LogoutRequest req)
    {
        await _refreshService.RevokeTokenAsync(req.RefreshToken, "User logout");
        return Ok(ApiResponse<object>.Ok(new { }, "Logged out"));
    }

    [Authorize]
    [HttpPost("logout-all")]
    public async Task<ActionResult<ApiResponse<object>>> LogoutAll()
    {
        var uid = _currentUser.UserId!.Value;
        var user = await _userManager.FindByIdAsync(uid.ToString()) ?? throw new NotFoundException("User not found");
        user.TokenVersion += 1;
        await _userManager.UpdateAsync(user);
        await _refreshService.RevokeAllForUserAsync(uid, "Logout from all devices");
        return Ok(ApiResponse<object>.Ok(new { }, "Signed out from all devices"));
    }

    [HttpPost("verify-email")]
    [EnableRateLimiting("otp-strict")]
    public async Task<ActionResult<ApiResponse<object>>> VerifyEmail(VerifyEmailRequest req)
    {
        var user = await _userManager.FindByEmailAsync(req.Email.Trim().ToLowerInvariant()) ?? throw new BusinessRuleException("Invalid verification request.");
        var (valid, _) = await _otpService.VerifyAndConsumeAsync(user.Id, "EmailVerification", req.Code);
        if (!valid) throw new BusinessRuleException("Invalid or expired verification code.");
        user.EmailConfirmed = true;
        await _userManager.UpdateAsync(user);
        return Ok(ApiResponse<object>.Ok(new { }, "Email verified successfully."));
    }

    [HttpPost("resend-verification")]
    [EnableRateLimiting("otp-strict")]
    public async Task<ActionResult<ApiResponse<object>>> ResendVerification(ResendVerificationRequest req)
    {
        var email = req.Email.Trim().ToLowerInvariant();
        var user = await _userManager.FindByEmailAsync(email);
        if (user != null && !user.EmailConfirmed && user.IsActive)
        {
            var otp = await _otpService.GenerateAsync(user.Id, "EmailVerification", TimeSpan.FromHours(2));
            var verificationLink = BuildEncryptedVerifyLink(email, otp);
            try
            {
                await _emailService.SendEmailVerificationAsync(email, user.FullName, otp, verificationLink);
            }
            catch (Exception)
            {
                return StatusCode(500, ApiResponse<object>.Fail("Failed to send verification email. Please try again later."));
            }
        }
        return Ok(ApiResponse<object>.Ok(new { }, "If an unverified account exists for that email, a verification link has been sent."));
    }

    [HttpPost("forgot-password")]
    [EnableRateLimiting("otp-strict")]
    public async Task<ActionResult<ApiResponse<object>>> ForgotPassword(ForgotPasswordRequest req)
    {
        var email = req.Email.Trim().ToLowerInvariant();
        var user = await _userManager.FindByEmailAsync(email);
        if (user != null && user.IsActive)
        {
            if (!await _userManager.HasPasswordAsync(user))
                return BadRequest(ApiResponse<object>.Fail("This account uses Google Sign-In. Please tap Continue with Google."));

            var otp = await _otpService.GenerateAsync(user.Id, "PasswordReset", TimeSpan.FromMinutes(2));
            try
            {
                await _emailService.SendForgotPasswordAsync(email, user.FullName, otp, string.Empty);
            }
            catch (Exception)
            {
                return StatusCode(500, ApiResponse<object>.Fail("Failed to send reset code email. Please try again later."));
            }
        }
        return Ok(ApiResponse<object>.Ok(new { }, "If an account exists for that email, a password reset code has been sent."));
    }

    [HttpPost("reset-password")]
    [EnableRateLimiting("otp-strict")]
    public async Task<ActionResult<ApiResponse<object>>> ResetPassword(ResetPasswordRequest req)
    {
        var email = req.Email.Trim().ToLowerInvariant();
        var user = await _userManager.FindByEmailAsync(email) ?? throw new BusinessRuleException("Invalid reset code.");
        var (valid, _) = await _otpService.VerifyAndConsumeAsync(user.Id, "PasswordReset", req.Code);
        if (!valid) throw new BusinessRuleException("Invalid or expired reset code.");

        var resetToken = await _userManager.GeneratePasswordResetTokenAsync(user);
        var res = await _userManager.ResetPasswordAsync(user, resetToken, req.NewPassword);
        if (!res.Succeeded)
            return BadRequest(ApiResponse<object>.Fail(string.Join("; ", res.Errors.Select(e => e.Description))));

        user.TokenVersion += 1;
        await _userManager.UpdateAsync(user);
        await _refreshService.RevokeAllForUserAsync(user.Id, "Password reset");
        try { await _emailService.SendPasswordResetConfirmationAsync(email, user.FullName); } catch { }
        return Ok(ApiResponse<object>.Ok(new { }, "Password has been reset."));
    }

    [Authorize]
    [HttpPost("change-password")]
    [EnableRateLimiting("auth-strict")]
    public async Task<ActionResult<ApiResponse<object>>> ChangePassword(ChangePasswordRequest req)
    {
        var user = await _userManager.FindByIdAsync(_currentUser.UserId!.Value.ToString()) ?? throw new NotFoundException("User not found.");
        var res = await _userManager.ChangePasswordAsync(user, req.CurrentPassword, req.NewPassword);
        if (!res.Succeeded)
            return BadRequest(ApiResponse<object>.Fail(string.Join("; ", res.Errors.Select(e => e.Description))));

        user.TokenVersion += 1;
        await _userManager.UpdateAsync(user);
        await _refreshService.RevokeAllForUserAsync(user.Id, "Password changed");
        try { await _emailService.SendPasswordChangedNotificationAsync(user.Email!, user.FullName); } catch { }
        return Ok(ApiResponse<object>.Ok(new { }, "Password changed. Please sign in again."));
    }

    [HttpPost("otp/verify")]
    [EnableRateLimiting("otp-strict")]
    public async Task<ActionResult<ApiResponse<object>>> VerifyOtp(VerifyOtpRequest req)
    {
        var user = await _userManager.FindByEmailAsync(req.Email.Trim().ToLowerInvariant()) ?? throw new BusinessRuleException("Invalid OTP request.");
        var (valid, _) = await _otpService.VerifyAndConsumeAsync(user.Id, req.Purpose, req.Code);
        if (!valid) throw new BusinessRuleException("Invalid or expired OTP.");
        return Ok(ApiResponse<object>.Ok(new { verified = true }, "OTP verified."));
    }

    private string BuildEncryptedVerifyLink(string email, string otp)
    {
        var config = HttpContext.RequestServices.GetRequiredService<IConfiguration>();
        var secret = config["Jwt:Secret"] ?? Environment.GetEnvironmentVariable("JWT_SECRET") ?? "finloop-verify-fallback-key";
        var payload = System.Text.Json.JsonSerializer.Serialize(new { email, code = otp });
        var encryptedToken = CryptoHelper.EncryptToken(payload, secret);
        var baseUrl = Environment.GetEnvironmentVariable("APP_PUBLIC_URL")?.TrimEnd('/')
            ?? $"{Request.Scheme}://{Request.Host}";
        return $"{baseUrl}/verify?token={encryptedToken}";
    }

    private async Task<AuthTokensDto> BuildAuthResponseAsync(ApplicationUser user, string deviceInfo)
    {
        await EnsureDefaultEmailSettingsAsync(user.Id);
        var normalizedDevice = (deviceInfo ?? string.Empty).Trim();
        var hasAnyPriorLogin = await _db.RefreshTokens.AnyAsync(t => t.UserId == user.Id);
        var hasKnownMatchingDevice = !string.IsNullOrWhiteSpace(normalizedDevice) &&
            await _db.RefreshTokens.AnyAsync(t => t.UserId == user.Id && t.DeviceInfo == normalizedDevice);
        var isNewDeviceLogin = hasAnyPriorLogin && !hasKnownMatchingDevice;

        var (accessToken, accessExp) = await _jwtService.GenerateAccessTokenAsync(user);
        var (rawRefresh, refreshEntity) = await _refreshService.IssueAsync(user, deviceInfo, _currentUser.IpAddress);

        if (isNewDeviceLogin && !string.IsNullOrWhiteSpace(user.Email))
        {
            try
            {
                await _emailService.SendNewDeviceLoginAlertAsync(
                    user.Email,
                    user.FullName,
                    normalizedDevice,
                    _currentUser.IpAddress,
                    DateTime.UtcNow);
            }
            catch
            {
                // Never block login if the email provider fails
            }
        }

        return new AuthTokensDto(accessToken, accessExp, rawRefresh, refreshEntity.ExpiresAt, await BuildUserProfileAsync(user));
    }

    private async Task EnsureDefaultEmailSettingsAsync(Guid userId)
    {
        if (!await _db.UserEmailSettings.AnyAsync(s => s.UserId == userId))
        {
            _db.UserEmailSettings.Add(new UserEmailSettings { UserId = userId });
            await _db.SaveChangesAsync();
        }
    }

    private async Task<UserProfileDto> BuildUserProfileAsync(ApplicationUser user)
    {
        if (string.IsNullOrWhiteSpace(user.ReferralCode) && user.IsRegistered)
        {
            user.ReferralCode = await GenerateUniqueReferralCodeAsync(user.FullName);
            await _userManager.UpdateAsync(user);
        }
        var roles = await _userManager.GetRolesAsync(user);
        var perms = await _db.RolePermissions.Where(rp => roles.Contains(rp.Role.Name!)).Select(rp => rp.Permission.Code).Distinct().ToListAsync();
        return user.ToUserProfile(roles, perms);
    }

    private async Task<string> GenerateUniqueReferralCodeAsync(string? fullName)
    {
        var prefix = new string((fullName ?? string.Empty).Where(char.IsLetter).Take(5).ToArray()).ToUpperInvariant();
        if (prefix.Length < 2) prefix = "USER";
        const string chars = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
        for (var attempt = 0; attempt < 10; attempt++)
        {
            var suffix = new string(Enumerable.Range(0, 3).Select(_ => chars[System.Security.Cryptography.RandomNumberGenerator.GetInt32(chars.Length)]).ToArray());
            var candidate = $"{prefix}{suffix}";
            if (!await _db.Users.AsNoTracking().AnyAsync(u => u.ReferralCode == candidate))
                return candidate;
        }
        return $"{prefix}{Guid.NewGuid().ToString("N")[..4].ToUpperInvariant()}";
    }

    private async Task LogAttemptAsync(string email, Guid? userId, bool succeeded, string? reason)
    {
        _db.LoginAttemptLogs.Add(new LoginAttemptLog { Email = email, UserId = userId, Succeeded = succeeded, FailureReason = reason, IpAddress = _currentUser.IpAddress, UserAgent = _currentUser.UserAgent });
        await _db.SaveChangesAsync();
    }

    private async Task EnsureUserRoleAssignedAsync(ApplicationUser user)
    {
        if (!await _roleManager.RoleExistsAsync("User"))
        {
            await _roleManager.CreateAsync(new ApplicationRole { Name = "User", Description = "Standard App User" });
        }

        var userRole = await _roleManager.FindByNameAsync("User");
        if (userRole != null)
        {
            var userPermCodes = new[]
            {
                Finloop.Domain.Constants.AppPermissions.ExpensesRead,
                Finloop.Domain.Constants.AppPermissions.ExpensesWrite,
                Finloop.Domain.Constants.AppPermissions.RecurringManage,
                Finloop.Domain.Constants.AppPermissions.GroupsManage,
                Finloop.Domain.Constants.AppPermissions.AuditRead
            };

            foreach (var code in userPermCodes)
            {
                var perm = await _db.Permissions.FirstOrDefaultAsync(p => p.Code == code);
                if (perm == null)
                {
                    perm = new Finloop.Domain.Entities.Permission { Code = code, Module = code.Split('.')[0], Description = code };
                    _db.Permissions.Add(perm);
                    await _db.SaveChangesAsync();
                }
                if (!await _db.RolePermissions.AnyAsync(rp => rp.RoleId == userRole.Id && rp.PermissionId == perm.Id))
                {
                    _db.RolePermissions.Add(new Finloop.Domain.Entities.RolePermission { RoleId = userRole.Id, PermissionId = perm.Id });
                }
            }
            await _db.SaveChangesAsync();
        }

        if (!await _userManager.IsInRoleAsync(user, "User"))
        {
            await _userManager.AddToRoleAsync(user, "User");
        }

        var superAdminEmail = (Environment.GetEnvironmentVariable("SUPER_ADMIN_EMAIL") ?? "mouli.ec109@gmail.com").Trim();
        if (!string.IsNullOrWhiteSpace(superAdminEmail) &&
            string.Equals(user.Email, superAdminEmail, StringComparison.OrdinalIgnoreCase))
        {
            if (!await _roleManager.RoleExistsAsync("SuperAdmin"))
                await _roleManager.CreateAsync(new ApplicationRole { Name = "SuperAdmin", Description = "Super Administrator" });
            if (!await _roleManager.RoleExistsAsync("Admin"))
                await _roleManager.CreateAsync(new ApplicationRole { Name = "Admin", Description = "System Administrator" });
            if (!await _userManager.IsInRoleAsync(user, "SuperAdmin"))
                await _userManager.AddToRoleAsync(user, "SuperAdmin");
            if (!await _userManager.IsInRoleAsync(user, "Admin"))
                await _userManager.AddToRoleAsync(user, "Admin");
        }
    }

    public record GoogleExchangeRequest(string SsoToken);
    public record GoogleIdTokenRequest(string IdToken, string? DeviceInfo);

    [HttpGet("google/config")]
    [AllowAnonymous]
    public IActionResult GoogleConfig()
    {
        var clientId = Environment.GetEnvironmentVariable("GOOGLE_CLIENT_ID") ?? "";
        return Ok(ApiResponse<object>.Ok(new { webClientId = clientId.Trim() }));
    }

    [HttpGet("google/start")]
    [AllowAnonymous]
    public IActionResult GoogleStart([FromQuery] string? redirectUri, [FromQuery] string? deviceInfo)
    {
        var clientId = Environment.GetEnvironmentVariable("GOOGLE_CLIENT_ID");
        if (string.IsNullOrWhiteSpace(clientId))
            return StatusCode(500, ApiResponse<object>.Fail("Google SSO is not configured on the server."));

        var targetRedirect = string.IsNullOrWhiteSpace(redirectUri) ? "spliwisely://google-auth" : redirectUri.Trim();
        var config = HttpContext.RequestServices.GetRequiredService<IConfiguration>();
        var secret = config["Jwt:Secret"] ?? Environment.GetEnvironmentVariable("JWT_SECRET") ?? "finloop-sso-fallback-key";

        var statePayload = System.Text.Json.JsonSerializer.Serialize(new
        {
            redirectUri = targetRedirect,
            deviceInfo = string.IsNullOrWhiteSpace(deviceInfo) ? "SplitWiselyMobile" : deviceInfo.Trim(),
            exp = DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeSeconds()
        });
        var state = CryptoHelper.EncryptToken(statePayload, secret);

        var scheme = Request.Host.Host.Contains("localhost", StringComparison.OrdinalIgnoreCase) ? Request.Scheme : "https";
        var baseUrl = Environment.GetEnvironmentVariable("APP_PUBLIC_URL")?.TrimEnd('/')
            ?? $"{scheme}://{Request.Host}";
        var callbackUrl = $"{baseUrl}/api/v1/auth/google/callback";

        var googleUrl =
            "https://accounts.google.com/o/oauth2/v2/auth" +
            $"?client_id={Uri.EscapeDataString(clientId.Trim())}" +
            $"&redirect_uri={Uri.EscapeDataString(callbackUrl)}" +
            "&response_type=code" +
            "&scope=openid%20email%20profile" +
            $"&state={Uri.EscapeDataString(state)}" +
            "&prompt=select_account";

        return Redirect(googleUrl);
    }

    [HttpGet("google/callback")]
    [AllowAnonymous]
    public async Task<IActionResult> GoogleCallback([FromQuery] string? code, [FromQuery] string? state, [FromQuery] string? error)
    {
        var config = HttpContext.RequestServices.GetRequiredService<IConfiguration>();
        var secret = config["Jwt:Secret"] ?? Environment.GetEnvironmentVariable("JWT_SECRET") ?? "finloop-sso-fallback-key";

        string redirectUri = "spliwisely://google-auth";
        string deviceInfo = "SplitWiselyMobile";

        var stateJson = CryptoHelper.TryDecryptToken(state, secret);
        if (string.IsNullOrWhiteSpace(stateJson))
            return ReturnAppHandoffHtml($"{redirectUri}?error={Uri.EscapeDataString("Invalid or expired Google sign-in state.")}", "Sign-in Error", "Invalid or expired Google sign-in state.");

        try
        {
            using var stateDoc = System.Text.Json.JsonDocument.Parse(stateJson);
            if (stateDoc.RootElement.TryGetProperty("redirectUri", out var rProp) && !string.IsNullOrWhiteSpace(rProp.GetString()))
                redirectUri = rProp.GetString()!;
            if (stateDoc.RootElement.TryGetProperty("deviceInfo", out var dProp) && !string.IsNullOrWhiteSpace(dProp.GetString()))
                deviceInfo = dProp.GetString()!;
            if (stateDoc.RootElement.TryGetProperty("exp", out var eProp) && eProp.GetInt64() < DateTimeOffset.UtcNow.ToUnixTimeSeconds())
                return ReturnAppHandoffHtml($"{redirectUri}?error={Uri.EscapeDataString("Google sign-in session expired. Please try again.")}", "Session Expired", "Google sign-in session expired. Please try again.");
        }
        catch
        {
            return ReturnAppHandoffHtml($"{redirectUri}?error={Uri.EscapeDataString("Invalid Google sign-in state.")}", "Sign-in Error", "Invalid Google sign-in state.");
        }

        var sep = redirectUri.Contains('?') ? "&" : "?";
        if (!string.IsNullOrWhiteSpace(error) || string.IsNullOrWhiteSpace(code))
            return ReturnAppHandoffHtml($"{redirectUri}{sep}error={Uri.EscapeDataString(error ?? "Google sign-in was cancelled.")}", "Sign-in Cancelled", error ?? "Google sign-in was cancelled.");

        var clientId = Environment.GetEnvironmentVariable("GOOGLE_CLIENT_ID");
        var clientSecret = Environment.GetEnvironmentVariable("GOOGLE_CLIENT_SECRET");
        if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(clientSecret))
            return ReturnAppHandoffHtml($"{redirectUri}{sep}error={Uri.EscapeDataString("Google SSO is not configured on the server.")}", "Configuration Error", "Google SSO is not configured on the server.");

        var scheme = Request.Host.Host.Contains("localhost", StringComparison.OrdinalIgnoreCase) ? Request.Scheme : "https";
        var baseUrl = Environment.GetEnvironmentVariable("APP_PUBLIC_URL")?.TrimEnd('/')
            ?? $"{scheme}://{Request.Host}";
        var callbackUrl = $"{baseUrl}/api/v1/auth/google/callback";

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        var tokenRes = await http.PostAsync(
            "https://oauth2.googleapis.com/token",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["code"] = code,
                ["client_id"] = clientId.Trim(),
                ["client_secret"] = clientSecret.Trim(),
                ["redirect_uri"] = callbackUrl,
                ["grant_type"] = "authorization_code"
            })
        );
        var tokenBody = await tokenRes.Content.ReadAsStringAsync();
        if (!tokenRes.IsSuccessStatusCode)
            return ReturnAppHandoffHtml($"{redirectUri}{sep}error={Uri.EscapeDataString("Failed to authenticate with Google.")}", "Google Auth Failed", "Failed to authenticate with Google.");

        string? googleAccessToken = null;
        using (var tDoc = System.Text.Json.JsonDocument.Parse(tokenBody))
        {
            if (tDoc.RootElement.TryGetProperty("access_token", out var atProp))
                googleAccessToken = atProp.GetString();
        }
        if (string.IsNullOrWhiteSpace(googleAccessToken))
            return ReturnAppHandoffHtml($"{redirectUri}{sep}error={Uri.EscapeDataString("Google did not return an access token.")}", "Google Auth Failed", "Google did not return an access token.");

        using var userInfoReq = new HttpRequestMessage(HttpMethod.Get, "https://www.googleapis.com/oauth2/v3/userinfo");
        userInfoReq.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", googleAccessToken);
        var userInfoRes = await http.SendAsync(userInfoReq);
        var userInfoBody = await userInfoRes.Content.ReadAsStringAsync();
        if (!userInfoRes.IsSuccessStatusCode)
            return ReturnAppHandoffHtml($"{redirectUri}{sep}error={Uri.EscapeDataString("Failed to load Google profile.")}", "Google Auth Failed", "Failed to load Google profile.");

        string email = "";
        string fullName = "";
        string? picture = null;
        using (var uDoc = System.Text.Json.JsonDocument.Parse(userInfoBody))
        {
            if (uDoc.RootElement.TryGetProperty("email", out var em)) email = (em.GetString() ?? "").Trim().ToLowerInvariant();
            if (uDoc.RootElement.TryGetProperty("name", out var nm)) fullName = (nm.GetString() ?? "").Trim();
            if (uDoc.RootElement.TryGetProperty("picture", out var pic)) picture = pic.GetString();
        }
        if (string.IsNullOrWhiteSpace(email))
            return ReturnAppHandoffHtml($"{redirectUri}{sep}error={Uri.EscapeDataString("Google account does not have an email address.")}", "Google Auth Failed", "Google account does not have an email address.");

        if (string.IsNullOrWhiteSpace(fullName))
            fullName = email.Split('@')[0];

        var (tokens, authError) = await CompleteGoogleLoginAsync(email, fullName, picture, deviceInfo);
        if (authError != null || tokens == null)
            return ReturnAppHandoffHtml($"{redirectUri}{sep}error={Uri.EscapeDataString(authError ?? "Google sign-in failed.")}", "Sign-In Failed", authError ?? "Google sign-in failed.");

        var ssoPayload = System.Text.Json.JsonSerializer.Serialize(new
        {
            tokens,
            exp = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds()
        });
        var ssoToken = CryptoHelper.EncryptToken(ssoPayload, secret);
        var finalUrl = $"{redirectUri}{sep}ssoToken={Uri.EscapeDataString(ssoToken)}";
        return ReturnAppHandoffHtml(finalUrl, "Signed in with Google", "Returning to Split Wisely...");
    }

    [HttpPost("google/id-token")]
    [EnableRateLimiting("auth-strict")]
    [AllowAnonymous]
    public async Task<ActionResult<ApiResponse<AuthTokensDto>>> GoogleIdToken(GoogleIdTokenRequest req)
    {
        if (string.IsNullOrWhiteSpace(req.IdToken))
            throw new BusinessRuleException("Google ID token is required.");

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        var infoRes = await http.GetAsync($"https://oauth2.googleapis.com/tokeninfo?id_token={Uri.EscapeDataString(req.IdToken.Trim())}");
        var infoBody = await infoRes.Content.ReadAsStringAsync();
        if (!infoRes.IsSuccessStatusCode)
            throw new UnauthorizedAppException("Invalid Google ID token.");

        string email = "";
        string fullName = "";
        string? picture = null;
        string aud = "";
        using (var doc = System.Text.Json.JsonDocument.Parse(infoBody))
        {
            if (doc.RootElement.TryGetProperty("email", out var em)) email = (em.GetString() ?? "").Trim().ToLowerInvariant();
            if (doc.RootElement.TryGetProperty("name", out var nm)) fullName = (nm.GetString() ?? "").Trim();
            if (doc.RootElement.TryGetProperty("picture", out var pic)) picture = pic.GetString();
            if (doc.RootElement.TryGetProperty("aud", out var a)) aud = (a.GetString() ?? "").Trim();
        }

        var expectedClientId = Environment.GetEnvironmentVariable("GOOGLE_CLIENT_ID")?.Trim();
        if (!string.IsNullOrWhiteSpace(expectedClientId) && !string.Equals(aud, expectedClientId, StringComparison.Ordinal))
            throw new UnauthorizedAppException("Google token audience mismatch.");

        if (string.IsNullOrWhiteSpace(email))
            throw new BusinessRuleException("Google account does not have an email address.");

        if (string.IsNullOrWhiteSpace(fullName))
            fullName = email.Split('@')[0];

        var deviceInfo = string.IsNullOrWhiteSpace(req.DeviceInfo) ? _currentUser.UserAgent : req.DeviceInfo.Trim();
        var (tokens, authError) = await CompleteGoogleLoginAsync(email, fullName, picture, deviceInfo);
        if (authError != null || tokens == null)
            throw new BusinessRuleException(authError ?? "Google sign-in failed.");

        return Ok(ApiResponse<AuthTokensDto>.Ok(tokens, "Google sign-in successful"));
    }

    private async Task<(AuthTokensDto? Tokens, string? Error)> CompleteGoogleLoginAsync(
        string email, string fullName, string? picture, string deviceInfo)
    {
        var user = await _userManager.FindByEmailAsync(email);
        if (user != null)
        {
            if (user.IsDeleted || !user.IsActive)
                return (null, "This account is inactive or deleted.");

            if (user.IsRegistered && await _userManager.HasPasswordAsync(user))
                return (null, "This email is registered with a password. Please sign in manually using your email and password.");

            if (!user.IsRegistered)
            {
                user.IsRegistered = true;
                user.InviteToken = null;
                user.InviteTokenExpiresAt = null;
                var currentName = user.FullName?.Trim() ?? string.Empty;
                var isPlaceholderName =
                    string.IsNullOrWhiteSpace(currentName) ||
                    currentName == "Member" ||
                    currentName.Contains('@') ||
                    (!string.IsNullOrWhiteSpace(user.PhoneNumber) && currentName == user.PhoneNumber.Trim());
                if (isPlaceholderName && !string.IsNullOrWhiteSpace(fullName))
                    user.FullName = fullName;
            }
            user.EmailConfirmed = true;
            if (string.IsNullOrWhiteSpace(user.AvatarUrl) && !string.IsNullOrWhiteSpace(picture))
                user.AvatarUrl = picture;
            user.UpdatedAt = DateTime.UtcNow;
            await _userManager.UpdateAsync(user);
            await EnsureUserRoleAssignedAsync(user);
        }
        else
        {
            user = new ApplicationUser
            {
                UserName = email,
                Email = email,
                FullName = fullName,
                AvatarUrl = picture,
                DefaultCurrency = "INR",
                EmailConfirmed = true,
                IsActive = true,
                IsRegistered = true
            };
            var createRes = await _userManager.CreateAsync(user);
            if (!createRes.Succeeded)
                return (null, "Could not create user account.");

            await EnsureUserRoleAssignedAsync(user);
        }

        return (await BuildAuthResponseAsync(user, deviceInfo), null);
    }

    private IActionResult ReturnAppHandoffHtml(string finalUrl, string _heading, string _subtitle) =>
        Redirect(finalUrl);

    [HttpPost("google/exchange")]
    [EnableRateLimiting("auth-strict")]
    [AllowAnonymous]
    public IActionResult GoogleExchange(GoogleExchangeRequest req)
    {
        var config = HttpContext.RequestServices.GetRequiredService<IConfiguration>();
        var secret = config["Jwt:Secret"] ?? Environment.GetEnvironmentVariable("JWT_SECRET") ?? "finloop-sso-fallback-key";

        var json = CryptoHelper.TryDecryptToken(req.SsoToken, secret);
        if (string.IsNullOrWhiteSpace(json))
            throw new BusinessRuleException("Invalid or expired Google sign-in token.");

        using var doc = System.Text.Json.JsonDocument.Parse(json);
        if (doc.RootElement.TryGetProperty("exp", out var expProp) && expProp.GetInt64() < DateTimeOffset.UtcNow.ToUnixTimeSeconds())
            throw new BusinessRuleException("Google sign-in token expired.");

        var tokens = System.Text.Json.JsonSerializer.Deserialize<AuthTokensDto>(
            doc.RootElement.GetProperty("tokens").GetRawText(),
            new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true }
        );
        if (tokens == null)
            throw new BusinessRuleException("Invalid Google sign-in payload.");

        return Ok(ApiResponse<AuthTokensDto>.Ok(tokens, "Google sign-in successful"));
    }
}

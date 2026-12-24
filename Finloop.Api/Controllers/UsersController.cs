using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Asp.Versioning;
using Finloop.Api.Authorization;
using Finloop.Api.Services;
using Finloop.Application.Common;
using Finloop.Application.DTOs;
using Finloop.Application.Interfaces;
using Finloop.Application.Mapping;
using Finloop.Domain.Constants;
using Finloop.Domain.Entities;
using Finloop.Domain.Exceptions;
using Finloop.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Finloop.Api.Controllers;

[Authorize]
[ApiController]
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/[controller]")]
public class UsersController : ControllerBase
{
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly ICurrentUserService _currentUser;
    private readonly IRefreshTokenService _refreshService;
    private readonly IOtpService _otpService;
    private readonly IEmailService _emailService;
    private readonly IExpoPushService _expoPush;
    private readonly AppDbContext _db;
    private readonly IEmailNotificationDispatcher _emailDispatcher;

    public UsersController(
        UserManager<ApplicationUser> userManager, ICurrentUserService currentUser,
        IRefreshTokenService refreshService, IOtpService otpService, IEmailService emailService,
        IExpoPushService expoPush, AppDbContext db, IEmailNotificationDispatcher emailDispatcher)
    {
        _userManager = userManager; _currentUser = currentUser; _refreshService = refreshService;
        _otpService = otpService; _emailService = emailService; _expoPush = expoPush; _db = db; _emailDispatcher = emailDispatcher;
    }

    [HttpGet("me")]
    public async Task<ActionResult<ApiResponse<UserProfileDto>>> GetMe()
    {
        var user = await _userManager.FindByIdAsync(_currentUser.UserId!.Value.ToString()) ?? throw new NotFoundException("User not found.");
        return Ok(ApiResponse<UserProfileDto>.Ok(await MapProfileAsync(user)));
    }

    [HttpPut("me")]
    public async Task<ActionResult<ApiResponse<UserProfileDto>>> UpdateMe(UpdateProfileRequest req)
    {
        var user = await _userManager.FindByIdAsync(_currentUser.UserId!.Value.ToString()) ?? throw new NotFoundException("User not found.");
        user.FullName = req.FullName.Trim();
        user.DefaultCurrency = req.DefaultCurrency.ToUpperInvariant();
        user.AvatarUrl = req.AvatarUrl;
        if (req.PhoneNumber != null)
        {
            user.PhoneNumber = string.IsNullOrWhiteSpace(req.PhoneNumber) ? null : req.PhoneNumber.Trim();
        }
        user.UpdatedAt = DateTime.UtcNow;
        user.UpdatedBy = user.Id;
        await _userManager.UpdateAsync(user);
        return Ok(ApiResponse<UserProfileDto>.Ok(await MapProfileAsync(user), "Profile updated"));
    }

    [HttpGet("me/email-settings")]
    public async Task<ActionResult<ApiResponse<EmailSettingsDto>>> GetEmailSettings()
    {
        var uid = _currentUser.UserId!.Value;
        var s = await _db.UserEmailSettings.AsNoTracking().FirstOrDefaultAsync(x => x.UserId == uid);
        var dto = s == null
            ? new EmailSettingsDto(false, false, false, true, true, true, true)
            : new EmailSettingsDto(
                s.AddedToGroup,
                s.ExpenseAdded,
                s.ExpenseEditedOrDeleted,
                s.ExpenseDue,
                s.SomeonePaysMe,
                s.MonthlySummary,
                s.MajorProductUpdates
            );
        return Ok(ApiResponse<EmailSettingsDto>.Ok(dto));
    }

    [HttpPut("me/email-settings")]
    public async Task<ActionResult<ApiResponse<EmailSettingsDto>>> UpdateEmailSettings(EmailSettingsDto req)
    {
        var uid = _currentUser.UserId!.Value;
        var s = await _db.UserEmailSettings.FirstOrDefaultAsync(x => x.UserId == uid);
        if (s == null)
        {
            s = new UserEmailSettings { UserId = uid };
            _db.UserEmailSettings.Add(s);
        }

        s.AddedToGroup = req.AddedToGroup;
        s.ExpenseAdded = req.ExpenseAdded;
        s.ExpenseEditedOrDeleted = req.ExpenseEditedOrDeleted;
        s.ExpenseDue = req.ExpenseDue;
        s.SomeonePaysMe = req.SomeonePaysMe;
        s.MonthlySummary = req.MonthlySummary;
        s.MajorProductUpdates = req.MajorProductUpdates;
        s.UpdatedAt = DateTime.UtcNow;

        await _db.SaveChangesAsync();
        return Ok(ApiResponse<EmailSettingsDto>.Ok(req, "Email settings updated"));
    }

    [HttpPost("me/change-email/request")]
    public async Task<ActionResult<ApiResponse<object>>> RequestEmailChange(RequestEmailChangeDto req)
    {
        var user = await _userManager.FindByIdAsync(_currentUser.UserId!.Value.ToString()) ?? throw new NotFoundException("User not found.");
        if (!await _userManager.CheckPasswordAsync(user, req.CurrentPassword)) throw new UnauthorizedAppException("Current password is incorrect.");
        var newEmail = req.NewEmail.Trim().ToLowerInvariant();
        if (await _userManager.FindByEmailAsync(newEmail) != null) throw new ConflictException("Email address is already in use.");

        var otp = await _otpService.GenerateAsync(user.Id, "EmailChange", TimeSpan.FromMinutes(15), newEmail);
        await _emailService.SendEmailVerificationAsync(newEmail, user.FullName, otp, $"https://finloop.app/confirm-email?code={otp}");
        return Ok(ApiResponse<object>.Ok(new { }, "Verification code sent to your new email address."));
    }

    [HttpPost("me/change-email/confirm")]
    public async Task<ActionResult<ApiResponse<UserProfileDto>>> ConfirmEmailChange(ConfirmEmailChangeDto req)
    {
        var user = await _userManager.FindByIdAsync(_currentUser.UserId!.Value.ToString()) ?? throw new NotFoundException("User not found.");
        var (valid, newEmail) = await _otpService.VerifyAndConsumeAsync(user.Id, "EmailChange", req.Code);
        if (!valid || string.IsNullOrWhiteSpace(newEmail)) throw new BusinessRuleException("Invalid or expired email change code.");

        user.Email = newEmail; user.NormalizedEmail = newEmail.ToUpperInvariant();
        user.UserName = newEmail; user.NormalizedUserName = newEmail.ToUpperInvariant();
        user.EmailConfirmed = true; user.TokenVersion += 1;
        await _userManager.UpdateAsync(user);
        await _refreshService.RevokeAllForUserAsync(user.Id, "Email changed");
        return Ok(ApiResponse<UserProfileDto>.Ok(await MapProfileAsync(user), "Email address updated."));
    }

    [HttpGet("me/sessions")]
    public async Task<ActionResult<ApiResponse<List<SessionDto>>>> GetSessions()
    {
        var uid = _currentUser.UserId!.Value;
        var rt = Request.Headers["X-Refresh-Token"].FirstOrDefault();
        var currentHash = string.IsNullOrWhiteSpace(rt) ? null : Finloop.Infrastructure.Services.CryptoHelper.Sha256(rt.Trim());
        var now = DateTime.UtcNow;
        var sessions = await _db.RefreshTokens
            .Where(r => r.UserId == uid && r.RevokedAt == null && r.ExpiresAt > now)
            .OrderByDescending(r => r.CreatedAt)
            .Take(20)
            .Select(r => new SessionDto(
                r.Id,
                r.DeviceInfo,
                r.IpAddress,
                r.CreatedAt,
                r.ExpiresAt,
                true,
                currentHash != null && r.TokenHash == currentHash))
            .ToListAsync();
        return Ok(ApiResponse<List<SessionDto>>.Ok(sessions));
    }

    [HttpDelete("me/sessions/{sessionId:guid}")]
    public async Task<ActionResult<ApiResponse<object>>> RevokeSession(Guid sessionId)
    {
        var uid = _currentUser.UserId!.Value;
        var session = await _db.RefreshTokens.FirstOrDefaultAsync(r => r.Id == sessionId && r.UserId == uid) ?? throw new NotFoundException("Session not found.");
        session.RevokedAt = DateTime.UtcNow; session.RevokedReason = "Revoked by user";
        await _db.SaveChangesAsync();
        return Ok(ApiResponse<object>.Ok(new { }, "Session revoked."));
    }

    [HttpGet]
    [HasPermission(AppPermissions.UsersRead)]
    public async Task<ActionResult<ApiResponse<PagedResult<UserProfileDto>>>> GetAll([FromQuery] PagedQuery query, [FromQuery] bool? isActive)
    {
        var q = _db.Users.AsNoTracking().AsQueryable();
        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            var term = query.Search.Trim().ToLower();
            q = q.Where(u => u.FullName.ToLower().Contains(term) || u.Email!.ToLower().Contains(term));
        }
        if (isActive.HasValue) q = q.Where(u => u.IsActive == isActive.Value);
        q = query.SortBy?.ToLowerInvariant() switch
        {
            "name" => query.SortDesc ? q.OrderByDescending(u => u.FullName) : q.OrderBy(u => u.FullName),
            "email" => query.SortDesc ? q.OrderByDescending(u => u.Email) : q.OrderBy(u => u.Email),
            _ => query.SortDesc ? q.OrderByDescending(u => u.CreatedAt) : q.OrderBy(u => u.CreatedAt)
        };
        var total = await q.CountAsync();
        var users = await q.Skip((query.Page - 1) * query.PageSize).Take(query.PageSize).ToListAsync();
        var dtos = new List<UserProfileDto>();
        foreach (var u in users) dtos.Add(await MapProfileAsync(u));
        return Ok(ApiResponse<PagedResult<UserProfileDto>>.Ok(new PagedResult<UserProfileDto> { Items = dtos, Page = query.Page, PageSize = query.PageSize, TotalCount = total }));
    }

    [HttpGet("{id:guid}")]
    [HasPermission(AppPermissions.UsersRead)]
    public async Task<ActionResult<ApiResponse<UserProfileDto>>> GetById(Guid id)
    {
        var user = await _userManager.FindByIdAsync(id.ToString()) ?? throw new NotFoundException("User not found.");
        return Ok(ApiResponse<UserProfileDto>.Ok(await MapProfileAsync(user)));
    }

    [HttpPatch("{id:guid}/status")]
    [HasPermission(AppPermissions.UsersManage)]
    public async Task<ActionResult<ApiResponse<object>>> SetActiveStatus(Guid id, [FromQuery] bool active)
    {
        var user = await _userManager.FindByIdAsync(id.ToString()) ?? throw new NotFoundException("User not found.");
        user.IsActive = active; user.TokenVersion += 1;
        await _userManager.UpdateAsync(user);
        if (!active) await _refreshService.RevokeAllForUserAsync(id, "Account deactivated");
        return Ok(ApiResponse<object>.Ok(new { user.Id, user.IsActive }, active ? "User activated" : "User deactivated"));
    }

    [HttpDelete("{id:guid}")]
    [HasPermission(AppPermissions.UsersManage)]
    public async Task<ActionResult<ApiResponse<object>>> SoftDelete(Guid id)
    {
        var user = await _userManager.FindByIdAsync(id.ToString()) ?? throw new NotFoundException("User not found.");
        user.IsDeleted = true; user.IsActive = false; user.DeletedAt = DateTime.UtcNow; user.DeletedBy = _currentUser.UserId; user.TokenVersion += 1;
        await _userManager.UpdateAsync(user);
        await _refreshService.RevokeAllForUserAsync(id, "User soft-deleted");
        return Ok(ApiResponse<object>.Ok(new { }, "User deleted"));
    }

    [HttpPost("match-contacts")]
    public async Task<ActionResult<ApiResponse<List<MatchedContactDto>>>> MatchContacts([FromBody] MatchContactsRequest req, CancellationToken ct)
    {
        var normalizedLast10 = (req.Phones ?? new List<string>())
            .Select(ExtractLast10Digits)
            .Where(d => d.Length == 10)
            .Distinct()
            .ToHashSet();

        var normalizedEmails = (req.Emails ?? new List<string>())
            .Select(e => e.Trim().ToLowerInvariant())
            .Where(e => !string.IsNullOrWhiteSpace(e))
            .Distinct()
            .ToHashSet();

        if (normalizedLast10.Count == 0 && normalizedEmails.Count == 0)
            return Ok(ApiResponse<List<MatchedContactDto>>.Ok(new List<MatchedContactDto>()));

        var candidates = await _db.Users
            .AsNoTracking()
            .Where(u => u.IsRegistered && u.IsActive && (u.PhoneNumber != null || u.Email != null))
            .ToListAsync(ct);

        var matched = candidates
            .Where(u =>
            {
                var emailMatch = !string.IsNullOrWhiteSpace(u.Email) &&
                                 normalizedEmails.Contains(u.Email.Trim().ToLowerInvariant());
                var phoneLast10 = ExtractLast10Digits(u.PhoneNumber);
                var phoneMatch = phoneLast10.Length == 10 && normalizedLast10.Contains(phoneLast10);
                return emailMatch || phoneMatch;
            })
            .Select(u => new MatchedContactDto(u.Id, u.FullName, u.PhoneNumber, u.Email, u.AvatarUrl))
            .ToList();

        return Ok(ApiResponse<List<MatchedContactDto>>.Ok(matched));
    }

    [HttpPost("invite")]
    public async Task<ActionResult<ApiResponse<InviteUserResponse>>> InviteUser([FromBody] InviteUserRequest req, CancellationToken ct)
    {
        var cleanName = string.IsNullOrWhiteSpace(req.FullName) ? "Friend" : req.FullName.Trim();
        var normalizedPhone = NormalizePhoneE164(req.Phone);
        var cleanEmail = string.IsNullOrWhiteSpace(req.Email) ? null : req.Email.Trim().ToLowerInvariant();

        if (normalizedPhone is null && cleanEmail is null)
            throw new BusinessRuleException("A valid phone number or email address is required to send an invite.");

        var last10 = ExtractLast10Digits(normalizedPhone);

        var existing = await _db.Users.FirstOrDefaultAsync(u =>
            (cleanEmail != null && u.Email != null && u.Email.ToLower() == cleanEmail) ||
            (last10.Length == 10 && u.PhoneNumber != null && u.PhoneNumber.EndsWith(last10)), ct);

        if (existing is not null)
        {
            if (!existing.IsRegistered && (string.IsNullOrWhiteSpace(existing.InviteToken) || existing.InviteTokenExpiresAt <= DateTime.UtcNow))
            {
                existing.InviteToken = GenerateInviteToken();
                existing.InviteTokenExpiresAt = DateTime.UtcNow.AddDays(30);
                existing.UpdatedAt = DateTime.UtcNow;
                await _userManager.UpdateAsync(existing);
            }

            var existingToken = existing.InviteToken ?? string.Empty;
            var existingUrl = $"https://split-wisely-zvlv.onrender.com/join?invite={existingToken}";
            var visibleExistingEmail = existing.Email != null && existing.Email.EndsWith("@invite.spliwisely.local", StringComparison.OrdinalIgnoreCase)
                ? null
                : existing.Email;

            return Ok(ApiResponse<InviteUserResponse>.Ok(new InviteUserResponse(
                existing.Id, existing.FullName, existing.PhoneNumber, visibleExistingEmail, existingToken, existingUrl, existing.IsRegistered)));
        }

        var token = GenerateInviteToken();
        var placeholderEmail = cleanEmail ?? $"invited_{token[..12].ToLowerInvariant()}@invite.spliwisely.local";

        var placeholder = new ApplicationUser
        {
            UserName = placeholderEmail,
            Email = placeholderEmail,
            PhoneNumber = normalizedPhone,
            FullName = cleanName,
            DefaultCurrency = "INR",
            IsActive = true,
            IsRegistered = false,
            InviteToken = token,
            InviteTokenExpiresAt = DateTime.UtcNow.AddDays(30),
            CreatedBy = _currentUser.UserId,
            CreatedAt = DateTime.UtcNow
        };

        var createResult = await _userManager.CreateAsync(placeholder);
        if (!createResult.Succeeded)
            throw new BusinessRuleException(string.Join("; ", createResult.Errors.Select(e => e.Description)));

        if (await _db.Roles.AnyAsync(r => r.NormalizedName == "USER")) await _userManager.AddToRoleAsync(placeholder, "User");

        var inviteUrl = $"https://split-wisely-zvlv.onrender.com/join?invite={token}";
        return Ok(ApiResponse<InviteUserResponse>.Ok(new InviteUserResponse(
            placeholder.Id, placeholder.FullName, placeholder.PhoneNumber, cleanEmail, token, inviteUrl, false), "Invite created"));
    }

    public record PushTokenRequest(string Token);

    [HttpPost("push-token")]
    public async Task<ActionResult<ApiResponse<object>>> RegisterPushToken([FromBody] PushTokenRequest req)
    {
        var uid = _currentUser.UserId!.Value;
        var user = await _db.Users.FirstOrDefaultAsync(u => u.Id == uid);
        if (user == null) return NotFound(ApiResponse<object>.Fail("User not found."));
        user.ExpoPushToken = string.IsNullOrWhiteSpace(req.Token) ? null : req.Token.Trim();
        await _db.SaveChangesAsync();
        return Ok(ApiResponse<object>.Ok(new { saved = !string.IsNullOrWhiteSpace(user.ExpoPushToken) }, "Push token updated"));
    }

    [HttpDelete("push-token")]
    public async Task<ActionResult<ApiResponse<object>>> ClearPushToken()
    {
        var uid = _currentUser.UserId!.Value;
        var user = await _db.Users.FirstOrDefaultAsync(u => u.Id == uid);
        if (user != null && user.ExpoPushToken != null)
        {
            user.ExpoPushToken = null;
            await _db.SaveChangesAsync();
        }
        return Ok(ApiResponse<object>.Ok(new { cleared = true }, "Push token cleared"));
    }

    public record NotifySettlementRequest(Guid TargetUserId, long AmountPaise, string Currency, string Method, Guid? GroupId);

    [HttpPost("notify-settlement")]
    public async Task<ActionResult<ApiResponse<object>>> NotifySettlement([FromBody] NotifySettlementRequest req)
    {
        var uid = _currentUser.UserId!.Value;
        if (req.TargetUserId == Guid.Empty || req.TargetUserId == uid)
            return Ok(ApiResponse<object>.Ok(new { sent = false }));

        var receiverToken = await _db.Users.AsNoTracking()
            .Where(u => u.Id == req.TargetUserId && u.ExpoPushToken != null)
            .Select(u => u.ExpoPushToken)
            .FirstOrDefaultAsync();

        var actorName = await _db.Users.AsNoTracking()
            .Where(u => u.Id == uid)
            .Select(u => u.FullName ?? u.Email ?? "Someone")
            .FirstOrDefaultAsync() ?? "Someone";

        string? groupName = null;
        if (req.GroupId.HasValue)
        {
            groupName = await _db.Groups.AsNoTracking()
                .Where(g => g.Id == req.GroupId.Value && !g.IsDeleted)
                .Select(g => g.Name)
                .FirstOrDefaultAsync();
        }

        var major = (req.AmountPaise / 100m).ToString("0.##");
        var title = string.IsNullOrWhiteSpace(groupName) ? "Settlement recorded" : $"Settlement in {groupName}";
        var body = $"{actorName} recorded a {req.Currency} {major} settlement via {req.Method}.";
        if (!string.IsNullOrWhiteSpace(receiverToken))
        {
            await _expoPush.SendToUsersAsync(
                new[] { receiverToken },
                title,
                body,
                "expenses",
                new { route = req.GroupId.HasValue ? $"/groups/{req.GroupId.Value}" : "/(tabs)/activity" });
        }

        await _emailDispatcher.NotifyUsersByPreferenceAsync(
            new[] { req.TargetUserId },
            s => s.SomeonePaysMe,
            $"Split Wisely: {title}",
            title,
            body);

        return Ok(ApiResponse<object>.Ok(new { sent = true }));
    }

    public record ProductUpdateBroadcastRequest(string Title, string Message);

    [Authorize(Roles = "Admin,SuperAdmin")]
    [HttpPost("admin/product-updates")]
    public async Task<ActionResult<ApiResponse<object>>> SendProductUpdate([FromBody] ProductUpdateBroadcastRequest req)
    {
        if (string.IsNullOrWhiteSpace(req.Title) || string.IsNullOrWhiteSpace(req.Message))
            return BadRequest(ApiResponse<object>.Fail("Title and Message are required."));

        var allUserIds = await _db.Users
            .AsNoTracking()
            .Where(u => !u.IsDeleted && u.IsActive && u.IsRegistered && u.EmailConfirmed && u.Email != null)
            .Select(u => u.Id)
            .ToListAsync();

        await _emailDispatcher.NotifyUsersByPreferenceAsync(
            allUserIds,
            s => s.MajorProductUpdates,
            $"Split Wisely Update: {req.Title.Trim()}",
            req.Title.Trim(),
            req.Message.Trim());

        return Ok(ApiResponse<object>.Ok(new { recipientPool = allUserIds.Count }, "Product update emails dispatched"));
    }

    public record CreateAdminRequest(string Email, string FullName);
    public record UpdateAdminRequest(string FullName, bool IsActive, string? NewPassword = null);
    public record BroadcastNotificationRequest(
        string Title,
        string Message,
        string NotificationType = "system_announcement",
        bool SendPush = true,
        bool SendEmail = false);

    [Authorize(Roles = "SuperAdmin")]
    [HttpGet("admin/admins")]
    public async Task<ActionResult<ApiResponse<object>>> GetAdmins()
    {
        var superAdmins = await _userManager.GetUsersInRoleAsync("SuperAdmin");
        var admins = await _userManager.GetUsersInRoleAsync("Admin");
        var map = new Dictionary<Guid, (ApplicationUser User, HashSet<string> Roles)>();

        foreach (var u in superAdmins)
        {
            if (u.IsDeleted) continue;
            if (!map.TryGetValue(u.Id, out var entry)) map[u.Id] = entry = (u, new HashSet<string>());
            entry.Roles.Add("SuperAdmin");
        }
        foreach (var u in admins)
        {
            if (u.IsDeleted) continue;
            if (!map.TryGetValue(u.Id, out var entry)) map[u.Id] = entry = (u, new HashSet<string>());
            entry.Roles.Add("Admin");
        }

        var list = map.Values
            .OrderByDescending(x => x.Roles.Contains("SuperAdmin"))
            .ThenBy(x => x.User.FullName ?? x.User.Email)
            .Select(x => new
            {
                id = x.User.Id,
                fullName = x.User.FullName,
                email = x.User.Email,
                roles = x.Roles.ToArray(),
                isActive = x.User.IsActive,
            });

        return Ok(ApiResponse<object>.Ok(list));
    }

    [Authorize(Roles = "SuperAdmin")]
    [HttpPost("admin/create-admin")]
    public async Task<ActionResult<ApiResponse<object>>> CreateAdmin([FromBody] CreateAdminRequest req)
    {
        var email = (req.Email ?? string.Empty).Trim().ToLowerInvariant();
        var fullName = (req.FullName ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(email))
            return BadRequest(ApiResponse<object>.Fail("Email is required."));
        if (string.IsNullOrWhiteSpace(fullName))
            return BadRequest(ApiResponse<object>.Fail("Full name is required."));

        var existing = await _userManager.FindByEmailAsync(email);
        if (existing != null)
            return Conflict(ApiResponse<object>.Fail("An account with this email already exists."));

        var tempPassword = GenerateTemporaryPassword();
        var user = new ApplicationUser
        {
            UserName = email,
            Email = email,
            FullName = fullName,
            EmailConfirmed = true,
            IsActive = true,
            IsRegistered = true,
            MustChangePassword = true,
        };
        var createRes = await _userManager.CreateAsync(user, tempPassword);
        if (!createRes.Succeeded)
        {
            var err = string.Join(" ", createRes.Errors.Select(e => e.Description));
            return BadRequest(ApiResponse<object>.Fail(string.IsNullOrWhiteSpace(err) ? "Could not create admin." : err));
        }

        await _userManager.AddToRoleAsync(user, "User");
        await _userManager.AddToRoleAsync(user, "Admin");

        var emailSent = false;
        try
        {
            await _emailService.SendNotificationEmailAsync(
                user.Email!,
                user.FullName,
                "Split Wisely: Your Admin Account Credentials",
                "Welcome to Split Wisely Admin",
                $"Your administrator account has been created.\n\nTemporary Password: {tempPassword}\n\nPlease sign in at the Admin Portal using this temporary password. You will be asked to set a new password before accessing the dashboard.");
            emailSent = true;
        }
        catch
        {
            // Account is created even if SMTP delivery fails
        }

        var roles = await _userManager.GetRolesAsync(user);
        return Ok(ApiResponse<object>.Ok(
            new { id = user.Id, fullName = user.FullName, email = user.Email, roles, isActive = user.IsActive, emailSent },
            emailSent
                ? $"Admin created and temporary password emailed to {user.Email}."
                : $"Admin created for {user.Email}, but email delivery failed."));
    }

    private static string GenerateTemporaryPassword()
    {
        const string upper = "ABCDEFGHJKLMNPQRSTUVWXYZ";
        const string lower = "abcdefghijkmnopqrstuvwxyz";
        const string digits = "23456789";
        const string special = "@#$!%*?";
        const string all = upper + lower + digits + special;

        var chars = new char[12];
        chars[0] = upper[RandomNumberGenerator.GetInt32(upper.Length)];
        chars[1] = lower[RandomNumberGenerator.GetInt32(lower.Length)];
        chars[2] = digits[RandomNumberGenerator.GetInt32(digits.Length)];
        chars[3] = special[RandomNumberGenerator.GetInt32(special.Length)];
        for (var i = 4; i < chars.Length; i++)
            chars[i] = all[RandomNumberGenerator.GetInt32(all.Length)];

        for (var i = chars.Length - 1; i > 0; i--)
        {
            var j = RandomNumberGenerator.GetInt32(i + 1);
            (chars[i], chars[j]) = (chars[j], chars[i]);
        }
        return new string(chars);
    }

    [Authorize(Roles = "SuperAdmin")]
    [HttpPut("admin/admins/{userId:guid}")]
    public async Task<ActionResult<ApiResponse<object>>> UpdateAdmin(Guid userId, [FromBody] UpdateAdminRequest req)
    {
        var uid = _currentUser.UserId!.Value;
        if (userId == uid)
            return BadRequest(ApiResponse<object>.Fail("Use Account settings to edit your own profile."));

        var user = await _userManager.FindByIdAsync(userId.ToString());
        if (user == null || user.IsDeleted)
            return NotFound(ApiResponse<object>.Fail("Admin not found."));
        if (await _userManager.IsInRoleAsync(user, "SuperAdmin"))
            return BadRequest(ApiResponse<object>.Fail("Cannot modify a SuperAdmin."));
        if (!await _userManager.IsInRoleAsync(user, "Admin"))
            return BadRequest(ApiResponse<object>.Fail("Target user is not an Admin."));

        var fullName = (req.FullName ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(fullName))
            return BadRequest(ApiResponse<object>.Fail("Full name is required."));

        user.FullName = fullName;
        user.IsActive = req.IsActive;
        var updateRes = await _userManager.UpdateAsync(user);
        if (!updateRes.Succeeded)
            return BadRequest(ApiResponse<object>.Fail("Could not update admin."));

        if (!string.IsNullOrWhiteSpace(req.NewPassword))
        {
            var token = await _userManager.GeneratePasswordResetTokenAsync(user);
            var pwRes = await _userManager.ResetPasswordAsync(user, token, req.NewPassword);
            if (!pwRes.Succeeded)
            {
                var err = string.Join(" ", pwRes.Errors.Select(e => e.Description));
                return BadRequest(ApiResponse<object>.Fail(string.IsNullOrWhiteSpace(err) ? "Could not update password." : err));
            }
        }

        if (!user.IsActive)
            await _refreshService.RevokeAllForUserAsync(user.Id, "Admin deactivated");

        var roles = await _userManager.GetRolesAsync(user);
        return Ok(ApiResponse<object>.Ok(
            new { id = user.Id, fullName = user.FullName, email = user.Email, roles, isActive = user.IsActive },
            $"Updated admin {user.Email}."));
    }

    [Authorize(Roles = "SuperAdmin")]
    [HttpDelete("admin/admins/{userId:guid}")]
    public async Task<ActionResult<ApiResponse<object>>> DeleteAdmin(Guid userId)
    {
        var uid = _currentUser.UserId!.Value;
        if (userId == uid)
            return BadRequest(ApiResponse<object>.Fail("You cannot delete your own account here."));

        var user = await _userManager.FindByIdAsync(userId.ToString());
        if (user == null || user.IsDeleted)
            return NotFound(ApiResponse<object>.Fail("Admin not found."));
        if (await _userManager.IsInRoleAsync(user, "SuperAdmin"))
            return BadRequest(ApiResponse<object>.Fail("Cannot delete a SuperAdmin."));
        if (!await _userManager.IsInRoleAsync(user, "Admin"))
            return BadRequest(ApiResponse<object>.Fail("Target user is not an Admin."));

        await _userManager.RemoveFromRoleAsync(user, "Admin");
        user.IsActive = false;
        user.IsDeleted = true;
        user.ExpoPushToken = null;
        await _userManager.UpdateAsync(user);
        await _refreshService.RevokeAllForUserAsync(user.Id, "Admin deleted");

        return Ok(ApiResponse<object>.Ok(new { deleted = true }, $"Deleted admin {user.Email}."));
    }

    [Authorize(Roles = "Admin,SuperAdmin")]
    [HttpPost("admin/broadcast-notification")]
    public async Task<ActionResult<ApiResponse<object>>> BroadcastNotification([FromBody] BroadcastNotificationRequest req)
    {
        if (string.IsNullOrWhiteSpace(req.Title) || string.IsNullOrWhiteSpace(req.Message))
            return BadRequest(ApiResponse<object>.Fail("Title and Message are required."));
        if (!req.SendPush && !req.SendEmail)
            return BadRequest(ApiResponse<object>.Fail("Select at least one delivery channel (push or email)."));

        var rawKind = (req.NotificationType ?? "system_announcement").Trim().ToLowerInvariant();
        var kind = rawKind == "overall" ? "system_announcement" : rawKind;
        if (kind != "system_announcement" && kind != "digest" && kind != "product_updates")
            return BadRequest(ApiResponse<object>.Fail("Invalid notification type. Use 'system_announcement', 'digest', or 'product_updates'."));

        var title = req.Title.Trim();
        var message = req.Message.Trim();

        var activeUsers = await _db.Users.AsNoTracking()
            .Where(u => !u.IsDeleted && u.IsActive && u.IsRegistered)
            .Select(u => new
            {
                u.Id,
                u.Email,
                Name = u.FullName ?? u.Email ?? "Member",
                u.ExpoPushToken,
            })
            .ToListAsync();

        if (kind != "system_announcement")
        {
            var settingsMap = await _db.UserEmailSettings.AsNoTracking()
                .ToDictionaryAsync(s => s.UserId);

            activeUsers = activeUsers.Where(u =>
            {
                if (!settingsMap.TryGetValue(u.Id, out var s)) return true; // default is ON
                return kind == "digest" ? s.MonthlySummary : s.MajorProductUpdates;
            }).ToList();
        }

        var pushCount = 0;
        var pushFailed = 0;
        var emailCount = 0;

        if (req.SendPush)
        {
            var tokens = activeUsers
                .Where(u => !string.IsNullOrWhiteSpace(u.ExpoPushToken))
                .Select(u => u.ExpoPushToken!)
                .Distinct()
                .ToList();

            if (tokens.Count > 0)
            {
                var pushResult = await _expoPush.SendToUsersAsync(tokens, title, message, "miscellaneous", new { route = "/(tabs)/activity" });
                pushCount = pushResult.Accepted;
                pushFailed = pushResult.Failed;

                if (pushResult.InvalidTokens.Count > 0)
                {
                    var staleUsers = await _db.Users
                        .Where(u => u.ExpoPushToken != null && pushResult.InvalidTokens.Contains(u.ExpoPushToken))
                        .ToListAsync();
                    foreach (var su in staleUsers)
                    {
                        su.ExpoPushToken = null;
                    }
                    if (staleUsers.Count > 0)
                    {
                        await _db.SaveChangesAsync();
                    }
                }
            }
        }

        if (req.SendEmail)
        {
            var recipients = activeUsers
                .Where(u => !string.IsNullOrWhiteSpace(u.Email))
                .GroupBy(u => u.Email!, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .ToList();

            foreach (var r in recipients)
            {
                try
                {
                    await _emailService.SendNotificationEmailAsync(r.Email!, r.Name, $"Split Wisely: {title}", title, message);
                    emailCount++;
                }
                catch
                {
                    // Continue delivering to remaining users even if one address fails
                }
            }
        }

        var senderId = _currentUser.UserId!.Value;
        var senderEmail = await _db.Users.AsNoTracking()
            .Where(u => u.Id == senderId)
            .Select(u => u.Email ?? string.Empty)
            .FirstOrDefaultAsync() ?? string.Empty;

        var record = new AdminBroadcast
        {
            SentByUserId = senderId,
            SentByEmail = senderEmail,
            NotificationType = kind,
            Title = title,
            Message = message,
            SendPush = req.SendPush,
            SendEmail = req.SendEmail,
            MatchedUsers = activeUsers.Count,
            PushRecipients = pushCount,
            EmailRecipients = emailCount,
            CreatedAt = DateTime.UtcNow,
        };
        _db.AdminBroadcasts.Add(record);
        await _db.SaveChangesAsync();

        return Ok(ApiResponse<object>.Ok(
            new
            {
                id = record.Id,
                notificationType = kind,
                matchedUsers = activeUsers.Count,
                pushRecipients = pushCount,
                pushFailed,
                emailRecipients = emailCount,
            },
            $"Broadcast sent (Matched: {activeUsers.Count}, Push accepted: {pushCount}{(pushFailed > 0 ? $", Push failed: {pushFailed}" : "")}, Email: {emailCount})."));
    }

    [Authorize(Roles = "Admin,SuperAdmin")]
    [HttpGet("admin/broadcast-notifications")]
    public async Task<ActionResult<ApiResponse<object>>> GetBroadcastNotifications()
    {
        var items = await _db.AdminBroadcasts.AsNoTracking()
            .OrderByDescending(b => b.CreatedAt)
            .Take(50)
            .Select(b => new
            {
                id = b.Id,
                sentByEmail = b.SentByEmail,
                notificationType = b.NotificationType,
                title = b.Title,
                message = b.Message,
                sendPush = b.SendPush,
                sendEmail = b.SendEmail,
                matchedUsers = b.MatchedUsers,
                pushRecipients = b.PushRecipients,
                emailRecipients = b.EmailRecipients,
                createdAt = b.CreatedAt,
            })
            .ToListAsync();

        return Ok(ApiResponse<object>.Ok(items));
    }

    internal static string? NormalizePhoneE164(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var digits = Regex.Replace(raw, @"\D", "");
        if (digits.Length == 10) return $"+91{digits}";
        if (digits.Length == 12 && digits.StartsWith("91")) return $"+{digits}";
        if (digits.Length >= 7) return $"+{digits}";
        return null;
    }

    internal static string ExtractLast10Digits(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var digits = Regex.Replace(raw, @"\D", "");
        return digits.Length >= 10 ? digits[^10..] : digits;
    }

    private static string GenerateInviteToken()
    {
        var bytes = RandomNumberGenerator.GetBytes(24);
        return Convert.ToBase64String(bytes).Replace("+", "-").Replace("/", "_").TrimEnd('=');
    }
    private async Task<UserProfileDto> MapProfileAsync(ApplicationUser user)
    {
        if (string.IsNullOrWhiteSpace(user.ReferralCode) && user.IsRegistered)
        {
            var prefix = new string((user.FullName ?? string.Empty).Where(char.IsLetter).Take(5).ToArray()).ToUpperInvariant();
            if (prefix.Length < 2) prefix = "USER";
            const string chars = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
            for (var attempt = 0; attempt < 10; attempt++)
            {
                var suffix = new string(Enumerable.Range(0, 3).Select(_ => chars[System.Security.Cryptography.RandomNumberGenerator.GetInt32(chars.Length)]).ToArray());
                var candidate = $"{prefix}{suffix}";
                if (!await _db.Users.AsNoTracking().AnyAsync(u => u.ReferralCode == candidate))
                {
                    user.ReferralCode = candidate;
                    break;
                }
            }
            user.ReferralCode ??= $"{prefix}{Guid.NewGuid().ToString("N")[..4].ToUpperInvariant()}";
            await _userManager.UpdateAsync(user);
        }
        var roles = await _userManager.GetRolesAsync(user);
        var perms = await _db.RolePermissions.Where(rp => roles.Contains(rp.Role.Name!)).Select(rp => rp.Permission.Code).Distinct().ToListAsync();
        return user.ToUserProfile(roles, perms);
    }
}

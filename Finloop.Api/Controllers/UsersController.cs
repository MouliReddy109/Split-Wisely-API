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

    [Authorize(Roles = "Admin")]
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

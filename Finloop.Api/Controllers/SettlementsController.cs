using Asp.Versioning;
using Finloop.Api.Authorization;
using Finloop.Api.Services;
using Finloop.Application.Common;
using Finloop.Application.Interfaces;
using Finloop.Domain.Constants;
using Finloop.Domain.Entities;
using Finloop.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Finloop.Api.Controllers;

public record CreateSettlementRequest(
    Guid? GroupId,
    Guid FromUserId,
    Guid ToUserId,
    long AmountPaise,
    string Currency = "INR",
    string Method = "UPI",
    DateTime? SettledAt = null
);

public record UpdateSettlementApprovalPreferencesRequest(
    Guid GroupId,
    bool AllMembersAutoApprove,
    Dictionary<Guid, bool>? MemberOverrides = null
);

public record UpdateSettlementDateRequest(DateTime SettledAt);

[Authorize]
[ApiController]
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/[controller]")]
public class SettlementsController : ControllerBase
{
    private readonly AppDbContext _db;
    private readonly ICurrentUserService _currentUser;
    private readonly IExpoPushService _expoPush;
    private readonly IEmailNotificationDispatcher _emailDispatcher;

    public SettlementsController(
        AppDbContext db,
        ICurrentUserService currentUser,
        IExpoPushService expoPush,
        IEmailNotificationDispatcher emailDispatcher)
    {
        _db = db;
        _currentUser = currentUser;
        _expoPush = expoPush;
        _emailDispatcher = emailDispatcher;
    }

    [HttpGet]
    [HasPermission(AppPermissions.ExpensesRead)]
    public async Task<ActionResult<ApiResponse<List<Settlement>>>> GetAll([FromQuery] Guid? groupId)
    {
        var uid = _currentUser.UserId!.Value;
        var memberGroupIds = await _db.GroupMembers
            .AsNoTracking()
            .Where(gm => gm.UserId == uid)
            .Select(gm => gm.GroupId)
            .ToListAsync();

        var q = _db.Settlements
            .AsNoTracking()
            .Where(s =>
                s.FromUserId == uid ||
                s.ToUserId == uid ||
                s.CreatedByUserId == uid ||
                (s.GroupId.HasValue && memberGroupIds.Contains(s.GroupId.Value)));

        if (groupId.HasValue)
            q = q.Where(s => s.GroupId == groupId.Value);

        var items = await q
            .OrderByDescending(s => s.SettledAt)
            .ToListAsync();

        return Ok(ApiResponse<List<Settlement>>.Ok(items));
    }

    [HttpPost]
    [HasPermission(AppPermissions.ExpensesWrite)]
    public async Task<ActionResult<ApiResponse<Settlement>>> Create([FromBody] CreateSettlementRequest req)
    {
        var uid = _currentUser.UserId!.Value;

        if (req.FromUserId == Guid.Empty || req.ToUserId == Guid.Empty || req.FromUserId == req.ToUserId)
            return BadRequest(ApiResponse<Settlement>.Fail("Valid distinct FromUserId and ToUserId are required."));

        if (req.AmountPaise <= 0)
            return BadRequest(ApiResponse<Settlement>.Fail("Settlement amount must be greater than zero."));

        if (uid != req.FromUserId && uid != req.ToUserId)
            return BadRequest(ApiResponse<Settlement>.Fail("You can only record a settlement involving yourself."));

        string? groupName = null;
        if (req.GroupId.HasValue)
        {
            var group = await _db.Groups
                .Include(g => g.Members)
                .AsNoTracking()
                .FirstOrDefaultAsync(g => g.Id == req.GroupId.Value);

            if (group == null)
                return NotFound(ApiResponse<Settlement>.Fail("Group not found."));

            if (!group.Members.Any(m => m.UserId == uid))
                return Forbid();

            if (!group.Members.Any(m => m.UserId == req.FromUserId) ||
                !group.Members.Any(m => m.UserId == req.ToUserId))
                return BadRequest(ApiResponse<Settlement>.Fail("Both settlement parties must be members of the group."));

            groupName = group.Name;
        }

        var method = (req.Method ?? "UPI").Trim().ToUpperInvariant();
        if (method != "UPI" && method != "CASH" && method != "BANK")
            method = "UPI";

        var currency = string.IsNullOrWhiteSpace(req.Currency)
            ? "INR"
            : req.Currency.Trim().ToUpperInvariant();

        var hasDuplicatePending = await _db.Settlements
            .AsNoTracking()
            .AnyAsync(s =>
                s.GroupId == req.GroupId &&
                s.FromUserId == req.FromUserId &&
                s.ToUserId == req.ToUserId &&
                s.Currency == currency &&
                s.Status == "pending");
        if (hasDuplicatePending)
            return Conflict(ApiResponse<Settlement>.Fail("A pending settlement for this member already exists."));

        var maxAllowedPaise = await ComputeMaxSettleablePaiseAsync(req.GroupId, req.FromUserId, req.ToUserId, currency);
        if (req.AmountPaise > maxAllowedPaise)
            return BadRequest(ApiResponse<Settlement>.Fail("Settlement amount exceeds the outstanding balance owed."));

        var approverId = req.FromUserId == uid ? req.ToUserId : req.FromUserId;
        var autoApprove = false;
        if (req.GroupId.HasValue && req.FromUserId == uid)
        {
            var prefs = await _db.SettlementApprovalPreferences
                .AsNoTracking()
                .Where(p => p.GroupId == req.GroupId.Value && p.ReceiverUserId == approverId)
                .ToListAsync();
            var memberRule = prefs.FirstOrDefault(p => p.PayerUserId == uid);
            var groupRule = prefs.FirstOrDefault(p => p.PayerUserId == null);
            autoApprove = memberRule?.AutoApprove ?? groupRule?.AutoApprove ?? true;
        }

        var settlement = new Settlement
        {
            GroupId = req.GroupId,
            FromUserId = req.FromUserId,
            ToUserId = req.ToUserId,
            AmountPaise = req.AmountPaise,
            Currency = currency,
            Method = method,
            Status = autoApprove ? "approved" : "pending",
            CreatedByUserId = uid,
            ReviewedByUserId = autoApprove ? approverId : null,
            ReviewedAt = autoApprove ? DateTime.UtcNow : null,
            SettledAt = req.SettledAt?.ToUniversalTime() ?? DateTime.UtcNow,
        };

        _db.Settlements.Add(settlement);

        var userNames = await _db.Users
            .AsNoTracking()
            .Where(u => u.Id == uid || u.Id == approverId)
            .ToDictionaryAsync(u => u.Id, u => u.FullName ?? u.Email ?? "Member");

        var actorName = userNames.TryGetValue(uid, out var an) ? an : "Member";
        var approverName = userNames.TryGetValue(approverId, out var apn) ? apn : "Member";
        var subtitle = autoApprove
            ? (string.IsNullOrWhiteSpace(groupName)
                ? $"Paid {approverName} via {method}"
                : $"Paid {approverName} in {groupName} via {method}")
            : (string.IsNullOrWhiteSpace(groupName)
                ? $"Sent to {approverName} for approval via {method}"
                : $"Sent in {groupName} to {approverName} for approval via {method}");

        _db.ActivityLogs.Add(new ActivityLog
        {
            UserId = uid,
            GroupId = req.GroupId,
            SettlementId = settlement.Id,
            Action = autoApprove ? "settlement_approved" : "settlement_added",
            Title = autoApprove ? "Settlement completed" : "Sent settlement for approval",
            Subtitle = subtitle,
            AmountPaise = req.AmountPaise,
            Currency = currency,
            CreatedAt = DateTime.UtcNow,
        });

        _db.ActivityLogs.Add(new ActivityLog
        {
            UserId = approverId,
            GroupId = req.GroupId,
            SettlementId = settlement.Id,
            Action = autoApprove ? "settlement_approved" : "settlement_added",
            Title = autoApprove ? "Settlement received" : "Settlement pending approval",
            Subtitle = string.IsNullOrWhiteSpace(groupName)
                ? $"{actorName} sent a settlement via {method}"
                : $"{actorName} sent a settlement in {groupName} via {method}",
            AmountPaise = req.AmountPaise,
            Currency = currency,
            CreatedAt = DateTime.UtcNow,
        });

        await _db.SaveChangesAsync();

        var approverToken = await _db.Users
            .AsNoTracking()
            .Where(u => u.Id == approverId && u.ExpoPushToken != null)
            .Select(u => u.ExpoPushToken)
            .FirstOrDefaultAsync();

        var major = (req.AmountPaise / 100m).ToString("0.##");
        var title = autoApprove
            ? (string.IsNullOrWhiteSpace(groupName) ? "Settlement received" : $"Settlement in {groupName}")
            : (string.IsNullOrWhiteSpace(groupName) ? "Settlement approval needed" : $"Settlement approval in {groupName}");
        var body = autoApprove
            ? $"{actorName} recorded a {currency} {major} settlement via {method} (auto-approved)."
            : $"{actorName} sent a {currency} {major} settlement via {method} for your approval.";
        if (!string.IsNullOrWhiteSpace(approverToken))
        {
            await _expoPush.SendToUsersAsync(
                new[] { approverToken },
                title,
                body,
                "expenses",
                new { route = req.GroupId.HasValue ? $"/groups/{req.GroupId.Value}" : "/(tabs)/activity" });
        }
        if (approverId != Guid.Empty && approverId != uid)
        {
            await _emailDispatcher.NotifyUsersByPreferenceAsync(
                new[] { approverId },
                s => s.SomeonePaysMe,
                $"Split Wisely: {title}",
                title,
                body);
        }

        return Ok(ApiResponse<Settlement>.Ok(settlement, autoApprove ? "Settlement approved" : "Settlement sent for approval"));
    }

    [HttpGet("preferences")]
    [HasPermission(AppPermissions.ExpensesRead)]
    public async Task<ActionResult<ApiResponse<object>>> GetPreferences([FromQuery] Guid groupId)
    {
        var uid = _currentUser.UserId!.Value;
        var isMember = await _db.GroupMembers
            .AsNoTracking()
            .AnyAsync(gm => gm.GroupId == groupId && gm.UserId == uid);
        if (!isMember) return Forbid();

        var rows = await _db.SettlementApprovalPreferences
            .AsNoTracking()
            .Where(p => p.GroupId == groupId && p.ReceiverUserId == uid)
            .ToListAsync();

        var groupRule = rows.FirstOrDefault(p => p.PayerUserId == null);
        var memberOverrides = rows
            .Where(p => p.PayerUserId.HasValue)
            .ToDictionary(p => p.PayerUserId!.Value.ToString(), p => p.AutoApprove);

        return Ok(ApiResponse<object>.Ok(new
        {
            allMembersAutoApprove = groupRule?.AutoApprove ?? true,
            memberOverrides,
        }));
    }

    [HttpPut("preferences")]
    [HasPermission(AppPermissions.ExpensesWrite)]
    public async Task<ActionResult<ApiResponse<object>>> UpdatePreferences([FromBody] UpdateSettlementApprovalPreferencesRequest req)
    {
        var uid = _currentUser.UserId!.Value;
        var isMember = await _db.GroupMembers
            .AsNoTracking()
            .AnyAsync(gm => gm.GroupId == req.GroupId && gm.UserId == uid);
        if (!isMember) return Forbid();

        var existing = await _db.SettlementApprovalPreferences
            .Where(p => p.GroupId == req.GroupId && p.ReceiverUserId == uid)
            .ToListAsync();

        var groupRule = existing.FirstOrDefault(p => p.PayerUserId == null);
        if (groupRule == null)
        {
            groupRule = new SettlementApprovalPreference
            {
                GroupId = req.GroupId,
                ReceiverUserId = uid,
                PayerUserId = null,
            };
            _db.SettlementApprovalPreferences.Add(groupRule);
        }
        groupRule.AutoApprove = req.AllMembersAutoApprove;
        groupRule.UpdatedAt = DateTime.UtcNow;

        if (req.MemberOverrides != null)
        {
            foreach (var (payerId, autoApprove) in req.MemberOverrides)
            {
                if (payerId == Guid.Empty || payerId == uid) continue;
                var row = existing.FirstOrDefault(p => p.PayerUserId == payerId);
                if (row == null)
                {
                    row = new SettlementApprovalPreference
                    {
                        GroupId = req.GroupId,
                        ReceiverUserId = uid,
                        PayerUserId = payerId,
                    };
                    _db.SettlementApprovalPreferences.Add(row);
                }
                row.AutoApprove = autoApprove;
                row.UpdatedAt = DateTime.UtcNow;
            }
        }

        await _db.SaveChangesAsync();
        return Ok(ApiResponse<object>.Ok(new
        {
            allMembersAutoApprove = req.AllMembersAutoApprove,
            memberOverrides = req.MemberOverrides ?? new Dictionary<Guid, bool>(),
        }, "Settlement approval preferences updated"));
    }

    [HttpPut("{id:guid}/date")]
    [HasPermission(AppPermissions.ExpensesWrite)]
    public async Task<ActionResult<ApiResponse<Settlement>>> UpdateDate(Guid id, [FromBody] UpdateSettlementDateRequest req)
    {
        var uid = _currentUser.UserId!.Value;
        var settlement = await _db.Settlements.FirstOrDefaultAsync(s => s.Id == id);
        if (settlement == null)
            return NotFound(ApiResponse<Settlement>.Fail("Settlement not found."));

        if (settlement.GroupId.HasValue)
        {
            var isMember = await _db.GroupMembers
                .AsNoTracking()
                .AnyAsync(gm => gm.GroupId == settlement.GroupId.Value && gm.UserId == uid);
            if (!isMember) return Forbid();
        }
        else if (settlement.FromUserId != uid && settlement.ToUserId != uid && settlement.CreatedByUserId != uid)
        {
            return Forbid();
        }

        var targetUtc = req.SettledAt.Kind == DateTimeKind.Unspecified
            ? DateTime.SpecifyKind(req.SettledAt, DateTimeKind.Utc)
            : req.SettledAt.ToUniversalTime();

        if (targetUtc.Date > DateTime.UtcNow.AddHours(14).Date)
            return BadRequest(ApiResponse<Settlement>.Fail("Payment date cannot be in the future."));

        settlement.SettledAt = targetUtc;
        await _db.SaveChangesAsync();

        return Ok(ApiResponse<Settlement>.Ok(settlement, "Payment date updated."));
    }

    [HttpPost("{id:guid}/approve")]
    [HasPermission(AppPermissions.ExpensesWrite)]
    public Task<ActionResult<ApiResponse<Settlement>>> Approve(Guid id) =>
        ReviewSettlementAsync(id, approve: true);

    [HttpPost("{id:guid}/reject")]
    [HasPermission(AppPermissions.ExpensesWrite)]
    public Task<ActionResult<ApiResponse<Settlement>>> Reject(Guid id) =>
        ReviewSettlementAsync(id, approve: false);

    private async Task<ActionResult<ApiResponse<Settlement>>> ReviewSettlementAsync(Guid id, bool approve)
    {
        var uid = _currentUser.UserId!.Value;
        var settlement = await _db.Settlements.AsNoTracking().FirstOrDefaultAsync(s => s.Id == id);
        if (settlement == null)
            return NotFound(ApiResponse<Settlement>.Fail("Settlement not found."));

        if (settlement.GroupId.HasValue)
        {
            var isMember = await _db.GroupMembers
                .AsNoTracking()
                .AnyAsync(gm => gm.GroupId == settlement.GroupId.Value && gm.UserId == uid);
            if (!isMember) return Forbid();
        }

        var isParty = uid == settlement.FromUserId || uid == settlement.ToUserId;
        var isCreator = settlement.CreatedByUserId == Guid.Empty || uid == settlement.CreatedByUserId;
        if (!isParty || isCreator)
            return BadRequest(ApiResponse<Settlement>.Fail("Only the other member can approve or reject this settlement."));

        if (!string.Equals(settlement.Status, "pending", StringComparison.OrdinalIgnoreCase))
            return Conflict(ApiResponse<Settlement>.Fail($"Settlement is already {settlement.Status}."));

        var newStatus = approve ? "approved" : "rejected";
        var reviewedAt = DateTime.UtcNow;
        var updatedRows = await _db.Settlements
            .Where(s => s.Id == id && s.Status == "pending")
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(s => s.Status, newStatus)
                .SetProperty(s => s.ReviewedByUserId, uid)
                .SetProperty(s => s.ReviewedAt, reviewedAt));

        if (updatedRows == 0)
            return Conflict(ApiResponse<Settlement>.Fail("Settlement has already been reviewed."));

        settlement.Status = newStatus;
        settlement.ReviewedByUserId = uid;
        settlement.ReviewedAt = reviewedAt;

        string? groupName = null;
        if (settlement.GroupId.HasValue)
        {
            groupName = await _db.Groups
                .AsNoTracking()
                .Where(g => g.Id == settlement.GroupId.Value)
                .Select(g => g.Name)
                .FirstOrDefaultAsync();
        }

        var actorName = await _db.Users
            .AsNoTracking()
            .Where(u => u.Id == uid)
            .Select(u => u.FullName ?? u.Email ?? "Member")
            .FirstOrDefaultAsync() ?? "Member";

        var action = approve ? "settlement_approved" : "settlement_rejected";
        var actionLabel = approve ? "approved" : "rejected";

        var existingLogs = await _db.ActivityLogs
            .Where(a => a.SettlementId == settlement.Id)
            .ToListAsync();

        var approverTitle = approve ? "Approved settlement" : "Rejected settlement";
        var approverSubtitle = string.IsNullOrWhiteSpace(groupName)
            ? $"You {actionLabel} settlement via {settlement.Method}"
            : $"You {actionLabel} settlement in {groupName} via {settlement.Method}";

        var approverLog = existingLogs.FirstOrDefault(a => a.UserId == uid);
        if (approverLog != null)
        {
            approverLog.Action = action;
            approverLog.Title = approverTitle;
            approverLog.Subtitle = approverSubtitle;
            approverLog.CreatedAt = DateTime.UtcNow;
        }
        else
        {
            _db.ActivityLogs.Add(new ActivityLog
            {
                UserId = uid,
                GroupId = settlement.GroupId,
                SettlementId = settlement.Id,
                Action = action,
                Title = approverTitle,
                Subtitle = approverSubtitle,
                AmountPaise = settlement.AmountPaise,
                Currency = settlement.Currency,
                CreatedAt = DateTime.UtcNow,
            });
        }

        var notifyTargetId = settlement.CreatedByUserId != Guid.Empty
            ? settlement.CreatedByUserId
            : (uid == settlement.ToUserId ? settlement.FromUserId : settlement.ToUserId);

        if (notifyTargetId != Guid.Empty && notifyTargetId != uid)
        {
            var senderTitle = approve ? "Settlement approved" : "Settlement rejected";
            var senderSubtitle = string.IsNullOrWhiteSpace(groupName)
                ? $"{actorName} {actionLabel} your settlement via {settlement.Method}"
                : $"{actorName} {actionLabel} your settlement in {groupName} via {settlement.Method}";

            var senderLog = existingLogs.FirstOrDefault(a => a.UserId == notifyTargetId);
            if (senderLog != null)
            {
                senderLog.Action = action;
                senderLog.Title = senderTitle;
                senderLog.Subtitle = senderSubtitle;
                senderLog.CreatedAt = DateTime.UtcNow;
            }
            else
            {
                _db.ActivityLogs.Add(new ActivityLog
                {
                    UserId = notifyTargetId,
                    GroupId = settlement.GroupId,
                    SettlementId = settlement.Id,
                    Action = action,
                    Title = senderTitle,
                    Subtitle = senderSubtitle,
                    AmountPaise = settlement.AmountPaise,
                    Currency = settlement.Currency,
                    CreatedAt = DateTime.UtcNow,
                });
            }
        }

        await _db.SaveChangesAsync();

        if (notifyTargetId != Guid.Empty && notifyTargetId != uid)
        {
            var targetToken = await _db.Users
                .AsNoTracking()
                .Where(u => u.Id == notifyTargetId && u.ExpoPushToken != null)
                .Select(u => u.ExpoPushToken)
                .FirstOrDefaultAsync();

            var major = (settlement.AmountPaise / 100m).ToString("0.##");
            var title = string.IsNullOrWhiteSpace(groupName)
                ? $"Settlement {actionLabel}"
                : $"Settlement {actionLabel} in {groupName}";
            var body = $"{actorName} {actionLabel} your {settlement.Currency} {major} settlement.";
            if (!string.IsNullOrWhiteSpace(targetToken))
            {
                await _expoPush.SendToUsersAsync(
                    new[] { targetToken },
                    title,
                    body,
                    "expenses",
                    new { route = settlement.GroupId.HasValue ? $"/groups/{settlement.GroupId.Value}" : "/(tabs)/activity" });
            }
            if (approve)
            {
                await _emailDispatcher.NotifyUsersByPreferenceAsync(
                    new[] { notifyTargetId },
                    s => s.SomeonePaysMe,
                    $"Split Wisely: {title}",
                    title,
                    body);
            }
        }

        return Ok(ApiResponse<Settlement>.Ok(settlement, $"Settlement {actionLabel}"));
    }

    private async Task<long> ComputeMaxSettleablePaiseAsync(Guid? groupId, Guid fromUserId, Guid toUserId, string currency)
    {
        var expensesQuery = _db.Expenses
            .Include(e => e.Splits)
            .AsNoTracking()
            .Where(e => e.Currency == currency);

        expensesQuery = groupId.HasValue
            ? expensesQuery.Where(e => e.GroupId == groupId.Value)
            : expensesQuery.Where(e => e.PaidByUserId == fromUserId || e.PaidByUserId == toUserId);

        var expenses = await expensesQuery.ToListAsync();

        var settlementsQuery = _db.Settlements
            .AsNoTracking()
            .Where(s =>
                s.Currency == currency &&
                s.Status == "approved");

        settlementsQuery = groupId.HasValue
            ? settlementsQuery.Where(s => s.GroupId == groupId.Value)
            : settlementsQuery.Where(s =>
                (s.FromUserId == fromUserId && s.ToUserId == toUserId) ||
                (s.FromUserId == toUserId && s.ToUserId == fromUserId));

        var settlements = await settlementsQuery.ToListAsync();

        long pairwiseOwed = 0;
        var memberNet = new Dictionary<Guid, long>();

        void AddNet(Guid userId, long delta)
        {
            memberNet[userId] = memberNet.TryGetValue(userId, out var cur) ? cur + delta : delta;
        }

        foreach (var exp in expenses)
        {
            if (groupId.HasValue) AddNet(exp.PaidByUserId, exp.AmountPaise);
            foreach (var sp in exp.Splits)
            {
                if (groupId.HasValue) AddNet(sp.UserId, -sp.OwedPaise);
                if (exp.PaidByUserId == toUserId && sp.UserId == fromUserId)
                    pairwiseOwed += sp.OwedPaise;
                else if (exp.PaidByUserId == fromUserId && sp.UserId == toUserId)
                    pairwiseOwed -= sp.OwedPaise;
            }
        }

        foreach (var st in settlements)
        {
            if (groupId.HasValue)
            {
                AddNet(st.FromUserId, st.AmountPaise);
                AddNet(st.ToUserId, -st.AmountPaise);
            }
            if (st.FromUserId == fromUserId && st.ToUserId == toUserId)
                pairwiseOwed -= st.AmountPaise;
            else if (st.FromUserId == toUserId && st.ToUserId == fromUserId)
                pairwiseOwed += st.AmountPaise;
        }

        if (!groupId.HasValue)
            return Math.Max(0, pairwiseOwed);

        var simplifyDebts = await _db.Groups
            .AsNoTracking()
            .Where(g => g.Id == groupId.Value)
            .Select(g => g.SimplifyDebts)
            .FirstOrDefaultAsync();

        if (!simplifyDebts)
            return Math.Max(0, pairwiseOwed);

        var fromOwes = memberNet.TryGetValue(fromUserId, out var fn) ? Math.Max(0, -fn) : 0;
        var toOwed = memberNet.TryGetValue(toUserId, out var tn) ? Math.Max(0, tn) : 0;
        return Math.Max(pairwiseOwed, Math.Min(fromOwes, toOwed));
    }
}

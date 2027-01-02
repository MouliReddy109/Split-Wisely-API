using Asp.Versioning;
using Finloop.Api.Authorization;
using Finloop.Api.Services;
using Finloop.Application.Common;
using Finloop.Application.DTOs;
using Finloop.Application.Interfaces;
using Finloop.Domain.Constants;
using Finloop.Domain.Entities;
using Finloop.Domain.Exceptions;
using Finloop.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Finloop.Api.Controllers;

[Authorize]
[ApiController]
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/recurring")]
public class RecurringController : ControllerBase
{
    private readonly AppDbContext _db;
    private readonly ICurrentUserService _currentUser;
    public RecurringController(AppDbContext db, ICurrentUserService currentUser) { _db = db; _currentUser = currentUser; }

    [HttpGet]
    [HasPermission(AppPermissions.RecurringManage)]
    public async Task<IActionResult> GetAll()
    {
        var uid = _currentUser.UserId!.Value;
        var items = await _db.RecurringPayments.Where(r => r.UserId == uid && !r.IsDeleted).OrderBy(r => r.NextDueDate).ToListAsync();
        return Ok(ApiResponse<List<RecurringPayment>>.Ok(items));
    }

    [HttpPost]
    [HasPermission(AppPermissions.RecurringManage)]
    public async Task<IActionResult> Create(CreateRecurringRequest req)
    {
        var uid = _currentUser.UserId!.Value;
        if (req.GroupId.HasValue)
        {
            var group = await _db.Groups.AsNoTracking().FirstOrDefaultAsync(g => g.Id == req.GroupId.Value && !g.IsDeleted);
            if (group != null && group.IsLocked && group.CreatedBy != uid)
                return StatusCode(403, ApiResponse<RecurringPayment>.Fail("This group is locked. Only the group creator can add bills."));
        }

        var item = new RecurringPayment
        {
            UserId = uid, GroupId = req.GroupId, Title = req.Title.Trim(), Category = req.Category,
            AmountPaise = req.AmountPaise, Currency = req.Currency.ToUpperInvariant(), IsVariableAmount = req.IsVariableAmount,
            Frequency = req.Frequency.ToLowerInvariant(), NextDueDate = req.NextDueDate, TotalInstallments = req.TotalInstallments
        };
        _db.RecurringPayments.Add(item);
        await _db.SaveChangesAsync();
        return Ok(ApiResponse<RecurringPayment>.Ok(item, "Recurring bill/EMI created"));
    }

    [HttpPut("{id:guid}")]
    [HasPermission(AppPermissions.RecurringManage)]
    public async Task<IActionResult> Update(Guid id, CreateRecurringRequest req)
    {
        var uid = _currentUser.UserId!.Value;
        var item = await _db.RecurringPayments.FirstOrDefaultAsync(r => r.Id == id && r.UserId == uid && !r.IsDeleted)
            ?? throw new NotFoundException("Recurring payment not found.");

        if (req.GroupId.HasValue)
        {
            var group = await _db.Groups.AsNoTracking().FirstOrDefaultAsync(g => g.Id == req.GroupId.Value && !g.IsDeleted);
            if (group != null && group.IsLocked && group.CreatedBy != uid)
                return StatusCode(403, ApiResponse<RecurringPayment>.Fail("This group is locked. Only the group creator can edit bills."));
        }

        item.GroupId = req.GroupId;
        item.Title = req.Title.Trim();
        item.Category = req.Category;
        item.AmountPaise = req.AmountPaise;
        item.Currency = req.Currency.ToUpperInvariant();
        item.IsVariableAmount = req.IsVariableAmount;
        item.Frequency = req.Frequency.ToLowerInvariant();
        item.NextDueDate = req.NextDueDate.Kind == DateTimeKind.Utc
            ? req.NextDueDate
            : req.NextDueDate.ToUniversalTime();
        item.TotalInstallments = req.TotalInstallments;
        item.UpdatedAt = DateTime.UtcNow;

        await _db.SaveChangesAsync();
        return Ok(ApiResponse<RecurringPayment>.Ok(item, "Recurring bill/EMI updated"));
    }

    [HttpPost("{id:guid}/share-link")]
    [HasPermission(AppPermissions.GroupsManage)]
    public async Task<IActionResult> GetOrCreateShareLink(Guid id)
    {
        var uid = _currentUser.UserId!.Value;
        var group = await _db.Groups.Include(g => g.Members).FirstOrDefaultAsync(g => g.Id == id && !g.IsDeleted);
        if (group == null) return NotFound(ApiResponse<object>.Fail("Group not found."));
        if (!group.Members.Any(m => m.UserId == uid)) return Forbid();

        if (string.IsNullOrWhiteSpace(group.ShareToken))
        {
            var bytes = System.Security.Cryptography.RandomNumberGenerator.GetBytes(12);
            group.ShareToken = Convert.ToBase64String(bytes)
                .Replace("+", "-")
                .Replace("/", "_")
                .TrimEnd('=');
            await _db.SaveChangesAsync();
        }

        var baseUrl = $"{Request.Scheme}://{Request.Host}";
        var guestViewUrl = $"{baseUrl}/g/{group.ShareToken}";
        var joinUrl = $"{baseUrl}/join?groupId={group.Id}";
        return Ok(ApiResponse<object>.Ok(new { group.ShareToken, guestViewUrl, joinUrl }));
    }

    [HttpDelete("{id:guid}/share-link")]
    [HasPermission(AppPermissions.GroupsManage)]
    public async Task<IActionResult> RevokeShareLink(Guid id)
    {
        var uid = _currentUser.UserId!.Value;
        var group = await _db.Groups.Include(g => g.Members).FirstOrDefaultAsync(g => g.Id == id && !g.IsDeleted);
        if (group == null) return NotFound(ApiResponse<object>.Fail("Group not found."));
        if (!group.Members.Any(m => m.UserId == uid)) return Forbid();

        group.ShareToken = null;
        await _db.SaveChangesAsync();
        return Ok(ApiResponse<object>.Ok(new { revoked = true }, "Guest view link disabled"));
    }

    [HttpDelete("{id:guid}")]
    [HasPermission(AppPermissions.RecurringManage)]
    public async Task<IActionResult> Delete(Guid id)
    {
        var uid = _currentUser.UserId!.Value;
        var item = await _db.RecurringPayments.FirstOrDefaultAsync(r => r.Id == id && r.UserId == uid);
        if (item == null) return NotFound(ApiResponse<object>.Fail("Recurring payment not found."));

        item.IsActive = false;
        item.IsDeleted = true;
        item.DeletedAt = DateTime.UtcNow;
        item.DeletedBy = uid;

        await _db.SaveChangesAsync();
        return Ok(ApiResponse<object>.Ok(new { id }, "Recurring bill/EMI deleted"));
    }

    [HttpPost("{id:guid}/mark-paid")]
    [HasPermission(AppPermissions.RecurringManage)]
    public async Task<IActionResult> MarkPaid(Guid id, [FromBody] MarkPaidRequest? req)
    {
        var uid = _currentUser.UserId!.Value;
        var item = await _db.RecurringPayments.FirstOrDefaultAsync(r => r.Id == id && r.UserId == uid) ?? throw new NotFoundException("Recurring payment not found.");

        if (item.GroupId.HasValue)
        {
            var group = await _db.Groups.AsNoTracking().FirstOrDefaultAsync(g => g.Id == item.GroupId.Value && !g.IsDeleted);
            if (group != null && group.IsLocked && group.CreatedBy != uid)
                return StatusCode(403, ApiResponse<object>.Fail("This group is locked. Only the group creator can record expenses."));
        }

        item.PaidInstallments += 1;
        var baseDue = DateTime.SpecifyKind(item.NextDueDate, DateTimeKind.Utc);
        item.NextDueDate = item.Frequency switch
        {
            "weekly" => baseDue.AddDays(7),
            "quarterly" => baseDue.AddMonths(3),
            "yearly" => baseDue.AddYears(1),
            _ => baseDue.AddMonths(1)
        };
        if (item.TotalInstallments.HasValue && item.PaidInstallments >= item.TotalInstallments.Value) item.IsActive = false;

        await _db.SaveChangesAsync();
        return Ok(ApiResponse<object>.Ok(new
        {
            recurring = new
            {
                item.Id,
                item.Title,
                item.PaidInstallments,
                item.TotalInstallments,
                item.NextDueDate,
                item.IsActive
            }
        }, "Marked as paid"));
    }

    [HttpPost("{id:guid}/undo-paid")]
    [HasPermission(AppPermissions.RecurringManage)]
    public async Task<IActionResult> UndoPaid(Guid id)
    {
        var uid = _currentUser.UserId!.Value;
        var item = await _db.RecurringPayments.FirstOrDefaultAsync(r => r.Id == id && r.UserId == uid)
            ?? throw new NotFoundException("Recurring payment not found.");

        if (item.PaidInstallments > 0)
        {
            item.PaidInstallments -= 1;
            var baseDue = DateTime.SpecifyKind(item.NextDueDate, DateTimeKind.Utc);
            item.NextDueDate = item.Frequency switch
            {
                "weekly" => baseDue.AddDays(-7),
                "quarterly" => baseDue.AddMonths(-3),
                "yearly" => baseDue.AddYears(-1),
                _ => baseDue.AddMonths(-1)
            };
        }
        item.IsActive = true;

        await _db.SaveChangesAsync();
        return Ok(ApiResponse<object>.Ok(new
        {
            recurring = new
            {
                item.Id,
                item.Title,
                item.PaidInstallments,
                item.TotalInstallments,
                item.NextDueDate,
                item.IsActive
            }
        }, "Payment undone"));
    }

    [HttpPost("{id:guid}/toggle-pause")]
    [HasPermission(AppPermissions.RecurringManage)]
    public async Task<IActionResult> TogglePause(Guid id)
    {
        var uid = _currentUser.UserId!.Value;
        var item = await _db.RecurringPayments.FirstOrDefaultAsync(r => r.Id == id && r.UserId == uid && !r.IsDeleted)
            ?? throw new NotFoundException("Recurring payment not found.");

        if (item.TotalInstallments.HasValue && item.PaidInstallments >= item.TotalInstallments.Value)
            return BadRequest(ApiResponse<object>.Fail("Completed recurring bills cannot be paused or resumed."));

        item.IsActive = !item.IsActive;
        item.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();

        return Ok(ApiResponse<object>.Ok(new { item.Id, item.IsActive }, item.IsActive ? "Recurring bill resumed" : "Recurring bill paused"));
    }
}

[Authorize]
[ApiController]
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/groups")]
public class GroupsController : ControllerBase
{
    private readonly AppDbContext _db;
    private readonly ICurrentUserService _currentUser;
    private readonly IExpoPushService _expoPush;
    private readonly IEmailNotificationDispatcher _emailDispatcher;
    public GroupsController(AppDbContext db, ICurrentUserService currentUser, IExpoPushService expoPush, IEmailNotificationDispatcher emailDispatcher)
    {
        _db = db; _currentUser = currentUser; _expoPush = expoPush; _emailDispatcher = emailDispatcher;
    }

    [HttpGet]
    [HasPermission(AppPermissions.GroupsManage)]
    public async Task<IActionResult> GetMyGroups()
    {
        var uid = _currentUser.UserId!.Value;
        var groups = await _db.Groups
            .AsNoTracking()
            .Where(g => !g.IsDeleted && g.Members.Any(m => m.UserId == uid))
            .OrderByDescending(g => g.CreatedAt)
            .Select(g => new
            {
                g.Id,
                g.Name,
                g.Type,
                g.CreatedBy,
                g.SettleUpDate,
                g.SimplifyDebts,
                g.IsLocked,
                g.Whiteboard,
                g.BudgetPaise,
                g.BudgetCurrency,
                g.CreatedAt,
                Members = g.Members
                    .OrderBy(m => m.JoinedAt)
                    .Select(m => new
                    {
                        m.GroupId,
                        m.UserId,
                        m.Role,
                        m.JoinedAt,
                        FullName = m.User != null ? (m.User.FullName ?? m.User.PhoneNumber ?? m.User.Email) : null,
                        Email = m.User != null ? m.User.Email : null,
                        Phone = m.User != null ? m.User.PhoneNumber : null
                    })
                    .ToList()
            })
            .ToListAsync();
        return Ok(ApiResponse<object>.Ok(groups));
    }

    [HttpGet("{id:guid}")]
    [HasPermission(AppPermissions.GroupsManage)]
    public async Task<IActionResult> GetById(Guid id)
    {
        var uid = _currentUser.UserId!.Value;
        var group = await _db.Groups
            .AsNoTracking()
            .Where(g => g.Id == id && !g.IsDeleted && g.Members.Any(m => m.UserId == uid))
            .Select(g => new
            {
                g.Id,
                g.Name,
                g.Type,
                g.CreatedBy,
                g.SettleUpDate,
                g.SimplifyDebts,
                g.IsLocked,
                g.Whiteboard,
                g.BudgetPaise,
                g.BudgetCurrency,
                g.CreatedAt,
                Members = g.Members
                    .OrderBy(m => m.JoinedAt)
                    .Select(m => new
                    {
                        m.GroupId,
                        m.UserId,
                        m.Role,
                        m.JoinedAt,
                        FullName = m.User != null ? (m.User.FullName ?? m.User.PhoneNumber ?? m.User.Email) : null,
                        Email = m.User != null ? m.User.Email : null,
                        Phone = m.User != null ? m.User.PhoneNumber : null
                    })
                    .ToList()
            })
            .FirstOrDefaultAsync();
        if (group == null) return NotFound(ApiResponse<object>.Fail("Group not found."));
        return Ok(ApiResponse<object>.Ok(group));
    }

    [HttpPost]
    [HasPermission(AppPermissions.GroupsManage)]
    public async Task<IActionResult> Create(CreateGroupRequest req)
    {
        var uid = _currentUser.UserId!.Value;
        var candidateIds = (req.MemberIds ?? new List<Guid>()).Append(uid).Distinct().ToList();
        var validMemberIds = await _db.Users
            .Where(u => candidateIds.Contains(u.Id) && !u.IsDeleted)
            .Select(u => u.Id)
            .ToListAsync();

        var group = new Group
        {
            Name = req.Name.Trim(),
            Type = string.IsNullOrWhiteSpace(req.Type) ? "trip" : req.Type.Trim().ToLowerInvariant(),
            SettleUpDate = req.SettleUpDate,
            SimplifyDebts = req.SimplifyDebts,
            IsLocked = req.IsLocked,
            Whiteboard = string.IsNullOrWhiteSpace(req.Whiteboard) ? null : req.Whiteboard.Trim(),
            BudgetPaise = req.BudgetPaise is > 0 ? req.BudgetPaise : null,
            BudgetCurrency = req.BudgetPaise is > 0
                ? (string.IsNullOrWhiteSpace(req.BudgetCurrency) ? "INR" : req.BudgetCurrency.Trim().ToUpperInvariant())
                : null,
            Members = validMemberIds.Select(mId => new GroupMember
            {
                UserId = mId,
                Role = mId == uid ? "admin" : "member"
            }).ToList()
        };
        _db.Groups.Add(group);
        if (!string.IsNullOrWhiteSpace(group.Whiteboard))
        {
            var actorName = await _db.Users
                .Where(u => u.Id == uid)
                .Select(u => u.FullName ?? u.Email ?? "Member")
                .FirstOrDefaultAsync() ?? "Member";
            _db.GroupWhiteboardHistories.Add(new GroupWhiteboardHistory
            {
                GroupId = group.Id,
                PreviousContent = null,
                NewContent = group.Whiteboard,
                ChangedByUserId = uid,
                ChangedByName = actorName,
                ChangedAt = DateTime.UtcNow,
                Source = string.IsNullOrWhiteSpace(req.WhiteboardSource) ? "group_create" : req.WhiteboardSource.Trim()
            });
        }
        await _db.SaveChangesAsync();

        var otherMemberIds = validMemberIds.Where(mId => mId != uid).ToList();
        if (otherMemberIds.Count > 0)
        {
            var actorName = await _db.Users
                .AsNoTracking()
                .Where(u => u.Id == uid)
                .Select(u => u.FullName ?? u.Email ?? "Someone")
                .FirstOrDefaultAsync() ?? "Someone";
            var tokens = await _db.Users
                .AsNoTracking()
                .Where(u => otherMemberIds.Contains(u.Id) && u.ExpoPushToken != null)
                .Select(u => u.ExpoPushToken!)
                .ToListAsync();
            if (tokens.Count > 0)
            {
                await _expoPush.SendToUsersAsync(
                    tokens,
                    $"Added to {group.Name}",
                    $"{actorName} added you to the group \"{group.Name}\".",
                    "groups",
                    new { route = $"/groups/{group.Id}" });
            }
            await _emailDispatcher.NotifyUsersByPreferenceAsync(
                otherMemberIds,
                s => s.AddedToGroup,
                $"You were added to {group.Name}",
                $"Added to {group.Name}",
                $"{actorName} added you to the group \"{group.Name}\" on Split Wisely.");
        }

        return Ok(ApiResponse<object>.Ok(new
        {
            group.Id,
            group.Name,
            group.Type,
            group.CreatedBy,
            group.SettleUpDate,
            group.SimplifyDebts,
            group.IsLocked,
            group.Whiteboard,
            group.CreatedAt
        }, "Group created"));
    }

    [HttpPut("{id:guid}")]
    [HasPermission(AppPermissions.GroupsManage)]
    public async Task<IActionResult> Update(Guid id, UpdateGroupRequest req)
    {
        var uid = _currentUser.UserId!.Value;
        var group = await _db.Groups
            .Include(g => g.Members)
            .FirstOrDefaultAsync(g => g.Id == id && !g.IsDeleted);

        if (group == null)
            return NotFound(ApiResponse<object>.Fail("Group not found."));

        var isMember = group.Members.Any(m => m.UserId == uid);
        if (!isMember)
            return Forbid();

        var isCreator = group.CreatedBy == uid ||
            group.Members.Any(m => m.UserId == uid && m.Role == "admin");

        if (req.IsLocked.HasValue && req.IsLocked.Value != group.IsLocked && !isCreator)
            return StatusCode(403, ApiResponse<object>.Fail("Only the group creator can lock or unlock this group."));

        var prevName = group.Name;
        var prevType = group.Type;
        var prevSettleUpDate = group.SettleUpDate;
        var prevSimplifyDebts = group.SimplifyDebts;
        var prevIsLocked = group.IsLocked;
        var prevWhiteboard = group.Whiteboard;

        if (!string.IsNullOrWhiteSpace(req.Name))
            group.Name = req.Name.Trim();

        if (!string.IsNullOrWhiteSpace(req.Type))
            group.Type = req.Type.Trim().ToLowerInvariant();

        if (req.SettleUpDate.HasValue)
            group.SettleUpDate = req.SettleUpDate.Value;

        if (req.SimplifyDebts.HasValue)
            group.SimplifyDebts = req.SimplifyDebts.Value;

        if (req.IsLocked.HasValue)
            group.IsLocked = req.IsLocked.Value;

        if (req.ClearBudget == true || (req.BudgetPaise.HasValue && req.BudgetPaise.Value <= 0))
        {
            group.BudgetPaise = null;
            group.BudgetCurrency = null;
            group.BudgetAlert80Sent = false;
            group.BudgetAlert100Sent = false;
        }
        else if (req.BudgetPaise.HasValue && req.BudgetPaise.Value > 0)
        {
            var nextCurr = string.IsNullOrWhiteSpace(req.BudgetCurrency)
                ? (group.BudgetCurrency ?? "INR")
                : req.BudgetCurrency.Trim().ToUpperInvariant();
            if (group.BudgetPaise != req.BudgetPaise.Value || !string.Equals(group.BudgetCurrency, nextCurr, StringComparison.OrdinalIgnoreCase))
            {
                group.BudgetPaise = req.BudgetPaise.Value;
                group.BudgetCurrency = nextCurr;
                group.BudgetAlert80Sent = false;
                group.BudgetAlert100Sent = false;
            }
        }

        if (req.Whiteboard != null)
        {
            var previousWhiteboard = group.Whiteboard;
            var nextWhiteboard = string.IsNullOrWhiteSpace(req.Whiteboard) ? null : req.Whiteboard.Trim();
            if (!string.Equals(previousWhiteboard ?? string.Empty, nextWhiteboard ?? string.Empty, StringComparison.Ordinal))
            {
                group.Whiteboard = nextWhiteboard;
                var actorName = await _db.Users
                    .Where(u => u.Id == uid)
                    .Select(u => u.FullName ?? u.Email ?? "Member")
                    .FirstOrDefaultAsync() ?? "Member";
                _db.GroupWhiteboardHistories.Add(new GroupWhiteboardHistory
                {
                    GroupId = group.Id,
                    PreviousContent = previousWhiteboard,
                    NewContent = nextWhiteboard,
                    ChangedByUserId = uid,
                    ChangedByName = actorName,
                    ChangedAt = DateTime.UtcNow,
                    Source = string.IsNullOrWhiteSpace(req.WhiteboardSource) ? "group_details_whiteboard" : req.WhiteboardSource.Trim()
                });
            }
        }

        if (req.MemberIds != null)
        {
            var creatorId = group.CreatedBy ?? uid;
            var desiredIds = req.MemberIds.Append(creatorId).Distinct().ToList();
            var validDesiredIds = await _db.Users
                .Where(u => desiredIds.Contains(u.Id) && !u.IsDeleted)
                .Select(u => u.Id)
                .ToListAsync();

            var validSet = validDesiredIds.ToHashSet();
            var existingSet = group.Members.Select(m => m.UserId).ToHashSet();

            var toRemove = group.Members.Where(m => m.UserId != creatorId && !validSet.Contains(m.UserId)).ToList();
            if (toRemove.Count > 0)
                _db.GroupMembers.RemoveRange(toRemove);

            foreach (var newMemberId in validSet.Except(existingSet))
            {
                group.Members.Add(new GroupMember
                {
                    GroupId = group.Id,
                    UserId = newMemberId,
                    Role = "member"
                });
            }
        }

        await _db.SaveChangesAsync();

        try
        {
            var actorName = await _db.Users.AsNoTracking()
                .Where(u => u.Id == uid)
                .Select(u => u.FullName ?? u.Email ?? "Someone")
                .FirstOrDefaultAsync() ?? "Someone";

            var settleDateChanged = req.SettleUpDate.HasValue && req.SettleUpDate.Value != prevSettleUpDate;
            var lockChanged = req.IsLocked.HasValue && req.IsLocked.Value != prevIsLocked;
            var whiteboardChanged = !string.Equals(prevWhiteboard ?? string.Empty, group.Whiteboard ?? string.Empty, StringComparison.Ordinal);
            var nameChanged = !string.Equals(prevName, group.Name, StringComparison.Ordinal);
            var typeChanged = !string.Equals(prevType, group.Type, StringComparison.OrdinalIgnoreCase);
            var simplifyChanged = req.SimplifyDebts.HasValue && req.SimplifyDebts.Value != prevSimplifyDebts;

            string? pushTitle = null;
            string? pushBody = null;
            if (lockChanged)
            {
                pushTitle = group.IsLocked ? $"Group locked: {group.Name}" : $"Group unlocked: {group.Name}";
                pushBody = $"{actorName} {(group.IsLocked ? "locked" : "unlocked")} {group.Name}.";
            }
            else if (settleDateChanged)
            {
                pushTitle = $"Settle-by date in {group.Name}";
                pushBody = $"{actorName} set the settle-by date to {group.SettleUpDate!.Value:dd MMM yyyy}.";
            }
            else if (whiteboardChanged)
            {
                pushTitle = $"Whiteboard updated in {group.Name}";
                pushBody = $"{actorName} updated the whiteboard in {group.Name}.";
            }
            else if (nameChanged)
            {
                pushTitle = $"Group renamed: {group.Name}";
                pushBody = $"{actorName} renamed \"{prevName}\" to \"{group.Name}\".";
            }
            else if (simplifyChanged || typeChanged)
            {
                pushTitle = $"Group settings updated: {group.Name}";
                pushBody = simplifyChanged
                    ? $"{actorName} turned Simplify Debts {(group.SimplifyDebts ? "ON" : "OFF")} in {group.Name}."
                    : $"{actorName} updated settings for {group.Name}.";
            }

            if (pushTitle != null && pushBody != null)
            {
                var tokens = await _db.GroupMembers.AsNoTracking()
                    .Where(gm => gm.GroupId == group.Id && gm.UserId != uid && gm.User.ExpoPushToken != null)
                    .Select(gm => gm.User.ExpoPushToken!)
                    .Distinct()
                    .ToListAsync();
                if (tokens.Count > 0)
                {
                    await _expoPush.SendToUsersAsync(tokens, pushTitle, pushBody, "groups", new { route = $"/groups/{group.Id}" });
                }
            }
        }
        catch { }

        return Ok(ApiResponse<object>.Ok(new
        {
            group.Id,
            group.Name,
            group.Type,
            group.CreatedBy,
            group.SettleUpDate,
            group.SimplifyDebts,
            group.IsLocked,
            group.Whiteboard,
            group.UpdatedAt
        }, "Group updated"));
    }

    [HttpGet("{id:guid}/whiteboard-history")]
    public async Task<IActionResult> GetWhiteboardHistory(Guid id)
    {
        var uid = _currentUser.UserId!.Value;
        var isMember = await _db.GroupMembers.AnyAsync(m => m.GroupId == id && m.UserId == uid);
        if (!isMember)
            return Forbid();

        var history = await _db.GroupWhiteboardHistories
            .AsNoTracking()
            .Where(h => h.GroupId == id)
            .OrderByDescending(h => h.ChangedAt)
            .Select(h => new
            {
                h.Id,
                h.GroupId,
                h.PreviousContent,
                h.NewContent,
                h.ChangedByUserId,
                h.ChangedByName,
                h.ChangedAt,
                h.Source
            })
            .ToListAsync();

        return Ok(ApiResponse<object>.Ok(history));
    }

    public record AddGroupMembersRequest(List<Guid> MemberIds);

    [HttpPost("{id:guid}/members")]
    [HasPermission(AppPermissions.GroupsManage)]
    public async Task<IActionResult> AddMembers(Guid id, AddGroupMembersRequest req)
    {
        var uid = _currentUser.UserId!.Value;
        var group = await _db.Groups.Include(g => g.Members).FirstOrDefaultAsync(g => g.Id == id && !g.IsDeleted);
        if (group == null) return NotFound(ApiResponse<object>.Fail("Group not found."));
        if (!group.Members.Any(m => m.UserId == uid)) return Forbid();

        var existingIds = group.Members.Select(m => m.UserId).ToHashSet();
        var candidateIds = (req.MemberIds ?? new List<Guid>()).Distinct().Where(mid => !existingIds.Contains(mid)).ToList();

        if (candidateIds.Count > 0)
        {
            var validUserIds = await _db.Users
                .Where(u => candidateIds.Contains(u.Id) && !u.IsDeleted)
                .Select(u => u.Id)
                .ToListAsync();

            foreach (var memberId in validUserIds)
            {
                group.Members.Add(new GroupMember { GroupId = group.Id, UserId = memberId, Role = "member" });
            }

            if (validUserIds.Count > 0)
            {
                await _db.SaveChangesAsync();
                var addedOtherIds = validUserIds.Where(mId => mId != uid).ToList();
                if (addedOtherIds.Count > 0)
                {
                    var actorName = await _db.Users
                        .AsNoTracking()
                        .Where(u => u.Id == uid)
                        .Select(u => u.FullName ?? u.Email ?? "Someone")
                        .FirstOrDefaultAsync() ?? "Someone";
                    var tokens = await _db.Users
                        .AsNoTracking()
                        .Where(u => addedOtherIds.Contains(u.Id) && u.ExpoPushToken != null)
                        .Select(u => u.ExpoPushToken!)
                        .ToListAsync();
                    if (tokens.Count > 0)
                    {
                        await _expoPush.SendToUsersAsync(
                            tokens,
                            $"Added to {group.Name}",
                            $"{actorName} added you to the group \"{group.Name}\".",
                            "groups",
                            new { route = $"/groups/{group.Id}" });
                    }
                    await _emailDispatcher.NotifyUsersByPreferenceAsync(
                        addedOtherIds,
                        s => s.AddedToGroup,
                        $"You were added to {group.Name}",
                        $"Added to {group.Name}",
                        $"{actorName} added you to the group \"{group.Name}\" on Split Wisely.");
                }
            }
        }

        return Ok(ApiResponse<object>.Ok(new { group.Id, MemberCount = group.Members.Count }, "Members added"));
    }

    [HttpPost("{id:guid}/join")]
    public async Task<IActionResult> JoinViaLink(Guid id)
    {
        var uid = _currentUser.UserId!.Value;
        var group = await _db.Groups.Include(g => g.Members).FirstOrDefaultAsync(g => g.Id == id && !g.IsDeleted);
        if (group == null) return NotFound(ApiResponse<object>.Fail("Group not found."));

        if (!group.Members.Any(m => m.UserId == uid))
        {
            group.Members.Add(new GroupMember { GroupId = group.Id, UserId = uid, Role = "member" });
            await _db.SaveChangesAsync();
        }

        return Ok(ApiResponse<object>.Ok(new { group.Id, group.Name, MemberCount = group.Members.Count }, "Joined group"));
    }

    [HttpPost("{id:guid}/share-link")]
    [HasPermission(AppPermissions.GroupsManage)]
    public async Task<IActionResult> GetOrCreateShareLink(Guid id)
    {
        var uid = _currentUser.UserId!.Value;
        var group = await _db.Groups.Include(g => g.Members).FirstOrDefaultAsync(g => g.Id == id && !g.IsDeleted);
        if (group == null) return NotFound(ApiResponse<object>.Fail("Group not found."));
        if (!group.Members.Any(m => m.UserId == uid)) return Forbid();

        if (string.IsNullOrWhiteSpace(group.ShareToken))
        {
            var bytes = System.Security.Cryptography.RandomNumberGenerator.GetBytes(12);
            group.ShareToken = Convert.ToBase64String(bytes)
                .Replace("+", "-")
                .Replace("/", "_")
                .TrimEnd('=');
            await _db.SaveChangesAsync();
        }

        var baseUrl = $"{Request.Scheme}://{Request.Host}";
        var guestViewUrl = $"{baseUrl}/g/{group.ShareToken}";
        var joinUrl = $"{baseUrl}/join?groupId={group.Id}";
        return Ok(ApiResponse<object>.Ok(new { group.ShareToken, guestViewUrl, joinUrl }));
    }

    [HttpDelete("{id:guid}/share-link")]
    [HasPermission(AppPermissions.GroupsManage)]
    public async Task<IActionResult> RevokeShareLink(Guid id)
    {
        var uid = _currentUser.UserId!.Value;
        var group = await _db.Groups.Include(g => g.Members).FirstOrDefaultAsync(g => g.Id == id && !g.IsDeleted);
        if (group == null) return NotFound(ApiResponse<object>.Fail("Group not found."));
        if (!group.Members.Any(m => m.UserId == uid)) return Forbid();

        group.ShareToken = null;
        await _db.SaveChangesAsync();
        return Ok(ApiResponse<object>.Ok(new { revoked = true }, "Guest view link disabled"));
    }

    [HttpDelete("{id:guid}")]
    [HasPermission(AppPermissions.GroupsManage)]
    public async Task<IActionResult> Delete(Guid id)
    {
        var uid = _currentUser.UserId!.Value;
        var group = await _db.Groups.Include(g => g.Members).FirstOrDefaultAsync(g => g.Id == id && !g.IsDeleted);
        if (group == null) return NotFound(ApiResponse<object>.Fail("Group not found."));
        if (!group.Members.Any(m => m.UserId == uid)) return Forbid();

        var hasActiveExpenses = await _db.Expenses.AnyAsync(e => e.GroupId == id && !e.IsDeleted);
        if (hasActiveExpenses)
            return BadRequest(ApiResponse<object>.Fail("Cannot delete a group with active expenses."));

        group.IsDeleted = true;
        group.DeletedAt = DateTime.UtcNow;
        group.DeletedBy = uid;

        await _db.SaveChangesAsync();
        return Ok(ApiResponse<object>.Ok(new { id }, "Group deleted"));
    }
}

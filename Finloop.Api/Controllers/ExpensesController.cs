using System.Globalization;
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
using FluentValidation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Finloop.Api.Controllers;

[Authorize]
[ApiController]
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/[controller]")]
public class ExpensesController : ControllerBase
{
    private readonly AppDbContext _db;
    private readonly ICurrentUserService _currentUser;
    private readonly IValidator<CreateExpenseRequest> _validator;
    private readonly IExpoPushService _expoPush;
    private readonly IEmailNotificationDispatcher _emailDispatcher;

    public ExpensesController(AppDbContext db, ICurrentUserService currentUser, IValidator<CreateExpenseRequest> validator, IExpoPushService expoPush, IEmailNotificationDispatcher emailDispatcher)
    {
        _db = db; _currentUser = currentUser; _validator = validator; _expoPush = expoPush; _emailDispatcher = emailDispatcher;
    }

    [HttpGet]
    [HasPermission(AppPermissions.ExpensesRead)]
    public async Task<ActionResult<ApiResponse<PagedResult<Expense>>>> GetAll(
        [FromQuery] PagedQuery query,
        [FromQuery] Guid? groupId,
        [FromQuery] int? year,
        [FromQuery] int? month,
        [FromQuery] string? category,
        [FromQuery] DateTime? from,
        [FromQuery] DateTime? to,
        [FromQuery] bool? personalOnly)
    {
        var uid = _currentUser.UserId!.Value;
        var memberGroupIds = await _db.GroupMembers
            .AsNoTracking()
            .Where(gm => gm.UserId == uid)
            .Select(gm => gm.GroupId)
            .ToListAsync();

        var q = _db.Expenses.Include(e => e.Splits).AsNoTracking()
            .Where(e =>
                e.CreatedBy == uid ||
                e.PaidByUserId == uid ||
                e.Splits.Any(s => s.UserId == uid) ||
                (e.GroupId.HasValue && memberGroupIds.Contains(e.GroupId.Value)));

        if (personalOnly == true) q = q.Where(e => e.GroupId == null && e.Splits.Count <= 1);
        if (groupId.HasValue) q = q.Where(e => e.GroupId == groupId.Value);
        if (year.HasValue) q = q.Where(e => e.ExpenseDate.Year == year.Value);
        if (month.HasValue) q = q.Where(e => e.ExpenseDate.Month == month.Value);
        if (from.HasValue)
        {
            var fromUtc = from.Value.Kind == DateTimeKind.Unspecified
                ? DateTime.SpecifyKind(from.Value, DateTimeKind.Utc)
                : from.Value.ToUniversalTime();
            q = q.Where(e => e.ExpenseDate >= fromUtc);
        }
        if (to.HasValue)
        {
            var toUtc = to.Value.Kind == DateTimeKind.Unspecified
                ? DateTime.SpecifyKind(to.Value, DateTimeKind.Utc)
                : to.Value.ToUniversalTime();
            q = q.Where(e => e.ExpenseDate <= toUtc);
        }
        if (!string.IsNullOrWhiteSpace(category)) q = q.Where(e => e.Category == category);
        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            var term = query.Search.Trim().ToLower();
            q = q.Where(e => e.Title.ToLower().Contains(term) || (e.Notes != null && e.Notes.ToLower().Contains(term)));
        }

        q = query.SortBy?.ToLowerInvariant() switch
        {
            "amount" => query.SortDesc ? q.OrderByDescending(e => e.AmountPaise) : q.OrderBy(e => e.AmountPaise),
            _ => query.SortDesc ? q.OrderByDescending(e => e.ExpenseDate) : q.OrderBy(e => e.ExpenseDate)
        };

        var total = await q.CountAsync();
        var items = await q.Skip((query.Page - 1) * query.PageSize).Take(query.PageSize).ToListAsync();

        var expenseIds = items.Select(e => e.Id).ToList();
        var receiptCounts = await _db.ExpenseReceipts
            .AsNoTracking()
            .Where(r => expenseIds.Contains(r.ExpenseId))
            .GroupBy(r => r.ExpenseId)
            .Select(g => new { ExpenseId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.ExpenseId, x => x.Count);

        foreach (var item in items)
        {
            item.ReceiptCount = receiptCounts.TryGetValue(item.Id, out var c) ? c : 0;
            item.ReceiptUris = new List<string>();
        }

        return Ok(ApiResponse<PagedResult<Expense>>.Ok(new PagedResult<Expense> { Items = items, Page = query.Page, PageSize = query.PageSize, TotalCount = total }));
    }

    [HttpGet("{id:guid}")]
    [HasPermission(AppPermissions.ExpensesRead)]
    public async Task<ActionResult<ApiResponse<Expense>>> GetById(Guid id)
    {
        var uid = _currentUser.UserId!.Value;
        var expense = await _db.Expenses
            .Include(e => e.Splits)
            .Include(e => e.Receipts)
            .AsNoTracking()
            .FirstOrDefaultAsync(e => e.Id == id && (e.CreatedBy == uid || e.PaidByUserId == uid || e.Splits.Any(s => s.UserId == uid)))
            ?? throw new NotFoundException("Expense not found.");

        var uris = expense.Receipts
            .OrderBy(r => r.CreatedAt)
            .Select(r => r.Uri)
            .ToList();

        expense.ReceiptUris = uris;
        expense.ReceiptCount = uris.Count;
        expense.Receipts = new List<ExpenseReceipt>();

        return Ok(ApiResponse<Expense>.Ok(expense));
    }

    [HttpPost]
    [HasPermission(AppPermissions.ExpensesWrite)]
    public async Task<ActionResult<ApiResponse<Expense>>> Create(CreateExpenseRequest req)
    {
        var validation = await _validator.ValidateAsync(req);
        if (!validation.IsValid) return BadRequest(ApiResponse<Expense>.Fail("Validation failed", validation.ToDictionary()));

        var uid = _currentUser.UserId!.Value;
        if (req.GroupId.HasValue)
        {
            var group = await _db.Groups.AsNoTracking().FirstOrDefaultAsync(g => g.Id == req.GroupId.Value && !g.IsDeleted);
            if (group != null)
            {
                if (group.IsLocked)
                    return StatusCode(403, ApiResponse<Expense>.Fail("This group is locked. Unlock the group to add or edit expenses."));
                var memberCount = await _db.GroupMembers.CountAsync(gm => gm.GroupId == req.GroupId.Value);
                if (memberCount <= 1)
                    return BadRequest(ApiResponse<Expense>.Fail("Add at least one other member to this group before adding an expense."));
            }
        }
        var idemKey = Request.Headers["Idempotency-Key"].FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(idemKey))
        {
            var existingRecord = await _db.IdempotencyRecords.FirstOrDefaultAsync(i => i.UserId == uid && i.IdempotencyKey == idemKey && i.ExpiresAt > DateTime.UtcNow);
            if (existingRecord != null) return StatusCode(existingRecord.StatusCode, existingRecord.ResponseBody);
        }

        var incomingUris = (req.ReceiptUris ?? new List<string>())
            .Where(u => !string.IsNullOrWhiteSpace(u))
            .ToList();
        if (incomingUris.Count > 5)
            return BadRequest(ApiResponse<Expense>.Fail("You can upload up to 5 photos per expense."));

        var expense = new Expense
        {
            GroupId = req.GroupId,
            PaidByUserId = req.PaidByUserId == Guid.Empty ? uid : req.PaidByUserId,
            Title = req.Title.Trim(),
            Category = req.Category,
            AmountPaise = req.AmountPaise,
            Currency = req.Currency.ToUpperInvariant(),
            ExpenseDate = req.ExpenseDate,
            Notes = req.Notes,
            Receipts = incomingUris.Select(uri => new ExpenseReceipt { Uri = uri }).ToList(),
            Splits = (req.Splits ?? new List<ExpenseSplitDto>()).Select(s => new ExpenseSplit { UserId = s.UserId, OwedPaise = s.OwedPaise, PaidPaise = s.PaidPaise }).ToList()
        };

        _db.Expenses.Add(expense);
        await _db.SaveChangesAsync();

        _db.ChangeTracker.Clear();

        expense.ReceiptUris = incomingUris;
        expense.ReceiptCount = incomingUris.Count;
        expense.Receipts = new List<ExpenseReceipt>();

        if (!string.IsNullOrWhiteSpace(idemKey))
        {
            _db.IdempotencyRecords.Add(new IdempotencyRecord
            {
                IdempotencyKey = idemKey, UserId = uid, RequestPath = Request.Path, StatusCode = 200,
                ResponseBody = System.Text.Json.JsonSerializer.Serialize(ApiResponse<Expense>.Ok(expense, "Expense created"), new System.Text.Json.JsonSerializerOptions { ReferenceHandler = System.Text.Json.Serialization.ReferenceHandler.IgnoreCycles }),
                ExpiresAt = DateTime.UtcNow.AddHours(24)
            });
            await _db.SaveChangesAsync();
        }

        if (expense.GroupId.HasValue)
        {
            var actorName = await _db.Users.AsNoTracking()
                .Where(u => u.Id == uid)
                .Select(u => u.FullName ?? u.Email ?? "Someone")
                .FirstOrDefaultAsync() ?? "Someone";
            var major = (expense.AmountPaise / 100m).ToString("0.##");
            await NotifyGroupMembersAsync(
                expense.GroupId,
                uid,
                "Expense Added",
                $"{actorName} added \"{expense.Title}\" ({expense.Currency} {major})",
                expense.Id,
                isEditOrDelete: false,
                ticket: new ExpenseTicketDetails(
                    expense.Title,
                    expense.Currency,
                    expense.AmountPaise,
                    expense.Category,
                    expense.ExpenseDate,
                    expense.Notes,
                    expense.ReceiptCount,
                    "Added"));
            await CheckGroupBudgetAlertsAsync(expense.GroupId, expense.Currency);
        }

        return Ok(ApiResponse<Expense>.Ok(expense, "Expense created"));
    }

    [HttpPut("{id:guid}")]
    [HasPermission(AppPermissions.ExpensesWrite)]
    public async Task<ActionResult<ApiResponse<Expense>>> Update(Guid id, CreateExpenseRequest req)
    {
        var validation = await _validator.ValidateAsync(req);
        if (!validation.IsValid) return BadRequest(ApiResponse<Expense>.Fail("Validation failed", validation.ToDictionary()));

        var uid = _currentUser.UserId!.Value;
        if (req.GroupId.HasValue)
        {
            var group = await _db.Groups.AsNoTracking().FirstOrDefaultAsync(g => g.Id == req.GroupId.Value && !g.IsDeleted);
            if (group != null)
            {
                if (group.IsLocked)
                    return StatusCode(403, ApiResponse<Expense>.Fail("This group is locked. Unlock the group to add or edit expenses."));
                var memberCount = await _db.GroupMembers.CountAsync(gm => gm.GroupId == req.GroupId.Value);
                if (memberCount <= 1)
                    return BadRequest(ApiResponse<Expense>.Fail("Add at least one other member to this group before adding an expense."));
            }
        }

        var expense = await _db.Expenses
            .FirstOrDefaultAsync(e => e.Id == id && (e.CreatedBy == uid || e.PaidByUserId == uid))
            ?? throw new NotFoundException("Expense not found.");

        var oldTitle = expense.Title;
        var oldAmountPaise = expense.AmountPaise;
        var oldCurrency = expense.Currency;
        var oldCategory = expense.Category;
        var oldDate = expense.ExpenseDate;

        expense.GroupId = req.GroupId;
        expense.PaidByUserId = req.PaidByUserId == Guid.Empty ? uid : req.PaidByUserId;
        expense.Title = req.Title.Trim();
        expense.Category = req.Category;
        expense.AmountPaise = req.AmountPaise;
        expense.Currency = req.Currency.ToUpperInvariant();
        expense.ExpenseDate = req.ExpenseDate;
        expense.Notes = req.Notes;

        await _db.ExpenseSplits.Where(s => s.ExpenseId == expense.Id).ExecuteDeleteAsync();
        var newSplits = (req.Splits ?? new List<ExpenseSplitDto>())
            .Select(s => new ExpenseSplit
            {
                ExpenseId = expense.Id,
                UserId = s.UserId,
                OwedPaise = s.OwedPaise,
                PaidPaise = s.PaidPaise
            })
            .ToList();
        if (newSplits.Count > 0)
        {
            _db.ExpenseSplits.AddRange(newSplits);
        }

        List<string> activeUris;
        if (req.ReceiptUris != null)
        {
            activeUris = req.ReceiptUris.Where(u => !string.IsNullOrWhiteSpace(u)).ToList();
            if (activeUris.Count > 5)
                return BadRequest(ApiResponse<Expense>.Fail("You can upload up to 5 photos per expense."));
            await _db.ExpenseReceipts.Where(r => r.ExpenseId == expense.Id).ExecuteDeleteAsync();
            if (activeUris.Count > 0)
            {
                _db.ExpenseReceipts.AddRange(activeUris.Select(uri => new ExpenseReceipt { ExpenseId = expense.Id, Uri = uri }));
            }
        }
        else
        {
            activeUris = await _db.ExpenseReceipts
                .AsNoTracking()
                .Where(r => r.ExpenseId == expense.Id)
                .OrderBy(r => r.CreatedAt)
                .Select(r => r.Uri)
                .ToListAsync();
        }

        await _db.SaveChangesAsync();

        _db.ChangeTracker.Clear();

        expense.Splits = newSplits;
        expense.ReceiptUris = activeUris;
        expense.ReceiptCount = activeUris.Count;
        expense.Receipts = new List<ExpenseReceipt>();

        if (expense.GroupId.HasValue)
        {
            var changes = new List<string>();
            if (!string.Equals(oldTitle, expense.Title, StringComparison.Ordinal))
                changes.Add($"Title: \"{oldTitle}\" -> \"{expense.Title}\"");
            if (oldAmountPaise != expense.AmountPaise || !string.Equals(oldCurrency, expense.Currency, StringComparison.OrdinalIgnoreCase))
                changes.Add($"Amount: {oldCurrency} {(oldAmountPaise / 100m):0.##} -> {expense.Currency} {(expense.AmountPaise / 100m):0.##}");
            if (!string.Equals(oldCategory, expense.Category, StringComparison.OrdinalIgnoreCase))
                changes.Add($"Category: {oldCategory} -> {expense.Category}");
            if (oldDate.Date != expense.ExpenseDate.Date)
                changes.Add($"Date: {oldDate:dd MMM yyyy} -> {expense.ExpenseDate:dd MMM yyyy}");
            var changesSummary = changes.Count > 0 ? string.Join("; ", changes) : null;

            var major = (expense.AmountPaise / 100m).ToString("0.##");
            await NotifyGroupMembersAsync(
                expense.GroupId,
                uid,
                "Expense Updated",
                $"\"{expense.Title}\" ({expense.Currency} {major}) was updated.",
                expense.Id,
                isEditOrDelete: true,
                ticket: new ExpenseTicketDetails(
                    expense.Title,
                    expense.Currency,
                    expense.AmountPaise,
                    expense.Category,
                    expense.ExpenseDate,
                    expense.Notes,
                    expense.ReceiptCount,
                    "Updated",
                    changesSummary));
            await CheckGroupBudgetAlertsAsync(expense.GroupId, expense.Currency);
        }

        return Ok(ApiResponse<Expense>.Ok(expense, "Expense updated"));
    }

    [HttpDelete("{id:guid}")]
    [HasPermission(AppPermissions.ExpensesWrite)]
    public async Task<ActionResult<ApiResponse<object>>> Delete(Guid id)
    {
        var uid = _currentUser.UserId!.Value;
        var expense = await _db.Expenses.FirstOrDefaultAsync(e => e.Id == id && e.CreatedBy == uid) ?? throw new NotFoundException("Expense not found.");
        var deletedGroupId = expense.GroupId;
        var deletedTitle = expense.Title;
        var deletedCurrency = expense.Currency;
        var deletedPaise = expense.AmountPaise;
        var deletedCategory = expense.Category;
        var deletedDate = expense.ExpenseDate;
        var deletedNotes = expense.Notes;
        var deletedReceiptCount = await _db.ExpenseReceipts.AsNoTracking().CountAsync(r => r.ExpenseId == expense.Id);
        _db.Expenses.Remove(expense);
        await _db.SaveChangesAsync();

        if (deletedGroupId.HasValue)
        {
            var major = (deletedPaise / 100m).ToString("0.##");
            await NotifyGroupMembersAsync(
                deletedGroupId,
                uid,
                "Expense Deleted",
                $"\"{deletedTitle}\" ({deletedCurrency} {major}) was removed.",
                isEditOrDelete: true,
                ticket: new ExpenseTicketDetails(
                    deletedTitle,
                    deletedCurrency,
                    deletedPaise,
                    deletedCategory,
                    deletedDate,
                    deletedNotes,
                    deletedReceiptCount,
                    "Deleted"));
        }

        return Ok(ApiResponse<object>.Ok(new { }, "Expense deleted"));
    }

    private sealed record ExpenseTicketDetails(
        string Title,
        string Currency,
        long AmountPaise,
        string Category,
        DateTime ExpenseDate,
        string? Notes,
        int ReceiptCount,
        string ActionLabel,
        string? ChangesSummary = null);

    private async Task NotifyGroupMembersAsync(
        Guid? groupId,
        Guid actorId,
        string title,
        string body,
        Guid? expenseId = null,
        bool isEditOrDelete = false,
        ExpenseTicketDetails? ticket = null)
    {
        if (!groupId.HasValue) return;
        try
        {
            var members = await _db.GroupMembers.AsNoTracking()
                .Where(gm => gm.GroupId == groupId.Value && gm.UserId != actorId)
                .Select(gm => new { gm.UserId, gm.User.ExpoPushToken })
                .ToListAsync();

            var tokens = members
                .Where(m => !string.IsNullOrWhiteSpace(m.ExpoPushToken))
                .Select(m => m.ExpoPushToken!)
                .Distinct()
                .ToList();
            if (tokens.Count > 0)
            {
                await _expoPush.SendToUsersAsync(tokens, title, body, "expenses", new { route = $"/groups/{groupId.Value}", expenseId });
            }

            var memberIds = members.Select(m => m.UserId).Distinct().ToList();
            if (memberIds.Count > 0)
            {
                var groupName = await _db.Groups.AsNoTracking()
                    .Where(g => g.Id == groupId.Value)
                    .Select(g => g.Name)
                    .FirstOrDefaultAsync() ?? "Shared Group";
                var actorName = await _db.Users.AsNoTracking()
                    .Where(u => u.Id == actorId)
                    .Select(u => u.FullName ?? u.Email ?? "Someone")
                    .FirstOrDefaultAsync() ?? "Someone";

                var emailSubject = $"Split Wisely · {groupName}: {title}";
                var emailHeadline = $"{title} in {groupName}";
                var emailBody = body;

                if (ticket != null)
                {
                    var culture = string.Equals(ticket.Currency, "INR", StringComparison.OrdinalIgnoreCase)
                        ? CultureInfo.GetCultureInfo("en-IN")
                        : CultureInfo.GetCultureInfo("en-US");
                    var major = (ticket.AmountPaise / 100m).ToString("#,##0.00", culture);
                    var lines = new List<string>
                    {
                        $"Group: {groupName}",
                        $"Status: {ticket.ActionLabel} by {actorName}",
                        $"Expense: {ticket.Title}",
                        $"Amount: {ticket.Currency} {major}",
                        $"Category: {ticket.Category}",
                        $"Date: {ticket.ExpenseDate:dd MMM yyyy}",
                    };
                    if (!string.IsNullOrWhiteSpace(ticket.ChangesSummary))
                        lines.Add($"Changes: {ticket.ChangesSummary}");
                    if (!string.IsNullOrWhiteSpace(ticket.Notes))
                        lines.Add($"Notes: {ticket.Notes}");
                    if (ticket.ReceiptCount > 0)
                        lines.Add($"Receipts: {ticket.ReceiptCount} {(ticket.ReceiptCount == 1 ? "receipt" : "receipts")} attached");
                    emailBody = string.Join("\n", lines);
                }

                await _emailDispatcher.NotifyUsersByPreferenceAsync(
                    memberIds,
                    s => isEditOrDelete ? s.ExpenseEditedOrDeleted : s.ExpenseAdded,
                    emailSubject,
                    emailHeadline,
                    emailBody);
            }
        }
        catch { }
    }

    private async Task CheckGroupBudgetAlertsAsync(Guid? groupId, string expenseCurrency)
    {
        if (!groupId.HasValue) return;
        try
        {
            var group = await _db.Groups
                .Include(g => g.Members)
                .ThenInclude(m => m.User)
                .FirstOrDefaultAsync(g => g.Id == groupId.Value && !g.IsDeleted);
            if (group == null || group.BudgetPaise is not > 0) return;

            var budgetCurr = string.IsNullOrWhiteSpace(group.BudgetCurrency) ? "INR" : group.BudgetCurrency.Trim().ToUpperInvariant();
            if (!string.Equals(budgetCurr, expenseCurrency, StringComparison.OrdinalIgnoreCase)) return;

            var totalSpentPaise = await _db.Expenses
                .AsNoTracking()
                .Where(e => !e.IsDeleted && e.GroupId == groupId.Value && e.Currency == budgetCurr)
                .SumAsync(e => (long?)e.AmountPaise) ?? 0;

            var pct = (totalSpentPaise * 100.0) / group.BudgetPaise.Value;
            if (pct < 80) return;

            var hit100 = pct >= 100;
            if (hit100 && group.BudgetAlert100Sent) return;
            if (!hit100 && group.BudgetAlert80Sent) return;

            if (hit100)
            {
                group.BudgetAlert100Sent = true;
                group.BudgetAlert80Sent = true;
            }
            else
            {
                group.BudgetAlert80Sent = true;
            }
            await _db.SaveChangesAsync();

            var culture = string.Equals(budgetCurr, "INR", StringComparison.OrdinalIgnoreCase)
                ? CultureInfo.GetCultureInfo("en-IN")
                : CultureInfo.GetCultureInfo("en-US");
            var symbol = string.Equals(budgetCurr, "INR", StringComparison.OrdinalIgnoreCase) ? "₹" : $"{budgetCurr} ";
            var spentStr = $"{symbol}{(totalSpentPaise / 100m).ToString("#,##0.00", culture)}";
            var budgetStr = $"{symbol}{(group.BudgetPaise.Value / 100m).ToString("#,##0.00", culture)}";
            var roundedPct = Math.Round(pct);

            var title = hit100
                ? "Budget Limit Reached (100%)"
                : $"Budget Alert ({roundedPct}%)";
            var body = hit100
                ? $"{group.Name} has reached {roundedPct}% of its {budgetStr} budget ({spentStr} spent)."
                : $"{group.Name} has used {roundedPct}% of its {budgetStr} budget ({spentStr} spent).";

            var tokens = group.Members
                .Select(m => m.User?.ExpoPushToken)
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .Select(t => t!)
                .Distinct()
                .ToList();
            if (tokens.Count > 0)
            {
                await _expoPush.SendToUsersAsync(tokens, title, body, "expenses", new { route = $"/groups/{group.Id}" });
            }

            var memberIds = group.Members.Select(m => m.UserId).Distinct().ToList();
            if (memberIds.Count > 0)
            {
                await _emailDispatcher.NotifyUsersByPreferenceAsync(
                    memberIds,
                    s => s.ExpenseAdded || s.ExpenseEditedOrDeleted,
                    $"Split Wisely · {group.Name}: {title}",
                    title,
                    body);
            }
        }
        catch { }
    }
}
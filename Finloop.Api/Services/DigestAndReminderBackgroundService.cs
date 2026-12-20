using Finloop.Application.Interfaces;
using Finloop.Domain.Entities;
using Finloop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Finloop.Api.Services;

public class DigestAndReminderBackgroundService : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<DigestAndReminderBackgroundService> _logger;

    public DigestAndReminderBackgroundService(
        IServiceScopeFactory scopeFactory,
        ILogger<DigestAndReminderBackgroundService> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Delay initial check slightly so startup completes quickly
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunDueRemindersAsync(stoppingToken);
                await RunMonthlyDigestsAsync(stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in DigestAndReminderBackgroundService");
            }

            try
            {
                await Task.Delay(TimeSpan.FromHours(1), stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task RunDueRemindersAsync(CancellationToken ct)
    {
        var nowUtc = DateTime.UtcNow;
        // Trigger daily due reminders from 03:30 UTC (~09:00 IST) onwards
        if (nowUtc.Hour < 3 || (nowUtc.Hour == 3 && nowUtc.Minute < 30)) return;

        var todayDate = nowUtc.Date;
        var tomorrowDate = todayDate.AddDays(1);

        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var emailService = scope.ServiceProvider.GetRequiredService<IEmailService>();

        var dueItems = await db.RecurringPayments
            .AsNoTracking()
            .Where(r =>
                !r.IsDeleted &&
                r.IsActive &&
                r.NextDueDate >= todayDate &&
                r.NextDueDate < tomorrowDate)
            .ToListAsync(ct);

        if (dueItems.Count == 0) return;

        var userIds = dueItems.Select(r => r.UserId).Distinct().ToList();
        var users = await db.Users
            .AsNoTracking()
            .Where(u => userIds.Contains(u.Id) && !u.IsDeleted && u.IsActive && u.IsRegistered && u.EmailConfirmed && u.Email != null)
            .ToDictionaryAsync(u => u.Id, ct);

        var settings = await db.UserEmailSettings
            .AsNoTracking()
            .Where(s => userIds.Contains(s.UserId))
            .ToDictionaryAsync(s => s.UserId, ct);

        var defaultSettings = new UserEmailSettings();

        foreach (var item in dueItems)
        {
            if (!users.TryGetValue(item.UserId, out var user)) continue;
            var prefs = settings.TryGetValue(item.UserId, out var s) ? s : defaultSettings;
            if (!prefs.ExpenseDue) continue;

            var key = $"email:due:{item.Id}:{todayDate:yyyy-MM-dd}";
            var alreadySent = await db.IdempotencyRecords
                .AsNoTracking()
                .AnyAsync(i => i.UserId == item.UserId && i.IdempotencyKey == key, ct);
            if (alreadySent) continue;

            var major = (item.AmountPaise / 100m).ToString("0.##");
            await emailService.SendNotificationEmailAsync(
                user.Email!,
                user.FullName,
                $"Payment Due Today: {item.Title}",
                "Bill / EMI Due Today",
                $"Your recurring payment \"{item.Title}\" ({item.Currency} {major}) is due today ({todayDate:dd MMM yyyy}). Open Split Wisely to review or mark it paid.");

            db.IdempotencyRecords.Add(new IdempotencyRecord
            {
                UserId = item.UserId,
                IdempotencyKey = key,
                RequestPath = "background-email/due",
                ResponseBody = "{\"sent\":true}",
                StatusCode = 200,
                CreatedAt = DateTime.UtcNow,
                ExpiresAt = DateTime.UtcNow.AddDays(7),
            });
            await db.SaveChangesAsync(ct);
        }
    }

    private async Task RunMonthlyDigestsAsync(CancellationToken ct)
    {
        var nowUtc = DateTime.UtcNow;
        // Send monthly summary on the 1st of each month (from 03:30 UTC / 09:00 IST)
        if (nowUtc.Day != 1 || nowUtc.Hour < 3 || (nowUtc.Hour == 3 && nowUtc.Minute < 30)) return;

        var periodEnd = new DateTime(nowUtc.Year, nowUtc.Month, 1, 0, 0, 0, DateTimeKind.Utc);
        var periodStart = periodEnd.AddMonths(-1);
        var digestKey = $"email:monthly-digest:{periodStart:yyyy-MM}";

        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var emailService = scope.ServiceProvider.GetRequiredService<IEmailService>();

        var users = await db.Users
            .AsNoTracking()
            .Where(u => !u.IsDeleted && u.IsActive && u.IsRegistered && u.EmailConfirmed && u.Email != null)
            .Select(u => new { u.Id, u.Email, u.FullName, u.DefaultCurrency })
            .ToListAsync(ct);

        if (users.Count == 0) return;

        var settings = await db.UserEmailSettings
            .AsNoTracking()
            .ToDictionaryAsync(s => s.UserId, ct);

        var defaultSettings = new UserEmailSettings();

        foreach (var user in users)
        {
            var prefs = settings.TryGetValue(user.Id, out var s) ? s : defaultSettings;
            if (!prefs.MonthlySummary) continue;

            var alreadySent = await db.IdempotencyRecords
                .AsNoTracking()
                .AnyAsync(i => i.UserId == user.Id && i.IdempotencyKey == digestKey, ct);
            if (alreadySent) continue;

            var personalPaise = await db.Expenses
                .AsNoTracking()
                .Where(e => !e.IsDeleted && e.GroupId == null && e.PaidByUserId == user.Id && e.ExpenseDate >= periodStart && e.ExpenseDate < periodEnd)
                .SumAsync(e => (long?)e.AmountPaise, ct) ?? 0;

            var groupPaise = await db.Expenses
                .AsNoTracking()
                .Where(e => !e.IsDeleted && e.GroupId != null && e.PaidByUserId == user.Id && e.ExpenseDate >= periodStart && e.ExpenseDate < periodEnd)
                .SumAsync(e => (long?)e.AmountPaise, ct) ?? 0;

            var curr = string.IsNullOrWhiteSpace(user.DefaultCurrency) ? "INR" : user.DefaultCurrency;
            var personalMajor = (personalPaise / 100m).ToString("0.##");
            var groupMajor = (groupPaise / 100m).ToString("0.##");

            await emailService.SendNotificationEmailAsync(
                user.Email!,
                user.FullName,
                $"Your {periodStart:MMMM yyyy} Split Wisely Summary",
                $"{periodStart:MMMM yyyy} Monthly Summary",
                $"Here is your spending recap for {periodStart:MMMM yyyy}:\n- Personal Expenses Paid: {curr} {personalMajor}\n- Group Expenses Paid: {curr} {groupMajor}\n\nOpen Split Wisely -> Analytics to view full category charts.");

            db.IdempotencyRecords.Add(new IdempotencyRecord
            {
                UserId = user.Id,
                IdempotencyKey = digestKey,
                RequestPath = "background-email/monthly-digest",
                ResponseBody = "{\"sent\":true}",
                StatusCode = 200,
                CreatedAt = DateTime.UtcNow,
                ExpiresAt = DateTime.UtcNow.AddDays(40),
            });
            await db.SaveChangesAsync(ct);
        }
    }
}

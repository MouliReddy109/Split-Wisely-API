using System.Globalization;
using System.Net;
using System.Text;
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

            var culture = string.Equals(item.Currency, "INR", StringComparison.OrdinalIgnoreCase)
                ? CultureInfo.GetCultureInfo("en-IN")
                : CultureInfo.GetCultureInfo("en-US");
            var major = (item.AmountPaise / 100m).ToString("#,##0.00", culture);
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

        var config = scope.ServiceProvider.GetService<IConfiguration>();
        var webBaseUrl = (config?["Frontend:WebUrl"] ?? config?["WebAppUrl"] ?? "https://split-wisely-zvlv.onrender.com").TrimEnd('/');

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

            var curr = string.IsNullOrWhiteSpace(user.DefaultCurrency) ? "INR" : user.DefaultCurrency.Trim().ToUpperInvariant();

            // 1. Compute overall & per-friend net balances across all non-deleted group expenses & approved settlements in primary currency
            var userGroupExpenses = await db.Expenses
                .AsNoTracking()
                .Include(e => e.Splits)
                .Where(e => !e.IsDeleted && e.GroupId != null && e.Currency == curr &&
                            (e.PaidByUserId == user.Id || e.Splits.Any(sp => sp.UserId == user.Id)))
                .Select(e => new
                {
                    e.PaidByUserId,
                    Splits = e.Splits.Select(sp => new { sp.UserId, sp.OwedPaise }).ToList()
                })
                .ToListAsync(ct);

            var userSettlements = await db.Settlements
                .AsNoTracking()
                .Where(st => st.Currency == curr &&
                             (st.Status == "approved" || st.Status == "completed") &&
                             (st.FromUserId == user.Id || st.ToUserId == user.Id))
                .Select(st => new { st.FromUserId, st.ToUserId, st.AmountPaise })
                .ToListAsync(ct);

            var friendBalances = new Dictionary<Guid, long>();
            foreach (var exp in userGroupExpenses)
            {
                if (exp.PaidByUserId == user.Id)
                {
                    foreach (var sp in exp.Splits)
                    {
                        if (sp.UserId == user.Id || sp.OwedPaise <= 0) continue;
                        friendBalances[sp.UserId] = friendBalances.GetValueOrDefault(sp.UserId) + sp.OwedPaise;
                    }
                }
                else
                {
                    var myOwed = exp.Splits.Where(sp => sp.UserId == user.Id).Sum(sp => sp.OwedPaise);
                    if (myOwed > 0)
                    {
                        friendBalances[exp.PaidByUserId] = friendBalances.GetValueOrDefault(exp.PaidByUserId) - myOwed;
                    }
                }
            }

            foreach (var st in userSettlements)
            {
                if (st.FromUserId == user.Id && st.ToUserId != user.Id)
                    friendBalances[st.ToUserId] = friendBalances.GetValueOrDefault(st.ToUserId) + st.AmountPaise;
                else if (st.ToUserId == user.Id && st.FromUserId != user.Id)
                    friendBalances[st.FromUserId] = friendBalances.GetValueOrDefault(st.FromUserId) - st.AmountPaise;
            }

            var nonZeroFriends = friendBalances
                .Where(kv => kv.Value != 0)
                .OrderByDescending(kv => Math.Abs(kv.Value))
                .ToList();

            var totalNetPaise = nonZeroFriends.Sum(kv => kv.Value);
            var topFriendIds = nonZeroFriends.Take(4).Select(kv => kv.Key).ToList();
            var friendNames = topFriendIds.Count > 0
                ? await db.Users
                    .AsNoTracking()
                    .Where(u => topFriendIds.Contains(u.Id))
                    .ToDictionaryAsync(u => u.Id, u => u.FullName, ct)
                : new Dictionary<Guid, string>();

            var friendRows = nonZeroFriends
                .Take(4)
                .Select(kv => new MonthlyFriendBalanceRow(
                    friendNames.GetValueOrDefault(kv.Key, "Friend"),
                    kv.Value))
                .ToList();

            // 2. Top 4 largest expenses in the previous month
            var monthExpenses = await db.Expenses
                .AsNoTracking()
                .Include(e => e.Splits)
                .Where(e => !e.IsDeleted && e.Currency == curr &&
                            e.ExpenseDate >= periodStart && e.ExpenseDate < periodEnd &&
                            (e.PaidByUserId == user.Id || e.Splits.Any(sp => sp.UserId == user.Id)))
                .Select(e => new
                {
                    e.Title,
                    e.ExpenseDate,
                    e.AmountPaise,
                    e.GroupId,
                    e.PaidByUserId,
                    MySharePaise = e.Splits.Where(sp => sp.UserId == user.Id).Sum(sp => sp.OwedPaise)
                })
                .ToListAsync(ct);

            var largestExpenses = monthExpenses
                .Select(e =>
                {
                    if (e.PaidByUserId == user.Id)
                    {
                        var isPersonalOrSelf = e.GroupId == null || e.AmountPaise == e.MySharePaise;
                        var impact = isPersonalOrSelf ? e.AmountPaise : Math.Max(0, e.AmountPaise - e.MySharePaise);
                        return new MonthlyLargestExpenseRow(
                            e.ExpenseDate,
                            e.Title,
                            isPersonalOrSelf ? "you spent" : "you lent",
                            impact,
                            IsOwe: false);
                    }

                    return new MonthlyLargestExpenseRow(
                        e.ExpenseDate,
                        e.Title,
                        "you borrowed",
                        e.MySharePaise,
                        IsOwe: true);
                })
                .Where(x => x.ImpactPaise > 0)
                .OrderByDescending(x => x.ImpactPaise)
                .Take(4)
                .ToList();

            var htmlBody = BuildMonthlyDigestHtml(
                periodStart,
                curr,
                totalNetPaise,
                friendRows,
                largestExpenses,
                webBaseUrl);

            await emailService.SendHtmlEmailAsync(
                user.Email!,
                $"Your {periodStart:MMMM yyyy} Split Wisely Summary",
                htmlBody);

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

    private sealed record MonthlyFriendBalanceRow(string Name, long NetPaise);

    private sealed record MonthlyLargestExpenseRow(DateTime Date, string Title, string ActionLabel, long ImpactPaise, bool IsOwe);

    private static string BuildMonthlyDigestHtml(
        DateTime periodStart,
        string currency,
        long totalNetPaise,
        IReadOnlyList<MonthlyFriendBalanceRow> friendRows,
        IReadOnlyList<MonthlyLargestExpenseRow> largestExpenses,
        string webBaseUrl)
    {
        var monthName = periodStart.ToString("MMMM", CultureInfo.InvariantCulture);
        var (totalLabel, totalColor) = totalNetPaise switch
        {
            < 0 => ("you owe", "#EA580C"),
            > 0 => ("you are owed", "#16A34A"),
            _ => ("settled up", "#16A34A")
        };
        var totalAmountText = totalNetPaise == 0
            ? "Settled up"
            : $"{totalLabel} <strong style='font-size:20px'>{FormatMoney(Math.Abs(totalNetPaise), currency)}</strong>";

        var sb = new StringBuilder();
        sb.Append(@"<!DOCTYPE html>
<html>
<head><meta charset='utf-8'/><meta name='viewport' content='width=device-width,initial-scale=1.0'/></head>
<body style='margin:0;padding:0;background-color:#F3F4F6;font-family:-apple-system,BlinkMacSystemFont,Segoe UI,Roboto,Helvetica,Arial,sans-serif;color:#1F2937;'>
  <table role='presentation' width='100%' cellpadding='0' cellspacing='0' style='background-color:#F3F4F6;padding:28px 12px;'>
    <tr>
      <td align='center'>
        <table role='presentation' width='100%' cellpadding='0' cellspacing='0' style='max-width:560px;'>
          <tr>
            <td align='center' style='padding-bottom:18px;'>
              <span style='display:inline-block;vertical-align:middle;width:28px;height:28px;line-height:28px;border-radius:8px;background-color:#7C3AED;color:#FFFFFF;font-weight:700;font-size:15px;text-align:center;'>S</span>
              <span style='display:inline-block;vertical-align:middle;margin-left:8px;font-size:18px;font-weight:700;color:#111827;'>Split Wisely</span>
            </td>
          </tr>
        </table>
        <table role='presentation' width='100%' cellpadding='0' cellspacing='0' style='max-width:560px;background-color:#FFFFFF;border-radius:10px;border:1px solid #E5E7EB;'>
          <tr>
            <td style='padding:28px 28px 24px 28px;'>
              <p style='margin:0 0 18px 0;font-size:14px;line-height:1.5;color:#374151;text-align:center;'>");
        sb.Append($"{WebUtility.HtmlEncode(monthName)} is over. <strong>Here's what's up</strong> in your account on Split Wisely:");
        sb.Append($@"</p>
              <table role='presentation' width='100%' cellpadding='0' cellspacing='0' style='margin-bottom:26px;'>
                <tr>
                  <td align='center'>
                    <a href='{WebUtility.HtmlEncode(webBaseUrl)}/groups' style='display:inline-block;background-color:#7C3AED;color:#FFFFFF;text-decoration:none;font-weight:600;font-size:14px;padding:12px 24px;border-radius:6px;'>Review your spending</a>
                  </td>
                </tr>
              </table>

              <table role='presentation' width='100%' cellpadding='0' cellspacing='0' style='border-bottom:1px solid #E5E7EB;padding-bottom:8px;margin-bottom:12px;'>
                <tr>
                  <td style='font-size:17px;font-weight:700;color:#111827;'>Total balance</td>
                  <td align='right' style='font-size:14px;color:{totalColor};'>{totalAmountText}</td>
                </tr>
              </table>");

        if (friendRows.Count == 0)
        {
            sb.Append("<p style='margin:8px 0 16px 0;font-size:13px;color:#6B7280;'>You are all settled up across your groups.</p>");
        }
        else
        {
            sb.Append("<table role='presentation' width='100%' cellpadding='0' cellspacing='0'>");
            var avatarColors = new[] { "#6366F1", "#0EA5E9", "#10B981", "#F59E0B" };
            for (var i = 0; i < friendRows.Count; i++)
            {
                var row = friendRows[i];
                var isOwe = row.NetPaise < 0;
                var statusText = isOwe ? "you owe" : "owes you";
                var statusColor = isOwe ? "#EA580C" : "#16A34A";
                var avatarBg = avatarColors[i % avatarColors.Length];
                var initials = WebUtility.HtmlEncode(GetInitials(row.Name));
                var safeName = WebUtility.HtmlEncode(row.Name);
                var amt = FormatMoney(Math.Abs(row.NetPaise), currency);

                sb.Append($@"
                <tr>
                  <td width='36' style='padding:7px 0;'>
                    <div style='width:28px;height:28px;line-height:28px;border-radius:14px;background-color:{avatarBg};color:#FFFFFF;font-size:11px;font-weight:700;text-align:center;'>{initials}</div>
                  </td>
                  <td style='padding:7px 8px;font-size:14px;color:#1F2937;'>{safeName}</td>
                  <td align='right' style='padding:7px 0;font-size:13px;color:{statusColor};white-space:nowrap;'>{statusText} <strong>{amt}</strong></td>
                </tr>");
            }
            sb.Append("</table>");
        }

        sb.Append($@"
              <p style='margin:10px 0 26px 0;font-size:13px;'>
                <a href='{WebUtility.HtmlEncode(webBaseUrl)}/groups' style='color:#6B7280;text-decoration:underline;'>See all friends &raquo;</a>
              </p>

              <table role='presentation' width='100%' cellpadding='0' cellspacing='0' style='border-bottom:1px solid #E5E7EB;padding-bottom:8px;margin-bottom:12px;'>
                <tr>
                  <td style='font-size:17px;font-weight:700;color:#111827;'>Largest expenses</td>
                </tr>
              </table>");

        if (largestExpenses.Count == 0)
        {
            sb.Append($"<p style='margin:8px 0 16px 0;font-size:13px;color:#6B7280;'>No expenses recorded in {WebUtility.HtmlEncode(monthName)}.</p>");
        }
        else
        {
            var maxImpact = largestExpenses.Max(x => x.ImpactPaise);
            sb.Append("<table role='presentation' width='100%' cellpadding='0' cellspacing='0'>");
            foreach (var exp in largestExpenses)
            {
                var pct = maxImpact > 0 ? Math.Clamp((int)Math.Round(exp.ImpactPaise * 100.0 / maxImpact), 14, 100) : 100;
                var barColor = exp.IsOwe ? "#FEE2E2" : "#DCFCE7";
                var textColor = exp.IsOwe ? "#EA580C" : "#16A34A";
                var monthAbbr = exp.Date.ToString("MMM", CultureInfo.InvariantCulture) + ".";
                var dayStr = exp.Date.ToString("dd", CultureInfo.InvariantCulture);
                var safeTitle = WebUtility.HtmlEncode(exp.Title);
                var amt = FormatMoney(exp.ImpactPaise, currency);

                sb.Append($@"
                <tr>
                  <td width='38' valign='middle' style='padding:6px 6px 6px 0;font-size:11px;line-height:1.2;color:#9CA3AF;text-align:center;'>{monthAbbr}<br/>{dayStr}</td>
                  <td valign='middle' style='padding:6px 8px 6px 0;'>
                    <table role='presentation' width='100%' cellpadding='0' cellspacing='0'>
                      <tr>
                        <td style='background-color:#FFFFFF;'>
                          <div style='width:{pct}%;background-color:{barColor};padding:6px 8px;border-radius:3px;font-size:13px;color:#1F2937;white-space:nowrap;overflow:hidden;text-overflow:ellipsis;'>{safeTitle}</div>
                        </td>
                      </tr>
                    </table>
                  </td>
                  <td align='right' valign='middle' style='padding:6px 0;font-size:13px;color:{textColor};white-space:nowrap;'>{exp.ActionLabel} <strong>{amt}</strong></td>
                </tr>");
            }
            sb.Append("</table>");
        }

        sb.Append($@"
              <p style='margin:10px 0 24px 0;font-size:13px;'>
                <a href='{WebUtility.HtmlEncode(webBaseUrl)}/activity' style='color:#6B7280;text-decoration:underline;'>See all transactions &raquo;</a>
              </p>

              <table role='presentation' width='100%' cellpadding='0' cellspacing='0' style='margin-bottom:20px;'>
                <tr>
                  <td align='center'>
                    <a href='{WebUtility.HtmlEncode(webBaseUrl)}' style='display:inline-block;background-color:#7C3AED;color:#FFFFFF;text-decoration:none;font-weight:600;font-size:14px;padding:12px 26px;border-radius:6px;'>Visit Split Wisely now</a>
                  </td>
                </tr>
              </table>

              <p style='margin:0 0 14px 0;font-size:12px;line-height:1.5;color:#4B5563;text-align:center;'>
                P.S. Already paid back your friend outside the app? In Split Wisely, choose &ldquo;Settle Up&rdquo; &rarr; &ldquo;Record a payment&rdquo; to clear your balance.
              </p>
              <p style='margin:0;font-size:13px;color:#374151;text-align:center;'>
                Have a great day! <span style='color:#9CA3AF;'>&mdash;The Split Wisely Team</span>
              </p>
            </td>
          </tr>
        </table>
        <table role='presentation' width='100%' cellpadding='0' cellspacing='0' style='max-width:560px;'>
          <tr>
            <td align='center' style='padding-top:18px;font-size:11px;line-height:1.6;color:#9CA3AF;'>
              Split Wisely<br/>
              <a href='{WebUtility.HtmlEncode(webBaseUrl)}/account' style='color:#9CA3AF;text-decoration:underline;'>Manage email preferences</a>
            </td>
          </tr>
        </table>
      </td>
    </tr>
  </table>
</body>
</html>");

        return sb.ToString();
    }

    private static string FormatMoney(long paise, string currency)
    {
        var culture = string.Equals(currency, "INR", StringComparison.OrdinalIgnoreCase)
            ? CultureInfo.GetCultureInfo("en-IN")
            : CultureInfo.GetCultureInfo("en-US");
        var symbol = string.Equals(currency, "INR", StringComparison.OrdinalIgnoreCase) ? "&#8377;" : $"{WebUtility.HtmlEncode(currency)} ";
        return $"{symbol}{(paise / 100m).ToString("#,##0.00", culture)}";
    }

    private static string GetInitials(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "?";
        var parts = name.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 1) return parts[0][..1].ToUpperInvariant();
        return $"{parts[0][..1]}{parts[^1][..1]}".ToUpperInvariant();
    }
}

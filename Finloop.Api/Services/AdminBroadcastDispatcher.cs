using Finloop.Application.Interfaces;
using Finloop.Domain.Entities;
using Finloop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Finloop.Api.Services;

public class AdminBroadcastDispatcher
{
    private readonly AppDbContext _db;
    private readonly IExpoPushService _expoPush;
    private readonly IEmailService _emailService;
    private readonly ILogger<AdminBroadcastDispatcher> _logger;

    public AdminBroadcastDispatcher(
        AppDbContext db,
        IExpoPushService expoPush,
        IEmailService emailService,
        ILogger<AdminBroadcastDispatcher> logger)
    {
        _db = db;
        _expoPush = expoPush;
        _emailService = emailService;
        _logger = logger;
    }

    public async Task DispatchAsync(AdminBroadcast broadcast, CancellationToken ct = default)
    {
        var activeUsers = await _db.Users.AsNoTracking()
            .Where(u => !u.IsDeleted && u.IsActive && u.IsRegistered)
            .Select(u => new
            {
                u.Id,
                u.Email,
                Name = u.FullName ?? u.Email ?? "Member",
                u.ExpoPushToken,
            })
            .ToListAsync(ct);

        var kind = (broadcast.NotificationType ?? "system_announcement").Trim().ToLowerInvariant();
        if (kind != "system_announcement" && kind != "overall")
        {
            var settingsMap = await _db.UserEmailSettings.AsNoTracking()
                .ToDictionaryAsync(s => s.UserId, ct);

            activeUsers = activeUsers.Where(u =>
            {
                if (!settingsMap.TryGetValue(u.Id, out var s)) return true;
                return kind == "digest" ? s.MonthlySummary : s.MajorProductUpdates;
            }).ToList();
        }

        var pushCount = 0;
        var pushFailed = 0;
        var emailCount = 0;

        if (broadcast.SendPush)
        {
            var tokens = activeUsers
                .Where(u => !string.IsNullOrWhiteSpace(u.ExpoPushToken))
                .Select(u => u.ExpoPushToken!)
                .Distinct()
                .ToList();

            if (tokens.Count > 0)
            {
                var pushResult = await _expoPush.SendToUsersAsync(
                    tokens,
                    broadcast.Title,
                    broadcast.Message,
                    "miscellaneous",
                    new { route = "/(tabs)/activity" });
                pushCount = pushResult.Accepted;
                pushFailed = pushResult.Failed;

                if (pushResult.InvalidTokens.Count > 0)
                {
                    var staleUsers = await _db.Users
                        .Where(u => u.ExpoPushToken != null && pushResult.InvalidTokens.Contains(u.ExpoPushToken))
                        .ToListAsync(ct);
                    foreach (var su in staleUsers)
                    {
                        su.ExpoPushToken = null;
                    }
                }
            }
        }

        if (broadcast.SendEmail)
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
                    await _emailService.SendNotificationEmailAsync(
                        r.Email!,
                        r.Name,
                        $"Split Wisely: {broadcast.Title}",
                        broadcast.Title,
                        broadcast.Message);
                    emailCount++;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to send broadcast email to {Email}", r.Email);
                }
            }
        }

        broadcast.MatchedUsers = activeUsers.Count;
        broadcast.PushRecipients = pushCount;
        broadcast.PushFailed = pushFailed;
        broadcast.EmailRecipients = emailCount;
        broadcast.Status = "sent";
        broadcast.SentAtUtc = DateTime.UtcNow;

        await _db.SaveChangesAsync(ct);
    }
}

public class AdminBroadcastBackgroundService : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<AdminBroadcastBackgroundService> _logger;

    public AdminBroadcastBackgroundService(
        IServiceScopeFactory scopeFactory,
        ILogger<AdminBroadcastBackgroundService> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ProcessDueBroadcastsAsync(stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in AdminBroadcastBackgroundService");
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task ProcessDueBroadcastsAsync(CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var dispatcher = scope.ServiceProvider.GetRequiredService<AdminBroadcastDispatcher>();

        var now = DateTime.UtcNow;
        var due = await db.AdminBroadcasts
            .Where(b => b.Status == "scheduled" && b.ScheduledForUtc != null && b.ScheduledForUtc <= now)
            .OrderBy(b => b.ScheduledForUtc)
            .Take(10)
            .ToListAsync(ct);

        if (due.Count == 0) return;

        // Mark processing first so concurrent ticks or restarts won't double-send
        foreach (var item in due)
        {
            item.Status = "processing";
        }
        await db.SaveChangesAsync(ct);

        foreach (var item in due)
        {
            try
            {
                await dispatcher.DispatchAsync(item, ct);
                _logger.LogInformation("Dispatched scheduled broadcast {Id} ({Title})", item.Id, item.Title);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to dispatch scheduled broadcast {Id}", item.Id);
                item.Status = "failed";
                await db.SaveChangesAsync(ct);
            }
        }
    }
}

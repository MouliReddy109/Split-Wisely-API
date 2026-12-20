using Finloop.Application.Interfaces;
using Finloop.Domain.Entities;
using Finloop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Finloop.Api.Services;

public interface IEmailNotificationDispatcher
{
    Task NotifyUsersByPreferenceAsync(
        IEnumerable<Guid> userIds,
        Func<UserEmailSettings, bool> preferenceSelector,
        string subject,
        string headline,
        string bodyText,
        CancellationToken ct = default);
}

public class EmailNotificationDispatcher : IEmailNotificationDispatcher
{
    private readonly AppDbContext _db;
    private readonly IEmailService _emailService;
    private readonly ILogger<EmailNotificationDispatcher> _logger;

    public EmailNotificationDispatcher(
        AppDbContext db,
        IEmailService emailService,
        ILogger<EmailNotificationDispatcher> logger)
    {
        _db = db;
        _emailService = emailService;
        _logger = logger;
    }

    public async Task NotifyUsersByPreferenceAsync(
        IEnumerable<Guid> userIds,
        Func<UserEmailSettings, bool> preferenceSelector,
        string subject,
        string headline,
        string bodyText,
        CancellationToken ct = default)
    {
        var distinctIds = userIds.Distinct().ToList();
        if (distinctIds.Count == 0) return;

        try
        {
            var recipients = await _db.Users
                .AsNoTracking()
                .Where(u =>
                    distinctIds.Contains(u.Id) &&
                    !u.IsDeleted &&
                    u.IsActive &&
                    u.IsRegistered &&
                    u.EmailConfirmed &&
                    u.Email != null)
                .Select(u => new { u.Id, u.Email, u.FullName })
                .ToListAsync(ct);

            if (recipients.Count == 0) return;

            var settingsMap = await _db.UserEmailSettings
                .AsNoTracking()
                .Where(s => distinctIds.Contains(s.UserId))
                .ToDictionaryAsync(s => s.UserId, ct);

            var defaultSettings = new UserEmailSettings();

            foreach (var r in recipients)
            {
                var prefs = settingsMap.TryGetValue(r.Id, out var found) ? found : defaultSettings;
                if (!preferenceSelector(prefs)) continue;

                try
                {
                    await _emailService.SendNotificationEmailAsync(
                        r.Email!,
                        r.FullName,
                        subject,
                        headline,
                        bodyText);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to send preference email '{Subject}' to user {UserId}", subject, r.Id);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed dispatching preference emails for '{Subject}'", subject);
        }
    }
}

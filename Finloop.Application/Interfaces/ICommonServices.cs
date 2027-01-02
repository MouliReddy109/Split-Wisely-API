using Finloop.Domain.Entities;
namespace Finloop.Application.Interfaces;

public interface IDateTimeService { DateTime UtcNow { get; } }
public interface ICurrentUserService { Guid? UserId { get; } string? Email { get; } string IpAddress { get; } string UserAgent { get; } bool IsAuthenticated { get; } }
public interface IJwtTokenService { Task<(string AccessToken, DateTime ExpiresAt)> GenerateAccessTokenAsync(ApplicationUser user); }
public interface IRefreshTokenService
{
    Task<(string RawToken, RefreshToken Entity)> IssueAsync(ApplicationUser user, string deviceInfo, string ipAddress, string? familyId = null);
    Task<(ApplicationUser User, string NewRawToken, RefreshToken NewEntity)> RotateAsync(string rawRefreshToken, string deviceInfo, string ipAddress);
    Task RevokeTokenAsync(string rawRefreshToken, string reason);
    Task RevokeAllForUserAsync(Guid userId, string reason);
}
public interface IOtpService
{
    Task<string> GenerateAsync(Guid userId, string purpose, TimeSpan ttl, string? targetValue = null);
    Task<(bool Valid, string? TargetValue)> VerifyAndConsumeAsync(Guid userId, string purpose, string rawCode);
}
public interface IEmailService
{
    Task SendEmailVerificationAsync(string toEmail, string fullName, string otpCode, string verificationLink);
    Task SendForgotPasswordAsync(string toEmail, string fullName, string otpCode, string resetLink);
    Task SendPasswordResetConfirmationAsync(string toEmail, string fullName);
    Task SendPasswordChangedNotificationAsync(string toEmail, string fullName);
    Task SendNewDeviceLoginAlertAsync(string toEmail, string fullName, string deviceInfo, string ipAddress, DateTime loginTimeUtc);
    Task SendNotificationEmailAsync(string toEmail, string fullName, string subject, string headline, string bodyText);
    Task SendHtmlEmailAsync(string toEmail, string subject, string htmlBody);
}

public record ExpoPushResult(int Attempted, int Accepted, int Failed, IReadOnlyList<string> InvalidTokens);

public interface IExpoPushService
{
    Task<ExpoPushResult> SendToUsersAsync(IEnumerable<string> expoPushTokens, string title, string body, string channelId = "expenses", object? data = null);
}
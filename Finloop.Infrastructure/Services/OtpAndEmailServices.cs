using System.Net;
using System.Net.Http.Headers;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Finloop.Application.Interfaces;
using Finloop.Domain.Entities;
using Finloop.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Finloop.Infrastructure.Services;

public class OtpService : IOtpService
{
    private readonly AppDbContext _db;
    private readonly byte[] _otpKey;

    public OtpService(AppDbContext db, IConfiguration config)
    {
        _db = db;
        var secret = config["Jwt:Secret"] ?? Environment.GetEnvironmentVariable("JWT_SECRET") ?? "finloop-otp-fallback-key";
        _otpKey = SHA256.HashData(Encoding.UTF8.GetBytes(secret));
    }

    public async Task<string> GenerateAsync(Guid userId, string purpose, TimeSpan ttl, string? targetValue = null)
    {
        var now = DateTime.UtcNow;

        if (purpose == "PasswordReset" && targetValue == null)
        {
            var active = await _db.OtpCodes
                .OrderByDescending(o => o.CreatedAt)
                .FirstOrDefaultAsync(o => o.UserId == userId && o.Purpose == purpose && !o.IsUsed && o.Attempts < 5 && o.ExpiresAt > now);

            if (active != null && (active.ExpiresAt - now) > TimeSpan.FromSeconds(30))
            {
                var reused = TryDecryptOtp(active.TargetValue);
                if (!string.IsNullOrEmpty(reused))
                    return reused;
            }
        }

        var existing = await _db.OtpCodes
            .Where(o => o.UserId == userId && o.Purpose == purpose && !o.IsUsed)
            .ToListAsync();
        foreach (var o in existing) o.IsUsed = true;

        var code = RandomNumberGenerator.GetInt32(100000, 999999).ToString();
        _db.OtpCodes.Add(new OtpCode
        {
            UserId = userId,
            Purpose = purpose,
            CodeHash = CryptoHelper.Sha256(code),
            TargetValue = purpose == "PasswordReset" && targetValue == null ? EncryptOtp(code) : targetValue,
            ExpiresAt = now.Add(ttl)
        });

        await _db.SaveChangesAsync();
        return code;
    }

    public async Task<(bool Valid, string? TargetValue)> VerifyAndConsumeAsync(Guid userId, string purpose, string rawCode)
    {
        var otp = await _db.OtpCodes
            .OrderByDescending(o => o.CreatedAt)
            .FirstOrDefaultAsync(o => o.UserId == userId && o.Purpose == purpose && !o.IsUsed);

        if (otp == null || otp.ExpiresAt < DateTime.UtcNow || otp.Attempts >= 5)
            return (false, null);

        otp.Attempts += 1;
        if (otp.CodeHash != CryptoHelper.Sha256(rawCode.Trim()))
        {
            await _db.SaveChangesAsync();
            return (false, null);
        }

        otp.IsUsed = true;
        var target = otp.TargetValue;
        if (purpose == "PasswordReset")
            otp.TargetValue = null;
        await _db.SaveChangesAsync();
        return (true, target);
    }

    private string EncryptOtp(string code)
    {
        using var aes = Aes.Create();
        aes.Key = _otpKey;
        aes.GenerateIV();
        using var encryptor = aes.CreateEncryptor();
        var plain = Encoding.UTF8.GetBytes(code);
        var cipher = encryptor.TransformFinalBlock(plain, 0, plain.Length);
        var combined = new byte[aes.IV.Length + cipher.Length];
        Buffer.BlockCopy(aes.IV, 0, combined, 0, aes.IV.Length);
        Buffer.BlockCopy(cipher, 0, combined, aes.IV.Length, cipher.Length);
        return Convert.ToBase64String(combined);
    }

    private string? TryDecryptOtp(string? encrypted)
    {
        if (string.IsNullOrWhiteSpace(encrypted)) return null;
        try
        {
            var combined = Convert.FromBase64String(encrypted);
            if (combined.Length <= 16) return null;
            using var aes = Aes.Create();
            aes.Key = _otpKey;
            var iv = new byte[16];
            var cipher = new byte[combined.Length - 16];
            Buffer.BlockCopy(combined, 0, iv, 0, 16);
            Buffer.BlockCopy(combined, 16, cipher, 0, cipher.Length);
            aes.IV = iv;
            using var decryptor = aes.CreateDecryptor();
            var plain = decryptor.TransformFinalBlock(cipher, 0, cipher.Length);
            return Encoding.UTF8.GetString(plain);
        }
        catch
        {
            return null;
        }
    }
}

public class SmtpEmailService : IEmailService
{
    private readonly IConfiguration _config;
    private readonly ILogger<SmtpEmailService> _logger;

    public SmtpEmailService(IConfiguration config, ILogger<SmtpEmailService> logger)
    {
        _config = config;
        _logger = logger;
    }

    public Task SendEmailVerificationAsync(string toEmail, string fullName, string otpCode, string verificationLink) =>
        SendHtmlAsync(toEmail, "Verify your Split Wisely email",
            $"<h2>Hi {WebUtility.HtmlEncode(fullName)},</h2><p>Click the button below to verify your email address (valid for <b>2 hours</b>):</p><p style='margin:20px 0'><a href='{WebUtility.HtmlEncode(verificationLink)}' style='background:#059669;color:#ffffff;padding:12px 20px;border-radius:8px;text-decoration:none;font-weight:600;display:inline-block'>Verify Email</a></p><p>Or copy and paste this link into your browser:<br/><a href='{WebUtility.HtmlEncode(verificationLink)}'>{WebUtility.HtmlEncode(verificationLink)}</a></p>");

    public Task SendForgotPasswordAsync(string toEmail, string fullName, string otpCode, string resetLink) =>
        SendHtmlAsync(toEmail, "Reset your Split Wisely password",
            $"<h2>Hi {WebUtility.HtmlEncode(fullName)},</h2><p>Your password reset code is:</p><p style='font-size:28px;font-weight:700;letter-spacing:4px;color:#059669;margin:16px 0'>{WebUtility.HtmlEncode(otpCode)}</p><p>This code is valid for <b>2 minutes</b>. Enter it in the Split Wisely app to set your new password.</p><p>If you did not request this, you can safely ignore this email.</p>");

    public Task SendPasswordResetConfirmationAsync(string toEmail, string fullName) =>
        SendHtmlAsync(toEmail, "Your Split Wisely password was reset",
            $"<p>Hi {WebUtility.HtmlEncode(fullName)}, your password has been reset successfully. All active sessions were signed out for your security.</p>");

    public Task SendPasswordChangedNotificationAsync(string toEmail, string fullName) =>
        SendHtmlAsync(toEmail, "Security Alert: Password Changed",
            $"<p>Hi {WebUtility.HtmlEncode(fullName)}, your account password was recently changed. If this was not you, reset your password immediately.</p>");

    public Task SendNewDeviceLoginAlertAsync(string toEmail, string fullName, string deviceInfo, string ipAddress, DateTime loginTimeUtc)
    {
        var safeName = WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(fullName) ? "there" : fullName);
        var safeDevice = WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(deviceInfo) ? "Unknown device" : deviceInfo);
        var safeIp = WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(ipAddress) ? "Unknown IP" : ipAddress);
        var timeLabel = WebUtility.HtmlEncode(loginTimeUtc.ToString("dd MMM yyyy, HH:mm 'UTC'"));
        return SendHtmlAsync(
            toEmail,
            "Security Alert: New Device Sign-In",
            $"<h2>Hi {safeName},</h2><p>Your Split Wisely account was just signed in from a new device:</p><ul><li><b>Device:</b> {safeDevice}</li><li><b>IP Address:</b> {safeIp}</li><li><b>Time:</b> {timeLabel}</li></ul><p>If this was you, no action is needed. If you do not recognize this sign-in, open Split Wisely &rarr; Account &rarr; Active Devices to log out other sessions and change your password immediately.</p>");
    }

    public Task SendNotificationEmailAsync(string toEmail, string fullName, string subject, string headline, string bodyText)
    {
        var safeName = WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(fullName) ? "there" : fullName);
        var safeHeadline = WebUtility.HtmlEncode(headline);
        var safeBody = WebUtility.HtmlEncode(bodyText).Replace("\n", "<br/>");
        return SendHtmlAsync(
            toEmail,
            subject,
            $"<div style='font-family:sans-serif;max-width:560px;margin:0 auto;padding:16px'><h2 style='color:#5B21B6;margin-bottom:8px'>{safeHeadline}</h2><p>Hi {safeName},</p><p style='line-height:1.5'>{safeBody}</p><hr style='border:none;border-top:1px solid #E5E7EB;margin:20px 0'/><p style='font-size:12px;color:#6B7280'>You can manage your email preferences anytime in Split Wisely &rarr; Account &rarr; Email Settings.</p></div>");
    }

    public Task SendHtmlEmailAsync(string toEmail, string subject, string htmlBody) =>
        SendHtmlAsync(toEmail, subject, htmlBody);

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };

    private async Task SendHtmlAsync(string to, string subject, string htmlBody)
    {
        var resendKey = Environment.GetEnvironmentVariable("RESEND_API_KEY");
        var brevoKey = Environment.GetEnvironmentVariable("BREVO_API_KEY");
        var username =
            Environment.GetEnvironmentVariable("SMTP_EMAIL") ??
            Environment.GetEnvironmentVariable("SMTP_USERNAME") ??
            Environment.GetEnvironmentVariable("SMTP_USER") ??
            Environment.GetEnvironmentVariable("Smtp__Username");
        var from =
            Environment.GetEnvironmentVariable("SMTP_FROM") ??
            Environment.GetEnvironmentVariable("Smtp__From") ??
            username ??
            "noreply@splitwisely.app";

        if (!string.IsNullOrWhiteSpace(resendKey))
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, "https://api.resend.com/emails");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", resendKey.Trim());
            req.Content = new StringContent(
                JsonSerializer.Serialize(new { from, to = new[] { to }, subject, html = htmlBody }),
                Encoding.UTF8,
                "application/json");
            var res = await Http.SendAsync(req);
            if (!res.IsSuccessStatusCode)
            {
                var errBody = await res.Content.ReadAsStringAsync();
                _logger.LogError("[EMAIL] Resend API failed ({Status}): {Body}", (int)res.StatusCode, errBody);
                throw new InvalidOperationException("Email provider failed.");
            }
            return;
        }

        if (!string.IsNullOrWhiteSpace(brevoKey))
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, "https://api.brevo.com/v3/smtp/email");
            req.Headers.Add("api-key", brevoKey.Trim());
            req.Content = new StringContent(
                JsonSerializer.Serialize(new
                {
                    sender = new { name = "Split Wisely", email = from },
                    to = new[] { new { email = to } },
                    subject,
                    htmlContent = htmlBody
                }),
                Encoding.UTF8,
                "application/json");
            var res = await Http.SendAsync(req);
            if (!res.IsSuccessStatusCode)
            {
                var errBody = await res.Content.ReadAsStringAsync();
                _logger.LogError("[EMAIL] Brevo API failed ({Status}): {Body}", (int)res.StatusCode, errBody);
                throw new InvalidOperationException("Email provider failed.");
            }
            return;
        }

        var password =
            Environment.GetEnvironmentVariable("SMTP_PASSWORD") ??
            Environment.GetEnvironmentVariable("Smtp__Password");
        var host =
            Environment.GetEnvironmentVariable("SMTP_HOST") ??
            Environment.GetEnvironmentVariable("Smtp__Host") ??
            (!string.IsNullOrWhiteSpace(username) && !string.IsNullOrWhiteSpace(password) ? "smtp.gmail.com" : null);
        var portRaw =
            Environment.GetEnvironmentVariable("SMTP_PORT") ??
            Environment.GetEnvironmentVariable("Smtp__Port") ??
            "587";

        if (string.IsNullOrWhiteSpace(host) || host == "localhost-dev" || string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(password))
        {
            _logger.LogError("[EMAIL] Email env vars (BREVO_API_KEY, RESEND_API_KEY, or SMTP_EMAIL/SMTP_PASSWORD) are not configured. Cannot send email to {To}.", to);
            throw new InvalidOperationException("Email service is not configured.");
        }

        using var client = new SmtpClient(host, int.TryParse(portRaw, out var p) ? p : 587)
        {
            Credentials = new NetworkCredential(username, password),
            EnableSsl = true,
            Timeout = 15000
        };

        var mail = new MailMessage(from, to, subject, htmlBody)
        {
            IsBodyHtml = true
        };
        try
        {
            await client.SendMailAsync(mail).WaitAsync(TimeSpan.FromSeconds(15));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[EMAIL] Failed sending email to {To} via {Host}:{Port}", to, host, portRaw);
            throw;
        }
    }
}
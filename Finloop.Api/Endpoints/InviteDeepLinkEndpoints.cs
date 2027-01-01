using System.Net;
using System.Text.Json;
using Finloop.Domain.Entities;
using Finloop.Application.Interfaces;
using Finloop.Infrastructure.Persistence;
using Finloop.Infrastructure.Services;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Finloop.Api.Endpoints;

public static class InviteDeepLinkEndpoints
{
    public static void MapInviteDeepLinkEndpoints(this WebApplication app)
    {
        app.MapGet("/.well-known/assetlinks.json", (IConfiguration config) =>
        {
            var packageName = config["DeepLinks:AndroidPackageName"] ?? "com.mouli.splitwisely";
            var sha256 = config["DeepLinks:AndroidSha256CertFingerprint"]
                ?? "FA:C6:17:45:DC:09:03:78:6F:B9:ED:E6:2A:96:2B:39:9F:73:48:F0:BB:6F:89:9B:83:32:66:75:91:03:3B:9C";

            var payload = new[]
            {
                new
                {
                    relation = new[] { "delegate_permission/common.handle_all_urls" },
                    target = new
                    {
                        @namespace = "android_app",
                        package_name = packageName,
                        sha256_cert_fingerprints = new[] { sha256 }
                    }
                }
            };
            return Results.Json(payload);
        }).AllowAnonymous();

        app.MapGet("/.well-known/apple-app-site-association", (IConfiguration config) =>
        {
            var appId = config["DeepLinks:AppleAppId"] ?? "TEAMID.com.mouli.splitwisely";
            var payload = new
            {
                applinks = new
                {
                    apps = Array.Empty<string>(),
                    details = new[]
                    {
                        new { appID = appId, paths = new[] { "/join", "/join/*", "/reset-password", "/reset-password/*" } }
                    }
                }
            };
            return Results.Json(payload);
        }).AllowAnonymous();

        app.MapGet("/join", async (HttpContext ctx, AppDbContext db, IConfiguration config) =>
        {
            var token = !string.IsNullOrWhiteSpace(ctx.Request.Query["invite"])
                ? ctx.Request.Query["invite"].ToString()
                : ctx.Request.Query["token"].ToString();
            var groupId = ctx.Request.Query["groupId"].ToString().Trim();
            var refId = ctx.Request.Query["ref"].ToString().Trim();
            var name = ctx.Request.Query["name"].ToString();
            var phone = ctx.Request.Query["phone"].ToString();
            var email = ctx.Request.Query["email"].ToString();
            var groupName = "";

            if (Guid.TryParse(groupId, out var parsedGroupId))
            {
                groupName = await db.Groups.AsNoTracking()
                    .Where(g => g.Id == parsedGroupId && !g.IsDeleted)
                    .Select(g => g.Name)
                    .FirstOrDefaultAsync() ?? "";
            }

            if (!string.IsNullOrWhiteSpace(token))
            {
                var invitedUser = await db.Users.AsNoTracking()
                    .FirstOrDefaultAsync(u => !u.IsRegistered && u.InviteToken == token.Trim());
                if (invitedUser != null)
                {
                    if (string.IsNullOrWhiteSpace(name)) name = invitedUser.FullName;
                    if (string.IsNullOrWhiteSpace(phone)) phone = invitedUser.PhoneNumber ?? "";
                    if (string.IsNullOrWhiteSpace(email)
                        && invitedUser.Email != null
                        && !invitedUser.Email.EndsWith("@invite.spliwisely.local", StringComparison.OrdinalIgnoreCase)
                        && !invitedUser.Email.EndsWith("@invite.finloop.local", StringComparison.OrdinalIgnoreCase))
                    {
                        email = invitedUser.Email;
                    }
                    if (string.IsNullOrWhiteSpace(groupId))
                    {
                        var invitedGroupId = await db.GroupMembers.AsNoTracking()
                            .Where(m => m.UserId == invitedUser.Id)
                            .Select(m => m.GroupId)
                            .FirstOrDefaultAsync();
                        if (invitedGroupId != Guid.Empty)
                        {
                            groupId = invitedGroupId.ToString();
                            groupName = await db.Groups.AsNoTracking()
                                .Where(g => g.Id == invitedGroupId && !g.IsDeleted)
                                .Select(g => g.Name)
                                .FirstOrDefaultAsync() ?? "";
                        }
                    }
                }
            }

            var scheme = config["DeepLinks:AppScheme"] ?? "spliwisely";
            var packageName = config["DeepLinks:AndroidPackageName"] ?? "com.mouli.splitwisely";

            var qs = $"invite={Uri.EscapeDataString(token)}&token={Uri.EscapeDataString(token)}&groupId={Uri.EscapeDataString(groupId)}&ref={Uri.EscapeDataString(refId)}&name={Uri.EscapeDataString(name)}&phone={Uri.EscapeDataString(phone)}&email={Uri.EscapeDataString(email)}";
            var customSchemeUrl = $"{scheme}://join?{qs}";

            var baseUrl = $"{ctx.Request.Scheme}://{ctx.Request.Host}";
            var webFallbackUrl = $"{baseUrl}/join?{qs}";
            var androidIntentUrl = $"intent://join?{qs}#Intent;scheme={scheme};package={packageName};S.browser_fallback_url={Uri.EscapeDataString(webFallbackUrl)};end";

            var safeToken = WebUtility.HtmlEncode(token);
            var safeGroupId = WebUtility.HtmlEncode(groupId);
            var safeHeading = string.IsNullOrWhiteSpace(groupName)
                ? "You're invited to Split Wisely!"
                : $"You're invited to join \"{WebUtility.HtmlEncode(groupName)}\"!";
            var safeCustomScheme = WebUtility.HtmlEncode(customSchemeUrl);
            var safeAndroidIntent = WebUtility.HtmlEncode(androidIntentUrl);

            var html = $$"""
<!doctype html>
<html lang="en">
<head>
  <meta charset="utf-8" />
  <meta name="viewport" content="width=device-width, initial-scale=1" />
  <title>Join Split Wisely</title>
  <style>
    body { font-family: -apple-system, BlinkMacSystemFont, "Segoe UI", Roboto, sans-serif; background: #0f172a; color: #f8fafc; margin: 0; padding: 20px; display: flex; justify-content: center; align-items: center; min-height: 100vh; }
    .card { background: #1e293b; border: 1px solid #334155; border-radius: 16px; padding: 24px; max-width: 420px; width: 100%; box-shadow: 0 10px 25px rgba(0,0,0,0.4); }
    h1 { margin: 0 0 6px; font-size: 22px; }
    p { color: #94a3b8; font-size: 14px; line-height: 1.5; margin: 0 0 16px; }
    .btn { display: block; width: 100%; box-sizing: border-box; text-align: center; padding: 13px 16px; border-radius: 10px; font-weight: 700; font-size: 15px; text-decoration: none; border: none; cursor: pointer; margin-bottom: 10px; }
    .btn-primary { background: #10b981; color: #052e16; }
    .btn-secondary { background: #334155; color: #f8fafc; }
    .tabs { display: flex; gap: 6px; background: #0f172a; padding: 4px; border-radius: 10px; margin-bottom: 14px; }
    .tab { flex: 1; padding: 9px 10px; border-radius: 8px; border: none; background: transparent; color: #94a3b8; font-weight: 700; font-size: 13px; cursor: pointer; }
    .tab.active { background: #334155; color: #f8fafc; }
    label { display: block; font-size: 12px; color: #cbd5e1; margin: 10px 0 4px; font-weight: 600; }
    input { width: 100%; box-sizing: border-box; padding: 11px 12px; border-radius: 8px; border: 1px solid #475569; background: #0f172a; color: #f8fafc; font-size: 14px; }
    .divider { text-align: center; color: #64748b; font-size: 12px; margin: 14px 0; }
    .status { padding: 10px 12px; border-radius: 8px; font-size: 13px; margin-top: 12px; display: none; }
    .status.ok { display: block; background: #064e3b; color: #a7f3d0; border: 1px solid #10b981; }
    .status.err { display: block; background: #7f1d1d; color: #fecaca; border: 1px solid #ef4444; }
  </style>
</head>
<body>
  <div class="card">
    <h1>{{safeHeading}}</h1>
    <p>Already have Split Wisely installed? Open the app directly to join right away.</p>

    <a id="openAppBtn" href="{{safeCustomScheme}}" class="btn btn-primary">Open in Split Wisely App</a>

    <div class="divider">Or continue in browser</div>

    <div class="tabs">
      <button type="button" id="tabSignIn" class="tab active">Sign In &amp; Join</button>
      <button type="button" id="tabSignUp" class="tab">Create Account</button>
    </div>

    <form id="signInForm" autocomplete="off">
      <input type="hidden" id="inviteGroupId" value="{{safeGroupId}}" />
      <label>Email</label>
      <input type="email" id="loginEmail" placeholder="you@example.com" required />
      <label>Password</label>
      <input type="password" id="loginPassword" placeholder="Enter your password" required />
      <button type="submit" class="btn btn-secondary" style="margin-top: 14px;">Sign In &amp; Join Group</button>
    </form>

    <form id="claimForm" autocomplete="off" style="display:none;">
      <input type="hidden" id="inviteToken" value="{{safeToken}}" />
      <label>Full Name</label>
      <input type="text" id="fullName" placeholder="Enter your full name" required />
      <label>Email</label>
      <input type="email" id="email" placeholder="you@example.com" required />
      <label>Create Password (min 8 chars, upper, lower, number, symbol)</label>
      <input type="password" id="password" placeholder="Create a password" required />
      <button type="submit" class="btn btn-secondary" style="margin-top: 14px;">Create Account &amp; Accept Invite</button>
    </form>

    <div id="statusBox" class="status"></div>
  </div>

  <script>
    const isAndroid = /Android/i.test(navigator.userAgent || "");
    document.getElementById("openAppBtn").href = isAndroid ? "{{safeAndroidIntent}}" : "{{safeCustomScheme}}";

    const tabSignIn = document.getElementById("tabSignIn");
    const tabSignUp = document.getElementById("tabSignUp");
    const signInForm = document.getElementById("signInForm");
    const claimForm = document.getElementById("claimForm");
    const statusBox = document.getElementById("statusBox");

    tabSignIn.addEventListener("click", () => {
      tabSignIn.classList.add("active");
      tabSignUp.classList.remove("active");
      signInForm.style.display = "block";
      claimForm.style.display = "none";
      statusBox.style.display = "none";
    });

    tabSignUp.addEventListener("click", () => {
      tabSignUp.classList.add("active");
      tabSignIn.classList.remove("active");
      claimForm.style.display = "block";
      signInForm.style.display = "none";
      statusBox.style.display = "none";
    });

    signInForm.addEventListener("submit", async (e) => {
      e.preventDefault();
      statusBox.className = "status";
      statusBox.textContent = "Signing in...";
      statusBox.style.display = "block";
      const gId = document.getElementById("inviteGroupId").value.trim();

      try {
        const res = await fetch("/api/v1/auth/login", {
          method: "POST",
          headers: {
            "Content-Type": "application/json",
            "X-App-Client": "spliwisely-mobile-v1"
          },
          body: JSON.stringify({
            email: document.getElementById("loginEmail").value.trim(),
            password: document.getElementById("loginPassword").value
          })
        });
        const data = await res.json();
        if (!res.ok || !data.success || !data.data?.accessToken) {
          throw new Error(data.message || "Invalid email or password");
        }
        if (gId) {
          const joinRes = await fetch("/api/v1/groups/" + encodeURIComponent(gId) + "/join", {
            method: "POST",
            headers: {
              "Authorization": "Bearer " + data.data.accessToken,
              "X-App-Client": "spliwisely-mobile-v1"
            }
          });
          const joinData = await joinRes.json();
          if (!joinRes.ok || !joinData.success) {
            throw new Error(joinData.message || "Could not join group");
          }
        }
        statusBox.className = "status ok";
        statusBox.textContent = "You're in! Open Split Wisely to view your group.";
      } catch (err) {
        statusBox.className = "status err";
        statusBox.textContent = err.message;
      }
    });

    claimForm.addEventListener("submit", async (e) => {
      e.preventDefault();
      statusBox.className = "status";
      statusBox.textContent = "Creating account...";
      statusBox.style.display = "block";

      const params = new URLSearchParams(window.location.search);
      const tokenVal = document.getElementById("inviteToken").value.trim() || params.get("invite") || params.get("token") || null;
      const refVal = params.get("ref") ? params.get("ref").trim() : null;
      const isGuidRef = refVal && /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i.test(refVal);
      const gId = document.getElementById("inviteGroupId").value.trim();

      try {
        const res = await fetch("/api/v1/auth/register", {
          method: "POST",
          headers: {
            "Content-Type": "application/json",
            "X-App-Client": "spliwisely-mobile-v1"
          },
          body: JSON.stringify({
            fullName: document.getElementById("fullName").value.trim(),
            email: document.getElementById("email").value.trim(),
            phone: null,
            password: document.getElementById("password").value,
            defaultCurrency: "INR",
            inviteToken: tokenVal,
            referredByUserId: isGuidRef ? refVal : null,
            referralCode: refVal && !isGuidRef ? refVal : null
          })
        });
        const data = await res.json();
        if (!res.ok || !data.success) {
          const errDetail = data.errors ? Object.values(data.errors).flat().join("; ") : "";
          throw new Error(errDetail || data.message || "Registration failed");
        }
        if (gId && data.data?.accessToken) {
          await fetch("/api/v1/groups/" + encodeURIComponent(gId) + "/join", {
            method: "POST",
            headers: {
              "Authorization": "Bearer " + data.data.accessToken,
              "X-App-Client": "spliwisely-mobile-v1"
            }
          });
        }
        statusBox.className = "status ok";
        statusBox.textContent = "Account created and linked to your group! Open Split Wisely and log in.";
      } catch (err) {
        statusBox.className = "status err";
        statusBox.textContent = err.message;
      }
    });
  </script>
</body>
</html>
""";
            return Results.Content(html, "text/html");
        }).AllowAnonymous();

        app.MapGet("/verify", async (HttpContext ctx, AppDbContext db, IOtpService otpService, IConfiguration config, ILoggerFactory loggerFactory) =>
        {
            var tokenParam = ctx.Request.Query["token"].ToString().Trim();
            var email = ctx.Request.Query["email"].ToString().Trim().ToLowerInvariant();
            var code = ctx.Request.Query["code"].ToString().Trim();

            if (!string.IsNullOrWhiteSpace(tokenParam))
            {
                var secret = config["Jwt:Secret"] ?? Environment.GetEnvironmentVariable("JWT_SECRET") ?? "finloop-verify-fallback-key";
                var decryptedJson = CryptoHelper.TryDecryptToken(tokenParam, secret);
                if (!string.IsNullOrWhiteSpace(decryptedJson))
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(decryptedJson);
                        if (doc.RootElement.TryGetProperty("email", out var eProp))
                            email = (eProp.GetString() ?? "").Trim().ToLowerInvariant();
                        if (doc.RootElement.TryGetProperty("code", out var cProp))
                            code = (cProp.GetString() ?? "").Trim();
                    }
                    catch { }
                }
            }

            var verified = false;
            var message = "Invalid or expired verification link. Please request a new verification email from Account Settings.";

            try
            {
                if (!string.IsNullOrWhiteSpace(email) && !string.IsNullOrWhiteSpace(code))
                {
                    var normalizedEmail = email.ToUpperInvariant();
                    var user = await db.Users.FirstOrDefaultAsync(u => u.NormalizedEmail == normalizedEmail && !u.IsDeleted);
                    if (user != null)
                    {
                        if (user.EmailConfirmed)
                        {
                            verified = true;
                            message = "Your email address is already verified. You can return to Split Wisely.";
                        }
                        else
                        {
                            var (valid, _) = await otpService.VerifyAndConsumeAsync(user.Id, "EmailVerification", code);
                            if (valid)
                            {
                                user.EmailConfirmed = true;
                                user.UpdatedAt = DateTime.UtcNow;
                                await db.SaveChangesAsync();
                                verified = true;
                                message = "Your email address has been verified! Return to the Split Wisely app — your profile will update automatically.";
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                loggerFactory.CreateLogger("EmailVerify").LogError(ex, "[VERIFY] Failed verifying email {Email}", email);
                message = "Unable to verify email right now. Please try again in a moment.";
            }

            var title = verified ? "Email Verified" : "Verification Failed";
            var badgeBg = verified ? "#064e3b" : "#7f1d1d";
            var badgeFg = verified ? "#6ee7b7" : "#fca5a5";
            var safeMsg = WebUtility.HtmlEncode(message);

            var html = $$"""
<!doctype html>
<html lang="en">
<head>
  <meta charset="utf-8" />
  <meta name="viewport" content="width=device-width, initial-scale=1" />
  <title>{{title}} - Split Wisely</title>
  <style>
    body { font-family: -apple-system, BlinkMacSystemFont, "Segoe UI", Roboto, sans-serif; background: #0f172a; color: #f8fafc; margin: 0; padding: 20px; display: flex; justify-content: center; align-items: center; min-height: 100vh; }
    .card { background: #1e293b; border: 1px solid #334155; border-radius: 16px; padding: 28px; max-width: 420px; width: 100%; text-align: center; box-shadow: 0 10px 25px rgba(0,0,0,0.4); }
    .badge { display: inline-block; padding: 6px 12px; border-radius: 999px; font-size: 13px; font-weight: 600; background: {{badgeBg}}; color: {{badgeFg}}; margin-bottom: 14px; }
    h1 { font-size: 22px; margin: 0 0 10px; }
    p { color: #cbd5e1; font-size: 14px; line-height: 1.5; margin: 0; }
  </style>
</head>
<body>
  <div class="card">
    <div class="badge">{{title}}</div>
    <h1>{{title}}</h1>
    <p>{{safeMsg}}</p>
  </div>
</body>
</html>
""";
            return Results.Content(html, "text/html");
        }).AllowAnonymous();

        app.MapGet("/reset-password", (HttpContext ctx, IConfiguration config) =>
        {
            var email = ctx.Request.Query["email"].ToString();
            var code = ctx.Request.Query["code"].ToString();
            var scheme = config["DeepLinks:AppScheme"] ?? "spliwisely";
            var qs = $"email={Uri.EscapeDataString(email)}&code={Uri.EscapeDataString(code)}";
            var customSchemeUrl = $"{scheme}://reset-password?{qs}";
            var safeCustomScheme = WebUtility.HtmlEncode(customSchemeUrl);
            var safeEmail = WebUtility.HtmlEncode(email);
            var safeCode = WebUtility.HtmlEncode(code);

            var html = $$"""
<!doctype html>
<html lang="en">
<head>
  <meta charset="utf-8" />
  <meta name="viewport" content="width=device-width, initial-scale=1" />
  <title>Reset Password - Split Wisely</title>
  <style>
    body { font-family: -apple-system, BlinkMacSystemFont, "Segoe UI", Roboto, sans-serif; background: #0f172a; color: #f8fafc; margin: 0; padding: 20px; display: flex; justify-content: center; align-items: center; min-height: 100vh; }
    .card { background: #1e293b; border: 1px solid #334155; border-radius: 16px; padding: 24px; max-width: 420px; width: 100%; box-shadow: 0 10px 25px rgba(0,0,0,0.4); }
    h1 { font-size: 20px; margin: 0 0 8px; }
    p { color: #94a3b8; font-size: 14px; line-height: 1.5; margin: 0 0 16px; }
    label { display: block; font-size: 12px; font-weight: 600; color: #cbd5e1; margin-bottom: 6px; }
    input { width: 100%; box-sizing: border-box; padding: 10px 12px; border-radius: 8px; border: 1px solid #475569; background: #0f172a; color: #f8fafc; font-size: 14px; margin-bottom: 14px; }
    .btn { display: block; width: 100%; box-sizing: border-box; text-align: center; background: #059669; color: #fff; font-weight: 600; padding: 12px; border-radius: 8px; border: none; cursor: pointer; text-decoration: none; font-size: 15px; }
    .btn-secondary { background: #334155; margin-bottom: 16px; }
    .status { margin-top: 12px; font-size: 13px; padding: 10px; border-radius: 8px; display: none; }
    .status.ok { display: block; background: #064e3b; color: #6ee7b7; }
    .status.err { display: block; background: #7f1d1d; color: #fca5a5; }
  </style>
</head>
<body>
  <div class="card">
    <h1>Reset your password</h1>
    <p>Open the Split Wisely app or set your new password below.</p>
    <a class="btn btn-secondary" href="{{safeCustomScheme}}">Open Split Wisely App</a>
    <form id="resetForm">
      <input type="hidden" id="email" value="{{safeEmail}}" />
      <input type="hidden" id="code" value="{{safeCode}}" />
      <label for="newPassword">New Password</label>
      <input type="password" id="newPassword" minlength="8" required placeholder="At least 8 characters" />
      <label for="confirmPassword">Confirm New Password</label>
      <input type="password" id="confirmPassword" minlength="8" required placeholder="Re-enter new password" />
      <button type="submit" class="btn">Reset Password</button>
    </form>
    <div id="statusBox" class="status"></div>
  </div>
  <script>
    setTimeout(function() { window.location.href = "{{safeCustomScheme}}"; }, 250);
    document.getElementById("resetForm").addEventListener("submit", async function(e) {
      e.preventDefault();
      const statusBox = document.getElementById("statusBox");
      const pw = document.getElementById("newPassword").value;
      const cpw = document.getElementById("confirmPassword").value;
      if (pw !== cpw) {
        statusBox.className = "status err";
        statusBox.textContent = "Passwords do not match.";
        return;
      }
      try {
        const res = await fetch("/api/v1/auth/reset-password", {
          method: "POST",
          headers: {
            "Content-Type": "application/json",
            "X-App-Client": "spliwisely-mobile-v1"
          },
          body: JSON.stringify({
            email: document.getElementById("email").value,
            code: document.getElementById("code").value,
            newPassword: pw
          })
        });
        const data = await res.json();
        if (!res.ok || !data.success) throw new Error(data.message || "Reset failed");
        statusBox.className = "status ok";
        statusBox.textContent = "Password updated! You can now sign in on Split Wisely.";
      } catch (err) {
        statusBox.className = "status err";
        statusBox.textContent = err.message;
      }
    });
  </script>
</body>
</html>
""";
            return Results.Content(html, "text/html");
        }).AllowAnonymous();

        app.MapGet("/g/{shareToken}", async (string shareToken, HttpContext ctx, AppDbContext db) =>
        {
            var token = (shareToken ?? string.Empty).Trim();
            var group = string.IsNullOrWhiteSpace(token)
                ? null
                : await db.Groups
                    .Include(g => g.Members)
                    .AsNoTracking()
                    .FirstOrDefaultAsync(g => g.ShareToken == token && !g.IsDeleted);

            if (group == null)
            {
                return Results.Content("""
<!doctype html>
<html lang="en">
<head><meta charset="utf-8" /><meta name="viewport" content="width=device-width, initial-scale=1" /><title>Group Not Found · Split Wisely</title>
<style>body{font-family:-apple-system,BlinkMacSystemFont,"Segoe UI",Roboto,sans-serif;background:#0f172a;color:#f8fafc;margin:0;padding:24px;display:flex;justify-content:center;align-items:center;min-height:100vh}.card{background:#1e293b;border:1px solid #334155;border-radius:18px;padding:28px;max-width:420px;width:100%;text-align:center}h1{margin:0 0 8px;font-size:20px}p{color:#94a3b8;font-size:14px;line-height:1.5}</style></head>
<body><div class="card"><h1>Link Unavailable</h1><p>This group view link is invalid or has been disabled by a member.</p></div></body>
</html>
""", "text/html", statusCode: 404);
            }

            var memberIds = group.Members.Select(m => m.UserId).ToList();
            var userNames = await db.Users
                .AsNoTracking()
                .Where(u => memberIds.Contains(u.Id))
                .ToDictionaryAsync(u => u.Id, u => string.IsNullOrWhiteSpace(u.FullName) ? "Member" : u.FullName.Trim());

            string NameOf(Guid uid) => userNames.TryGetValue(uid, out var n) ? n : "Member";

            var expenses = await db.Expenses
                .Include(e => e.Splits)
                .AsNoTracking()
                .Where(e => e.GroupId == group.Id && !e.IsDeleted)
                .OrderByDescending(e => e.ExpenseDate)
                .ToListAsync();

            var settlements = await db.Settlements
                .AsNoTracking()
                .Where(s => s.GroupId == group.Id && !s.IsDeleted && s.Status == "approved")
                .ToListAsync();

            var spendByCurrency = new Dictionary<string, long>();
            var netByCurrency = new Dictionary<string, Dictionary<Guid, long>>();

            void AddNet(string curr, Guid uid, long delta)
            {
                if (!netByCurrency.TryGetValue(curr, out var map))
                {
                    map = new Dictionary<Guid, long>();
                    netByCurrency[curr] = map;
                }
                map[uid] = map.TryGetValue(uid, out var cur) ? cur + delta : delta;
            }

            foreach (var exp in expenses)
            {
                var curr = string.IsNullOrWhiteSpace(exp.Currency) ? "INR" : exp.Currency.ToUpperInvariant();
                spendByCurrency[curr] = spendByCurrency.TryGetValue(curr, out var tot) ? tot + exp.AmountPaise : exp.AmountPaise;
                AddNet(curr, exp.PaidByUserId, exp.AmountPaise);
                foreach (var sp in exp.Splits)
                    AddNet(curr, sp.UserId, -sp.OwedPaise);
            }

            foreach (var st in settlements)
            {
                var curr = string.IsNullOrWhiteSpace(st.Currency) ? "INR" : st.Currency.ToUpperInvariant();
                AddNet(curr, st.FromUserId, st.AmountPaise);
                AddNet(curr, st.ToUserId, -st.AmountPaise);
            }

            string FormatMoney(long paise, string curr)
            {
                var sym = curr switch { "USD" => "$", "EUR" => "€", "GBP" => "£", "AED" => "AED ", _ => "₹" };
                var culture = curr == "INR"
                    ? System.Globalization.CultureInfo.GetCultureInfo("en-IN")
                    : System.Globalization.CultureInfo.GetCultureInfo("en-US");
                var absMajor = Math.Abs(paise) / 100m;
                var formatted = absMajor.ToString(absMajor % 1m == 0 ? "#,##0" : "#,##0.00", culture);
                return paise < 0 ? $"-{sym}{formatted}" : $"{sym}{formatted}";
            }

            var totalSpendHtml = spendByCurrency.Count == 0
                ? FormatMoney(0, "INR")
                : string.Join(" · ", spendByCurrency.Select(kv => FormatMoney(kv.Value, kv.Key)));

            var transfersSb = new System.Text.StringBuilder();
            foreach (var (curr, map) in netByCurrency)
            {
                var debtors = map.Where(kv => kv.Value < 0).Select(kv => (Id: kv.Key, Amt: -kv.Value)).OrderByDescending(x => x.Amt).ToList();
                var creditors = map.Where(kv => kv.Value > 0).Select(kv => (Id: kv.Key, Amt: kv.Value)).OrderByDescending(x => x.Amt).ToList();
                int d = 0, c = 0;
                while (d < debtors.Count && c < creditors.Count)
                {
                    var take = Math.Min(debtors[d].Amt, creditors[c].Amt);
                    if (take > 0)
                    {
                        var fromName = WebUtility.HtmlEncode(NameOf(debtors[d].Id));
                        var toName = WebUtility.HtmlEncode(NameOf(creditors[c].Id));
                        transfersSb.Append($"""
<div class="row"><span><strong>{fromName}</strong> owes <strong>{toName}</strong></span><span class="amt">{WebUtility.HtmlEncode(FormatMoney(take, curr))}</span></div>
""");
                    }
                    debtors[d] = (debtors[d].Id, debtors[d].Amt - take);
                    creditors[c] = (creditors[c].Id, creditors[c].Amt - take);
                    if (debtors[d].Amt == 0) d++;
                    if (creditors[c].Amt == 0) c++;
                }
            }

            var transfersHtml = transfersSb.Length > 0
                ? transfersSb.ToString()
                : "<div class=\"muted\">All settled up! No pending balances.</div>";

            var expensesSb = new System.Text.StringBuilder();
            foreach (var exp in expenses.Take(30))
            {
                var curr = string.IsNullOrWhiteSpace(exp.Currency) ? "INR" : exp.Currency.ToUpperInvariant();
                var titleEnc = WebUtility.HtmlEncode(exp.Title);
                var payerEnc = WebUtility.HtmlEncode(NameOf(exp.PaidByUserId));
                var dateStr = exp.ExpenseDate.ToString("dd MMM yyyy");
                var amtStr = WebUtility.HtmlEncode(FormatMoney(exp.AmountPaise, curr));
                expensesSb.Append($"""
<div class="row">
  <div>
    <div class="exp-title">{titleEnc}</div>
    <div class="muted">{dateStr} · Paid by {payerEnc}</div>
  </div>
  <div class="amt">{amtStr}</div>
</div>
""");
            }

            var expensesHtml = expensesSb.Length > 0
                ? expensesSb.ToString()
                : "<div class=\"muted\">No expenses logged yet.</div>";

            var safeGroupName = WebUtility.HtmlEncode(group.Name);
            var joinUrl = $"{ctx.Request.Scheme}://{ctx.Request.Host}/join?groupId={Uri.EscapeDataString(group.Id.ToString())}";
            var safeJoinUrl = WebUtility.HtmlEncode(joinUrl);

            var html = $$"""
<!doctype html>
<html lang="en">
<head>
  <meta charset="utf-8" />
  <meta name="viewport" content="width=device-width, initial-scale=1" />
  <title>{{safeGroupName}} · Split Wisely</title>
  <style>
    body { font-family: -apple-system, BlinkMacSystemFont, "Segoe UI", Roboto, sans-serif; background: #0b1120; color: #f8fafc; margin: 0; padding: 20px; display: flex; justify-content: center; }
    .wrap { max-width: 520px; width: 100%; display: flex; flex-direction: column; gap: 14px; padding-bottom: 32px; }
    .card { background: #151e32; border: 1px solid #26334d; border-radius: 18px; padding: 18px; }
    .badge { display: inline-block; font-size: 11px; font-weight: 700; letter-spacing: 0.6px; text-transform: uppercase; color: #a78bfa; background: rgba(139,92,246,0.16); padding: 4px 10px; border-radius: 999px; margin-bottom: 8px; }
    h1 { margin: 0 0 6px; font-size: 22px; }
    .meta { color: #94a3b8; font-size: 13px; }
    .stat-box { margin-top: 14px; padding: 12px 14px; background: #0f172a; border-radius: 12px; border: 1px solid #26334d; display: flex; justify-content: space-between; align-items: center; }
    h2 { margin: 0 0 10px; font-size: 13px; letter-spacing: 0.7px; text-transform: uppercase; color: #94a3b8; }
    .row { display: flex; justify-content: space-between; align-items: center; gap: 12px; padding: 10px 0; border-top: 1px solid #222f46; font-size: 14px; }
    .row:first-of-type { border-top: 0; padding-top: 2px; }
    .exp-title { font-weight: 600; color: #f1f5f9; }
    .muted { color: #94a3b8; font-size: 12.5px; margin-top: 2px; }
    .amt { font-weight: 700; color: #34d399; white-space: nowrap; font-variant-numeric: tabular-nums; }
    .cta { display: block; text-align: center; padding: 13px 16px; border-radius: 12px; background: #6366f1; color: #fff; text-decoration: none; font-weight: 700; font-size: 15px; }
  </style>
</head>
<body>
  <div class="wrap">
    <div class="card">
      <div class="badge">Read-Only Guest View</div>
      <h1>{{safeGroupName}}</h1>
      <div class="meta">{{group.Members.Count}} members · {{expenses.Count}} expenses</div>
      <div class="stat-box">
        <span class="meta">Total group spend</span>
        <strong style="font-size:17px;">{{WebUtility.HtmlEncode(totalSpendHtml)}}</strong>
      </div>
    </div>

    <div class="card">
      <h2>Balances</h2>
      {{transfersHtml}}
    </div>

    <div class="card">
      <h2>Recent Expenses</h2>
      {{expensesHtml}}
    </div>

    <a class="cta" href="{{safeJoinUrl}}">Join Group &amp; Log Expenses</a>
  </div>
</body>
</html>
""";
            return Results.Content(html, "text/html");
        }).AllowAnonymous();
    }
}
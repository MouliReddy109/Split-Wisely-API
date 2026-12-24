using System.Net.Http.Json;
using System.Text.Json;
using Finloop.Application.Interfaces;
using Microsoft.Extensions.Logging;

namespace Finloop.Infrastructure.Services;

public class ExpoPushService : IExpoPushService
{
    private readonly HttpClient _http;
    private readonly ILogger<ExpoPushService> _logger;

    public ExpoPushService(HttpClient http, ILogger<ExpoPushService> logger)
    {
        _http = http;
        _logger = logger;
    }

    public async Task<ExpoPushResult> SendToUsersAsync(
        IEnumerable<string> expoPushTokens,
        string title,
        string body,
        string channelId = "expenses",
        object? data = null)
    {
        var tokens = expoPushTokens
            .Where(t => !string.IsNullOrWhiteSpace(t) &&
                        (t.StartsWith("ExponentPushToken[", StringComparison.Ordinal) ||
                         t.StartsWith("ExpoPushToken[", StringComparison.Ordinal)))
            .Distinct()
            .ToList();

        if (tokens.Count == 0)
            return new ExpoPushResult(0, 0, 0, Array.Empty<string>());

        var accepted = 0;
        var failed = 0;
        var invalidTokens = new List<string>();

        foreach (var chunk in tokens.Chunk(100))
        {
            var messages = chunk.Select(token => new
            {
                to = token,
                title,
                body,
                sound = "default",
                channelId,
                priority = "high",
                data = data ?? new { }
            }).ToList();

            try
            {
                using var res = await _http.PostAsJsonAsync("https://exp.host/--/api/v2/push/send", messages);
                var raw = await res.Content.ReadAsStringAsync();
                if (!res.IsSuccessStatusCode)
                {
                    failed += chunk.Length;
                    _logger.LogWarning("Expo push send failed ({Status}): {Error}", (int)res.StatusCode, raw);
                    continue;
                }

                using var doc = JsonDocument.Parse(raw);
                if (doc.RootElement.TryGetProperty("data", out var dataArr) && dataArr.ValueKind == JsonValueKind.Array)
                {
                    var idx = 0;
                    foreach (var ticket in dataArr.EnumerateArray())
                    {
                        var token = idx < chunk.Length ? chunk[idx] : string.Empty;
                        var status = ticket.TryGetProperty("status", out var s) ? s.GetString() : null;
                        if (string.Equals(status, "ok", StringComparison.OrdinalIgnoreCase))
                        {
                            accepted++;
                        }
                        else
                        {
                            failed++;
                            var errCode = ticket.TryGetProperty("details", out var d) &&
                                          d.TryGetProperty("error", out var ec)
                                ? ec.GetString()
                                : null;
                            var msg = ticket.TryGetProperty("message", out var m) ? m.GetString() : null;
                            _logger.LogWarning("Expo push ticket error for {Token}: {Code} {Message}", token, errCode, msg);
                            if (string.Equals(errCode, "DeviceNotRegistered", StringComparison.OrdinalIgnoreCase) &&
                                !string.IsNullOrEmpty(token))
                            {
                                invalidTokens.Add(token);
                            }
                        }
                        idx++;
                    }
                }
                else
                {
                    accepted += chunk.Length;
                }
            }
            catch (Exception ex)
            {
                failed += chunk.Length;
                _logger.LogWarning(ex, "Expo push send threw an exception");
            }
        }

        return new ExpoPushResult(tokens.Count, accepted, failed, invalidTokens);
    }
}

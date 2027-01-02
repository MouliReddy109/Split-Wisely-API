namespace Finloop.Api.Services;

public static class WebUrlHelper
{
    public static string GetWebBaseUrl(IConfiguration? config = null)
    {
        var configured = config?["Frontend:WebUrl"]
            ?? config?["WebAppUrl"]
            ?? Environment.GetEnvironmentVariable("FRONTEND_WEB_URL");
        return (configured ?? string.Empty).Trim().TrimEnd('/');
    }
}

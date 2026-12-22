using Asp.Versioning;
using Finloop.Application.Common;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Finloop.Api.Controllers;

public record AppVersionResponse(
    string LatestVersion,
    string MinRequiredVersion,
    string AndroidUrl,
    string IosUrl,
    string ReleaseNotes
);

[AllowAnonymous]
[ApiController]
[ApiVersion("1.0")]
[Route("api/v{version:apiVersion}/[controller]")]
public class AppController : ControllerBase
{
    private readonly IConfiguration _config;

    public AppController(IConfiguration config)
    {
        _config = config;
    }

    [HttpGet("version")]
    public ActionResult<ApiResponse<AppVersionResponse>> GetVersion()
    {
        var section = _config.GetSection("AppVersion");
        var latest = section["LatestVersion"] ?? "1.0.0";
        var minRequired = section["MinRequiredVersion"] ?? "1.0.0";
        var androidUrl = section["AndroidUrl"] ?? "https://play.google.com/store/apps/details?id=com.mouli.splitwisely";
        var iosUrl = section["IosUrl"] ?? "https://apps.apple.com/";
        var releaseNotes = section["ReleaseNotes"] ?? string.Empty;

        return Ok(ApiResponse<AppVersionResponse>.Ok(
            new AppVersionResponse(latest, minRequired, androidUrl, iosUrl, releaseNotes)));
    }
}

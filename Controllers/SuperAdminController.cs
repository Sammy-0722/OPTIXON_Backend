using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using AIManagement.Api.services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;

namespace AIManagement.Api.Controllers;

public sealed record SuperAdminLoginRequest(string? Email, string? Password);
public sealed record ChangeCredentialsRequest(
    string? CurrentPassword, string? NewName, string? NewEmail, string? NewPassword);
public sealed record CompanyAccessRequest(
    bool? Activated, List<string>? EnabledModels, Dictionary<string, DateTime>? ModelExpiresAtUtc);

[ApiController]
[Route("api/superadmin")]
public class SuperAdminController : ControllerBase
{
    private readonly SuperAdminService _admin;
    private readonly IConfiguration _config;

    public SuperAdminController(SuperAdminService admin, IConfiguration config)
    {
        _admin = admin;
        _config = config;
    }

    private string CookieName =>
        string.IsNullOrWhiteSpace(_config["Jwt:CookieName"]) ? "aim_auth_token" : _config["Jwt:CookieName"]!;

    private void SetAuthCookie(string token, DateTime expiresAt)
    {
        Response.Cookies.Append(CookieName, token, new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Lax,
            Secure = Request.IsHttps,
            Expires = new DateTimeOffset(expiresAt, TimeSpan.Zero),
            Path = "/"
        });
    }

    private IActionResult SessionResponse(SuperAdminSession s)
    {
        SetAuthCookie(s.Token, s.ExpiresAt);
        return Ok(new
        {
            token = s.Token,
            expiresAt = s.ExpiresAt,
            user = new { id = s.Id, email = s.Email, fullName = s.FullName, tenantId = s.TenantId, role = s.Role }
        });
    }

    private static async Task Delay(CancellationToken ct)
    {
        try { await Task.Delay(500, ct); } catch (OperationCanceledException) { }
    }

    // POST /api/superadmin/auth/login
    [AllowAnonymous]
    [HttpPost("auth/login")]
    public async Task<IActionResult> Login([FromBody] SuperAdminLoginRequest req, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.Email) || string.IsNullOrEmpty(req.Password))
            return BadRequest(new { error = "Email and password are required." });

        var session = _admin.Login(req.Email, req.Password);
        if (session == null)
        {
            await Delay(ct); // slows down password guessing
            return Unauthorized(new { error = "Invalid email or password." });
        }

        return SessionResponse(session);
    }

    // POST /api/superadmin/auth/change-credentials
    [Authorize(Roles = "SuperAdmin")]
    [HttpPost("auth/change-credentials")]
    public async Task<IActionResult> ChangeCredentials([FromBody] ChangeCredentialsRequest req, CancellationToken ct)
    {
        var result = _admin.ChangeCredentials(req.CurrentPassword, req.NewName, req.NewEmail, req.NewPassword);
        if (!result.Ok)
        {
            if (result.Error == "Current password is incorrect.") await Delay(ct);
            return BadRequest(new { error = result.Error });
        }

        return SessionResponse(result.Session!);
    }

    // GET /api/superadmin/overview
    [Authorize(Roles = "SuperAdmin")]
    [HttpGet("overview")]
    public async Task<IActionResult> Overview(CancellationToken ct) =>
        Ok(await _admin.GetOverviewAsync(ct));

    // GET /api/superadmin/companies
    [Authorize(Roles = "SuperAdmin")]
    [HttpGet("companies")]
    public async Task<IActionResult> Companies(CancellationToken ct) =>
        Ok(await _admin.GetCompaniesAsync(ct));

    // PUT /api/superadmin/companies/{tenantId}/access
    [Authorize(Roles = "SuperAdmin")]
    [HttpPut("companies/{tenantId}/access")]
    public IActionResult SetAccess(string tenantId, [FromBody] CompanyAccessRequest req)
    {
        var result = _admin.UpdateAccess(
            tenantId, new AccessUpdate(req.Activated, req.EnabledModels, req.ModelExpiresAtUtc));

        return result.Ok
            ? Ok(result.State)
            : StatusCode(result.StatusCode, new { error = result.Error });
    }

    // DELETE /api/superadmin/companies/{tenantId}
    [Authorize(Roles = "SuperAdmin")]
    [HttpDelete("companies/{tenantId}")]
    public async Task<IActionResult> RemoveCompany(string tenantId, CancellationToken ct)
    {
        var actor = User.FindFirstValue(ClaimTypes.Email) ?? User.FindFirstValue("email");
        var result = await _admin.RemoveCompanyAsync(tenantId, actor, ct);

        return result.Ok
            ? Ok(new
            {
                removed = true,
                tenantId = result.TenantId,
                removedAtUtc = result.RemovedAtUtc,
                message = "Company removed and access revoked."
            })
            : StatusCode(result.StatusCode, new { error = result.Error, message = result.Error });
    }

    // GET /api/superadmin/detections?days=1|7|30&companyId=<tenantId optional>
    [Authorize(Roles = "SuperAdmin")]
    [HttpGet("detections")]
    public async Task<IActionResult> Detections(
        [FromQuery] int days = 1, [FromQuery] string? companyId = null, CancellationToken ct = default)
    {
        if (days != 1 && days != 7 && days != 30)
            return BadRequest(new { error = "days must be 1, 7 or 30." });

        var tenant = string.IsNullOrWhiteSpace(companyId) ? null : companyId.Trim();
        if (tenant != null && !SuperAdminService.IsValidTenantId(tenant))
            return BadRequest(new { error = "Invalid company id." });

        return Ok(await _admin.GetDetectionsAsync(tenant, days, ct));
    }

    // GET /api/superadmin/health
    [Authorize(Roles = "SuperAdmin")]
    [HttpGet("health")]
    public async Task<IActionResult> Health(CancellationToken ct) =>
        Ok(await _admin.GetHealthAsync(ct));

    [Authorize(Roles = "SuperAdmin")]
    [HttpGet("catalog")]
    public IActionResult GetCatalog([FromServices] CatalogStore catalog)
        => Ok(catalog.GetAll());

    [Authorize(Roles = "SuperAdmin")]
    [HttpPut("catalog/{modelId}")]
    public IActionResult UpdateCatalogItem(
        string modelId,
        [FromBody] CatalogPatch patch,
        [FromServices] CatalogStore catalog)
    {
        if (patch is { PriceMonthly: null, DefaultMonths: null, MaxCameras: null, AvailableToBuy: null })
            return BadRequest(new { message = "Nothing to update." });
        if (patch.PriceMonthly < 0)
            return BadRequest(new { message = "Price must be 0 or more." });
        if (patch.DefaultMonths is < 1 or > 60)
            return BadRequest(new { message = "Default period must be 1 to 60 months." });
        if (patch.MaxCameras is < 1 or > 1000)
            return BadRequest(new { message = "Max cameras must be 1 to 1000." });

        var updated = catalog.Update(modelId, patch);
        return updated is null
            ? NotFound(new { message = $"Unknown model '{modelId}'." })
            : Ok(updated);
    }

    // Program.cs, before builder.Build():
    // builder.Services.AddSingleton<CatalogStore>();

}
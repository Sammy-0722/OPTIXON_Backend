using System.Net.Mail;
using AIManagement.Api.Models;
using AIManagement.Api.Repositories;
using AIManagement.Api.services;
using Microsoft.AspNetCore.Mvc;

namespace AIManagement.Api.Controllers;

[ApiController]
[Route("api/setup")]
public class SetupController : ControllerBase
{
    private const string Tenant = "default";   // later: read from the JWT
    private static readonly string[] KnownModels = { "face", "phone", "traffic" };
    private static readonly string[] KnownPlans = { "monthly", "yearly" };

    private readonly SetupStore _store;
    private readonly CameraStore _cameras;
    private readonly FaceRepository _faces;

    public SetupController(SetupStore store, CameraStore cameras, FaceRepository faces)
    {
        _store = store;
        _cameras = cameras;
        _faces = faces;
    }

    // ---------- request bodies ----------
    public record CompanyRequest(
        string Name, string? Industry, string? Size, string? Country,
        string? ContactName, string ContactEmail, string? ContactPhone);

    public record PurchaseRequest(List<string> Models, string? Plan);
    public record AlertsRequest(List<string> Emails, int? PhoneAlertSeconds, bool? NotifyOnUnknownFaces);
    public record StepRequest(int Step);

    // ---------- read ----------
    // The wizard calls this on load and after every save.
    [HttpGet]
    public async Task<IActionResult> Get() => Ok(await BuildAsync());

    // The models a company can buy. Prices and expiry will come from the Super Admin later.
    [HttpGet("catalog")]
    public IActionResult Catalog() => Ok(new[]
    {
        new { id = "face",    name = "Face Recognition",   description = "Recognise employees from camera, image and video" },
        new { id = "phone",   name = "Phone Detection",    description = "Alert when a phone is held in the hand" },
        new { id = "traffic", name = "Traffic Management", description = "Lane, speed and number-plate detection" }
    });

    // ---------- step 1: company ----------
    [HttpPut("company")]
    public async Task<IActionResult> SaveCompany([FromBody] CompanyRequest r)
    {
        if (string.IsNullOrWhiteSpace(r.Name))
            return BadRequest(new { message = "Company name is required." });

        if (!IsEmail(r.ContactEmail))
            return BadRequest(new { message = "A valid contact email is required." });

        _store.Update(Tenant, s => s.Company = new CompanyInfo
        {
            Name = r.Name.Trim(),
            Industry = r.Industry?.Trim() ?? "",
            Size = r.Size?.Trim() ?? "",
            Country = r.Country?.Trim() ?? "",
            ContactName = r.ContactName?.Trim() ?? "",
            ContactEmail = r.ContactEmail.Trim(),
            ContactPhone = r.ContactPhone?.Trim() ?? ""
        });

        return Ok(await BuildAsync());
    }

    // ---------- step 2: purchase ----------
    [HttpPut("purchase")]
    public async Task<IActionResult> SavePurchase([FromBody] PurchaseRequest r)
    {
        var models = (r.Models ?? new()).Select(m => m.Trim().ToLowerInvariant()).Distinct().ToList();

        if (models.Count == 0)
            return BadRequest(new { message = "Select at least one model." });

        var unknown = models.Where(m => !KnownModels.Contains(m)).ToList();
        if (unknown.Count > 0)
            return BadRequest(new { message = $"Unknown model: {string.Join(", ", unknown)}." });

        var plan = (r.Plan ?? "monthly").Trim().ToLowerInvariant();
        if (!KnownPlans.Contains(plan))
            return BadRequest(new { message = "Plan must be monthly or yearly." });

        _store.Update(Tenant, s =>
        {
            // Changing what is bought cancels an earlier payment
            var changed = !s.Purchase.Models.OrderBy(x => x).SequenceEqual(models.OrderBy(x => x))
                          || s.Purchase.Plan != plan;

            s.Purchase.Models = models;
            s.Purchase.Plan = plan;

            if (changed)
            {
                s.Purchase.Paid = false;
                s.Purchase.PaidAt = null;
                s.Purchase.ExpiresAt = null;
            }
        });

        return Ok(await BuildAsync());
    }

    // PLACEHOLDER: marks the purchase as paid. Replace the body with the real
    // payment check (gateway webhook or Super Admin approval) when it exists.
    [HttpPost("purchase/pay")]
    public async Task<IActionResult> Pay()
    {
        var current = _store.Get(Tenant);

        if (current.Purchase.Models.Count == 0)
            return BadRequest(new { message = "Select a model before paying." });

        _store.Update(Tenant, s =>
        {
            var now = DateTime.UtcNow;
            s.Purchase.Paid = true;
            s.Purchase.PaidAt = now;
            s.Purchase.ExpiresAt = s.Purchase.Plan == "yearly" ? now.AddYears(1) : now.AddMonths(1);
        });

        return Ok(await BuildAsync());
    }

    // ---------- step 5: alerts ----------
    [HttpPut("alerts")]
    public async Task<IActionResult> SaveAlerts([FromBody] AlertsRequest r)
    {
        var emails = (r.Emails ?? new())
            .Select(e => e.Trim().ToLowerInvariant())
            .Where(e => e.Length > 0)
            .Distinct()
            .ToList();

        if (emails.Count == 0)
            return BadRequest(new { message = "Add at least one alert email." });

        var bad = emails.FirstOrDefault(e => !IsEmail(e));
        if (bad != null)
            return BadRequest(new { message = $"\"{bad}\" is not a valid email." });

        var seconds = r.PhoneAlertSeconds ?? 20;
        if (seconds < 5 || seconds > 600)
            return BadRequest(new { message = "Phone alert time must be between 5 and 600 seconds." });

        _store.Update(Tenant, s => s.Alerts = new AlertSettings
        {
            Emails = emails,
            PhoneAlertSeconds = seconds,
            NotifyOnUnknownFaces = r.NotifyOnUnknownFaces ?? false
        });

        return Ok(await BuildAsync());
    }

    // ---------- remember where the user is (optional) ----------
    [HttpPut("step")]
    public async Task<IActionResult> SaveStep([FromBody] StepRequest r)
    {
        if (r.Step < 0 || r.Step > 5)
            return BadRequest(new { message = "Step must be between 0 and 5." });

        _store.Update(Tenant, s => s.CurrentStep = r.Step);
        return Ok(await BuildAsync());
    }

    // ---------- step 6: activate ----------
    [HttpPost("activate")]
    public async Task<IActionResult> Activate()
    {
        var view = await BuildAsync();

        if (view.Missing.Count > 0)
            return BadRequest(new
            {
                message = "Setup is not complete.",
                missing = view.Missing
            });

        _store.Update(Tenant, s =>
        {
            s.Activated = true;
            s.ActivatedAt ??= DateTime.UtcNow;
            s.CurrentStep = 5;
        });

        return Ok(await BuildAsync());
    }

    // ---------- shared view ----------
    public sealed record StepStatus(string Key, bool Done, bool Required);

    public sealed record SetupView(
        SetupState State,
        List<StepStatus> Steps,
        List<string> Missing,
        int CameraCount,
        int PeopleCount);

    private async Task<SetupView> BuildAsync()
    {
        var state = _store.Get(Tenant);
        var cameraCount = _cameras.ForTenant(Tenant).Count;
        var peopleCount = (await _faces.GetPeopleDetailsAsync()).Count;

        var needsPeople = state.Purchase.Models.Contains("face");

        var steps = new List<StepStatus>
        {
            new("company",  !string.IsNullOrWhiteSpace(state.Company.Name) && IsEmail(state.Company.ContactEmail), true),
            new("purchase", state.Purchase.Models.Count > 0 && state.Purchase.Paid, true),
            new("cameras",  cameraCount > 0, true),
            // People are only needed when Face Recognition was bought
            new("people",   !needsPeople || peopleCount > 0, needsPeople),
            new("alerts",   state.Alerts.Emails.Count > 0, true),
        };

        var missing = steps.Where(s => s.Required && !s.Done).Select(s => s.Key).ToList();

        return new SetupView(state, steps, missing, cameraCount, peopleCount);
    }

    private static bool IsEmail(string? value) =>
        !string.IsNullOrWhiteSpace(value) &&
        MailAddress.TryCreate(value.Trim(), out var a) &&
        a.Address == value.Trim();
}
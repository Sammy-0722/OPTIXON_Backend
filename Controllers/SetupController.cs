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

    public record PurchaseRequest(List<string> Models, string? Plan, string? Note);
    public record AlertsRequest(List<string> Emails, int? PhoneAlertSeconds, bool? NotifyOnUnknownFaces);
    public record StepRequest(int Step);
    public record EnabledModelsRequest(List<string>? EnabledModels);

    // ---------- read ----------
    // The wizard and the dashboard call this on load and after every save.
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
    // Before payment: replaces the selection (a changed selection cancels any earlier payment).
    // After payment: the paid models stay active. Extra models become PendingModels until /purchase/pay.
    [HttpPut("purchase")]
    public async Task<IActionResult> SavePurchase([FromBody] PurchaseRequest r)
    {
        var models = (r.Models ?? new()).Select(m => m.Trim().ToLowerInvariant()).Distinct().ToList();

        if (models.Count == 0)
            return BadRequest(new { message = "Select at least one model." });

        var unknown = models.Where(m => !KnownModels.Contains(m)).ToList();
        if (unknown.Count > 0)
            return BadRequest(new { message = $"Unknown model: {string.Join(", ", unknown)}." });

        var note = (r.Note ?? "").Trim();
        if (note.Length > 500)
            return BadRequest(new { message = "The note can be at most 500 characters." });

        var current = _store.Get(Tenant);
        var plan = (r.Plan ?? (current.Purchase.Paid ? current.Purchase.Plan : "monthly")).Trim().ToLowerInvariant();
        if (!KnownPlans.Contains(plan))
            return BadRequest(new { message = "Plan must be monthly or yearly." });

        // ---- already paid: add-ons only, nothing that is active gets switched off ----
        if (current.Purchase.Paid)
        {
            var dropped = current.Purchase.Models.Where(m => !models.Contains(m)).ToList();
            if (dropped.Count > 0)
                return BadRequest(new { message = $"You have already paid for {string.Join(", ", dropped)}. Paid models can't be removed here." });

            if (plan != current.Purchase.Plan)
                return BadRequest(new { message = $"New models use your current {current.Purchase.Plan} plan." });

            _store.Update(Tenant, s =>
            {
                s.Purchase.PendingModels = models.Where(m => !s.Purchase.Models.Contains(m)).ToList();
                s.Purchase.Note = note;
            });
            return Ok(await BuildAsync());
        }

        // ---- not paid yet (the wizard) ----
        _store.Update(Tenant, s =>
        {
            // Changing what is bought cancels an earlier payment
            var changed = !s.Purchase.Models.OrderBy(x => x).SequenceEqual(models.OrderBy(x => x))
                          || s.Purchase.Plan != plan;

            s.Purchase.Models = models;
            s.Purchase.Plan = plan;
            s.Purchase.Note = note;
            s.Purchase.PendingModels = new();

            // Never keep a model switched on that is no longer in the purchase
            s.EnabledModels = s.EnabledModels.Where(models.Contains).ToList();

            if (changed)
            {
                s.Purchase.Paid = false;
                s.Purchase.PaidAt = null;
                s.Purchase.ExpiresAt = null;
                s.Purchase.ModelExpiresAt = new();
            }
        });

        return Ok(await BuildAsync());
    }

    // PLACEHOLDER: marks the purchase as paid. Replace the body with the real
    // payment check (gateway webhook or Super Admin approval) when it exists.
    // First payment: pays the whole selection. Later: pays only the PendingModels (add-ons).
    [HttpPost("purchase/pay")]
    public async Task<IActionResult> Pay()
    {
        var current = _store.Get(Tenant).Purchase;

        if (current.Models.Count == 0)
            return BadRequest(new { message = "Select a model before paying." });

        if (current.Paid && current.PendingModels.Count == 0)
            return BadRequest(new { message = "Nothing to pay. Select additional models first." });

        _store.Update(Tenant, s =>
        {
            var p = s.Purchase;
            var now = DateTime.UtcNow;
            var until = p.Plan == "yearly" ? now.AddYears(1) : now.AddMonths(1);
            List<string> paying;

            if (p.Paid)
            {
                // Keep the expiry of models bought earlier (old files only had one shared date)
                foreach (var m in p.Models)
                    if (!p.ModelExpiresAt.ContainsKey(m) && p.ExpiresAt is DateTime old)
                        p.ModelExpiresAt[m] = old;

                paying = p.PendingModels.ToList();
                var before = s.EnabledModels.Count == 0 ? p.Models.ToList() : s.EnabledModels.ToList();
                p.Models = p.Models.Concat(paying).Distinct().ToList();
                s.EnabledModels = before.Concat(paying).Distinct().ToList();   // new models start switched on
            }
            else
            {
                paying = p.Models.ToList();
                p.Paid = true;
                s.EnabledModels = paying.ToList();                              // a fresh payment switches everything on
            }

            foreach (var m in paying) p.ModelExpiresAt[m] = until;
            p.PendingModels = new();
            p.PaidAt = now;
            p.ExpiresAt = p.ModelExpiresAt.Values.Min();
        });

        return Ok(await BuildAsync());
    }

    // ---------- enable / disable purchased models ----------
    // PUT /api/setup/models  { "enabledModels": ["face", "traffic"] }
    // Only useful with 2+ purchased models, but a single model is accepted as long as it stays on.
    [HttpPut("models")]
    public async Task<IActionResult> SaveEnabledModels([FromBody] EnabledModelsRequest r)
    {
        var current = _store.Get(Tenant);

        if (!current.Purchase.Paid)
            return BadRequest(new { message = "Purchase and pay for a model first." });

        var requested = (r.EnabledModels ?? new())
            .Select(m => m.Trim().ToLowerInvariant())
            .Where(m => m.Length > 0)
            .Distinct()
            .ToList();

        if (requested.Count == 0)
            return BadRequest(new { message = "Keep at least one model enabled." });

        var notBought = requested.Where(m => !current.Purchase.Models.Contains(m)).ToList();
        if (notBought.Count > 0)
            return BadRequest(new { message = $"Not purchased: {string.Join(", ", notBought)}." });

        _store.Update(Tenant, s => s.EnabledModels = requested);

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
        int PeopleCount,
        // Paid AND switched on. The dashboard, sidebar and /cameras read this to decide what to show.
        List<string> EnabledModels);

    private async Task<SetupView> BuildAsync()
    {
        var state = _store.Get(Tenant);
        var cameraCount = _cameras.ForTenant(Tenant).Count;
        var peopleCount = (await _faces.GetPeopleDetailsAsync()).Count;

        var enabled = state.ActiveModels();

        // People are only needed while Face Recognition is bought and switched on
        var needsPeople = enabled.Contains("face");

        var steps = new List<StepStatus>
        {
            new("company",  !string.IsNullOrWhiteSpace(state.Company.Name) && IsEmail(state.Company.ContactEmail), true),
            new("purchase", state.Purchase.Models.Count > 0 && state.Purchase.Paid, true),
            new("cameras",  cameraCount > 0, true),
            new("people",   !needsPeople || peopleCount > 0, needsPeople),
            new("alerts",   state.Alerts.Emails.Count > 0, true),
        };

        var missing = steps.Where(s => s.Required && !s.Done).Select(s => s.Key).ToList();

        return new SetupView(state, steps, missing, cameraCount, peopleCount, enabled);
    }

    private static bool IsEmail(string? value) =>
        !string.IsNullOrWhiteSpace(value) &&
        MailAddress.TryCreate(value.Trim(), out var a) &&
        a.Address == value.Trim();
}
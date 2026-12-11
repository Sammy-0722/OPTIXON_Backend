namespace AIManagement.Api.Models;

public sealed class SetupState
{
    public string TenantId { get; set; } = "default";
    public int CurrentStep { get; set; } = 0;          // 0..5, matches the wizard order
    public bool Activated { get; set; }
    public DateTime? ActivatedAt { get; set; }
    public CompanyInfo Company { get; set; } = new();
    public PurchaseInfo Purchase { get; set; } = new();
    public AlertSettings Alerts { get; set; } = new();

    // Models the user has switched on. Always a subset of Purchase.Models.
    // Empty (old setup.json files) is read as "all purchased models".
    public List<string> EnabledModels { get; set; } = new();

    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    // Models the user can actually use: paid for AND switched on. Nothing before payment.
    // (A method, not a property, so it is not written to setup.json.)
    public List<string> ActiveModels()
    {
        if (!Purchase.Paid) return new();
        return EnabledModels.Count == 0
            ? Purchase.Models.ToList()
            : Purchase.Models.Where(m => EnabledModels.Contains(m)).ToList();
    }
}

public sealed class CompanyInfo
{
    public string Name { get; set; } = "";
    public string Industry { get; set; } = "";
    public string Size { get; set; } = "";
    public string Country { get; set; } = "";
    public string ContactName { get; set; } = "";
    public string ContactEmail { get; set; } = "";
    public string ContactPhone { get; set; } = "";
}

public sealed class PurchaseInfo
{
    // "face", "phone", "traffic"
    public List<string> Models { get; set; } = new();
    public string Plan { get; set; } = "monthly";      // "monthly" | "yearly"
    public bool Paid { get; set; }
    public DateTime? PaidAt { get; set; }
    public DateTime? ExpiresAt { get; set; }               // earliest model expiry ("next expiry")

    // Models already paid for. Add-ons chosen later wait in PendingModels until they are paid.
    public List<string> PendingModels { get; set; } = new();

    // Per-model expiry, e.g. { "face": "2027-01-09T..." }. Old files without it fall back to ExpiresAt.
    public Dictionary<string, DateTime> ModelExpiresAt { get; set; } = new();

    // Optional message for the super admin, saved with the purchase request.
    public string Note { get; set; } = "";
}

public sealed class AlertSettings
{
    public List<string> Emails { get; set; } = new();
    // Stored for later: the camera worker still uses its fixed 20 s timer.
    public int PhoneAlertSeconds { get; set; } = 20;
    public bool NotifyOnUnknownFaces { get; set; }
}
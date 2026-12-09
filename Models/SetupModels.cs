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
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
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
    public DateTime? ExpiresAt { get; set; }
}

public sealed class AlertSettings
{
    public List<string> Emails { get; set; } = new();
    // Stored for later: the camera worker still uses its fixed 20 s timer.
    public int PhoneAlertSeconds { get; set; } = 20;
    public bool NotifyOnUnknownFaces { get; set; }
}
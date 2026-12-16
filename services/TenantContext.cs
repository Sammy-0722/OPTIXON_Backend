using System.Security.Claims;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AIManagement.Api.services;

/// <summary>The company (tenant) the current request works on.</summary>
public interface ITenantContext
{
    /// <summary>True when the signed-in user's token names their company. They cannot switch.</summary>
    bool IsClaimBound { get; }

    string TenantId { get; }

    /// <summary>Creates a brand-new company id, makes it the caller's active one and returns it.</summary>
    string StartNew();
}

/// <summary>
/// Remembers, per caller, which company they are currently working on (App_Data/active-tenants.json).
/// Nothing is ever deleted: starting a new company leaves the previous company's data where it is.
/// </summary>
public sealed class ActiveTenantStore
{
    private readonly string _path;
    private readonly object _lock = new();
    private readonly Dictionary<string, string> _map;

    public ActiveTenantStore(IWebHostEnvironment env, ILogger<ActiveTenantStore> log)
    {
        var dir = Path.Combine(env.ContentRootPath, "App_Data");
        Directory.CreateDirectory(dir);
        _path = Path.Combine(dir, "active-tenants.json");
        _map = Load(_path, log);
    }

    public string? Get(string subject)
    {
        lock (_lock) return _map.TryGetValue(subject, out var tenant) ? tenant : null;
    }

    public void Set(string subject, string tenantId)
    {
        lock (_lock)
        {
            _map[subject] = tenantId;
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_map));
            File.Move(tmp, _path, overwrite: true); // atomic replace: a crash never leaves a half-written file
        }
    }

    private static Dictionary<string, string> Load(string path, ILogger log)
    {
        try
        {
            if (File.Exists(path))
                return JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path)) ?? new();
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Could not read {Path}; starting with no active-tenant mappings", path);
        }
        return new();
    }
}

/// <summary>
/// Resolution order: a tenant claim in the JWT (when present) -> the caller's active company (set by StartNew) -> "default".
/// The caller is the authenticated user's id; unauthenticated callers all share the "anonymous" slot
/// (fine while the API has no login; add [Authorize] before running with several real customers).
/// </summary>
public sealed class TenantContext : ITenantContext
{
    public const string DefaultTenant = "default";

    private static readonly string[] SubjectClaims =
        { ClaimTypes.NameIdentifier, "sub", "userId", "user_id", "id", ClaimTypes.Email, "email" };
    private static readonly string[] TenantClaims =
        { "tenantId", "tenant_id", "tid", "companyId", "company_id" };

    private readonly IHttpContextAccessor _http;
    private readonly ActiveTenantStore _active;
    private string? _cached;

    public TenantContext(IHttpContextAccessor http, ActiveTenantStore active)
    {
        _http = http;
        _active = active;
    }

    public string TenantId => _cached ??= Resolve();

    public bool IsClaimBound => ClaimTenant() is not null;

    public string StartNew()
    {
        if (IsClaimBound)
            throw new InvalidOperationException("This account belongs to one company and cannot start another.");

        var id = "t" + Guid.NewGuid().ToString("N")[..12];
        _active.Set(Subject(), id);
        _cached = id; // the rest of this request already works on the new company
        return id;
    }

    private ClaimsPrincipal? User => _http.HttpContext?.User;

    private bool IsAuthenticated => User?.Identity?.IsAuthenticated == true;

    private string Subject()
    {
        if (IsAuthenticated)
        {
            foreach (var type in SubjectClaims)
            {
                var v = User!.FindFirst(type)?.Value;
                if (!string.IsNullOrWhiteSpace(v)) return "user:" + v.Trim();
            }
        }
        return "anonymous";
    }

    // The token is the authority when it names a company; the active-company mapping only
    // applies to users whose token does not.
    private string Resolve() => ClaimTenant() ?? _active.Get(Subject()) ?? DefaultTenant;

    private string? ClaimTenant()
    {
        if (!IsAuthenticated) return null;

        foreach (var type in TenantClaims)
        {
            var raw = User!.FindFirst(type)?.Value;
            if (string.IsNullOrWhiteSpace(raw)) continue;

            // a claim that is present but unusable must not quietly fall into "default"
            return Clean(raw) ?? throw new InvalidOperationException(
                $"The '{type}' claim is not a valid company id (letters, digits, '-' and '_', up to 64 characters).");
        }
        return null;
    }

    /// <summary>Tenant ids end up in keys and file names: letters, digits, '-' and '_' only.</summary>
    private static string? Clean(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var s = value.Trim().ToLowerInvariant();

        // Reject instead of rewriting, so two different ids can never become the same company.
        // "default" is reserved for the shared legacy / anonymous bucket.
        return s != DefaultTenant && Regex.IsMatch(s, "^[a-z0-9_-]{1,64}$") ? s : null;
    }
}
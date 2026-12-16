using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IdentityModel.Tokens.Jwt;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AIManagement.Api.Models;
using AIManagement.Api.Repositories;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.Tokens;

namespace AIManagement.Api.services;

public sealed record SuperAdminSession(
    string Token, DateTime ExpiresAt, string Id, string Email, string FullName, string TenantId, string Role);

public sealed record ChangeCredentialsResult(bool Ok, string? Error, SuperAdminSession? Session);

public sealed record SuperAdminOverview(
    int CompaniesCount,
    int CamerasTotal,
    int CamerasOnline,
    int RegisteredPeople,
    int Recognized24h,
    int Unknown24h,
    DateTime TimestampUtc);

public sealed record CompanyItem(
    string TenantId,
    CompanyInfo Company,
    PurchaseInfo Purchase,
    List<string> EnabledModels,
    bool Activated,
    int CurrentStep,
    DateTime UpdatedAt,
    int CamerasTotal,
    int CamerasOnline,
    int RegisteredPeople,
    int Recognized24h,
    int Unknown24h);

public sealed record AccessUpdate(
    bool? Activated,
    List<string>? EnabledModels,
    Dictionary<string, DateTime>? ModelExpiresAtUtc);

public sealed record AccessUpdateResult(bool Ok, int StatusCode, string? Error, SetupState? State);

public sealed record RemoveCompanyResult(
    bool Ok, int StatusCode, string? Error, string? TenantId, DateTime? RemovedAtUtc);

// Granularity is "hour" (24 buckets) for 1 day, otherwise "day" (one bucket per day).
public sealed record DetectionsResponse(
    string Granularity, string? CompanyId, IReadOnlyList<FaceRepository.DetectionBucket> Buckets);

// Status: "ok" | "warn" | "bad" | "unknown". Measured=false means the backend has no source for it yet.
public sealed record ServiceHealthItem(
    string Id, string Name, string Detail, string Status, int? LatencyMs, bool Measured);

public sealed record HealthResponse(DateTime CheckedAtUtc, List<ServiceHealthItem> Services);

/// <summary>
/// Super admin sign-in, credential changes, and cross-tenant overview / access control.
/// Credentials live in App_Data/superadmin.json (salted PBKDF2). Seeded on first run from:
///   SuperAdmin:Email, SuperAdmin:Name, SuperAdmin:InitialPassword (or SuperAdmin:Password)
/// Optional: SuperAdmin:SnapshotFolder = folder the health check probes (absolute, or relative to the content root).
/// </summary>
public sealed class SuperAdminService
{
    public const string RoleName = "SuperAdmin";
    public const string AdminTenantId = "superadmin";
    public const string AdminUserId = "superadmin";

    private const int Iterations = 210_000;
    private const int MinPasswordLength = 10;
    private static readonly string[] KnownModels = { "face", "phone", "traffic" };
    private static readonly Regex TenantPattern = new("^[A-Za-z0-9._:-]{1,64}$", RegexOptions.Compiled);
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private sealed class AdminFile
    {
        public string Email { get; set; } = "";
        public string Name { get; set; } = "Super Admin";
        public string PasswordHash { get; set; } = "";
    }

    private readonly IConfiguration _config;
    private readonly SetupStore _setup;
    private readonly CameraStore _cameras;
    private readonly CameraMonitor _monitor;
    private readonly FaceRepository _faces;
    private readonly ITrafficProcessingService? _traffic;
    private readonly string _contentRoot;
    private readonly string _path;
    private readonly object _lock = new();
    private AdminFile _file = new();

    public SuperAdminService(
        IWebHostEnvironment env,
        IConfiguration config,
        SetupStore setup,
        CameraStore cameras,
        CameraMonitor monitor,
        FaceRepository faces,
        ITrafficProcessingService? traffic = null)
    {
        _config = config;
        _setup = setup;
        _cameras = cameras;
        _monitor = monitor;
        _faces = faces;
        _traffic = traffic;
        _contentRoot = env.ContentRootPath;

        _path = Path.Combine(_contentRoot, "App_Data", "superadmin.json");
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);

        if (File.Exists(_path))
        {
            try
            {
                _file = JsonSerializer.Deserialize<AdminFile>(File.ReadAllText(_path)) ?? new AdminFile();
            }
            catch
            {
                Console.WriteLine("[superadmin] superadmin.json could not be read; super admin sign-in is disabled until it is fixed.");
                _file = new AdminFile();
            }
            return;
        }

        var email = (config["SuperAdmin:Email"] ?? "").Trim().ToLowerInvariant();
        var name = (config["SuperAdmin:Name"] ?? "").Trim();
        var password = config["SuperAdmin:InitialPassword"] ?? config["SuperAdmin:Password"] ?? "";

        if (email.Contains('@') && password.Length >= MinPasswordLength)
        {
            _file = new AdminFile
            {
                Email = email,
                Name = name.Length > 0 ? name : "Super Admin",
                PasswordHash = HashPassword(password)
            };
            Save();
        }
        else
        {
            Console.WriteLine($"[superadmin] SuperAdmin:Email and SuperAdmin:InitialPassword (min {MinPasswordLength} chars) are required on first run; super admin sign-in is disabled.");
        }
    }

    /* ------------------------------------------------------------ auth */

    public SuperAdminSession? Login(string? email, string? password)
    {
        lock (_lock)
        {
            if (string.IsNullOrEmpty(_file.PasswordHash)) return null;

            // always verify, so wrong email and wrong password take the same time
            var passwordOk = VerifyPassword(password ?? "", _file.PasswordHash);
            var emailOk = string.Equals((email ?? "").Trim(), _file.Email, StringComparison.OrdinalIgnoreCase);
            if (!passwordOk || !emailOk) return null;

            return CreateSession();
        }
    }

    public ChangeCredentialsResult ChangeCredentials(
        string? currentPassword, string? newName, string? newEmail, string? newPassword)
    {
        var wantsName = !string.IsNullOrWhiteSpace(newName);
        var wantsEmail = !string.IsNullOrWhiteSpace(newEmail);
        var wantsPassword = !string.IsNullOrEmpty(newPassword);

        if (!wantsName && !wantsEmail && !wantsPassword)
            return Fail("Provide a new name, email, password, or any combination.");

        var name = (newName ?? "").Trim();
        var email = (newEmail ?? "").Trim().ToLowerInvariant();

        if (wantsName && name.Length > 100)
            return Fail("Name must be at most 100 characters.");
        if (wantsEmail && (!email.Contains('@') || email.Length > 254))
            return Fail("A valid email is required.");
        if (wantsPassword && newPassword!.Length < MinPasswordLength)
            return Fail($"Password must be at least {MinPasswordLength} characters.");

        lock (_lock)
        {
            if (string.IsNullOrEmpty(_file.PasswordHash) ||
                !VerifyPassword(currentPassword ?? "", _file.PasswordHash))
                return Fail("Current password is incorrect.");

            if (wantsName) _file.Name = name;
            if (wantsEmail) _file.Email = email;
            if (wantsPassword) _file.PasswordHash = HashPassword(newPassword!);
            Save();

            return new ChangeCredentialsResult(true, null, CreateSession());
        }

        static ChangeCredentialsResult Fail(string error) => new(false, error, null);
    }

    /* ------------------------------------------------------- companies */

    public static bool IsValidTenantId(string? tenantId) =>
        !string.IsNullOrEmpty(tenantId) && TenantPattern.IsMatch(tenantId);

    public async Task<List<CompanyItem>> GetCompaniesAsync(CancellationToken ct)
    {
        var list = new List<CompanyItem>();

        foreach (var s in _setup.All().Where(s => !s.Removed)
                                      .OrderBy(s => s.Company.Name, StringComparer.OrdinalIgnoreCase)
                                      .ThenBy(s => s.TenantId, StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();

            var (total, online) = CameraCounts(s.TenantId);
            var dash = await _faces.GetDashboardSummaryAsync(s.TenantId);

            list.Add(new CompanyItem(
                s.TenantId,
                s.Company,
                s.Purchase,
                s.ActiveModels(),
                s.Activated,
                s.CurrentStep,
                s.UpdatedAt,
                total,
                online,
                dash.RegisteredPeople,
                dash.Recognized24h,
                dash.Unknown24h));
        }
        return list;
    }

    public async Task<SuperAdminOverview> GetOverviewAsync(CancellationToken ct)
    {
        var items = await GetCompaniesAsync(ct);
        return new SuperAdminOverview(
            items.Count,
            items.Sum(i => i.CamerasTotal),
            items.Sum(i => i.CamerasOnline),
            items.Sum(i => i.RegisteredPeople),
            items.Sum(i => i.Recognized24h),
            items.Sum(i => i.Unknown24h),
            DateTime.UtcNow);
    }

    public AccessUpdateResult UpdateAccess(string tenantId, AccessUpdate req)
    {
        if (!IsValidTenantId(tenantId))
            return new(false, 400, "Invalid tenant id.", null);

        // Check first: Update() would otherwise create an empty record for an unknown tenant,
        // and removed companies must not be modified through access updates.
        var existing = _setup.Find(tenantId);
        if (existing == null || existing.Removed)
            return new(false, 404, "Company not found.", null);

        // Validate and normalise expiry dates before touching the store
        var expiries = new Dictionary<string, DateTime>();
        if (req.ModelExpiresAtUtc != null)
        {
            foreach (var (rawModel, rawDate) in req.ModelExpiresAtUtc)
            {
                var model = (rawModel ?? "").Trim().ToLowerInvariant();
                if (!KnownModels.Contains(model))
                    return new(false, 400, $"Unknown model '{rawModel}'.", null);

                expiries[model] = rawDate.Kind == DateTimeKind.Unspecified
                    ? DateTime.SpecifyKind(rawDate, DateTimeKind.Utc)
                    : rawDate.ToUniversalTime();
            }
        }

        var now = DateTime.UtcNow;

        var updated = _setup.Update(tenantId, state =>
        {
            // 1) per-model expiry (this is what "grants" a model)
            foreach (var (model, date) in expiries)
            {
                state.Purchase.ModelExpiresAt[model] = date;
                state.Purchase.PendingModels.Remove(model);

                if (!state.Purchase.Models.Contains(model))
                {
                    state.Purchase.Models.Add(model);
                    // keep a granted model usable when an explicit "enabled" subset is in force
                    if (req.EnabledModels == null && state.EnabledModels.Count > 0)
                        state.EnabledModels.Add(model);
                }
            }

            if (expiries.Count > 0 && state.Purchase.Models.Count > 0)
            {
                state.Purchase.Paid = true;
                state.Purchase.PaidAt ??= now;
            }

            // 2) enabled models (always a subset of purchased models)
            if (req.EnabledModels != null)
            {
                state.EnabledModels = req.EnabledModels
                    .Select(m => (m ?? "").Trim().ToLowerInvariant())
                    .Where(m => state.Purchase.Models.Contains(m))
                    .Distinct()
                    .ToList();
            }

            // 3) activation
            if (req.Activated.HasValue)
            {
                state.Activated = req.Activated.Value;
                if (state.Activated) state.ActivatedAt ??= now;
            }

            // earliest expiry among purchased models
            var dates = state.Purchase.Models
                .Where(state.Purchase.ModelExpiresAt.ContainsKey)
                .Select(m => state.Purchase.ModelExpiresAt[m])
                .ToList();
            if (dates.Count > 0) state.Purchase.ExpiresAt = dates.Min();
        });

        return new(true, 200, null, updated);
    }

    public async Task<RemoveCompanyResult> RemoveCompanyAsync(
        string tenantId, string? actorEmail = null, CancellationToken ct = default)
    {
        var normalized = (tenantId ?? "").Trim();
        if (!IsValidTenantId(normalized) ||
            string.Equals(normalized, AdminTenantId, StringComparison.OrdinalIgnoreCase))
            return new(false, 400, "Invalid tenant id.", null, null);

        var existing = _setup.Find(normalized);
        if (existing == null || existing.Removed)
            return new(false, 404, "Company not found.", null, null);

        var now = DateTime.UtcNow;
        var actor = string.IsNullOrWhiteSpace(actorEmail) ? _file.Email : actorEmail.Trim();

        _setup.Update(normalized, state =>
        {
            // Soft deletion only: preserve Purchase, EnabledModels, Alerts, cameras, recordings, and DB rows.
            state.Removed = true;
            state.RemovedAt = now;
            state.RemovedBy = actor;
            state.Activated = false;
        });

        _monitor.StopTenant(normalized);
        if (_traffic != null)
        {
            try { await _traffic.StopAnalysisAsync(ct, normalized); }
            catch (Exception ex) { Console.WriteLine($"[superadmin] traffic stop for '{normalized}': {ex.Message}"); }
        }

        return new(true, 200, null, normalized, now);
    }

    /* ------------------------------------------------- live monitoring */

    // tenantId null = all companies combined. days: 1 (24 hourly buckets), 7 or 30 (daily buckets).
    public async Task<DetectionsResponse> GetDetectionsAsync(string? tenantId, int days, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var buckets = await _faces.GetDetectionBucketsAsync(tenantId, days);
        return new DetectionsResponse(days > 1 ? "day" : "hour", tenantId, buckets);
    }

    // Only reports what the backend can really measure. Everything else is Status "unknown", Measured false.
    public async Task<HealthResponse> GetHealthAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var services = new List<ServiceHealthItem>
        {
            new("api", "API server", "Answering this request", "ok", null, true)
        };

        // PostgreSQL: a real round trip through FaceRepository
        var sw = Stopwatch.StartNew();
        try
        {
            await _faces.PingAsync();
            sw.Stop();
            var ms = (int)sw.ElapsedMilliseconds;
            services.Add(new("database", "Database", "PostgreSQL answered", ms > 500 ? "warn" : "ok", ms, true));
        }
        catch (Exception ex)
        {
            services.Add(new("database", "Database", "Not reachable (" + ex.GetType().Name + ")", "bad", null, true));
        }

        // Camera workers: how many monitored cameras have an online worker right now
        var monitored = _cameras.All().Where(c => c.Modules.Count > 0).ToList();
        var online = monitored.Count(c => _monitor.States.TryGetValue(c.Id, out var st) && st.Status == "online");
        var camStatus = monitored.Count == 0 ? "unknown"
            : online == monitored.Count ? "ok"
            : online == 0 ? "bad"
            : "warn";
        var camDetail = monitored.Count == 0
            ? "No cameras are configured"
            : $"{online} of {monitored.Count} cameras online";
        services.Add(new("cameras", "Camera stream workers", camDetail, camStatus, null, true));

        services.Add(CheckStorage());

        // No backend source yet: shown as "no data" instead of invented numbers
        services.Add(new("face-model", "Face model service", "No health source in the backend yet", "unknown", null, false));
        services.Add(new("phone-model", "Phone model service", "No health source in the backend yet", "unknown", null, false));

        return new HealthResponse(DateTime.UtcNow, services);
    }

    /* --------------------------------------------------------- helpers */

    // Online = the camera's worker is running and its last status is "online".
    // CameraMonitor.States is keyed by camera id and emptied when a camera is stopped.
    private (int Total, int Online) CameraCounts(string tenantId)
    {
        var cams = _cameras.ForTenant(tenantId);
        var online = cams.Count(c =>
            _monitor.States.TryGetValue(c.Id, out var st) && st.Status == "online");
        return (cams.Count, online);
    }

    private ServiceHealthItem CheckStorage()
    {
        var configured = _config["SuperAdmin:SnapshotFolder"];
        var usingFallback = string.IsNullOrWhiteSpace(configured);
        var dir = usingFallback
            ? Path.Combine(_contentRoot, "App_Data")
            : Path.IsPathRooted(configured!) ? configured! : Path.Combine(_contentRoot, configured!);
        var hint = usingFallback ? " (checking App_Data; set SuperAdmin:SnapshotFolder to your snapshot folder)" : "";

        if (!Directory.Exists(dir))
            return new("storage", "Snapshot storage", "Folder not found" + hint, "bad", null, true);

        try
        {
            var sw = Stopwatch.StartNew();
            var probe = Path.Combine(dir, ".health-" + Guid.NewGuid().ToString("N") + ".tmp");
            File.WriteAllBytes(probe, new byte[] { 1 });
            File.Delete(probe);
            sw.Stop();

            double? freeGb = null;
            try
            {
                var root = Path.GetPathRoot(Path.GetFullPath(dir));
                if (!string.IsNullOrEmpty(root))
                    freeGb = new DriveInfo(root).AvailableFreeSpace / 1073741824.0;
            }
            catch
            {
                // free space is optional
            }

            var status = freeGb is < 0.2 ? "bad" : freeGb is < 1.0 ? "warn" : "ok";
            var detail = (freeGb.HasValue ? $"Writable, {freeGb.Value:0.0} GB free" : "Writable") + hint;
            return new("storage", "Snapshot storage", detail, status, (int)sw.ElapsedMilliseconds, true);
        }
        catch (Exception ex)
        {
            return new("storage", "Snapshot storage", "Not writable (" + ex.GetType().Name + ")" + hint, "bad", null, true);
        }
    }

    private SuperAdminSession CreateSession()
    {
        var secret = _config["Jwt:SecretKey"]
            ?? throw new InvalidOperationException("Jwt:SecretKey is missing.");
        var issuer = _config["Jwt:Issuer"] ?? "AIManagement.Api";
        var audience = _config["Jwt:Audience"] ?? "AIManagement.Web";
        var expiryMinutes = _config.GetValue<int?>("SuperAdmin:ExpiryMinutes")
                            ?? _config.GetValue<int?>("Jwt:ExpiryMinutes") ?? 480;

        var expiresAt = DateTime.UtcNow.AddMinutes(expiryMinutes);
        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(secret));
        var creds = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);

        var claims = new List<Claim>
        {
            new(JwtRegisteredClaimNames.Sub, AdminUserId),
            new(ClaimTypes.NameIdentifier, AdminUserId),
            new(JwtRegisteredClaimNames.Email, _file.Email),
            new(ClaimTypes.Email, _file.Email),
            new(ClaimTypes.Name, _file.Name),
            new("tenant_id", AdminTenantId),
            new(ClaimTypes.Role, RoleName)
        };

        var jwt = new JwtSecurityToken(issuer, audience, claims, expires: expiresAt, signingCredentials: creds);
        var token = new JwtSecurityTokenHandler().WriteToken(jwt);

        return new SuperAdminSession(token, expiresAt, AdminUserId, _file.Email, _file.Name, AdminTenantId, RoleName);
    }

    private static string HashPassword(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, 32);
        return $"v1.{Iterations}.{Convert.ToBase64String(salt)}.{Convert.ToBase64String(hash)}";
    }

    private static bool VerifyPassword(string password, string stored)
    {
        try
        {
            var parts = stored.Split('.');
            if (parts.Length != 4 || parts[0] != "v1") return false;

            var iterations = int.Parse(parts[1]);
            var salt = Convert.FromBase64String(parts[2]);
            var expected = Convert.FromBase64String(parts[3]);
            var actual = Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, expected.Length);
            return CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        catch
        {
            return false;
        }
    }

    // Caller holds _lock (or is the constructor)
    private void Save()
    {
        var temp = _path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(_file, Json));
        File.Move(temp, _path, overwrite: true);
    }
}
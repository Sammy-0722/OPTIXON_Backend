using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using AIManagement.Api.services;
using Microsoft.AspNetCore.Mvc;

namespace AIManagement.Api.Controllers;

/// <summary>
/// Camera list sync, worker status and live annotated video.
///
/// Config (all optional, appsettings.json):
///   "Auth":        { "TenantClaim": "tenant_id", "RequireTenant": false }
///   "CameraHosts": { "AllowLoopback": false, "AllowLinkLocal": false, "AllowPublic": false,
///                    "AllowedHosts": [ "127.0.0.1" ] }
///
/// Tenant: read from the JWT claim named by Auth:TenantClaim. With no claim (dev / LAN testing) the
/// tenant falls back to "default" unless Auth:RequireTenant is true, in which case the call is refused.
/// To enforce login at the framework level once JWT bearer is registered, add [Authorize] to this class:
/// the tenant logic below works the same with or without it.
/// </summary>
[ApiController]
[Route("api/[controller]")]
public class CameraMonitorController : ControllerBase
{
    public record CameraDto(
        string? Id,
        string Name,
        string Location,
        string Url,
        List<string>? Modules,
        TrafficSettings? Traffic);

    /// <summary>A camera that was not saved, with every reason why.</summary>
    public record RejectedCamera(
        int Index,
        string? Id,
        string? Name,
        bool KeptPrevious,
        List<string> Errors);

    private const string DefaultTenant = "default";
    private const int MaxCameras = 500;
    private const int MaxNameLength = 100;
    private const int MaxLocationLength = 200;
    private const int MaxUrlLength = 2048;
    private const int MaxTenantLength = 64;
    private const int FrameMaxAgeMs = 60;   // a frame younger than this is shared between viewers
    private const int FrameDelayMs = 80;    // pause between frames sent to one viewer
    private static readonly TimeSpan DnsTimeout = TimeSpan.FromSeconds(2);

    private static readonly HashSet<string> KnownModules = new(StringComparer.Ordinal)
    {
        "face", "phone", "traffic"
    };

    private static readonly Regex IdPattern = new("^[A-Za-z0-9._:-]{1,64}$", RegexOptions.Compiled);
    private static readonly IPAddress AwsMetadataV6 = IPAddress.Parse("fd00:ec2::254");

    /// <summary>One shared, already-annotated frame per camera.</summary>
    private sealed record SharedFrame(byte[] Jpeg, long Stamp);

    private sealed class FrameSlot
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public volatile SharedFrame? Latest;

        public bool IsFresh()
        {
            var f = Latest;
            if (f == null) return false;
            var ageMs = (Stopwatch.GetTimestamp() - f.Stamp) * 1000.0 / Stopwatch.Frequency;
            return ageMs < FrameMaxAgeMs;
        }
    }

    // Static because controllers live for one request; the cache must outlive them.
    private static readonly ConcurrentDictionary<string, FrameSlot> Slots = new();

    private readonly CameraStore _store;
    private readonly CameraMonitor _monitor;
    private readonly StreamHub _hub;

    private readonly string _tenantClaim;
    private readonly bool _requireTenant;
    private readonly bool _allowLoopback;
    private readonly bool _allowLinkLocal;
    private readonly bool _allowPublic;
    private readonly HashSet<string> _allowedHosts;

    public CameraMonitorController(
        CameraStore store,
        CameraMonitor monitor,
        StreamHub hub,
        IConfiguration config)
    {
        _store = store;
        _monitor = monitor;
        _hub = hub;

        var claim = config["Auth:TenantClaim"];
        _tenantClaim = string.IsNullOrWhiteSpace(claim) ? "tenant_id" : claim.Trim();
        _requireTenant = config.GetValue<bool>("Auth:RequireTenant");

        _allowLoopback = config.GetValue<bool>("CameraHosts:AllowLoopback");
        _allowLinkLocal = config.GetValue<bool>("CameraHosts:AllowLinkLocal");
        _allowPublic = config.GetValue<bool>("CameraHosts:AllowPublic");
        _allowedHosts = new HashSet<string>(
            config.GetSection("CameraHosts:AllowedHosts").Get<string[]>() ?? Array.Empty<string>(),
            StringComparer.OrdinalIgnoreCase);
    }

    /* ------------------------------------------------------------ tenant */

    /// <summary>
    /// Tenant from the JWT claim, "default" when there is none (unless RequireTenant is on).
    /// On failure returns false with the HTTP status to answer with.
    /// </summary>
    private bool TryResolveTenant(out string tenantId, out int denyStatus)
    {
        tenantId = DefaultTenant;
        denyStatus = 0;

        var user = HttpContext.User;
        var authenticated = user.Identity?.IsAuthenticated == true;
        var claim = authenticated ? user.FindFirst(_tenantClaim)?.Value?.Trim() : null;

        if (!string.IsNullOrEmpty(claim))
        {
            if (claim.Length > MaxTenantLength)
            {
                denyStatus = StatusCodes.Status403Forbidden;
                return false;
            }
            tenantId = claim;
            return true;
        }

        if (_requireTenant)
        {
            denyStatus = authenticated ? StatusCodes.Status403Forbidden : StatusCodes.Status401Unauthorized;
            return false;
        }

        return true; // dev / LAN mode
    }

    /// <summary>A camera by id, only if it belongs to this tenant (other tenants look like "not found").</summary>
    private CameraRecord? FindOwned(string tenantId, string id) =>
        _store.All().FirstOrDefault(c => c.Id == id && c.TenantId == tenantId);

    /* -------------------------------------------------------------- sync */

    // The Cameras page pushes its whole list here whenever it changes.
    // Valid cameras are saved; invalid ones come back in "rejected" with every reason.
    // A rejected edit of an existing camera keeps the previous version instead of deleting it.
    [HttpPost("sync")]
    public async Task<IActionResult> Sync([FromBody] List<CameraDto> cameras, CancellationToken ct)
    {
        if (!TryResolveTenant(out var tenantId, out var deny)) return StatusCode(deny);

        if (cameras.Count > MaxCameras)
            return BadRequest(new { error = $"At most {MaxCameras} cameras can be synced at once." });

        var all = _store.All().ToList();

        var existingById = new Dictionary<string, CameraRecord>(StringComparer.Ordinal);
        foreach (var c in all.Where(c => c.TenantId == tenantId))
            if (!string.IsNullOrEmpty(c.Id)) existingById.TryAdd(c.Id, c);

        var otherTenantIds = new HashSet<string>(
            all.Where(c => c.TenantId != tenantId && !string.IsNullOrEmpty(c.Id)).Select(c => c.Id!),
            StringComparer.Ordinal);

        var records = new List<CameraRecord>();
        var rejected = new List<RejectedCamera>();
        var seenIds = new HashSet<string>(StringComparer.Ordinal);

        for (var i = 0; i < cameras.Count; i++)
        {
            var c = cameras[i];
            var errors = new List<string>();

            // ---- name / location
            var name = (c.Name ?? "").Trim();
            if (name.Length == 0) errors.Add("Camera name is required.");
            else if (name.Length > MaxNameLength) errors.Add($"Camera name is longer than {MaxNameLength} characters.");

            var location = (c.Location ?? "").Trim();
            if (location.Length > MaxLocationLength) errors.Add($"Location is longer than {MaxLocationLength} characters.");

            // ---- id: optional, generated when blank
            var id = (c.Id ?? "").Trim();
            var idIsDuplicate = false;
            if (id.Length == 0)
            {
                do { id = Guid.NewGuid().ToString(); }
                while (seenIds.Contains(id) || otherTenantIds.Contains(id) || existingById.ContainsKey(id));
            }
            else if (!IdPattern.IsMatch(id))
            {
                errors.Add("Camera id may only contain letters, digits and . _ : - (max 64 characters).");
            }
            else if (seenIds.Contains(id))
            {
                idIsDuplicate = true;
                errors.Add($"Duplicate camera id '{id}'.");
            }
            else if (otherTenantIds.Contains(id))
            {
                errors.Add($"Camera id '{id}' is already in use.");
            }

            // ---- modules: normalized, unknown names rejected
            var modules = new List<string>();
            foreach (var raw in c.Modules ?? new List<string>())
            {
                var m = (raw ?? "").Trim().ToLowerInvariant();
                if (!KnownModules.Contains(m))
                {
                    errors.Add($"Unknown module '{raw}'. Allowed: {string.Join(", ", KnownModules)}.");
                    continue;
                }
                if (!modules.Contains(m)) modules.Add(m);
            }

            // ---- stream URL (scheme + LAN-only host rules)
            var url = (c.Url ?? "").Trim();
            var urlError = await ValidateCameraUrlAsync(url, ct);
            if (urlError != null) errors.Add(urlError);

            if (errors.Count == 0)
            {
                seenIds.Add(id);
                records.Add(new CameraRecord
                {
                    Id = id,
                    TenantId = tenantId,
                    Name = name,
                    Location = location,
                    Url = url,
                    Modules = modules,
                    // only keep traffic settings when the module is ticked
                    Traffic = modules.Contains("traffic") ? (c.Traffic ?? new TrafficSettings()) : null
                });
                continue;
            }

            // Rejected. If this was an edit of a camera that already exists, keep the old version
            // so one bad edit never deletes a working camera.
            var keptPrevious = false;
            if (!idIsDuplicate && id.Length > 0 && !seenIds.Contains(id) &&
                existingById.TryGetValue(id, out var previous))
            {
                records.Add(previous);
                seenIds.Add(id);
                keptPrevious = true;
            }

            rejected.Add(new RejectedCamera(i, string.IsNullOrWhiteSpace(c.Id) ? null : c.Id!.Trim(), name.Length == 0 ? null : name, keptPrevious, errors));
        }

        // free the shared frames of cameras that are gone
        foreach (var oldId in existingById.Keys)
            if (!seenIds.Contains(oldId)) Slots.TryRemove(oldId, out _);

        _store.ReplaceForTenant(tenantId, records);
        return Ok(new { saved = records.Count, rejected });
    }

    /* ----------------------------------------------------------- reads */

    // What the worker is doing for this tenant's cameras only.
    [HttpGet("status")]
    public IActionResult Status()
    {
        if (!TryResolveTenant(out var tenantId, out var deny)) return StatusCode(deny);

        var ids = new HashSet<string>(
            _store.All().Where(c => c.TenantId == tenantId && !string.IsNullOrEmpty(c.Id)).Select(c => c.Id!),
            StringComparer.Ordinal);

        return Ok(_monitor.States.Where(kv => ids.Contains(kv.Key)).Select(kv => kv.Value));
    }

    // Includes "shots" (best snapshots, newest first) and the traffic fields
    // (trafficError, trafficVehicles, trafficStats, trafficEvents)
    [HttpGet("{id}/state")]
    public IActionResult State(string id)
    {
        if (!TryResolveTenant(out var tenantId, out var deny)) return StatusCode(deny);
        if (FindOwned(tenantId, id) == null) return NotFound();

        return _monitor.States.TryGetValue(id, out var s) ? Ok(s) : NotFound();
    }

    // The image of one snapshot card: /api/CameraMonitor/{id}/best?key=face:123
    [HttpGet("{id}/best")]
    public IActionResult Best(string id, [FromQuery] string key)
    {
        if (!TryResolveTenant(out var tenantId, out var deny)) return StatusCode(deny);
        if (string.IsNullOrWhiteSpace(key) || key.Length > 128) return BadRequest(new { error = "A valid key is required." });
        if (FindOwned(tenantId, id) == null) return NotFound();
        if (!_monitor.States.TryGetValue(id, out var s)) return NotFound();

        var jpeg = s.GetShot(key);
        return jpeg != null ? File(jpeg, "image/jpeg") : NotFound();
    }

    /* ----------------------------------------------------------- video */

    // Smooth video: fresh frames from StreamHub, with the worker's latest results painted on top
    // (traffic lanes / zone / vehicles / plates with the hide flags applied, then face / phone boxes).
    // The annotated frame is produced once per camera and shared by every viewer.
    [HttpGet("{id}/video")]
    public async Task Video(string id, CancellationToken ct)
    {
        if (!TryResolveTenant(out var tenantId, out var deny)) { Response.StatusCode = deny; return; }

        var cam = FindOwned(tenantId, id);
        if (cam == null) { Response.StatusCode = 404; return; }

        Response.ContentType = "multipart/x-mixed-replace; boundary=frame";
        Response.Headers.CacheControl = "no-cache, no-store";

        long lastStamp = 0;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var frame = await GetSharedFrameAsync(cam, ct);

                // skip a frame this viewer already received
                if (frame != null && frame.Stamp != lastStamp)
                {
                    lastStamp = frame.Stamp;
                    var jpeg = frame.Jpeg;

                    await Response.WriteAsync(
                        $"--frame\r\nContent-Type: image/jpeg\r\nContent-Length: {jpeg.Length}\r\n\r\n", ct);
                    await Response.Body.WriteAsync(jpeg, ct);
                    await Response.WriteAsync("\r\n", ct);
                    await Response.Body.FlushAsync(ct);
                }

                await Task.Delay(FrameDelayMs, ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { } // viewer closed the connection
    }

    /// <summary>
    /// The latest annotated frame for a camera. The first viewer that finds it stale decodes, annotates and
    /// re-encodes once; everyone else reuses the result for the next few milliseconds.
    /// </summary>
    private async Task<SharedFrame?> GetSharedFrameAsync(CameraRecord cam, CancellationToken ct)
    {
        var slot = Slots.GetOrAdd(cam.Id!, _ => new FrameSlot());
        if (slot.IsFresh()) return slot.Latest;

        await slot.Gate.WaitAsync(ct);
        try
        {
            if (slot.IsFresh()) return slot.Latest; // another viewer produced it while we waited

            var (jpeg, _) = await _hub.GetFrameAsync(cam.Url);
            if (jpeg == null) return slot.Latest;

            if (_monitor.States.TryGetValue(cam.Id!, out var s))
                jpeg = s.Annotate(jpeg);

            var frame = new SharedFrame(jpeg, Stopwatch.GetTimestamp());
            slot.Latest = frame;
            return frame;
        }
        finally
        {
            slot.Gate.Release();
        }
    }

    /* ----------------------------------------------- camera URL checks */

    /// <summary>
    /// http / https / rtsp only. The host must be on a private LAN range. Loopback, link-local and cloud
    /// metadata addresses (169.254.x.x, fe80::/10, fd00:ec2::254) are blocked unless allowed in config,
    /// as are public addresses. Returns an error message, or null when the URL is fine.
    /// </summary>
    private async Task<string?> ValidateCameraUrlAsync(string url, CancellationToken ct)
    {
        if (url.Length == 0) return "Stream URL is required.";
        if (url.Length > MaxUrlLength) return $"Stream URL is longer than {MaxUrlLength} characters.";
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return "Stream URL is not a valid absolute URL.";
        if (uri.Scheme != "http" && uri.Scheme != "https" && uri.Scheme != "rtsp")
            return "Stream URL must start with http://, https:// or rtsp://.";

        var host = uri.DnsSafeHost;
        if (string.IsNullOrEmpty(host)) return "Stream URL has no host.";

        // explicitly allowed hosts skip every check below
        if (_allowedHosts.Contains(host)) return null;

        IPAddress[] addresses;
        if (IPAddress.TryParse(host, out var literal))
        {
            addresses = new[] { literal };
        }
        else
        {
            if (!_allowLoopback &&
                (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
                 host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)))
                return "localhost is blocked.";

            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(DnsTimeout);
                addresses = await Dns.GetHostAddressesAsync(host, cts.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return $"Could not resolve host '{host}' in time.";
            }
            catch (SocketException)
            {
                return $"Could not resolve host '{host}'.";
            }

            if (addresses.Length == 0) return $"Could not resolve host '{host}'.";
        }

        // every address the name points to must be acceptable
        foreach (var address in addresses)
        {
            var reason = BlockedReason(address);
            if (reason != null) return $"Host '{host}' is not allowed: {reason}";
        }

        return null;
    }

    private string? BlockedReason(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();

        if (IPAddress.IsLoopback(address))
            return _allowLoopback ? null : "loopback addresses are blocked.";

        if (address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any) || address.Equals(IPAddress.None))
            return "unspecified and broadcast addresses are blocked.";

        if (IsLinkLocalOrMetadata(address))
            return _allowLinkLocal ? null : "link-local and cloud-metadata addresses are blocked.";

        if (IsMulticastOrReserved(address))
            return "multicast and reserved addresses are blocked.";

        if (IsPrivate(address)) return null;

        return _allowPublic ? null : "it is not on a private LAN range.";
    }

    private static bool IsLinkLocalOrMetadata(IPAddress a)
    {
        if (a.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = a.GetAddressBytes();
            return b[0] == 169 && b[1] == 254; // includes 169.254.169.254
        }
        return a.IsIPv6LinkLocal || a.Equals(AwsMetadataV6);
    }

    private static bool IsMulticastOrReserved(IPAddress a)
    {
        if (a.AddressFamily == AddressFamily.InterNetwork) return a.GetAddressBytes()[0] >= 224;
        return a.IsIPv6Multicast;
    }

    private static bool IsPrivate(IPAddress a)
    {
        var b = a.GetAddressBytes();
        if (a.AddressFamily == AddressFamily.InterNetwork)
            return b[0] == 10 ||
                   (b[0] == 172 && (b[1] & 0xF0) == 16) ||
                   (b[0] == 192 && b[1] == 168);

        return (b[0] & 0xFE) == 0xFC; // fc00::/7 unique local
    }
}
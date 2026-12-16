using System.Text.Json;
using AIManagement.Api.services;
using Microsoft.AspNetCore.Mvc;

namespace AIManagement.Api.Controllers;

// Per-camera Traffic Management settings (bound from the Cameras page, stored on CameraRecord)
public class TrafficSettings
{
    public string Mode { get; set; } = "lane";            // "lane" | "speed" | "full"
    public string? LaneCalibration { get; set; }           // file name (see TrafficCalibrationController.Folders)
    public string? SpeedCalibration { get; set; }          // file name (see TrafficCalibrationController.Folders)
    public double SpeedLimit { get; set; } = 60;           // km/h
    public double Confidence { get; set; } = 0.30;
    public string PlateFormat { get; set; } = "auto";
    public bool HideLaneColors { get; set; }
    public bool HideSpeedZone { get; set; }
    public bool HideOutsideLanes { get; set; }
    public bool HidePlates { get; set; }
}

[ApiController]
[Route("api/[controller]")]
public class TrafficCalibrationController : ControllerBase
{
    private readonly string _contentRoot;
    private readonly string? _extraRoot;
    private readonly ITenantContext _tenant;

    public TrafficCalibrationController(IWebHostEnvironment env, IConfiguration config, ITenantContext tenant)
    {
        _contentRoot = env.ContentRootPath;
        _extraRoot = config["Traffic:CalibrationFolder"];   // optional: where your existing calibration files already live
        _tenant = tenant;
    }

    /// <summary>The company this request works on.</summary>
    private string Tenant => _tenant.TenantId;

    private static bool ValidKind(string kind) => kind is "lane" or "speed";

    /// <summary>
    /// Folders searched for one company's calibration files, in order. The FIRST one is where uploads are saved.
    ///   1. App_Data/calibrations/tenant_{tenantId}/{kind}      (every company, its own files only)
    /// Files that existed before companies were separated belong to the "default" company only:
    ///   2. Services/Traffic/Calibration/{kind}  and  Services/Traffic/Calibration
    ///   3. {Traffic:CalibrationFolder}/{kind}  and  {Traffic:CalibrationFolder}  (appsettings.json, optional)
    /// </summary>
    public static List<string> Folders(string contentRoot, string kind, string? extraRoot, string? tenantId = null)
    {
        var list = new List<string>
        {
            Path.Combine(contentRoot, "App_Data", "calibrations", TenantPaths.Folder(tenantId), kind)
        };

        if (TenantPaths.Normalize(tenantId) == TenantPaths.DefaultTenant)
        {
            var cal = Path.Combine(contentRoot, "services", "Traffic", "Calibration");
            list.Add(Path.Combine(cal, kind));
            list.Add(cal);

            if (!string.IsNullOrWhiteSpace(extraRoot))
            {
                var root = Path.GetFullPath(extraRoot, contentRoot);
                list.Add(Path.Combine(root, kind));
                list.Add(root);
            }
        }

        return list.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    // Used by the traffic workers to turn a saved file name into a real path (null if missing or unsafe).
    // Only the given company's folders are searched, so a name from another company never resolves.
    public static string? PathFor(string contentRoot, string kind, string? name, string? extraRoot = null, string? tenantId = null)
    {
        if (!ValidKind(kind) || string.IsNullOrWhiteSpace(name)) return null;
        var safe = Path.GetFileName(name);
        foreach (var folder in Folders(contentRoot, kind, extraRoot, tenantId))
        {
            var full = Path.Combine(folder, safe);
            if (System.IO.File.Exists(full)) return full;
        }
        return null;
    }

    // GET api/TrafficCalibration?kind=lane  ->  { folder: "where uploads go", files: ["highway_3lane_calib.json", ...] }
    // Every call scans the disk again, so new files show up as soon as the page asks (Rescan button).
    [HttpGet]
    public IActionResult List([FromQuery] string kind)
    {
        if (!ValidKind(kind)) return BadRequest("kind must be lane or speed");
        var folders = Folders(_contentRoot, kind, _extraRoot, Tenant);

        var files = new List<string>();
        var other = kind == "lane" ? "speed" : "lane";
        foreach (var folder in folders.Where(Directory.Exists))
        {
            // a folder that is not the lane / speed subfolder holds both kinds: hide files that are clearly the other kind
            var flat = !string.Equals(Path.GetFileName(folder), kind, StringComparison.OrdinalIgnoreCase);
            files.AddRange(Directory.GetFiles(folder, "*.json")
                .Select(f => Path.GetFileName(f)!)
                .Where(n => !flat
                            || n.Contains(kind, StringComparison.OrdinalIgnoreCase)
                            || !n.Contains(other, StringComparison.OrdinalIgnoreCase))
                .OrderBy(n => n));
        }

        // relative path: the absolute server path is not for the browser
        return Ok(new
        {
            folder = Path.GetRelativePath(_contentRoot, folders[0]),
            files = files.Distinct(StringComparer.OrdinalIgnoreCase).ToList()
        });
    }

    // GET api/TrafficCalibration/plate-profiles  ->  the OCR profiles from default.yaml
    // (found with the same lookup the live analysis and the renderer use)
    [HttpGet("plate-profiles")]
    public IActionResult PlateProfiles()
    {
        try
        {
            var cfg = AutonoxConfig.Load(TrafficConfigPaths.ResolveDefaultConfigPath(_contentRoot));
            return Ok(cfg.Plates.OcrProfiles.Keys.OrderBy(k => k).ToList());
        }
        catch
        {
            return Ok(Array.Empty<string>());
        }
    }

    // POST api/TrafficCalibration/lane   (multipart, field "file")
    [HttpPost("{kind}")]
    [RequestSizeLimit(5_000_000)]
    public async Task<IActionResult> Upload(string kind, IFormFile file)
    {
        if (!ValidKind(kind)) return BadRequest("kind must be lane or speed");
        if (file == null || file.Length == 0) return BadRequest("No file received.");

        var name = Path.GetFileName(file.FileName);
        if (!name.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            return BadRequest("Only .json calibration files are allowed.");

        using var ms = new MemoryStream();
        await file.CopyToAsync(ms);
        try { JsonDocument.Parse(ms.ToArray()); }
        catch { return BadRequest("This file is not valid JSON."); }

        // always saved into this company's own folder
        var dir = Folders(_contentRoot, kind, _extraRoot, Tenant)[0];
        Directory.CreateDirectory(dir);
        await System.IO.File.WriteAllBytesAsync(Path.Combine(dir, name), ms.ToArray());
        return Ok(new { name });
    }
}
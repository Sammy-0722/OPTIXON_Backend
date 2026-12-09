using System.IO.Compression;
using AIManagement.Api.Repositories;
using AIManagement.Api.services;
using AIManagement.Api.Services;
using Microsoft.AspNetCore.Mvc;

namespace AIManagement.Api.Controllers;

[ApiController]
[Route("api/setup/people")]
public class SetupPeopleController : ControllerBase
{
    private const long MaxZipBytes = 200L * 1024 * 1024;
    private const long MaxImageBytes = 10L * 1024 * 1024;
    private const int MaxImagesPerPerson = 5;
    private const int MaxPeople = 500;
    private const int MaxEntries = 2500;

    private static readonly string[] AllowedExtensions = { ".jpg", ".jpeg", ".png" };

    private readonly FaceInferenceService _inference;
    private readonly FaceRepository _faces;

    public SetupPeopleController(FaceInferenceService inference, FaceRepository faces)
    {
        _inference = inference;
        _faces = faces;
    }

    public sealed record BulkResult(
        string Folder,
        string EmployeeId,
        string Name,
        string Status,          // "registered" | "added" (employee already existed) | "failed"
        int ImagesSaved,
        List<string> Warnings);

    // ZIP layout: <EmployeeId>_<Full Name>/photo1.jpg, photo2.jpg ... (up to 5 per person)
    [HttpPost("bulk")]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(MaxZipBytes)]
    [RequestFormLimits(MultipartBodyLengthLimit = MaxZipBytes)]
    public async Task<IActionResult> Bulk(IFormFile file, CancellationToken ct)
    {
        if (file == null || file.Length == 0)
            return BadRequest(new { message = "Please upload a ZIP file." });

        if (!file.FileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            return BadRequest(new { message = "The file must be a .zip." });

        if (file.Length > MaxZipBytes)
            return BadRequest(new { message = "ZIP must be smaller than 200 MB." });

        ZipArchive zip;
        try
        {
            zip = new ZipArchive(file.OpenReadStream(), ZipArchiveMode.Read);
        }
        catch (InvalidDataException)
        {
            return BadRequest(new { message = "This is not a valid ZIP file." });
        }

        using (zip)
        {
            if (zip.Entries.Count > MaxEntries)
                return BadRequest(new { message = $"ZIP has too many files (max {MaxEntries})." });

            // 1. Group image entries by their parent folder
            var groups = new Dictionary<string, List<ZipArchiveEntry>>();
            var ignored = new List<string>();

            foreach (var entry in zip.Entries)
            {
                if (string.IsNullOrEmpty(entry.Name)) continue;                    // a folder entry
                if (entry.FullName.StartsWith("__MACOSX/")) continue;              // Mac junk
                if (entry.Name.StartsWith(".")) continue;

                if (!AllowedExtensions.Contains(Path.GetExtension(entry.Name).ToLowerInvariant()))
                {
                    ignored.Add($"{entry.FullName}: not a jpg or png");
                    continue;
                }

                var parts = entry.FullName.Replace('\\', '/')
                    .Split('/', StringSplitOptions.RemoveEmptyEntries);

                if (parts.Length < 2)
                {
                    ignored.Add($"{entry.FullName}: must be inside a person folder");
                    continue;
                }

                // The folder right above the image, so an extra wrapper folder is fine
                var folder = parts[^2];

                if (!groups.TryGetValue(folder, out var list))
                    groups[folder] = list = new List<ZipArchiveEntry>();

                list.Add(entry);
            }

            if (groups.Count == 0)
                return BadRequest(new { message = "No person folders with images were found.", ignored });

            if (groups.Count > MaxPeople)
                return BadRequest(new { message = $"ZIP has too many people (max {MaxPeople})." });

            // 2. Which employee IDs already exist (so the result can say "added" instead of "registered")
            var existing = (await _faces.GetPeopleDetailsAsync())
                .Select(p => p.EmployeeId)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var results = new List<BulkResult>();

            // 3. One person at a time. One bad person never stops the rest.
            foreach (var (folder, entries) in groups.OrderBy(g => g.Key))
            {
                ct.ThrowIfCancellationRequested();
                results.Add(await RegisterOne(folder, entries, existing, ct));
            }

            return Ok(new
            {
                message = "Bulk registration finished.",
                total = results.Count,
                registered = results.Count(r => r.Status != "failed"),
                failed = results.Count(r => r.Status == "failed"),
                results,
                ignored
            });
        }
    }

    private async Task<BulkResult> RegisterOne(
        string folder,
        List<ZipArchiveEntry> entries,
        HashSet<string> existing,
        CancellationToken ct)
    {
        var warnings = new List<string>();

        // Folder name: EMP001_Anshit Kumar  (split at the first underscore)
        var cut = folder.IndexOf('_');
        if (cut <= 0 || cut == folder.Length - 1)
            return new BulkResult(folder, "", "", "failed", 0,
                new() { "Folder name must look like EMP001_Full Name." });

        var employeeId = folder[..cut].Trim();
        var name = folder[(cut + 1)..].Replace('_', ' ').Trim();

        if (employeeId.Length == 0 || name.Length == 0)
            return new BulkResult(folder, employeeId, name, "failed", 0,
                new() { "Employee ID and name must not be empty." });

        var chosen = entries.OrderBy(e => e.FullName).ToList();

        if (chosen.Count > MaxImagesPerPerson)
        {
            warnings.Add($"Only the first {MaxImagesPerPerson} images were used.");
            chosen = chosen.Take(MaxImagesPerPerson).ToList();
        }

        // Create every embedding first. Nothing is saved unless at least one works.
        var embeddings = new List<float[]>();

        foreach (var entry in chosen)
        {
            if (entry.Length > MaxImageBytes)
            {
                warnings.Add($"{entry.Name}: larger than 10 MB, skipped.");
                continue;
            }

            try
            {
                await using var input = entry.Open();
                using var ms = new MemoryStream();
                await input.CopyToAsync(ms, ct);

                embeddings.Add(await _inference.GetEmbeddingAsync(ms.ToArray(), ct));
            }
            catch (InvalidOperationException ex)
            {
                warnings.Add($"{entry.Name}: {ex.Message}");
            }
        }

        if (embeddings.Count == 0)
            return new BulkResult(folder, employeeId, name, "failed", 0, warnings);

        try
        {
            foreach (var embedding in embeddings)
                await _faces.SaveEmbeddingAsync(employeeId, name, embedding);
        }
        catch (Exception ex)
        {
            warnings.Add($"Saving failed: {ex.Message}");
            return new BulkResult(folder, employeeId, name, "failed", 0, warnings);
        }

        var status = existing.Contains(employeeId) ? "added" : "registered";
        existing.Add(employeeId);

        return new BulkResult(folder, employeeId, name, status, embeddings.Count, warnings);
    }
}
using System.IO.Compression;
using System.Text;
using AIManagement.Api.Repositories;
using AIManagement.Api.services;
using AIManagement.Api.Services;
using ClosedXML.Excel;
using Microsoft.AspNetCore.Mvc;

namespace AIManagement.Api.Controllers;

[ApiController]
[Route("api/setup/people")]
public class SetupPeopleController : ControllerBase
{
    private const long MaxZipBytes = 200L * 1024 * 1024;
    private const long MaxImageBytes = 10L * 1024 * 1024;
    private const long MaxSheetBytes = 5L * 1024 * 1024;
    private const int MaxImagesPerPerson = 5;
    private const int MaxPeople = 500;
    private const int MaxEntries = 2500;

    private static readonly string[] AllowedExtensions = { ".jpg", ".jpeg", ".png" };
    private static readonly string[] SheetExtensions = { ".csv", ".xlsx" };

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
        string Status,          // "registered" | "added" (employee already existed) | "failed" | "skipped" (info row)
        int ImagesSaved,
        List<string> Warnings);

    private sealed record Img(ZipArchiveEntry Entry, string Path, string Name, string Stem, string Dir, string Folder);

    // ZIP layouts:
    //  A) people.csv / people.xlsx (employeeId, name, photos) + photos anywhere in the ZIP
    //  B) <EmployeeId>_<Full Name>/photo1.jpg, photo2.jpg ... (up to 5 per person)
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

            // 1. Sort entries into images, spreadsheets and ignored files
            var images = new List<Img>();
            var sheets = new List<ZipArchiveEntry>();
            var ignored = new List<string>();

            foreach (var entry in zip.Entries)
            {
                if (string.IsNullOrEmpty(entry.Name)) continue;                    // a folder entry

                var path = entry.FullName.Replace('\\', '/').Trim('/');
                var segs = path.Split('/', StringSplitOptions.RemoveEmptyEntries);

                // Mac junk, hidden files, Excel temp files
                if (segs.Any(s => s.StartsWith(".") || s == "__MACOSX") || entry.Name.StartsWith("~$")) continue;

                var ext = Path.GetExtension(entry.Name).ToLowerInvariant();

                if (SheetExtensions.Contains(ext))
                {
                    sheets.Add(entry);
                    continue;
                }

                if (!AllowedExtensions.Contains(ext))
                {
                    ignored.Add($"{entry.FullName}: not a jpg or png");
                    continue;
                }

                images.Add(new Img(
                    entry, path, entry.Name,
                    Path.GetFileNameWithoutExtension(entry.Name),
                    string.Join('/', segs[..^1]),
                    segs.Length > 1 ? segs[^2] : ""));
            }

            // 2. Which employee IDs already exist (so the result can say "added" instead of "registered")
            var existing = (await _faces.GetPeopleDetailsAsync())
                .Select(p => p.EmployeeId)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var results = new List<BulkResult>();

            if (sheets.Count > 0)
            {
                // ---- Spreadsheet + photos ----
                var named = sheets
                    .Where(s => Path.GetFileNameWithoutExtension(s.Name).Equals("people", StringComparison.OrdinalIgnoreCase))
                    .ToList();
                var candidates = named.Count > 0 ? named : sheets;

                if (candidates.Count > 1)
                    return BadRequest(new { message = "Found more than one spreadsheet. Keep a single people.csv or people.xlsx in the ZIP." });

                var (error, sheetResults) = await RegisterFromSheet(candidates[0], images, existing, ct);
                if (error != null)
                    return BadRequest(new { message = error, ignored });

                results.AddRange(sheetResults);
            }
            else
            {
                // ---- <EmployeeId>_<Full Name>/ folders ----
                var groups = new Dictionary<string, List<ZipArchiveEntry>>();

                foreach (var img in images)
                {
                    if (img.Dir.Length == 0)
                    {
                        ignored.Add($"{img.Path}: must be inside a person folder");
                        continue;
                    }

                    // The folder right above the image, so an extra wrapper folder is fine
                    if (!groups.TryGetValue(img.Folder, out var list))
                        groups[img.Folder] = list = new List<ZipArchiveEntry>();

                    list.Add(img.Entry);
                }

                if (groups.Count == 0)
                    return BadRequest(new { message = "No people were found. Add a people.csv/people.xlsx with photos, or one <EmployeeId>_<Full Name> folder per person.", ignored });

                if (groups.Count > MaxPeople)
                    return BadRequest(new { message = $"ZIP has too many people (max {MaxPeople})." });

                // One person at a time. One bad person never stops the rest.
                foreach (var (folder, entries) in groups.OrderBy(g => g.Key))
                {
                    ct.ThrowIfCancellationRequested();
                    results.Add(await RegisterFromFolder(folder, entries, existing, ct));
                }
            }

            return Ok(new
            {
                message = "Bulk registration finished.",
                total = results.Count(r => r.Status != "skipped"),
                registered = results.Count(r => r.Status is "registered" or "added"),
                failed = results.Count(r => r.Status == "failed"),
                results,
                ignored
            });
        }
    }

    // =====================================================================
    // Spreadsheet flow
    // =====================================================================
    private async Task<(string? Error, List<BulkResult> Results)> RegisterFromSheet(
        ZipArchiveEntry sheet,
        List<Img> images,
        HashSet<string> existing,
        CancellationToken ct)
    {
        var results = new List<BulkResult>();

        List<string[]> table;
        try
        {
            table = await ReadSheetAsync(sheet, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ($"Could not read {sheet.Name}: {ex.Message}", results);
        }

        if (table.Count < 2)
            return ($"{sheet.Name} has no people rows.", results);

        var header = table[0].Select(Norm).ToArray();
        int Col(params string[] names) => Array.FindIndex(header, h => names.Contains(h));

        var idCol = Col("employeeid", "empid", "id", "employeeno", "empno", "staffid");
        var nameCol = Col("name", "fullname", "employeename", "personname");
        var photoCol = Col("photos", "photo", "photofiles", "photofilenames", "files", "images", "filenames", "folder", "photofolder");

        if (idCol < 0)
            return ($"{sheet.Name} needs an employeeId column.", results);

        var index = new ImageIndex(images);
        var usedBy = new Dictionary<ZipArchiveEntry, string>();
        var firstRow = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        for (var r = 1; r < table.Count; r++)
        {
            ct.ThrowIfCancellationRequested();

            var row = table[r];
            string Cell(int c) => c >= 0 && c < row.Length ? row[c].Trim() : "";

            var id = Cell(idCol);
            var name = Cell(nameCol);
            var photosCell = Cell(photoCol);

            if (id.Length == 0 && name.Length == 0 && photosCell.Length == 0) continue;   // blank row

            if (results.Count >= MaxPeople)
                return ($"The spreadsheet has too many people (max {MaxPeople}).", results);

            var label = $"{sheet.Name} row {r + 1}";
            var warnings = new List<string>();

            if (id.Length == 0)
            {
                results.Add(new BulkResult(label, "", name, "failed", 0, new() { "Employee ID is missing." }));
                continue;
            }

            if (!firstRow.TryAdd(id, r + 1))
            {
                results.Add(new BulkResult(label, id, name, "failed", 0,
                    new() { $"Employee ID {id} is repeated (first used on row {firstRow[id]})." }));
                continue;
            }

            // Find this person's photos
            var found = new List<Img>();

            if (photosCell.Length > 0)
            {
                var tokens = photosCell.Split(new[] { ';', '|', ',', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

                foreach (var token in tokens)
                {
                    var hits = index.FindFile(token);

                    if (hits.Count > 1)
                    {
                        warnings.Add($"{token}: matches {hits.Count} files. Use the full path, such as photos/{token}.");
                        continue;
                    }

                    if (hits.Count == 0) hits = index.FindFolder(token);

                    if (hits.Count == 0) warnings.Add($"{token}: not found in the ZIP.");
                    else found.AddRange(hits);
                }
            }
            else
            {
                found = index.FindById(id);
                if (found.Count == 0)
                    warnings.Add("No photos listed, and no folder or file starts with this employee ID.");
            }

            found = found.DistinctBy(i => i.Entry).OrderBy(i => i.Path).ToList();

            // Name may come from an <EmployeeId>_<Full Name> folder when the sheet leaves it empty
            if (name.Length == 0 && found.Count > 0)
            {
                var folder = found[0].Folder;
                if (HasIdPrefix(folder, id) && folder.Length > id.Length + 1)
                    name = folder[(id.Length + 1)..].Replace('_', ' ').Trim();
            }

            if (name.Length == 0)
            {
                warnings.Insert(0, "Name is missing.");
                results.Add(new BulkResult(label, id, name, "failed", 0, warnings));
                continue;
            }

            if (found.Count == 0)
            {
                warnings.Add("No photos found for this person.");
                results.Add(new BulkResult(label, id, name, "failed", 0, warnings));
                continue;
            }

            foreach (var f in found)
            {
                if (usedBy.TryGetValue(f.Entry, out var other))
                    warnings.Add($"{f.Name}: also used by {other}.");
                else
                    usedBy[f.Entry] = id;
            }

            results.Add(await RegisterPerson(label, id, name, found.Select(f => f.Entry).ToList(), warnings, existing, ct));
        }

        if (results.Count == 0)
            return ($"{sheet.Name} has no people rows.", results);

        // Photos in the ZIP that no row asked for
        var unused = images.Where(i => !usedBy.ContainsKey(i.Entry)).Select(i => $"{i.Path}: not used by any row").ToList();
        if (unused.Count > 0)
        {
            const int show = 20;
            var notes = unused.Take(show).ToList();
            if (unused.Count > show) notes.Add($"…and {unused.Count - show} more.");
            results.Add(new BulkResult("(unused photos)", "", "Unused photos", "skipped", 0, notes));
        }

        return (null, results);
    }

    private static string Norm(string s) =>
        new string(s.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();

    private static bool HasIdPrefix(string s, string id) =>
        s.Equals(id, StringComparison.OrdinalIgnoreCase) ||
        (s.Length > id.Length &&
         s.StartsWith(id, StringComparison.OrdinalIgnoreCase) &&
         "_- .".Contains(s[id.Length]));

    private sealed class ImageIndex
    {
        private readonly List<Img> _all;
        public ImageIndex(List<Img> all) => _all = all;

        private static string Clean(string token)
        {
            var t = token.Replace('\\', '/').Trim();
            while (t.StartsWith("./")) t = t[2..];
            return t.Trim('/');
        }

        /// A file by full path, path suffix, file name, or file name without extension.
        public List<Img> FindFile(string token)
        {
            var t = Clean(token);
            if (t.Length == 0) return new();

            var hits = _all.Where(i => i.Path.Equals(t, StringComparison.OrdinalIgnoreCase)).ToList();
            if (hits.Count > 0) return hits;

            hits = _all.Where(i => i.Path.EndsWith("/" + t, StringComparison.OrdinalIgnoreCase)).ToList();
            if (hits.Count > 0) return hits;

            if (!t.Contains('/'))
            {
                hits = _all.Where(i => i.Name.Equals(t, StringComparison.OrdinalIgnoreCase)).ToList();
                if (hits.Count > 0) return hits;

                hits = _all.Where(i => i.Stem.Equals(t, StringComparison.OrdinalIgnoreCase)).ToList();
            }
            return hits;
        }

        /// Every image inside a folder (matched by path or by folder name).
        public List<Img> FindFolder(string token)
        {
            var t = Clean(token);
            if (t.Length == 0) return new();

            return _all.Where(i =>
                i.Dir.Equals(t, StringComparison.OrdinalIgnoreCase) ||
                i.Dir.EndsWith("/" + t, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        /// Photos for an ID: a folder "EMP001" / "EMP001_Name", or files "EMP001.jpg" / "EMP001_1.jpg".
        public List<Img> FindById(string id) =>
            _all.Where(i => HasIdPrefix(i.Folder, id) || HasIdPrefix(i.Stem, id)).ToList();
    }

    private static async Task<List<string[]>> ReadSheetAsync(ZipArchiveEntry entry, CancellationToken ct)
    {
        if (entry.Length > MaxSheetBytes)
            throw new InvalidOperationException("the spreadsheet is larger than 5 MB.");

        await using var input = entry.Open();
        using var ms = new MemoryStream();
        await input.CopyToAsync(ms, ct);

        if (entry.Name.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase))
        {
            ms.Position = 0;
            using var wb = new XLWorkbook(ms);
            var range = wb.Worksheets.First().RangeUsed();
            if (range == null) return new();

            return range.Rows()
                .Select(row => row.Cells().Select(c => c.GetFormattedString().Trim()).ToArray())
                .Where(cells => cells.Any(c => c.Length > 0))
                .ToList();
        }

        return ParseCsv(Encoding.UTF8.GetString(ms.ToArray()));
    }

    private static List<string[]> ParseCsv(string text)
    {
        text = text.TrimStart('\uFEFF');

        var firstLine = text.Split('\n', 2)[0];
        var delim = new[] { ',', ';', '\t' }.OrderByDescending(c => firstLine.Count(x => x == c)).First();

        var rows = new List<string[]>();
        var cells = new List<string>();
        var sb = new StringBuilder();
        var quoted = false;

        void EndCell() { cells.Add(sb.ToString().Trim()); sb.Clear(); }
        void EndRow()
        {
            EndCell();
            if (cells.Any(c => c.Length > 0)) rows.Add(cells.ToArray());
            cells = new List<string>();
        }

        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];

            if (quoted)
            {
                if (ch == '"' && i + 1 < text.Length && text[i + 1] == '"') { sb.Append('"'); i++; }
                else if (ch == '"') quoted = false;
                else sb.Append(ch);
            }
            else if (ch == '"') quoted = true;
            else if (ch == delim) EndCell();
            else if (ch == '\r') { /* handled with \n */ }
            else if (ch == '\n') EndRow();
            else sb.Append(ch);
        }

        if (sb.Length > 0 || cells.Count > 0) EndRow();
        return rows;
    }

    // =====================================================================
    // Folder flow (unchanged behaviour)
    // =====================================================================
    private Task<BulkResult> RegisterFromFolder(
        string folder,
        List<ZipArchiveEntry> entries,
        HashSet<string> existing,
        CancellationToken ct)
    {
        // Folder name: EMP001_Anshit Kumar  (split at the first underscore)
        var cut = folder.IndexOf('_');
        if (cut <= 0 || cut == folder.Length - 1)
            return Task.FromResult(new BulkResult(folder, "", "", "failed", 0,
                new() { "Folder name must look like EMP001_Full Name." }));

        var employeeId = folder[..cut].Trim();
        var name = folder[(cut + 1)..].Replace('_', ' ').Trim();

        if (employeeId.Length == 0 || name.Length == 0)
            return Task.FromResult(new BulkResult(folder, employeeId, name, "failed", 0,
                new() { "Employee ID and name must not be empty." }));

        return RegisterPerson(folder, employeeId, name, entries.OrderBy(e => e.FullName).ToList(), new List<string>(), existing, ct);
    }

    // =====================================================================
    // Shared: embed + save one person
    // =====================================================================
    private async Task<BulkResult> RegisterPerson(
        string label,
        string employeeId,
        string name,
        List<ZipArchiveEntry> entries,
        List<string> warnings,
        HashSet<string> existing,
        CancellationToken ct)
    {
        var chosen = entries;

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
            return new BulkResult(label, employeeId, name, "failed", 0, warnings);

        try
        {
            foreach (var embedding in embeddings)
                await _faces.SaveEmbeddingAsync(employeeId, name, embedding);
        }
        catch (Exception ex)
        {
            warnings.Add($"Saving failed: {ex.Message}");
            return new BulkResult(label, employeeId, name, "failed", 0, warnings);
        }

        var status = existing.Contains(employeeId) ? "added" : "registered";
        existing.Add(employeeId);

        return new BulkResult(label, employeeId, name, status, embeddings.Count, warnings);
    }
}
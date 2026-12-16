using System.Text.Json;

namespace AIManagement.Api.services;

public sealed record CatalogItem(
    string ModelId,
    decimal PriceMonthly,
    int DefaultMonths,
    int MaxCameras,
    bool AvailableToBuy);

public sealed record CatalogPatch(
    decimal? PriceMonthly,
    int? DefaultMonths,
    int? MaxCameras,
    bool? AvailableToBuy);

public sealed class CatalogStore
{
    private static readonly JsonSerializerOptions Json =
        new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly object _gate = new();
    private readonly string _path;
    private List<CatalogItem> _items;

    public CatalogStore(IWebHostEnvironment env)
    {
        _path = Path.Combine(env.ContentRootPath, "App_Data", "catalog.json");
        _items = Load();
    }

    public IReadOnlyList<CatalogItem> GetAll()
    {
        lock (_gate) return _items.ToList();
    }

    /// Returns null when the model id is unknown. Ranges are validated by the controller.
    public CatalogItem? Update(string modelId, CatalogPatch patch)
    {
        lock (_gate)
        {
            var index = _items.FindIndex(i =>
                i.ModelId.Equals(modelId, StringComparison.OrdinalIgnoreCase));
            if (index < 0) return null;

            var current = _items[index];
            var updated = current with
            {
                PriceMonthly = patch.PriceMonthly ?? current.PriceMonthly,
                DefaultMonths = patch.DefaultMonths ?? current.DefaultMonths,
                MaxCameras = patch.MaxCameras ?? current.MaxCameras,
                AvailableToBuy = patch.AvailableToBuy ?? current.AvailableToBuy
            };

            // Save first, so memory never gets ahead of disk if the write fails.
            var next = _items.ToList();
            next[index] = updated;
            Save(next);
            _items = next;
            return updated;
        }
    }

    private List<CatalogItem> Load()
    {
        var defaults = new List<CatalogItem>
        {
            new("face", 4999m, 12, 10, true),
            new("phone", 3999m, 6, 5, true),
            new("traffic", 5999m, 6, 5, true)
        };

        if (!File.Exists(_path))
        {
            Save(defaults);
            return defaults;
        }

        // A corrupt file throws here on purpose, so saved prices aren't silently reset.
        var saved = JsonSerializer.Deserialize<List<CatalogItem>>(File.ReadAllText(_path), Json) ?? new();
        return defaults
            .Select(d => saved.FirstOrDefault(s => s.ModelId == d.ModelId) ?? d)
            .ToList();
    }

    private void Save(List<CatalogItem> items)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var tmp = _path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(items, Json));
        File.Move(tmp, _path, overwrite: true);
    }
}
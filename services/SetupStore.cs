using System.Text.Json;
using AIManagement.Api.Models;

namespace AIManagement.Api.services;

public sealed class SetupStore
{
    private readonly string _path;
    private readonly object _lock = new();
    private Dictionary<string, SetupState> _states = new();

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public SetupStore(IWebHostEnvironment env)
    {
        _path = Path.Combine(env.ContentRootPath, "App_Data", "setup.json");
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);

        if (File.Exists(_path))
        {
            try
            {
                _states = JsonSerializer.Deserialize<Dictionary<string, SetupState>>(
                    File.ReadAllText(_path)) ?? new();
            }
            catch { /* broken file: start empty */ }
        }
    }

    // Returns a copy, so callers can't change stored data by accident.
    public SetupState Get(string tenantId)
    {
        lock (_lock) return Clone(GetOrCreate(tenantId));
    }

    // Apply a change under the lock, save, return the new state.
    public SetupState Update(string tenantId, Action<SetupState> change)
    {
        lock (_lock)
        {
            var state = GetOrCreate(tenantId);
            change(state);
            state.UpdatedAt = DateTime.UtcNow;
            Save();
            return Clone(state);
        }
    }

    private SetupState GetOrCreate(string tenantId)
    {
        if (!_states.TryGetValue(tenantId, out var state))
        {
            state = new SetupState { TenantId = tenantId };
            _states[tenantId] = state;
        }
        return state;
    }

    private void Save()
    {
        // Write to a temp file first, so a crash never leaves a half-written setup.json
        var temp = _path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(_states, Json));
        File.Move(temp, _path, overwrite: true);
    }

    private static SetupState Clone(SetupState s) =>
        JsonSerializer.Deserialize<SetupState>(JsonSerializer.Serialize(s))!;
}
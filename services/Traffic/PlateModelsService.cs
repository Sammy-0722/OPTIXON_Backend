using System.Collections.Concurrent;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;

namespace AIManagement.Api.services;

/// <summary>Singleton service: loads the plate models once per OCR profile and shares them between analyses.</summary>
public sealed class PlateModelsService : IDisposable
{
    private readonly ConcurrentDictionary<string, Lazy<PlateModels>> _models = new();
    private readonly string _contentRoot;
    private readonly ILogger<PlateModelsService> _log;

    public PlateModelsService(IWebHostEnvironment env, ILogger<PlateModelsService> log)
    {
        _contentRoot = env.ContentRootPath;
        _log = log;
    }

    public PlateModels Get(string profile) =>
        _models.GetOrAdd(profile ?? "", pr => new Lazy<PlateModels>(() => LoadProfile(pr),
            LazyThreadSafetyMode.PublicationOnly)).Value;       // a failed load is retried, not cached

    private PlateModels LoadProfile(string profile)
    {
        var configPath = TrafficConfigPaths.ResolveDefaultConfigPath(_contentRoot);
        if (!File.Exists(configPath))
            throw new FileNotFoundException(
                $"default.yaml not found. Checked path: '{configPath}'. Content root: '{_contentRoot}'. " +
                $"Base directory: '{AppContext.BaseDirectory}'. Working directory: '{Directory.GetCurrentDirectory()}'. " +
                "Copy the configs and models folders into the content root.", configPath);

        var cfg = AutonoxConfig.Load(configPath);
        TrafficConfigPaths.ResolveRelativePaths(cfg, configPath, _contentRoot, _log);   // rewrites paths that exist as-is elsewhere
        if (!string.IsNullOrEmpty(profile)) cfg.Plates.OcrProfile = profile;

        _log.LogInformation("Loading plate models: profile='{Profile}' config={Config}", profile, configPath);
        return PlateModels.Load(cfg, TrafficConfigPaths.SearchRoots(_contentRoot, configPath));
    }

    public void Dispose()
    {
        foreach (var l in _models.Values) if (l.IsValueCreated) l.Value.Dispose();
    }
}
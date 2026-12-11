using System.Reflection;
using Microsoft.Extensions.Logging;

namespace AIManagement.Api.services;

/// <summary>
/// Shared by TrafficProcessingService and PlateModelsService so both find configs/default.yaml and any
/// relative model paths the same way, whatever Directory.GetCurrentDirectory() happens to be.
/// </summary>
public static class TrafficConfigPaths
{
    /// <summary>First existing default.yaml; if none exists, the preferred content-root location (for error messages).</summary>
    public static string ResolveDefaultConfigPath(string contentRoot)
    {
        string preferred = Path.Combine(contentRoot, "configs", "default.yaml");
        string[] candidates =
        {
            preferred,
            Path.Combine(Directory.GetCurrentDirectory(), "configs", "default.yaml"),
            Path.Combine(AppContext.BaseDirectory, "configs", "default.yaml"),
            Path.Combine(contentRoot, "services", "Traffic", "Calibration", "default.yaml"),
        };
        return candidates.FirstOrDefault(File.Exists) ?? preferred;
    }

    /// <summary>
    /// Folders to look in for relative files, in priority order. The working directory comes first so that
    /// anything that already works today keeps resolving exactly as before.
    /// </summary>
    public static string[] SearchRoots(string contentRoot, string? configPath = null)
    {
        var roots = new List<string>
        {
            Directory.GetCurrentDirectory(),
            contentRoot,
            AppContext.BaseDirectory,
        };
        if (configPath is not null)
        {
            var configDir = Path.GetDirectoryName(Path.GetFullPath(configPath))!;
            roots.Add(Directory.GetParent(configDir)?.FullName ?? configDir);   // the folder that holds configs/
            roots.Add(configDir);
        }
        return roots
            .Select(r => Path.GetFullPath(r))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    /// <summary>
    /// Rewrites relative path-like string properties to absolute ones. A value is changed only if it does not
    /// resolve from the working directory and does exist under one of the other roots.
    /// </summary>
    public static void ResolveRelativePaths(object cfg, string configPath, string contentRoot, ILogger? log = null)
    {
        var configDir = Path.GetDirectoryName(Path.GetFullPath(configPath))!;
        string[] roots =
        {
            Directory.GetParent(configDir)?.FullName ?? configDir,   // the folder that holds configs/
            contentRoot,
            AppContext.BaseDirectory,
            configDir,
        };
        Visit(cfg, roots, new HashSet<object>(ReferenceEqualityComparer.Instance), log);
    }

    private static void Visit(object node, string[] roots, HashSet<object> seen, ILogger? log)
    {
        if (!seen.Add(node)) return;

        foreach (var p in node.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (!p.CanRead || p.GetIndexParameters().Length > 0) continue;
            var value = p.GetValue(node);

            if (value is string text)
            {
                if (p.CanWrite && FindUnderRoots(text, roots) is { } full)
                {
                    p.SetValue(node, full);
                    log?.LogInformation("Traffic config path {Property}: {Relative} -> {Full}", p.Name, text, full);
                }
            }
            // only walk into the config's own section classes, not framework types
            else if (value is not null && p.PropertyType.IsClass && p.PropertyType.Assembly == node.GetType().Assembly)
            {
                Visit(value, roots, seen, log);
            }
        }
    }

    private static string? FindUnderRoots(string value, string[] roots)
    {
        if (string.IsNullOrWhiteSpace(value) || Path.IsPathRooted(value)) return null;

        // must look like a path: has a folder part or an extension (so a profile name is never rewritten)
        if (value.IndexOfAny(new[] { '/', '\\' }) < 0 && !Path.HasExtension(value)) return null;

        if (File.Exists(value) || Directory.Exists(value)) return null;    // already works as it is

        try
        {
            return roots
                .Select(root => Path.GetFullPath(Path.Combine(root, value)))
                .FirstOrDefault(full => File.Exists(full) || Directory.Exists(full));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;    // not a path after all (e.g. a regex or alphabet string)
        }
    }
}

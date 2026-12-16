using System.Text.RegularExpressions;

namespace AIManagement.Api.services;

/// <summary>
/// One place that turns a tenant id into a safe name for folders, file names and SignalR groups.
/// Only letters, digits '-' and '_' survive (no '.', no separators), so an id can never climb out of its folder.
/// null / blank => "default".
/// </summary>
public static class TenantPaths
{
    public const string DefaultTenant = "default";

    private static readonly Regex Unsafe = new("[^a-z0-9_-]", RegexOptions.Compiled);

    public static string Normalize(string? tenantId)
    {
        var id = string.IsNullOrWhiteSpace(tenantId) ? DefaultTenant : tenantId.Trim().ToLowerInvariant();
        id = Unsafe.Replace(id, "-");
        if (id.Length > 64) id = id[..64];
        return id.Trim('-').Length == 0 ? DefaultTenant : id;
    }

    /// <summary>Folder name for one company. The prefix keeps it clear of reserved Windows names such as "con".</summary>
    public static string Folder(string? tenantId) => "tenant_" + Normalize(tenantId);
}

/// <summary>SignalR group that receives one company's traffic messages.</summary>
public static class TrafficGroups
{
    public static string For(string? tenantId) => "traffic:" + TenantPaths.Normalize(tenantId);
}

using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Options;
using static AIManagement.Api.services.StartTrafficRequest;

namespace AIManagement.Api.services;

/// <summary>Stores uploaded videos and downloads videos from a link, so they can be analysed like a stream.</summary>
public sealed class TrafficUploadService
{
    private static readonly string[] Allowed = { ".mp4", ".avi", ".mov", ".mkv", ".webm" };

    private readonly TrafficOptions _opt;
    private readonly HttpClient _http;
    public string Folder { get; }
    private long MaxBytes => (long)_opt.MaxUploadMb * 1024 * 1024;

    public TrafficUploadService(IOptions<TrafficOptions> options)
    {
        _opt = options.Value;
        Folder = Path.GetFullPath(_opt.UploadsDir);
        Directory.CreateDirectory(Folder);

        // The address check happens at connect time, so it also covers redirects and DNS tricks.
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 3,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            ConnectCallback = async (ctx, ct) =>
            {
                var all = await Dns.GetHostAddressesAsync(ctx.DnsEndPoint.Host, ct);
                var ok = _opt.AllowPrivateDownloadHosts ? all : all.Where(IsPublic).ToArray();
                if (ok.Length == 0) throw new HttpRequestException("That address is not allowed.");

                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await socket.ConnectAsync(ok, ctx.DnsEndPoint.Port, ct);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch { socket.Dispose(); throw; }
            }
        };
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(10) };
    }

    private string TenantFolder(string? tenantId)
    {
        var dir = Path.Combine(Folder, TenantPaths.Folder(tenantId));
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>Save a file chosen in the browser.</summary>
    public async Task<UploadInfo> SaveAsync(IFormFile file, CancellationToken ct, string? tenantId = null)
    {
        if (file.Length == 0) throw new InvalidOperationException("The file is empty.");
        if (file.Length > MaxBytes) throw new InvalidOperationException($"The video is larger than {_opt.MaxUploadMb} MB.");
        var ext = Path.GetExtension(file.FileName).ToLowerInvariant();
        if (!Allowed.Contains(ext))
            throw new InvalidOperationException($"Use one of these video types: {string.Join(", ", Allowed)}.");

        Cleanup();
        var name = NewName(ext);
        await using (var fs = File.Create(Path.Combine(TenantFolder(tenantId), name)))
            await file.CopyToAsync(fs, ct);
        return new UploadInfo(name, name, file.Length);
    }

    /// <summary>Download a video from an http(s) link.</summary>
    public async Task<UploadInfo> DownloadAsync(string? link, CancellationToken ct, string? tenantId = null)
    {
        if (!Uri.TryCreate(link?.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            throw new InvalidOperationException("Enter a full http:// or https:// link to a video file.");

        Cleanup();
        string? path = null;
        try
        {
            using var res = await _http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!res.IsSuccessStatusCode)
                throw new InvalidOperationException($"The link answered with error {(int)res.StatusCode}.");

            var type = res.Content.Headers.ContentType?.MediaType ?? "";
            if (type.StartsWith("text/", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("That link is a web page, not a video file. Use a direct link to the video.");
            if (res.Content.Headers.ContentLength > MaxBytes)
                throw new InvalidOperationException($"The video is larger than {_opt.MaxUploadMb} MB.");

            var ext = Path.GetExtension(uri.AbsolutePath).ToLowerInvariant();
            if (!Allowed.Contains(ext)) ext = ".mp4";
            var name = NewName(ext);
            path = Path.Combine(TenantFolder(tenantId), name);

            long total = 0;
            await using (var src = await res.Content.ReadAsStreamAsync(ct))
            await using (var dst = File.Create(path))
            {
                var buf = new byte[81920];
                int n;
                while ((n = await src.ReadAsync(buf, ct)) > 0)
                {
                    total += n;
                    if (total > MaxBytes) throw new InvalidOperationException($"The video is larger than {_opt.MaxUploadMb} MB.");
                    await dst.WriteAsync(buf.AsMemory(0, n), ct);
                }
            }
            if (total == 0) throw new InvalidOperationException("The link returned an empty file.");
            return new UploadInfo(name, name, total);
        }
        catch
        {
            if (path != null) TryDelete(path);
            throw;
        }
    }

    /// <summary>Full path of a stored video. Only bare names this service created are accepted.</summary>
    public string? Resolve(string? uploadId, string? tenantId = null)
    {
        if (string.IsNullOrWhiteSpace(uploadId)) return null;
        var name = uploadId.Trim();
        if (name != Path.GetFileName(name) || !name.StartsWith("upload_", StringComparison.Ordinal)) return null;
        if (!Allowed.Contains(Path.GetExtension(name).ToLowerInvariant())) return null;
        var path = Path.Combine(Folder, TenantPaths.Folder(tenantId), name);
        return File.Exists(path) ? path : null;
    }

    private static string NewName(string ext) => $"upload_{Guid.NewGuid():N}{ext}";

    private void Cleanup()
    {
        var cutoff = DateTime.UtcNow - TimeSpan.FromHours(Math.Max(1, _opt.UploadRetentionHours));
        foreach (var f in Directory.EnumerateFiles(Folder, "upload_*", SearchOption.AllDirectories))
            if (File.GetCreationTimeUtc(f) < cutoff) TryDelete(f);   // a file still being analysed is skipped (locked)
    }

    private static void TryDelete(string path) { try { File.Delete(path); } catch (IOException) { } }

    private static bool IsPublic(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any)) return false;
        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
            return !(ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6UniqueLocal || ip.IsIPv6Multicast);

        var b = ip.GetAddressBytes();
        return !(b[0] == 0 || b[0] == 10 || b[0] >= 224
              || (b[0] == 100 && b[1] >= 64 && b[1] <= 127)    // carrier-grade NAT
              || (b[0] == 169 && b[1] == 254)                  // link-local / cloud metadata
              || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
              || (b[0] == 192 && b[1] == 168));
    }
}
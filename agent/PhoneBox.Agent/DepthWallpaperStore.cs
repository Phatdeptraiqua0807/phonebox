using System.Globalization;
using System.Security.Cryptography;

namespace PhoneBox.Agent;

/// <summary>
/// Serves the two user-configured local images for the depth-effect wallpaper (base background and transparent
/// foreground cutout). Reads strictly the two configured paths, validates extensions, magic bytes and bounds,
/// and caches content hashes/ETags keyed by file metadata.
/// </summary>
public sealed class DepthWallpaperStore
{
    public const int MaxBytes = 16 * 1024 * 1024;

    public sealed record Asset(byte[] Bytes, string ContentType, string Revision, string ETag);

    private static readonly Dictionary<string, (string CanonicalExt, string ContentType)> AllowedExtensions =
        new(StringComparer.OrdinalIgnoreCase)
        {
            [".jpg"] = (".jpg", "image/jpeg"),
            [".jpeg"] = (".jpg", "image/jpeg"),
            [".png"] = (".png", "image/png"),
            [".webp"] = (".webp", "image/webp"),
        };

    private readonly Lock _gate = new();
    private readonly Dictionary<string, (long Length, DateTime WrittenUtc, string Rev, string ETag, string ContentType)> _meta =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Validates a configured local image path. Rejects relative paths, traversal segments, UNC/device paths,
    /// NTFS alternate data streams, and unsupported file extensions.
    /// </summary>
    internal static string? ValidatePath(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var trimmed = raw.Trim();
        if (trimmed.Length > 512) return null;
        if (trimmed.IndexOf('\0') >= 0) return null;
        if (trimmed.StartsWith(@"\\", StringComparison.Ordinal) || trimmed.StartsWith("//", StringComparison.Ordinal))
            return null;
        // Reject NTFS alternate data stream syntax (colon after drive specifier).
        var colonAfterDrive = trimmed.IndexOf(':', trimmed.Length >= 2 && trimmed[1] == ':' ? 2 : 0);
        if (colonAfterDrive >= 0) return null;
        if (!Path.IsPathRooted(trimmed)) return null;

        var parts = trimmed.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        foreach (var part in parts)
        {
            if (part == ".." || part == ".") return null;
        }

        var ext = Path.GetExtension(trimmed);
        if (!AllowedExtensions.ContainsKey(ext)) return null;

        try
        {
            var full = Path.GetFullPath(trimmed);
            if (full.StartsWith(@"\\", StringComparison.Ordinal)) return null;
            if (!AllowedExtensions.ContainsKey(Path.GetExtension(full))) return null;
            return full;
        }
        catch
        {
            return null;
        }
    }

    public (string? BaseRev, string? FgRev) Revisions(WallpaperConfig? wp)
    {
        if (wp is null) return (null, null);
        return (RevisionFor(wp.WallpaperBasePath), RevisionFor(wp.WallpaperForegroundPath));
    }

    public Asset? Read(WallpaperConfig? wp, string? layer)
    {
        if (wp is null) return null;
        var rawPath = layer switch
        {
            "base" => wp.WallpaperBasePath,
            "fg" => wp.WallpaperForegroundPath,
            _ => null,
        };
        var path = ValidatePath(rawPath);
        if (path is null) return null;

        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length <= 0 || info.Length > MaxBytes) return null;
            if ((info.Attributes & FileAttributes.Directory) != 0) return null;

            var ext = Path.GetExtension(path);
            if (!AllowedExtensions.TryGetValue(ext, out var spec)) return null;

            var bytes = File.ReadAllBytes(path);
            if (bytes.Length == 0 || bytes.Length > MaxBytes) return null;
            if (!WallpaperStore.LooksValid(spec.CanonicalExt, bytes)) return null;

            var rev = ComputeRevision(bytes);
            var etag = $"\"dw-{rev}\"";
            lock (_gate)
            {
                _meta[path] = (info.Length, info.LastWriteTimeUtc, rev, etag, spec.ContentType);
            }
            return new Asset(bytes, spec.ContentType, rev, etag);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    private string? RevisionFor(string? rawPath)
    {
        var path = ValidatePath(rawPath);
        if (path is null) return null;

        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length <= 0 || info.Length > MaxBytes) return null;
            if ((info.Attributes & FileAttributes.Directory) != 0) return null;

            var ext = Path.GetExtension(path);
            if (!AllowedExtensions.TryGetValue(ext, out var spec)) return null;

            lock (_gate)
            {
                if (_meta.TryGetValue(path, out var cached)
                    && cached.Length == info.Length
                    && cached.WrittenUtc == info.LastWriteTimeUtc)
                {
                    return cached.Rev;
                }
            }

            var bytes = File.ReadAllBytes(path);
            if (bytes.Length == 0 || bytes.Length > MaxBytes) return null;
            if (!WallpaperStore.LooksValid(spec.CanonicalExt, bytes)) return null;

            var rev = ComputeRevision(bytes);
            var etag = $"\"dw-{rev}\"";
            lock (_gate)
            {
                _meta[path] = (info.Length, info.LastWriteTimeUtc, rev, etag, spec.ContentType);
            }
            return rev;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    private static string ComputeRevision(byte[] bytes)
    {
        var hash = SHA256.HashData(bytes);
        return Convert.ToHexStringLower(hash.AsSpan(0, 8));
    }
}

/// <summary>
/// Reads the current Windows system accent colour (base colour + WinUI 3 dark-mode AccentLight2 tint used for
/// active taskbar and NavigationView indicator bars). Returns null on non-Windows platforms or if unavailable.
/// </summary>
public static class SystemAccent
{
    public static (string Base, string Light)? Read()
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            using var acc = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Accent");
            if (acc?.GetValue("AccentPalette") is byte[] pal && pal.Length >= 16)
            {
                // AccentPalette contains 8 RGBA slots (4 bytes each): [1] = AccentLight2 (dark-surface pill), [3] = base Accent.
                var light = $"#{pal[4]:x2}{pal[5]:x2}{pal[6]:x2}";
                var baseCol = $"#{pal[12]:x2}{pal[13]:x2}{pal[14]:x2}";
                return (baseCol, light);
            }
            using var dwm = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\DWM");
            if (dwm?.GetValue("AccentColor") is int abgr)
            {
                var u = unchecked((uint)abgr);
                int r = (int)(u & 0xFF), g = (int)((u >> 8) & 0xFF), b = (int)((u >> 16) & 0xFF);
                var baseCol = $"#{r:x2}{g:x2}{b:x2}";
                int lr = r + ((255 - r) * 45 / 100);
                int lg = g + ((255 - g) * 45 / 100);
                int lb = b + ((255 - b) * 45 / 100);
                return (baseCol, $"#{lr:x2}{lg:x2}{lb:x2}");
            }
        }
        catch { }
        return null;
    }
}

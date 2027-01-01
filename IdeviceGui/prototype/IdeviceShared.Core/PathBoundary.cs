using System.IO;
using System.Net;
using System.Security;

namespace IdeviceShared;

public enum PathAttributeProbeState
{
    Absent,
    Present,
    Error,
}

/// <summary>
/// Cross-component path boundary checks: direct attribute/reparse-point probing (no Exists short-circuit),
/// ancestor reparse-point chain walks, and device-namespace/admin-share detection.
/// </summary>
public static class PathBoundary
{
    /// <summary>
    /// Reads path attributes directly via <see cref="File.GetAttributes(string)"/> without calling
    /// <c>File.Exists</c>/<c>Directory.Exists</c> first (R18.4-3), distinguishing absent paths from real errors.
    /// </summary>
    public static PathAttributeProbeState TryGetAttributes(
        string path,
        out FileAttributes attributes,
        out Exception? error)
    {
        attributes = default;
        error = null;
        try
        {
            attributes = File.GetAttributes(path);
            return PathAttributeProbeState.Present;
        }
        catch (FileNotFoundException)
        {
            return PathAttributeProbeState.Absent;
        }
        catch (DirectoryNotFoundException)
        {
            return PathAttributeProbeState.Absent;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or NotSupportedException or ArgumentException or PathTooLongException)
        {
            error = ex;
            return PathAttributeProbeState.Error;
        }
    }

    /// <summary>
    /// Returns <c>true</c> if <paramref name="path"/> currently has <see cref="FileAttributes.ReparsePoint"/>.
    /// Probes directly via <see cref="File.GetAttributes(string)"/> without an <c>Exists</c> short-circuit.
    /// </summary>
    public static bool IsReparsePoint(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        return TryGetAttributes(path, out var attrs, out _) == PathAttributeProbeState.Present
               && (attrs & FileAttributes.ReparsePoint) != 0;
    }

    /// <summary>
    /// Returns <c>true</c> if <paramref name="path"/> has <see cref="FileAttributes.ReparsePoint"/> or probing failed.
    /// Missing paths (<see cref="PathAttributeProbeState.Absent"/>) return <c>false</c>.
    /// </summary>
    public static bool IsReparsePointOrError(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        var state = TryGetAttributes(path, out var attrs, out _);
        return state switch
        {
            PathAttributeProbeState.Absent => false,
            PathAttributeProbeState.Present => (attrs & FileAttributes.ReparsePoint) != 0,
            _ => true,
        };
    }

    /// <summary>
    /// Returns <c>true</c> only if <paramref name="path"/> exists as a regular (non-directory, non-reparse-point) file.
    /// Probes directly via <see cref="File.GetAttributes(string)"/> without an <c>Exists</c> short-circuit.
    /// </summary>
    public static bool IsPresentNonReparseFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        return TryGetAttributes(path, out var attrs, out _) == PathAttributeProbeState.Present
               && (attrs & (FileAttributes.ReparsePoint | FileAttributes.Directory)) == 0;
    }

    /// <summary>
    /// Walks <paramref name="fullPath"/> upward to the path root checking each segment directly via
    /// <see cref="File.GetAttributes(string)"/>. Fails closed (<c>true</c>) on attribute/path errors.
    /// </summary>
    public static bool TryFindReparsePoint(string fullPath, out string offendingPath)
        => TryFindReparsePoint(fullPath, stopAtRoot: null, out offendingPath);

    /// <summary>
    /// Walks <paramref name="fullPath"/> upward until <paramref name="stopAtRoot"/> (inclusive) or the path root,
    /// checking each segment directly via <see cref="File.GetAttributes(string)"/>.
    /// Fails closed (<c>true</c>) on attribute/path errors.
    /// </summary>
    public static bool TryFindReparsePoint(string fullPath, string? stopAtRoot, out string offendingPath)
    {
        offendingPath = "";
        if (string.IsNullOrEmpty(fullPath))
            return false;

        try
        {
            var stopNorm = string.IsNullOrWhiteSpace(stopAtRoot)
                ? TrimTrailingSeparators(Path.GetPathRoot(fullPath) ?? "")
                : TrimTrailingSeparators(stopAtRoot);

            string? current = fullPath;
            while (!string.IsNullOrEmpty(current))
            {
                var state = TryGetAttributes(current, out var attrs, out _);
                if (state == PathAttributeProbeState.Error)
                {
                    offendingPath = current;
                    return true;
                }

                if (state == PathAttributeProbeState.Present && (attrs & FileAttributes.ReparsePoint) != 0)
                {
                    offendingPath = current;
                    return true;
                }

                if (string.Equals(TrimTrailingSeparators(current), stopNorm, StringComparison.OrdinalIgnoreCase))
                    break;

                current = Path.GetDirectoryName(current);
            }

            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or NotSupportedException or ArgumentException or PathTooLongException)
        {
            offendingPath = fullPath;
            return true;
        }
    }

    /// <summary>
    /// Returns <c>true</c> for Windows device namespaces (<c>\\?\</c>, <c>\\.\</c>, <c>\??\</c>),
    /// loopback/local-host UNC paths, and administrative shares (<c>X$</c>, <c>ADMIN$</c>, <c>IPC$</c>, <c>PRINT$</c>).
    /// </summary>
    public static bool IsDeviceNamespaceOrAdminShare(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        var norm = path.Replace('/', '\\');
        if (norm.StartsWith(@"\\?\", StringComparison.Ordinal) ||
            norm.StartsWith(@"\\.\", StringComparison.Ordinal) ||
            norm.StartsWith(@"\??\", StringComparison.Ordinal))
        {
            return true;
        }

        string? host = null;
        string? share = null;
        if (norm.StartsWith(@"\\", StringComparison.Ordinal))
        {
            var rest = norm.AsSpan(2);
            var slash = rest.IndexOf('\\');
            if (slash < 0)
            {
                host = rest.ToString();
            }
            else
            {
                host = rest[..slash].ToString();
                var afterHost = rest[(slash + 1)..];
                var nextSlash = afterHost.IndexOf('\\');
                share = (nextSlash < 0 ? afterHost : afterHost[..nextSlash]).ToString();
            }
        }
        else if (Uri.TryCreate(path, UriKind.Absolute, out var uri) && uri.IsUnc)
        {
            host = uri.Host;
            var segs = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segs.Length > 0) share = segs[0];
        }

        if (host is null) return false;
        if (IsLoopbackOrLocalHost(host)) return true;
        return !string.IsNullOrEmpty(share) && IsAdminShareName(share);
    }

    /// <summary>
    /// Returns <c>true</c> for UNC paths, <c>\\?\UNC\</c>, non-drive-letter extended device paths
    /// (<c>\\?\GLOBALROOT\...</c>, <c>\\?\Volume{...</c>, <c>\\.\...</c>, <c>\??\...</c>), and UNC URIs.
    /// Extended local drive paths of the form <c>\\?\C:\...</c> return <c>false</c>.
    /// </summary>
    public static bool IsUncOrDeviceNamespacePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        var trimmed = path.Trim();
        var norm = trimmed.Replace('/', '\\');
        if (norm.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            return true;
        if (norm.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            return !(norm.Length >= 7
                     && char.IsAsciiLetter(norm[4])
                     && norm[5] == ':'
                     && norm[6] == '\\');
        }
        if (norm.StartsWith(@"\\.\", StringComparison.Ordinal) ||
            norm.StartsWith(@"\??\", StringComparison.Ordinal) ||
            norm.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return true;
        }

        return Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) && uri.IsUnc;
    }

    public static bool IsUnderDirectory(string candidate, string root)
    {
        var a = TrimTrailingSeparators(candidate);
        var b = TrimTrailingSeparators(root);
        if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase))
            return true;
        var prefix = Path.EndsInDirectorySeparator(b) ? b : b + Path.DirectorySeparatorChar;
        return a.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    public static string TrimTrailingSeparators(string path)
    {
        var norm = path.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
        var trimmed = norm.TrimEnd(Path.DirectorySeparatorChar);
        if (trimmed.Length == 2 && trimmed[1] == ':')
            return trimmed + Path.DirectorySeparatorChar;
        return trimmed.Length == 0 ? norm : trimmed;
    }

    private static bool IsLoopbackOrLocalHost(string rawHost)
    {
        var host = rawHost.Trim().TrimEnd('.');
        if (host.Length == 0 || host is "." or "?") return true;
        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)) return true;
        if (!string.IsNullOrEmpty(Environment.MachineName) &&
            string.Equals(host, Environment.MachineName, StringComparison.OrdinalIgnoreCase))
            return true;

        var ipText = host.Length >= 2 && host[0] == '[' && host[^1] == ']' ? host[1..^1] : host;
        if (IPAddress.TryParse(ipText, out var ip))
        {
            if (IPAddress.IsLoopback(ip)) return true;
            if (ip.IsIPv4MappedToIPv6 && IPAddress.IsLoopback(ip.MapToIPv4())) return true;
        }

        const string ipv6LiteralSuffix = ".ipv6-literal.net";
        if (host.EndsWith(ipv6LiteralSuffix, StringComparison.OrdinalIgnoreCase))
        {
            var literal = host[..^ipv6LiteralSuffix.Length].Replace('-', ':');
            var zoneIdx = literal.IndexOf('s');
            if (zoneIdx >= 0) literal = literal[..zoneIdx];
            if (IPAddress.TryParse(literal, out var v6) &&
                (IPAddress.IsLoopback(v6) || (v6.IsIPv4MappedToIPv6 && IPAddress.IsLoopback(v6.MapToIPv4()))))
                return true;
        }

        return false;
    }

    private static bool IsAdminShareName(string share) =>
        (share.Length == 2 && char.IsAsciiLetter(share[0]) && share[1] == '$') ||
        string.Equals(share, "ADMIN$", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(share, "IPC$", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(share, "PRINT$", StringComparison.OrdinalIgnoreCase);
}

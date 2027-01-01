using System.IO;
using System.Net;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Text;
using System.Xml.Linq;

namespace IdeviceWeb.Security;

internal sealed class CertManager : IDisposable
{
    private const string CaFileName = "ca.pfx";
    private const string CaCertCerName = "ca.cer";
    private const string CaPassFileName = "ca.key";

    private const int MaxRetiredLeaves = 4;
    private readonly string _certsDirectory;
    private readonly Action<string>? _log;
    private readonly Lock _lock = new();
    private readonly List<X509Certificate2> _retiredLeaves = [];
    private X509Certificate2? _rootCa;
    private X509Certificate2? _leafCert;
    private string? _leafIp;

    public CertManager(string certsDirectory, Action<string>? log = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(certsDirectory);
        _certsDirectory = certsDirectory;
        _log = log;
    }

    public X509Certificate2 EnsureRootCa()
    {
        lock (_lock)
        {
            if (_rootCa is not null && _rootCa.NotAfter > DateTimeOffset.UtcNow.AddDays(30))
                return _rootCa;

            Directory.CreateDirectory(_certsDirectory);
            RestrictDirectoryToCurrentUser(_certsDirectory);

            var pfxPath = Path.Combine(_certsDirectory, CaFileName);
            var passPath = Path.Combine(_certsDirectory, CaPassFileName);
            var cerPath = Path.Combine(_certsDirectory, CaCertCerName);

            var oldThumbprint = "none";
            var regenReason = "missing";

            if (File.Exists(pfxPath) && File.Exists(passPath))
            {
                try
                {
                    var pass = ReadProtectedPassphrase(passPath);
                    var loaded = X509CertificateLoader.LoadPkcs12FromFile(
                        pfxPath,
                        pass,
                        X509KeyStorageFlags.Exportable | X509KeyStorageFlags.UserKeySet);

                    oldThumbprint = ShortThumbprint(loaded.Thumbprint);
                    if (loaded.HasPrivateKey && loaded.NotAfter > DateTimeOffset.UtcNow.AddDays(30))
                    {
                        _rootCa = loaded;
                        EnsurePublicCertFile(cerPath, loaded);
                        return _rootCa;
                    }

                    regenReason = loaded.HasPrivateKey ? "expiring_soon" : "no_private_key";
                    loaded.Dispose();
                }
                catch (Exception ex)
                {
                    regenReason = $"load_failed: {ex.GetType().Name}";
                }
            }

            _rootCa?.Dispose();
            _rootCa = CreateAndPersistRootCa(pfxPath, passPath, cerPath);
            var newThumbprint = ShortThumbprint(_rootCa.Thumbprint);
            if (!string.Equals(regenReason, "missing", StringComparison.Ordinal))
            {
                _log?.Invoke($"[证书] 已重新生成根 CA（原因={regenReason}，旧={oldThumbprint}，新={newThumbprint}），请重新安装 .mobileconfig 描述文件。");
            }
            return _rootCa;
        }
    }

    public X509Certificate2 GetOrCreateServerCertificate(IPAddress lanIp)
    {
        ArgumentNullException.ThrowIfNull(lanIp);

        var normalizedIp = lanIp.IsIPv4MappedToIPv6 ? lanIp.MapToIPv4() : lanIp;
        var ipText = normalizedIp.ToString();

        lock (_lock)
        {
            if (_leafCert is not null
                && string.Equals(_leafIp, ipText, StringComparison.Ordinal)
                && _leafCert.NotAfter > DateTimeOffset.UtcNow.AddDays(7))
            {
                return _leafCert;
            }

            var ca = EnsureRootCa();
            var leaf = CreateServerLeafCertificate(ca, normalizedIp);
            if (_leafCert is not null)
            {
                _retiredLeaves.Add(_leafCert);
                while (_retiredLeaves.Count > MaxRetiredLeaves)
                {
                    var oldest = _retiredLeaves[0];
                    _retiredLeaves.RemoveAt(0);
                    oldest.Dispose();
                }
            }
            _leafCert = leaf;
            _leafIp = ipText;
            return _leafCert;
        }
    }

    public byte[] ExportPublicCaDer()
    {
        var ca = EnsureRootCa();
        return ca.Export(X509ContentType.Cert);
    }

    public string BuildMobileConfigXml(string? displayHost = null)
    {
        var der = ExportPublicCaDer();
        var certBase64 = Convert.ToBase64String(der, Base64FormattingOptions.InsertLineBreaks);
        var hostLabel = string.IsNullOrWhiteSpace(displayHost) ? "LAN" : displayHost.Trim();

        var rootPayloadUuid = DeterministicGuid($"root:{hostLabel}:{Convert.ToHexString(SHA256.HashData(der))[..16]}").ToString().ToUpperInvariant();
        var profileUuid = DeterministicGuid($"profile:{hostLabel}:{rootPayloadUuid}").ToString().ToUpperInvariant();

        var doc = new XDocument(
            new XDeclaration("1.0", "UTF-8", null),
            new XDocumentType("plist", "-//Apple//DTD PLIST 1.0//EN", "http://www.apple.com/DTDs/PropertyList-1.0.dtd", null),
            new XElement("plist",
                new XAttribute("version", "1.0"),
                new XElement("dict",
                    new XElement("key", "PayloadContent"),
                    new XElement("array",
                        new XElement("dict",
                            new XElement("key", "PayloadCertificateFileName"),
                            new XElement("string", "LegacyIPAManagerLANRootCA.cer"),
                            new XElement("key", "PayloadContent"),
                            new XElement("data", certBase64),
                            new XElement("key", "PayloadDescription"),
                            new XElement("string", "Installs the local LAN Root CA for Legacy IPA Manager OTA installation."),
                            new XElement("key", "PayloadDisplayName"),
                            new XElement("string", "Legacy IPA Manager LAN Root CA"),
                            new XElement("key", "PayloadIdentifier"),
                            new XElement("string", $"com.yktkada.ideviceweb.ca.{rootPayloadUuid}"),
                            new XElement("key", "PayloadType"),
                            new XElement("string", "com.apple.security.root"),
                            new XElement("key", "PayloadUUID"),
                            new XElement("string", rootPayloadUuid),
                            new XElement("key", "PayloadVersion"),
                            new XElement("integer", 1))),
                    new XElement("key", "PayloadDescription"),
                    new XElement("string", $"Trust local Legacy IPA Manager LAN server ({hostLabel}) for HTTPS OTA."),
                    new XElement("key", "PayloadDisplayName"),
                    new XElement("string", $"Legacy IPA Manager LAN ({hostLabel})"),
                    new XElement("key", "PayloadIdentifier"),
                    new XElement("string", $"com.yktkada.ideviceweb.profile.{profileUuid}"),
                    new XElement("key", "PayloadOrganization"),
                    new XElement("string", "Legacy IPA Manager"),
                    new XElement("key", "PayloadRemovalDisallowed"),
                    new XElement("false"),
                    new XElement("key", "PayloadType"),
                    new XElement("string", "Configuration"),
                    new XElement("key", "PayloadUUID"),
                    new XElement("string", profileUuid),
                    new XElement("key", "PayloadVersion"),
                    new XElement("integer", 1))));

        return doc.Declaration + Environment.NewLine + doc.ToString();
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _leafCert?.Dispose();
            _leafCert = null;
            foreach (var retired in _retiredLeaves)
                retired.Dispose();
            _retiredLeaves.Clear();
            _rootCa?.Dispose();
            _rootCa = null;
        }
    }

    private X509Certificate2 CreateAndPersistRootCa(string pfxPath, string passPath, string cerPath)
    {
        using var rsa = RSA.Create(2048);
        var subject = new X500DistinguishedName("CN=Legacy IPA Manager LAN Root CA, O=Legacy IPA Manager");
        var req = new CertificateRequest(subject, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, false));

        var now = DateTimeOffset.UtcNow;
        using var transientCa = req.CreateSelfSigned(now.AddDays(-1), now.AddYears(10));

        var pass = Convert.ToBase64String(RandomNumberGenerator.GetBytes(24));
        var pfxBytes = transientCa.Export(X509ContentType.Pfx, pass);

        var passBytes = EncodeProtectedPassphrase(pass);
        WriteFileAtomicWithCurrentUserAcl(passPath, passBytes);
        WriteFileAtomicWithCurrentUserAcl(pfxPath, pfxBytes);

        var loaded = X509CertificateLoader.LoadPkcs12(
            pfxBytes,
            pass,
            X509KeyStorageFlags.Exportable | X509KeyStorageFlags.UserKeySet);
        EnsurePublicCertFile(cerPath, loaded);
        return loaded;
    }

    private static X509Certificate2 CreateServerLeafCertificate(X509Certificate2 ca, IPAddress lanIp)
    {
        using var leafKey = RSA.Create(2048);
        var subject = new X500DistinguishedName($"CN={lanIp}");
        var req = new CertificateRequest(subject, leafKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment,
            true));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") },
            false));

        var san = new SubjectAlternativeNameBuilder();
        san.AddIpAddress(lanIp);
        if (!IPAddress.IsLoopback(lanIp))
            san.AddIpAddress(IPAddress.Loopback);
        san.AddDnsName("localhost");
        req.CertificateExtensions.Add(san.Build());
        req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, false));

        var serial = new byte[16];
        RandomNumberGenerator.Fill(serial);
        serial[0] &= 0x7F; // positive ASN.1 integer

        var now = DateTimeOffset.UtcNow;
        using var signed = req.Create(ca, now.AddDays(-1), now.AddDays(365), serial);
        using var withKey = signed.CopyWithPrivateKey(leafKey);

        // Reload via PKCS#12 into UserKeySet so Windows Schannel can serve TLS cleanly.
        var pfx = withKey.Export(X509ContentType.Pfx);
        return X509CertificateLoader.LoadPkcs12(pfx, (string?)null, X509KeyStorageFlags.UserKeySet);
    }

    private static void EnsurePublicCertFile(string cerPath, X509Certificate2 ca)
    {
        var der = ca.Export(X509ContentType.Cert);
        File.WriteAllBytes(cerPath, der);
    }

    private void RestrictDirectoryToCurrentUser(string path)
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            var sid = WindowsIdentity.GetCurrent().User;
            if (sid is null) return;
            var info = new DirectoryInfo(path);
            var security = info.GetAccessControl();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            security.AddAccessRule(new FileSystemAccessRule(
                sid,
                FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
            info.SetAccessControl(security);
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[安全][警告] 限制目录 ACL 失败（{path}）：{ex.Message}");
        }
    }

    private void RestrictFileToCurrentUser(string path)
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            var sid = WindowsIdentity.GetCurrent().User;
            if (sid is null) return;
            var info = new FileInfo(path);
            var security = info.GetAccessControl();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            security.AddAccessRule(new FileSystemAccessRule(
                sid,
                FileSystemRights.FullControl,
                AccessControlType.Allow));
            info.SetAccessControl(security);
        }
        catch (Exception ex)
        {
            _log?.Invoke($"[安全][警告] 限制文件 ACL 失败（{path}）：{ex.Message}");
        }
    }

    private void WriteFileAtomicWithCurrentUserAcl(string targetPath, byte[] data)
    {
        var dir = Path.GetDirectoryName(targetPath) ?? _certsDirectory;
        var tmpPath = Path.Combine(dir, $".tmp-{Guid.NewGuid():N}");
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var security = BuildCurrentUserFileSecurity();
                if (security is not null)
                {
                    try
                    {
                        var tmpInfo = new FileInfo(tmpPath);
                        using (var fs = tmpInfo.Create(
                            FileMode.CreateNew,
                            FileSystemRights.FullControl,
                            FileShare.None,
                            bufferSize: 4096,
                            FileOptions.None,
                            security))
                        {
                            fs.Write(data, 0, data.Length);
                            fs.Flush(flushToDisk: true);
                        }
                        File.Move(tmpPath, targetPath, overwrite: true);
                        return;
                    }
                    catch (Exception ex)
                    {
                        TryDeleteQuietly(tmpPath);
                        _log?.Invoke($"[安全][警告] 原子创建并设置 ACL 失败（{targetPath}），降级为常规写入后设置 ACL：{ex.Message}");
                    }
                }
            }

            File.WriteAllBytes(tmpPath, data);
            RestrictFileToCurrentUser(tmpPath);
            File.Move(tmpPath, targetPath, overwrite: true);
        }
        catch
        {
            TryDeleteQuietly(tmpPath);
            throw;
        }
    }

    private static FileSecurity? BuildCurrentUserFileSecurity()
    {
        if (!OperatingSystem.IsWindows()) return null;
        var sid = WindowsIdentity.GetCurrent().User;
        if (sid is null) return null;
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(
            sid,
            FileSystemRights.FullControl,
            AccessControlType.Allow));
        return security;
    }

    private static void TryDeleteQuietly(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { /* best-effort temp cleanup */ }
    }

    private byte[] EncodeProtectedPassphrase(string passphrase)
    {
        if (OperatingSystem.IsWindows())
        {
            try
            {
                var raw = Encoding.UTF8.GetBytes(passphrase);
                var protectedBytes = ProtectedData.Protect(raw, null, DataProtectionScope.CurrentUser);
                return Encoding.UTF8.GetBytes("DPAPI:" + Convert.ToBase64String(protectedBytes));
            }
            catch (Exception ex)
            {
                _log?.Invoke($"[安全][警告] DPAPI 加密失败，降级为仅 ACL 保护文件：{ex.Message}");
            }
        }

        return Encoding.UTF8.GetBytes(passphrase);
    }

    private static string ReadProtectedPassphrase(string passPath)
    {
        var content = File.ReadAllText(passPath, Encoding.UTF8).Trim();
        if (OperatingSystem.IsWindows() && content.StartsWith("DPAPI:", StringComparison.Ordinal))
        {
            var blob = Convert.FromBase64String(content["DPAPI:".Length..]);
            var raw = ProtectedData.Unprotect(blob, null, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(raw);
        }

        return content;
    }

    private static Guid DeterministicGuid(string seed)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(seed));
        Span<byte> bytes = stackalloc byte[16];
        hash[..16].CopyTo(bytes);
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x40);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid(bytes);
    }

    private static string ShortThumbprint(string? thumbprint)
    {
        if (string.IsNullOrEmpty(thumbprint))
            return "none";
        return thumbprint.Length <= 8 ? thumbprint : thumbprint[..8];
    }
}

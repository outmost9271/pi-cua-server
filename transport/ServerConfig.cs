using System.Net;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using DeepSeek.Cua.Protocol;

namespace PiCua;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class ServerConfig
{
    public required string Listen { get; init; }
    public required int Port { get; init; }
    public required string Psk { get; init; }
    public string? Certificate { get; init; }

    public static ServerConfig Load(string path = "config.json")
    {
        var config = WireJson.Parse(File.ReadAllText(path)).Deserialize<ServerConfig>(WireJson.Options)
            ?? throw new InvalidDataException("配置为空");
        if (!IPAddress.TryParse(config.Listen, out var address) || !IsPrivate(address))
            throw new InvalidDataException("listen 应为明确的本机回环或私网 IP 地址，不接受通配监听");
        if (config.Port is < 1 or > 65535) throw new InvalidDataException("port 必须介于 1 和 65535");
        if (string.IsNullOrWhiteSpace(config.Psk) || Encoding.UTF8.GetByteCount(config.Psk) is < 32 or > 256)
            throw new InvalidDataException("psk 必须是 32 至 256 字节的随机密钥");
        if (config.Certificate != null && string.IsNullOrWhiteSpace(config.Certificate))
            throw new InvalidDataException("certificate 应为 PFX 路径或 null");
        return config;
    }

    private static bool IsPrivate(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip) || ip.IsIPv6UniqueLocal) return true;
        return ip.GetAddressBytes() is [10, _, _, _] or [172, >= 16 and <= 31, _, _]
            or [192, 168, _, _] or [100, >= 64 and < 128, _, _];
    }

    public X509Certificate2 LoadCertificate()
    {
        var path = Path.GetFullPath(Certificate ?? "server.pfx");
        var password = Environment.GetEnvironmentVariable("CUA_PFX_PASSWORD");
        if (Certificate == null && !File.Exists(path)) Generate(path, password);
        // Schannel needs a persisted key container while Kestrel uses the certificate.
        var flags = OperatingSystem.IsWindows() ? X509KeyStorageFlags.DefaultKeySet : X509KeyStorageFlags.EphemeralKeySet;
        var cert = X509CertificateLoader.LoadPkcs12FromFile(path, password, flags);
        var now = DateTime.UtcNow;
        if (!cert.HasPrivateKey || cert.NotAfter.ToUniversalTime() <= now || cert.NotBefore.ToUniversalTime() > now)
        {
            cert.Dispose();
            throw new InvalidDataException("证书缺少私钥或不在有效期，未覆盖原文件");
        }
        return cert;
    }

    private void Generate(string path, string? password)
    {
        using var rsa = RSA.Create(3072);
        var csr = new CertificateRequest("CN=Pi CUA", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddIpAddress(IPAddress.Parse(Listen));
        csr.CertificateExtensions.Add(san.Build());
        csr.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        csr.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        csr.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection() { new("1.3.6.1.5.5.7.3.1") }, false));
        var now = DateTimeOffset.UtcNow;
        using var cert = csr.CreateSelfSigned(now.AddMinutes(-5), now.AddYears(5));
        var bytes = cert.Export(X509ContentType.Pfx, password);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = CreatePrivate(temp)) { file.Write(bytes); file.Flush(true); }
            File.Move(temp, path, overwrite: false);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); File.Delete(temp); }
    }

    private static FileStream CreatePrivate(string path)
    {
        if (!OperatingSystem.IsWindows())
            return File.Open(path, new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite });
        using var identity = WindowsIdentity.GetCurrent();
        var acl = new FileSecurity();
        acl.SetAccessRuleProtection(true, false);
        acl.AddAccessRule(new FileSystemAccessRule(identity.User!, FileSystemRights.FullControl, AccessControlType.Allow));
        return new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.Write, FileShare.None, 4096, FileOptions.None, acl);
    }
}
